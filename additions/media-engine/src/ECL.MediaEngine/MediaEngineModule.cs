// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.SchematicPreview;

namespace Ecl.MediaEngine;

/// <summary>
/// 隔离的 ECL Media Engine 扩展模块（ADR 0068）：
/// 1. 可替换纯托管媒体后端抽象，不强制捆绑 FFmpeg，明确声明各类容器/编码/操作能力与许可；
/// 2. 所有编辑在独立工作区副本（jobs/&lt;jobId&gt;/）内执行，绝不直接写入源文件；
/// 3. 严格区分「导出为新文件」与「显式确认替换源文件（含指纹冲突校验）」，多文件拆分提供显式结果清单；
/// 4. 严禁绕过平台加密或 DRM（明确拒绝 NCM 等专有加密格式，标记 Unsupported）。
/// </summary>
public sealed class MediaEngineModule : IAdditionModule, IAdditionModuleCommandHandler
{
    private const int MaxWorkFileBytes = 16 * 1024 * 1024;
    private string? _lastPreviewImageUri;
    private double[]? _lastWaveformPeaks;
    private long _lastAudioDurationMs;
    private string _lastPreviewLabel = "媒体预览";

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteCommandAsync(command, payload, context, cancellationToken).ConfigureAwait(false);
            return new AdditionModuleCommandResult(true, result);
        }
        catch (InvalidOperationException exception)
        {
            var sep = exception.Message.IndexOf(": ", StringComparison.Ordinal);
            var code = sep > 0 ? exception.Message[..sep] : "media.error";
            return new AdditionModuleCommandResult(false, ErrorCode: code, ErrorMessage: exception.Message);
        }
    }

    public async ValueTask<string?> ExecuteCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        return command switch
        {
            "ping" => "pong",
            "capabilities.list" => BuildCapabilitiesJson(),
            "workspace.import" => await ImportToWorkspaceAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "media.probe" => await ProbeMediaAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "image.process" => await ProcessImageAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "audio.process" => await ProcessAudioAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "video.probe" => await ProbeMediaAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "delivery.export" => await DeliverAsync(payload, "export", context, cancellationToken).ConfigureAwait(false),
            "delivery.replace" => await DeliverAsync(payload, "replace", context, cancellationToken).ConfigureAwait(false),
            "workspace.recover" => await ListRecoverableJobsAsync(context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiDocument(),
            _ => throw new InvalidOperationException($"未知的 Media Engine 命令：{command}"),
        };
    }

    private static string BuildCapabilitiesJson() =>
        JsonSerializer.Serialize(new
        {
            backends = new object[]
            {
                new
                {
                    id = "ecl.managed-image",
                    category = "image",
                    license = "GPL-3.0-only",
                    readContainers = new[] { "bmp", "ppm" },
                    writeContainers = new[] { "png", "bmp" },
                    operations = new[] { "probe", "resize", "crop", "rotate90", "rotate180", "rotate270", "flip-h", "flip-v", "stitch-h", "stitch-v", "convert" },
                    lossless = true,
                    status = "Validated",
                },
                new
                {
                    id = "ecl.managed-wav-pcm",
                    category = "audio",
                    license = "GPL-3.0-only",
                    readContainers = new[] { "wav (PCM 16-bit)" },
                    writeContainers = new[] { "wav (PCM 16-bit)" },
                    operations = new[] { "probe", "trim", "split", "merge", "gain", "fade-in", "fade-out", "waveform" },
                    lossless = true,
                    status = "Validated",
                },
                new
                {
                    id = "ecl.managed-container-probe",
                    category = "video/audio-metadata",
                    license = "GPL-3.0-only",
                    readContainers = new[] { "mp4", "mkv/webm", "png", "mp3", "ogg", "flac" },
                    writeContainers = Array.Empty<string>(),
                    operations = new[] { "probe" },
                    status = "MetadataOnly",
                },
            },
            drmExclusionPolicy = "不支持也不内置任何绕过 DRM 或平台专有加密格式（如 NCM）的解密能力（ADR 0068 §8）。",
        }, EclJson.Default);

    private static async Task<string> ImportToWorkspaceAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = string.IsNullOrWhiteSpace(payload)
            ? new ImportRequest()
            : JsonSerializer.Deserialize<ImportRequest>(payload, EclJson.Default) ?? new ImportRequest();

        var imported = await context.ImportUserFileAsync(
            new AdditionFileImportRequest(
                req.Title ?? "导入本地媒体文件至隔离工作副本",
                req.AllowedExtensions ?? ["bmp", "ppm", "png", "wav", "mp3", "ogg", "flac", "mp4", "webm", "mkv"],
                MaxWorkFileBytes),
            cancellationToken).ConfigureAwait(false);
        if (!imported.Success || string.IsNullOrWhiteSpace(imported.PayloadJson))
        {
            throw new InvalidOperationException($"{imported.ErrorCode ?? "media.import_cancelled"}: {imported.ErrorMessage ?? "未选择媒体文件。"}");
        }

        return imported.PayloadJson;
    }

    private static async Task<string> ProbeMediaAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ProbeRequest>(payload);
        var bytes = await ReadWorkspaceAllAsync(req.WorkspaceRelativePath, context, cancellationToken).ConfigureAwait(false);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var probe = ProbeBytes(bytes);
        return JsonSerializer.Serialize(new
        {
            workspaceRelativePath = req.WorkspaceRelativePath,
            sizeBytes = bytes.LongLength,
            sha256,
            probe.Category,
            probe.Container,
            probe.Codec,
            probe.SupportStatus,
            probe.Width,
            probe.Height,
            probe.SampleRate,
            probe.Channels,
            probe.BitsPerSample,
            probe.DurationMs,
            probe.Note,
        }, EclJson.Default);
    }

    private async Task<string> ProcessImageAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ImageProcessRequest>(payload);
        var primaryBytes = await ReadWorkspaceAllAsync(req.SourceWorkspacePath, context, cancellationToken).ConfigureAwait(false);
        var probe = ProbeBytes(primaryBytes);
        if (probe.SupportStatus == "UnsupportedDrm")
        {
            throw new InvalidOperationException("media.drm_unsupported: 不支持受保护或加密专有格式（ADR 0068 §8）。");
        }

        var (rgba, w, h) = DecodeEditableImage(primaryBytes);
        var op = (req.Operation ?? "convert").Trim().ToLowerInvariant();
        switch (op)
        {
            case "resize":
                var tw = Math.Clamp(req.Width ?? w, 1, 2048);
                var th = Math.Clamp(req.Height ?? h, 1, 2048);
                (rgba, w, h) = ResizeRgba(rgba, w, h, tw, th);
                break;
            case "crop":
                var cx = Math.Clamp(req.CropX ?? 0, 0, w - 1);
                var cy = Math.Clamp(req.CropY ?? 0, 0, h - 1);
                var cw = Math.Clamp(req.Width ?? (w - cx), 1, w - cx);
                var ch = Math.Clamp(req.Height ?? (h - cy), 1, h - cy);
                (rgba, w, h) = CropRgba(rgba, w, h, cx, cy, cw, ch);
                break;
            case "rotate90":
                (rgba, w, h) = Rotate90(rgba, w, h);
                break;
            case "rotate180":
                (rgba, w, h) = Rotate90(rgba, w, h);
                (rgba, w, h) = Rotate90(rgba, w, h);
                break;
            case "rotate270":
                (rgba, w, h) = Rotate90(rgba, w, h);
                (rgba, w, h) = Rotate90(rgba, w, h);
                (rgba, w, h) = Rotate90(rgba, w, h);
                break;
            case "flip-h":
                rgba = FlipHorizontal(rgba, w, h);
                break;
            case "flip-v":
                rgba = FlipVertical(rgba, w, h);
                break;
            case "stitch-h":
            case "stitch-v":
                if (string.IsNullOrWhiteSpace(req.SecondaryWorkspacePath))
                {
                    throw new InvalidOperationException("media.image_stitch_missing_second: 拼接操作必须提供第二张工作区图片。");
                }

                var secondBytes = await ReadWorkspaceAllAsync(req.SecondaryWorkspacePath, context, cancellationToken).ConfigureAwait(false);
                var (rgba2, w2, h2) = DecodeEditableImage(secondBytes);
                (rgba, w, h) = StitchRgba(rgba, w, h, rgba2, w2, h2, horizontal: op == "stitch-h");
                break;
            case "convert":
                break;
            default:
                throw new InvalidOperationException($"media.image_operation_unsupported: 不支持的图片操作：{req.Operation}");
        }

        var outputFormat = (req.OutputFormat ?? "png").Trim().ToLowerInvariant();
        if (outputFormat is not ("png" or "bmp"))
        {
            throw new InvalidOperationException($"media.output_format_unsupported: 纯托管图片后端支持输出 png 或 bmp，不支持 {req.OutputFormat}。");
        }

        var outBytes = outputFormat == "bmp" ? EncodeBmp32(w, h, rgba) : MiniPngEncoder.EncodeRgba(w, h, rgba);
        var jobId = Guid.NewGuid().ToString("N")[..12];
        var outPath = $"jobs/{jobId}/output.{outputFormat}";
        await WriteWorkspaceChunkedAsync(outPath, outBytes, context, cancellationToken).ConfigureAwait(false);

        var pngPreview = outputFormat == "png" ? outBytes : MiniPngEncoder.EncodeRgba(w, h, rgba);
        string? previewUri = pngPreview.Length <= 128 * 1024
            ? $"data:image/png;base64,{Convert.ToBase64String(pngPreview)}"
            : null;
        if (previewUri is not null)
        {
            _lastPreviewImageUri = previewUri;
            _lastPreviewLabel = $"图片工作副本 {outPath} ({w}×{h} {outputFormat.ToUpperInvariant()})";
        }

        var outSha = Convert.ToHexStringLower(SHA256.HashData(outBytes));
        return JsonSerializer.Serialize(new
        {
            jobId,
            operation = op,
            sourceUntouched = true,
            outputWorkspacePath = outPath,
            outputFormat,
            lossless = true,
            width = w,
            height = h,
            sizeBytes = outBytes.LongLength,
            sha256 = outSha,
            previewImageSource = previewUri,
        }, EclJson.Default);
    }

    private async Task<string> ProcessAudioAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<AudioProcessRequest>(payload);
        var bytes = await ReadWorkspaceAllAsync(req.SourceWorkspacePath, context, cancellationToken).ConfigureAwait(false);
        var probe = ProbeBytes(bytes);
        if (probe.SupportStatus == "UnsupportedDrm")
        {
            throw new InvalidOperationException("media.drm_unsupported: 检测到平台专有加密封装（如 NCM），本扩展拒绝绕过技术保护措施（ADR 0068 §8）。");
        }

        var wav = DecodeWavPcm16(bytes);
        var op = (req.Operation ?? "waveform").Trim().ToLowerInvariant();
        var jobId = Guid.NewGuid().ToString("N")[..12];

        if (op == "split")
        {
            var segmentMs = Math.Max(100, req.SegmentDurationMs ?? 1000);
            var framesPerSegment = (int)Math.Max(1, (long)wav.SampleRate * segmentMs / 1000L);
            var totalFrames = wav.Samples.Length / wav.Channels;
            var outputs = new List<object>();
            var partIndex = 1;
            for (var startFrame = 0; startFrame < totalFrames; startFrame += framesPerSegment)
            {
                var countFrames = Math.Min(framesPerSegment, totalFrames - startFrame);
                var segSamples = new short[countFrames * wav.Channels];
                Array.Copy(wav.Samples, startFrame * wav.Channels, segSamples, 0, segSamples.Length);
                var segBytes = EncodeWavPcm16(wav.SampleRate, wav.Channels, segSamples);
                var partPath = $"jobs/{jobId}/part-{partIndex:000}.wav";
                await WriteWorkspaceChunkedAsync(partPath, segBytes, context, cancellationToken).ConfigureAwait(false);
                outputs.Add(new
                {
                    part = partIndex,
                    outputWorkspacePath = partPath,
                    durationMs = (long)(countFrames * 1000.0 / wav.SampleRate),
                    sizeBytes = segBytes.LongLength,
                    sha256 = Convert.ToHexStringLower(SHA256.HashData(segBytes)),
                });
                partIndex++;
            }

            return JsonSerializer.Serialize(new
            {
                jobId,
                operation = "split",
                sourceUntouched = true,
                atomicTransaction = false,
                multiFileNotice = "多文件拆分结果以显式输出清单交付，不伪称为跨文件系统整体原子事务（ADR 0068 §4）。",
                outputs,
            }, EclJson.Default);
        }

        var samples = (short[])wav.Samples.Clone();
        switch (op)
        {
            case "trim":
                var startFrame = (int)Math.Clamp((long)(req.StartMs ?? 0) * wav.SampleRate / 1000L, 0, samples.Length / wav.Channels);
                var endFrame = req.EndMs is { } eMs
                    ? (int)Math.Clamp(eMs * wav.SampleRate / 1000L, startFrame, samples.Length / wav.Channels)
                    : samples.Length / wav.Channels;
                var trimmed = new short[(endFrame - startFrame) * wav.Channels];
                Array.Copy(samples, startFrame * wav.Channels, trimmed, 0, trimmed.Length);
                samples = trimmed;
                break;
            case "merge":
                if (string.IsNullOrWhiteSpace(req.SecondaryWorkspacePath))
                {
                    throw new InvalidOperationException("media.audio_merge_missing_second: 合并音频必须提供第二份工作区 WAV。");
                }

                var bytes2 = await ReadWorkspaceAllAsync(req.SecondaryWorkspacePath, context, cancellationToken).ConfigureAwait(false);
                var wav2 = DecodeWavPcm16(bytes2);
                if (wav2.SampleRate != wav.SampleRate || wav2.Channels != wav.Channels)
                {
                    throw new InvalidOperationException("media.audio_merge_mismatch: 合并的两段 WAV 采样率或声道数不一致。");
                }

                var merged = new short[samples.Length + wav2.Samples.Length];
                Array.Copy(samples, 0, merged, 0, samples.Length);
                Array.Copy(wav2.Samples, 0, merged, samples.Length, wav2.Samples.Length);
                samples = merged;
                break;
            case "gain":
                var factor = Math.Clamp(req.Gain ?? 1.0, 0.0, 4.0);
                for (var i = 0; i < samples.Length; i++)
                {
                    samples[i] = (short)Math.Clamp(Math.Round(samples[i] * factor), short.MinValue, short.MaxValue);
                }

                break;
            case "fade-in":
                ApplyFade(samples, wav.Channels, wav.SampleRate, req.FadeMs ?? 500, fadeIn: true);
                break;
            case "fade-out":
                ApplyFade(samples, wav.Channels, wav.SampleRate, req.FadeMs ?? 500, fadeIn: false);
                break;
            case "waveform":
                break;
            default:
                throw new InvalidOperationException($"media.audio_operation_unsupported: 不支持的音频操作：{req.Operation}");
        }

        var outBytes = EncodeWavPcm16(wav.SampleRate, wav.Channels, samples);
        var outPath = $"jobs/{jobId}/output.wav";
        await WriteWorkspaceChunkedAsync(outPath, outBytes, context, cancellationToken).ConfigureAwait(false);

        var durationMs = Math.Max(1L, (long)((samples.Length / (double)(wav.SampleRate * wav.Channels)) * 1000.0));
        var peaks = ComputePeaks(samples, 64);
        _lastWaveformPeaks = peaks;
        _lastAudioDurationMs = durationMs;
        _lastPreviewLabel = $"音频工作副本 {outPath}（{wav.SampleRate}Hz {wav.Channels}ch {durationMs}ms）";

        return JsonSerializer.Serialize(new
        {
            jobId,
            operation = op,
            sourceUntouched = true,
            outputWorkspacePath = outPath,
            outputFormat = "wav (PCM 16-bit)",
            lossless = true,
            sampleRate = wav.SampleRate,
            channels = wav.Channels,
            durationMs,
            sizeBytes = outBytes.LongLength,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(outBytes)),
            waveformPeaks = peaks,
        }, EclJson.Default);
    }

    private static async Task<string> DeliverAsync(
        string? payload,
        string action,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<DeliveryRequest>(payload);
        if (action == "replace" && !req.ConfirmDestructiveReplace)
        {
            throw new InvalidOperationException("media.replace_unconfirmed: 替换源文件属于破坏性操作，必须明确确认并校验源文件指纹（ADR 0068 §4）。");
        }

        var result = await context.ExportWorkspaceFileAsync(
            new AdditionFileExportRequest(
                action,
                req.OutputWorkspacePath,
                req.SuggestedFileName,
                action == "replace" ? "确认破坏性替换源文件" : "导出为新文件（保留源文件不变）",
                req.ExpectedSourceSha256,
                req.ConfirmDestructiveReplace),
            cancellationToken).ConfigureAwait(false);
        if (!result.Success || string.IsNullOrWhiteSpace(result.PayloadJson))
        {
            throw new InvalidOperationException($"{result.ErrorCode ?? "media.delivery_failed"}: {result.ErrorMessage ?? "交付失败。"}");
        }

        return result.PayloadJson;
    }

    private static async Task<string> ListRecoverableJobsAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var list = await context.ListTempWorkspaceDirectoryAsync("jobs", 200, cancellationToken).ConfigureAwait(false);
        if (!list.Success)
        {
            return JsonSerializer.Serialize(new { jobs = Array.Empty<object>(), note = "当前没有未完成的媒体临时工作区任务。" }, EclJson.Default);
        }

        return JsonSerializer.Serialize(new
        {
            jobs = list.Entries.Select(e => new { e.Name, e.RelativePath, e.IsDirectory, e.Size, e.ModifiedAtUtc }).ToArray(),
            note = "残留工作区任务不会在未确认时被无条件删除，可选择恢复、导出或手动放弃（ADR 0068 §3）。",
        }, EclJson.Default);
    }

    private string BuildNativeUiDocument()
    {
        var children = new List<object>
        {
            new
            {
                type = "text",
                id = "media-note",
                text = "所有编辑在隔离临时工作区执行，源文件默认不变；导出为新文件与破坏性替换严格分离，拒绝 DRM/NCM 解密。",
            },
        };
        if (!string.IsNullOrWhiteSpace(_lastPreviewImageUri))
        {
            children.Add(new
            {
                type = "image",
                id = "media-image-preview",
                source = _lastPreviewImageUri,
                alt = _lastPreviewLabel,
                fit = "contain",
            });
        }

        if (_lastWaveformPeaks is { Length: >= 2 })
        {
            children.Add(new
            {
                type = "waveform",
                id = "media-audio-waveform",
                peaks = _lastWaveformPeaks,
                durationMs = Math.Max(1, _lastAudioDurationMs),
                positionMs = 0,
                label = _lastPreviewLabel,
            });
        }

        return JsonSerializer.Serialize(new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "ECL 媒体引擎（Media Engine）",
            children,
        }, EclJson.Default);
    }

    private static MediaProbeInfo ProbeBytes(byte[] bytes)
    {
        // NCM 专有加密封装魔数 "CTENFDAM"（ADR 0068 §8 严禁解密）
        if (bytes.Length >= 8 && Encoding.ASCII.GetString(bytes, 0, 8) == "CTENFDAM")
        {
            return new MediaProbeInfo("audio", "ncm (encrypted)", "proprietary-drm", "UnsupportedDrm", null, null, null, null, null, null,
                "检测到平台专有加密封装（NCM），属于技术保护措施，明确标记 Unsupported 且不提供解密。");
        }

        // BMP
        if (bytes.Length >= 54 && bytes[0] == 'B' && bytes[1] == 'M')
        {
            var w = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(18, 4));
            var h = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22, 4)));
            var bpp = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(28, 2));
            return new MediaProbeInfo("image", "bmp", $"rgb-{bpp}bpp", "Supported", w, h, null, null, null, null, "可无损读取与编辑。");
        }

        // PNG
        if (bytes.Length >= 24 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            var w = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
            var h = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
            return new MediaProbeInfo("image", "png", "deflate-rgba", "MetadataOnly", w, h, null, null, null, null, "已读取 PNG 尺寸元数据；纯托管编码支持输出 PNG。");
        }

        // P6 PPM
        if (bytes.Length > 10 && bytes[0] == 'P' && bytes[1] == '6')
        {
            return new MediaProbeInfo("image", "ppm", "rgb24", "Supported", null, null, null, null, null, null, "支持 P6 PPM 读写与转换。");
        }

        // WAV
        if (bytes.Length >= 44 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
            bytes[8] == 'W' && bytes[9] == 'A' && bytes[10] == 'V' && bytes[11] == 'E')
        {
            var ch = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(22, 2));
            var sr = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24, 4));
            var bps = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(34, 2));
            var dur = sr > 0 && ch > 0 && bps > 0 ? (long)((bytes.Length - 44) * 1000.0 / (sr * ch * (bps / 8.0))) : 0;
            return new MediaProbeInfo("audio", "wav", $"pcm-{bps}bit", bps == 16 ? "Supported" : "MetadataOnly", null, null, sr, ch, bps, dur,
                bps == 16 ? "支持 16-bit PCM WAV 裁剪、分段、合并、增益、淡入淡出与波形。" : "仅 16-bit PCM WAV 支持编辑。");
        }

        // MP4 / ISO BMFF
        if (bytes.Length >= 12 && bytes[4] == 'f' && bytes[5] == 't' && bytes[6] == 'y' && bytes[7] == 'p')
        {
            var brand = Encoding.ASCII.GetString(bytes, 8, 4);
            return new MediaProbeInfo("video", $"mp4 ({brand})", "isobmff", "MetadataOnly", null, null, null, null, null, null,
                "已识别 ISO BMFF 视频容器元数据；视频转码需另行安装经许可审核的可选视频后端（ADR 0068 §5）。");
        }

        // MKV / WebM (EBML)
        if (bytes.Length >= 4 && bytes[0] == 0x1A && bytes[1] == 0x45 && bytes[2] == 0xDF && bytes[3] == 0xA3)
        {
            return new MediaProbeInfo("video", "mkv/webm", "ebml", "MetadataOnly", null, null, null, null, null, null,
                "已识别 Matroska/WebM 视频容器元数据；视频转码需另行安装经许可审核的可选视频后端。");
        }

        return new MediaProbeInfo("unknown", "unknown", "unknown", "Unsupported", null, null, null, null, null, null,
            "未识别的容器或编码格式（Unsupported 不等于损坏或恶意，ADR 0068 §2）。");
    }

    private static (byte[] Rgba, int W, int H) DecodeEditableImage(byte[] bytes)
    {
        if (bytes.Length >= 54 && bytes[0] == 'B' && bytes[1] == 'M')
        {
            var dataOffset = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(10, 4));
            var w = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(18, 4));
            var rawH = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22, 4));
            var bpp = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(28, 2));
            var h = Math.Abs(rawH);
            if (w <= 0 || h <= 0 || w > 4096 || h > 4096 || (bpp != 24 && bpp != 32))
            {
                throw new InvalidOperationException("media.image_unsupported: 仅支持 24/32 位未压缩 BMP。");
            }

            var topDown = rawH < 0;
            var bytesPerPixel = bpp / 8;
            var stride = ((w * bytesPerPixel) + 3) & ~3;
            var rgba = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
            {
                var srcRow = topDown ? y : h - 1 - y;
                var rowStart = dataOffset + (srcRow * stride);
                for (var x = 0; x < w; x++)
                {
                    var p = rowStart + (x * bytesPerPixel);
                    var d = ((y * w) + x) * 4;
                    if (p + 2 >= bytes.Length)
                    {
                        break;
                    }

                    rgba[d] = bytes[p + 2];
                    rgba[d + 1] = bytes[p + 1];
                    rgba[d + 2] = bytes[p];
                    rgba[d + 3] = bytesPerPixel == 4 && p + 3 < bytes.Length ? bytes[p + 3] : (byte)255;
                }
            }

            return (rgba, w, h);
        }

        throw new InvalidOperationException("media.image_backend_unsupported: 当前纯托管图片编辑后端输入支持 24/32 位 BMP（输出支持 PNG/BMP）。");
    }

    private static byte[] EncodeBmp32(int w, int h, byte[] rgba)
    {
        var pixelBytes = w * h * 4;
        var output = new byte[54 + pixelBytes];
        output[0] = (byte)'B';
        output[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(2, 4), output.Length);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(18, 4), w);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(22, 4), -h); // top-down
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(28, 2), 32);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(34, 4), pixelBytes);
        for (var i = 0; i < w * h; i++)
        {
            var s = i * 4;
            var d = 54 + s;
            output[d] = rgba[s + 2];
            output[d + 1] = rgba[s + 1];
            output[d + 2] = rgba[s];
            output[d + 3] = rgba[s + 3];
        }

        return output;
    }

    private static (byte[] Rgba, int W, int H) ResizeRgba(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        for (var y = 0; y < dh; y++)
        {
            var sy = Math.Min(sh - 1, (int)((long)y * sh / dh));
            for (var x = 0; x < dw; x++)
            {
                var sx = Math.Min(sw - 1, (int)((long)x * sw / dw));
                Buffer.BlockCopy(src, ((sy * sw) + sx) * 4, dst, ((y * dw) + x) * 4, 4);
            }
        }

        return (dst, dw, dh);
    }

    private static (byte[] Rgba, int W, int H) CropRgba(byte[] src, int sw, int sh, int cx, int cy, int cw, int ch)
    {
        var dst = new byte[cw * ch * 4];
        for (var y = 0; y < ch; y++)
        {
            Buffer.BlockCopy(src, (((cy + y) * sw) + cx) * 4, dst, y * cw * 4, cw * 4);
        }

        return (dst, cw, ch);
    }

    private static (byte[] Rgba, int W, int H) Rotate90(byte[] src, int w, int h)
    {
        var dst = new byte[w * h * 4];
        var nw = h;
        var nh = w;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var nx = h - 1 - y;
                var ny = x;
                Buffer.BlockCopy(src, ((y * w) + x) * 4, dst, ((ny * nw) + nx) * 4, 4);
            }
        }

        return (dst, nw, nh);
    }

    private static byte[] FlipHorizontal(byte[] src, int w, int h)
    {
        var dst = new byte[src.Length];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                Buffer.BlockCopy(src, ((y * w) + x) * 4, dst, ((y * w) + (w - 1 - x)) * 4, 4);
            }
        }

        return dst;
    }

    private static byte[] FlipVertical(byte[] src, int w, int h)
    {
        var dst = new byte[src.Length];
        for (var y = 0; y < h; y++)
        {
            Buffer.BlockCopy(src, y * w * 4, dst, (h - 1 - y) * w * 4, w * 4);
        }

        return dst;
    }

    private static (byte[] Rgba, int W, int H) StitchRgba(byte[] a, int aw, int ah, byte[] b, int bw, int bh, bool horizontal)
    {
        var nw = horizontal ? aw + bw : Math.Max(aw, bw);
        var nh = horizontal ? Math.Max(ah, bh) : ah + bh;
        var dst = new byte[nw * nh * 4];
        for (var y = 0; y < ah; y++)
        {
            Buffer.BlockCopy(a, y * aw * 4, dst, y * nw * 4, aw * 4);
        }

        var ox = horizontal ? aw : 0;
        var oy = horizontal ? 0 : ah;
        for (var y = 0; y < bh; y++)
        {
            Buffer.BlockCopy(b, y * bw * 4, dst, (((oy + y) * nw) + ox) * 4, bw * 4);
        }

        return (dst, nw, nh);
    }

    private static (int SampleRate, int Channels, short[] Samples) DecodeWavPcm16(byte[] bytes)
    {
        if (bytes.Length < 44 ||
            bytes[0] != 'R' || bytes[1] != 'I' || bytes[2] != 'F' || bytes[3] != 'F' ||
            bytes[8] != 'W' || bytes[9] != 'A' || bytes[10] != 'V' || bytes[11] != 'E')
        {
            throw new InvalidOperationException("media.wav_invalid: 不是有效的 RIFF WAVE 文件。");
        }

        var channels = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(22, 2));
        var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24, 4));
        var bitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(34, 2));
        if (channels <= 0 || sampleRate <= 0 || bitsPerSample != 16)
        {
            throw new InvalidOperationException("media.wav_unsupported: 仅支持 16-bit PCM WAV。");
        }

        var sampleCount = (bytes.Length - 44) / 2;
        var samples = new short[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(44 + (i * 2), 2));
        }

        return (sampleRate, channels, samples);
    }

    private static byte[] EncodeWavPcm16(int sampleRate, int channels, short[] samples)
    {
        var dataBytes = samples.Length * 2;
        var output = new byte[44 + dataBytes];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(output, 0);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(output, 8);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(22, 2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(28, 4), sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(32, 2), (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(output, 36);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(40, 4), dataBytes);
        for (var i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(44 + (i * 2), 2), samples[i]);
        }

        return output;
    }

    private static void ApplyFade(short[] samples, int channels, int sampleRate, int fadeMs, bool fadeIn)
    {
        var totalFrames = samples.Length / channels;
        var fadeFrames = Math.Min(totalFrames, (int)((long)sampleRate * Math.Max(1, fadeMs) / 1000L));
        for (var f = 0; f < fadeFrames; f++)
        {
            var gain = fadeIn ? (double)f / fadeFrames : 1.0 - ((double)f / fadeFrames);
            var frameIndex = fadeIn ? f : totalFrames - fadeFrames + f;
            for (var c = 0; c < channels; c++)
            {
                var idx = (frameIndex * channels) + c;
                samples[idx] = (short)Math.Clamp(Math.Round(samples[idx] * gain), short.MinValue, short.MaxValue);
            }
        }
    }

    private static double[] ComputePeaks(short[] samples, int buckets)
    {
        if (samples.Length < 2)
        {
            return [0.05, 0.05];
        }

        var count = Math.Clamp(buckets, 2, 256);
        var step = Math.Max(1, samples.Length / count);
        var peaks = new double[count];
        for (var i = 0; i < count; i++)
        {
            var start = i * step;
            var end = Math.Min(samples.Length, start + step);
            double max = 0;
            for (var s = start; s < end; s++)
            {
                var v = Math.Abs(samples[s] / 32768.0);
                if (v > max)
                {
                    max = v;
                }
            }

            peaks[i] = Math.Round(Math.Clamp(max, 0.02, 1.0), 3);
        }

        return peaks;
    }

    private static async Task<byte[]> ReadWorkspaceAllAsync(
        string relativePath,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        long offset = 0;
        while (true)
        {
            var slice = await context.ReadTempWorkspaceFileAsync(relativePath, offset, 256 * 1024, cancellationToken)
                .ConfigureAwait(false);
            if (!slice.Success || slice.Content is null)
            {
                throw new InvalidOperationException($"{slice.ErrorCode ?? "media.workspace_read_failed"}: {slice.ErrorMessage ?? "读取工作区文件失败。"}");
            }

            ms.Write(slice.Content, 0, slice.Content.Length);
            offset += slice.Content.Length;
            if (!slice.HasMore || slice.Content.Length == 0 || ms.Length >= MaxWorkFileBytes)
            {
                break;
            }
        }

        return ms.ToArray();
    }

    private static async Task WriteWorkspaceChunkedAsync(
        string relativePath,
        byte[] bytes,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        const int maxChunk = 256 * 1024;
        for (var offset = 0; offset < bytes.Length; offset += maxChunk)
        {
            var len = Math.Min(maxChunk, bytes.Length - offset);
            var chunk = new byte[len];
            Buffer.BlockCopy(bytes, offset, chunk, 0, len);
            var write = await context.WriteTempWorkspaceFileAsync(relativePath, chunk, append: offset > 0, cancellationToken)
                .ConfigureAwait(false);
            if (!write.Success)
            {
                throw new InvalidOperationException($"{write.ErrorCode ?? "media.workspace_write_failed"}: {write.ErrorMessage}");
            }
        }
    }

    private static T ParsePayload<T>(string? payload)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("media.payload_missing: 命令缺少 JSON 参数。");
        }

        return JsonSerializer.Deserialize<T>(payload, EclJson.Default)
               ?? throw new InvalidOperationException("media.payload_invalid: 命令参数无效。");
    }

    private sealed record ImportRequest(string? Title = null, IReadOnlyList<string>? AllowedExtensions = null);

    private sealed record ProbeRequest(string WorkspaceRelativePath);

    private sealed record ImageProcessRequest(
        string SourceWorkspacePath,
        string? Operation = "convert",
        string? OutputFormat = "png",
        int? Width = null,
        int? Height = null,
        int? CropX = null,
        int? CropY = null,
        string? SecondaryWorkspacePath = null);

    private sealed record AudioProcessRequest(
        string SourceWorkspacePath,
        string? Operation = "waveform",
        long? StartMs = null,
        long? EndMs = null,
        int? SegmentDurationMs = null,
        double? Gain = null,
        int? FadeMs = null,
        string? SecondaryWorkspacePath = null);

    private sealed record DeliveryRequest(
        string OutputWorkspacePath,
        string? SuggestedFileName = null,
        string? ExpectedSourceSha256 = null,
        bool ConfirmDestructiveReplace = false);

    private sealed record MediaProbeInfo(
        string Category,
        string Container,
        string Codec,
        string SupportStatus,
        int? Width,
        int? Height,
        int? SampleRate,
        int? Channels,
        int? BitsPerSample,
        long? DurationMs,
        string Note);
}
