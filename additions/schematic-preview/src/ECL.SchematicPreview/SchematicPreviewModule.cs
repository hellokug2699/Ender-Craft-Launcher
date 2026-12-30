// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.World.Nbt;

namespace Ecl.SchematicPreview;

/// <summary>
/// 隔离的 Schematic Preview 扩展模块（ADD-03 / ADR 0032、0042、0055、0060）：
/// 只读解析 Litematica (.litematic)、Sponge (.schem v2/v3)、MCEdit (.schematic) 与 Vanilla/Create (.nbt) 结构文件，
/// 生成结构摘要、确定性示意着色 2D 分层切片 PNG 与有界 Native UI v1.2 voxel3d 预览。
/// 严格只读，拒绝 ZIP 容器与未公开规范的 Axiom .bp，并强制实施解压/体积/深度预算。
/// </summary>
public sealed class SchematicPreviewModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string ParserVersion = "1.0.0";
    public const int ModelSchemaVersion = 1;
    public const long MaxCompressedFileBytes = 64L * 1024 * 1024;
    public const long MaxDecompressedBytes = 256L * 1024 * 1024;
    public const int MaxAxisSize = 8192;
    public const long MaxVolumeBlocks = 16_777_216L;
    public const int MaxPaletteEntries = 65_536;
    public const int MaxInlinePngBytes = 128 * 1024;
    public const int MaxVoxelAxis = 64;
    public const int MaxVoxelCount = 16_384;
    private const int StreamChunkBytes = 256 * 1024;

    private readonly Dictionary<string, ParsedSchematicDocument> _loaded = new(StringComparer.Ordinal);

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
            var code = sep > 0 ? exception.Message[..sep] : "schematic_preview.error";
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
            "status" => BuildStatusJson(),
            "discover" => await DiscoverAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "import-local" => await ImportLocalAsync(context, cancellationToken).ConfigureAwait(false),
            "inspect" => await InspectAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "slice" => Slice(payload),
            "voxel3d" => BuildVoxel3D(payload),
            "native-ui" => BuildNativeUi(payload),
            _ => throw new InvalidOperationException($"未知的 Schematic Preview 命令：{command}"),
        };
    }

    private static string BuildStatusJson() =>
        JsonSerializer.Serialize(new
        {
            parserVersion = ParserVersion,
            modelSchemaVersion = ModelSchemaVersion,
            nativeUiApiVersion = "1.2.0",
            budgets = new
            {
                maxCompressedFileBytes = MaxCompressedFileBytes,
                maxDecompressedBytes = MaxDecompressedBytes,
                maxAxisSize = MaxAxisSize,
                maxVolumeBlocks = MaxVolumeBlocks,
                maxPaletteEntries = MaxPaletteEntries,
            },
            formats = new object[]
            {
                new { id = "litematica", extension = ".litematic", status = "validated" },
                new { id = "sponge-schematic", extension = ".schem", status = "validated (v2/v3; v1 summary-only)" },
                new { id = "mcedit-schematic", extension = ".schematic", status = "validated" },
                new { id = "nbt-structure", extension = ".nbt", status = "validated" },
                new { id = "axiom-blueprint", extension = ".bp", status = "unsupported" },
                new { id = "zip-container", extension = ".zip", status = "unsupported" },
            },
        }, EclJson.Default);

    private static async Task<string> DiscoverAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<DiscoverRequest>(payload);
        var targetDir = string.IsNullOrWhiteSpace(request.RelativeDirectory) ? "schematics" : request.RelativeDirectory.Trim();
        var listing = await context.ListInstanceDirectoryAsync(request.InstanceId, targetDir, 2000, cancellationToken)
            .ConfigureAwait(false);
        if (!listing.Success)
        {
            throw new InvalidOperationException($"{listing.ErrorCode ?? "schematic_preview.list_failed"}: {listing.ErrorMessage ?? "无法列举投影目录。"}");
        }

        var warnings = new List<string>();
        if (listing.Truncated)
        {
            warnings.Add("parse.list_truncated: 目录超过 2000 项，仅显示前 2000 项。");
        }

        var items = listing.Entries.Select(entry =>
        {
            var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
            var supportStatus = entry.IsLink
                ? "link_skipped"
                : ext switch
                {
                    ".litematic" or ".schem" or ".schematic" or ".nbt" => "supported",
                    ".bp" => "unsupported_axiom",
                    ".zip" => "unsupported_zip",
                    _ => entry.IsDirectory ? "directory" : "other",
                };
            return new
            {
                entry.Name,
                entry.RelativePath,
                entry.IsDirectory,
                entry.Size,
                entry.ModifiedAtUtc,
                entry.TypeId,
                entry.IsLink,
                supportStatus,
            };
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            instanceId = request.InstanceId,
            relativeDirectory = targetDir,
            truncated = listing.Truncated,
            items,
            warnings,
        }, EclJson.Default);
    }

    private static async Task<string> ImportLocalAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var imported = await context.ImportUserFileAsync(
            new AdditionFileImportRequest(
                "选择本地投影文件",
                ["litematic", "schem", "schematic", "nbt"],
                16 * 1024 * 1024),
            cancellationToken).ConfigureAwait(false);
        if (!imported.Success || string.IsNullOrWhiteSpace(imported.PayloadJson))
        {
            throw new InvalidOperationException($"{imported.ErrorCode ?? "schematic_preview.import_failed"}: {imported.ErrorMessage ?? "导入投影文件失败。"}");
        }

        return imported.PayloadJson;
    }

    private async Task<string> InspectAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<InspectRequest>(payload);
        var scope = (request.SourceScope ?? "instance").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(request.RelativePath))
        {
            throw new InvalidOperationException("additions.instance_path_invalid: 必须提供相对路径。");
        }

        var ext = Path.GetExtension(request.RelativePath).ToLowerInvariant();
        if (ext == ".bp")
        {
            throw new InvalidOperationException("schematic_preview.format_unsupported: Axiom .bp 格式未公开稳定规范，首批不支持解析（format.axiom_unverified）。");
        }

        var (bytes, fingerprint) = scope == "workspace"
            ? await ReadWorkspaceFileAsync(request.RelativePath, context, cancellationToken).ConfigureAwait(false)
            : await ReadInstanceFileStreamedAsync(request.InstanceId ?? string.Empty, request.RelativePath, context, cancellationToken).ConfigureAwait(false);

        if (bytes.Length == 0)
        {
            throw new InvalidOperationException("schematic_preview.truncated: 投影文件为空。");
        }

        // ZIP 签名检测（PK\x03\x04）
        if (bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04)
        {
            throw new InvalidOperationException("schematic_preview.format_unsupported: 检测到 ZIP 容器签名，首批不支持 ZIP 包装投影（format.zip_container_unsupported）。");
        }

        var rawNbt = DecompressIfGzippedBounded(bytes);
        if (rawNbt.Length == 0 || rawNbt[0] != 0x0A)
        {
            throw new InvalidOperationException("schematic_preview.extension_mismatch: 文件不是有效的 NBT Compound 根标签。");
        }

        NbtTag root;
        try
        {
            using var ms = new MemoryStream(rawNbt, writable: false);
            root = NbtFile.Read(ms, new NbtReadOptions { MaxDepth = 512, MaxBytes = MaxDecompressedBytes });
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"schematic_preview.corrupt: NBT 解析失败：{exception.Message}");
        }

        var parsed = ParseStructure(root, ext, fingerprint, bytes.LongLength, rawNbt.LongLength);
        var documentId = Guid.NewGuid().ToString("N");
        _loaded[documentId] = parsed;

        var summaryJson = JsonSerializer.Serialize(new
        {
            documentId,
            parserVersion = ParserVersion,
            modelSchemaVersion = ModelSchemaVersion,
            fingerprint = parsed.Fingerprint,
            formatId = parsed.FormatId,
            formatVersion = parsed.FormatVersion,
            dataVersion = parsed.DataVersion,
            dimensions = new { x = parsed.SizeX, y = parsed.SizeY, z = parsed.SizeZ },
            volume = (long)parsed.SizeX * parsed.SizeY * parsed.SizeZ,
            regionCount = parsed.RegionCount,
            paletteCount = parsed.Palette.Count,
            nonAirBlocks = parsed.NonAirCount,
            entityCount = parsed.EntityCount,
            blockEntityCount = parsed.BlockEntityCount,
            completeness = parsed.Completeness,
            topPalette = parsed.TopPalette,
            warnings = parsed.Warnings,
            previewCapabilities = new
            {
                summary2d = true,
                slice = parsed.Completeness == "Complete" ? "image" : null,
                spatial3d = parsed.Completeness == "Complete",
            },
        }, EclJson.Default);

        await context.WriteTempWorkspaceFileAsync(
            $"cache/{parsed.Fingerprint}/summary.json",
            Encoding.UTF8.GetBytes(summaryJson),
            append: false,
            cancellationToken).ConfigureAwait(false);

        return summaryJson;
    }

    private string Slice(string? payload)
    {
        var request = ParsePayload<SliceRequest>(payload);
        if (!_loaded.TryGetValue(request.DocumentId, out var doc))
        {
            throw new InvalidOperationException("schematic_preview.document_not_found: 请先执行 inspect 加载投影文件。");
        }

        if (doc.Completeness != "Complete" || doc.BlockIndices is null)
        {
            throw new InvalidOperationException("schematic_preview.preview_unavailable: 当前文档为 SummaryOnly 或未完整解析，无法生成切片。");
        }

        var axis = (request.Axis ?? "y").Trim().ToLowerInvariant();
        int width;
        int height;
        int maxIndex;
        switch (axis)
        {
            case "x":
                maxIndex = doc.SizeX;
                width = doc.SizeZ;
                height = doc.SizeY;
                break;
            case "z":
                maxIndex = doc.SizeZ;
                width = doc.SizeX;
                height = doc.SizeY;
                break;
            case "y":
                maxIndex = doc.SizeY;
                width = doc.SizeX;
                height = doc.SizeZ;
                break;
            default:
                throw new InvalidOperationException("schematic_preview.slice_invalid: 轴向必须是 x、y 或 z。");
        }

        if (request.Index < 0 || request.Index >= maxIndex)
        {
            throw new InvalidOperationException($"schematic_preview.slice_invalid: 层索引须在 0..{maxIndex - 1} 之间。");
        }

        var step = 1;
        var outW = width;
        var outH = height;
        var warnings = new List<string>();
        while (outW > 256 || outH > 256)
        {
            step *= 2;
            outW = Math.Max(1, (width + step - 1) / step);
            outH = Math.Max(1, (height + step - 1) / step);
        }

        if (step > 1)
        {
            warnings.Add($"preview.slice_downsampled: 切片按 {step}× 下采样至 {outW}×{outH}，仅影响显示。");
        }

        byte[] png;
        while (true)
        {
            var rgba = new byte[outW * outH * 4];
            for (var py = 0; py < outH; py++)
            {
                for (var px = 0; px < outW; px++)
                {
                    var u = Math.Min(width - 1, px * step);
                    var v = Math.Min(height - 1, py * step);
                    var (bx, by, bz) = axis switch
                    {
                        "x" => (request.Index, height - 1 - v, u),
                        "z" => (u, height - 1 - v, request.Index),
                        _ => (u, request.Index, v),
                    };
                    var paletteIndex = doc.GetBlockAt(bx, by, bz);
                    var (r, g, b, a) = paletteIndex <= 0 || paletteIndex >= doc.Palette.Count || IsAirState(doc.Palette[paletteIndex])
                        ? ((byte)24, (byte)28, (byte)36, (byte)255)
                        : DeterministicBlockColor(doc.Palette[paletteIndex]);
                    var offset = ((py * outW) + px) * 4;
                    rgba[offset] = r;
                    rgba[offset + 1] = g;
                    rgba[offset + 2] = b;
                    rgba[offset + 3] = a;
                }
            }

            png = MiniPngEncoder.EncodeRgba(outW, outH, rgba);
            if (png.Length <= MaxInlinePngBytes || (outW <= 32 && outH <= 32))
            {
                break;
            }

            step *= 2;
            outW = Math.Max(1, (width + step - 1) / step);
            outH = Math.Max(1, (height + step - 1) / step);
            if (!warnings.Any(w => w.StartsWith("preview.slice_downsampled", StringComparison.Ordinal)))
            {
                warnings.Add($"preview.slice_downsampled: 为满足 128 KiB 内联 PNG 上限，切片下采样至 {outW}×{outH}。");
            }
        }

        var dataUri = $"data:image/png;base64,{Convert.ToBase64String(png)}";
        return JsonSerializer.Serialize(new
        {
            documentId = request.DocumentId,
            axis,
            index = request.Index,
            width = outW,
            height = outH,
            downsampled = step > 1,
            colorDisclaimer = "示意着色，非原版材质或游戏内最终渲染效果。",
            imageSource = dataUri,
            legend = doc.TopPalette,
            warnings,
            nativeUiNode = new
            {
                type = "image",
                id = $"slice-{axis}-{request.Index}",
                source = dataUri,
                alt = $"{doc.FormatId} {axis.ToUpperInvariant()}={request.Index} 切片（示意着色）",
                fit = "contain",
            },
        }, EclJson.Default);
    }

    private string BuildVoxel3D(string? payload)
    {
        var request = ParsePayload<VoxelRequest>(payload);
        if (!_loaded.TryGetValue(request.DocumentId, out var doc))
        {
            throw new InvalidOperationException("schematic_preview.document_not_found: 请先执行 inspect 加载投影文件。");
        }

        if (doc.Completeness != "Complete" || doc.BlockIndices is null)
        {
            throw new InvalidOperationException("schematic_preview.preview_unavailable: 当前文档未完整解析，无法构建体素 3D 预览。");
        }

        var step = 1;
        while ((doc.SizeX + step - 1) / step > MaxVoxelAxis ||
               (doc.SizeY + step - 1) / step > MaxVoxelAxis ||
               (doc.SizeZ + step - 1) / step > MaxVoxelAxis)
        {
            step *= 2;
        }

        var sx = Math.Max(1, (doc.SizeX + step - 1) / step);
        var sy = Math.Max(1, (doc.SizeY + step - 1) / step);
        var sz = Math.Max(1, (doc.SizeZ + step - 1) / step);

        var paletteList = new List<string>();
        var paletteMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var voxels = new List<object>();
        var truncated = false;

        for (var y = 0; y < sy && !truncated; y++)
        {
            for (var z = 0; z < sz && !truncated; z++)
            {
                for (var x = 0; x < sx; x++)
                {
                    var idx = doc.GetBlockAt(Math.Min(doc.SizeX - 1, x * step), Math.Min(doc.SizeY - 1, y * step), Math.Min(doc.SizeZ - 1, z * step));
                    if (idx < 0 || idx >= doc.Palette.Count || IsAirState(doc.Palette[idx]))
                    {
                        continue;
                    }

                    var (r, g, b, _) = DeterministicBlockColor(doc.Palette[idx]);
                    var hex = $"#{r:X2}{g:X2}{b:X2}";
                    if (!paletteMap.TryGetValue(hex, out var colorIndex))
                    {
                        if (paletteList.Count >= 256)
                        {
                            colorIndex = 0;
                        }
                        else
                        {
                            colorIndex = paletteList.Count;
                            paletteMap[hex] = colorIndex;
                            paletteList.Add(hex);
                        }
                    }

                    voxels.Add(new[] { x, y, z, colorIndex });
                    if (voxels.Count >= MaxVoxelCount)
                    {
                        truncated = true;
                        break;
                    }
                }
            }
        }

        if (paletteList.Count == 0)
        {
            paletteList.Add("#78909C");
        }

        return JsonSerializer.Serialize(new
        {
            documentId = request.DocumentId,
            downsampleStep = step,
            truncated,
            colorDisclaimer = "示意着色，非原版材质或游戏内最终渲染效果。",
            nativeUiDocument = new
            {
                type = "page",
                apiVersion = "1.2.0",
                title = $"{doc.FormatId} 体素 3D 示意预览",
                children = new object[]
                {
                    new
                    {
                        type = "text",
                        id = "disclaimer",
                        text = $"示意着色，非原版材质或游戏内最终渲染效果。尺寸 {doc.SizeX}×{doc.SizeY}×{doc.SizeZ}，体素数 {voxels.Count}{(truncated ? "（已按预算截断）" : string.Empty)}。",
                    },
                    new
                    {
                        type = "voxel3d",
                        id = "voxel-view",
                        sizeX = sx,
                        sizeY = sy,
                        sizeZ = sz,
                        palette = paletteList,
                        voxels,
                        yaw = 35.0,
                        pitch = -22.0,
                        zoom = 1.0,
                        caption = $"体素网格 {sx}×{sy}×{sz}（下采样 {step}×）",
                    },
                },
            },
        }, EclJson.Default);
    }

    private string BuildNativeUi(string? payload)
    {
        if (!string.IsNullOrWhiteSpace(payload))
        {
            var req = JsonSerializer.Deserialize<VoxelRequest>(payload, EclJson.Default);
            if (req is not null && !string.IsNullOrWhiteSpace(req.DocumentId) && _loaded.ContainsKey(req.DocumentId))
            {
                using var voxelDoc = JsonDocument.Parse(BuildVoxel3D(payload));
                return voxelDoc.RootElement.GetProperty("nativeUiDocument").GetRawText();
            }
        }

        return JsonSerializer.Serialize(new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "投影预览（Schematic Preview）",
            children = new object[]
            {
                new
                {
                    type = "text",
                    id = "hint",
                    text = "选择实例内投影文件或导入本地 .litematic/.schem/.schematic/.nbt 文件执行只读检查、二维切片与体素 3D 示意预览。",
                },
            },
        }, EclJson.Default);
    }

    private static ParsedSchematicDocument ParseStructure(
        NbtTag root,
        string extension,
        string fingerprint,
        long compressedBytes,
        long decompressedBytes)
    {
        var warnings = new List<string>();
        var dataVersion = TryGetInt(root, "DataVersion");
        if (dataVersion is null)
        {
            warnings.Add("version.data_version_unknown: 文件未包含 DataVersion。");
        }

        // 1. Litematica (.litematic)
        if (root.Child("Regions") is { Type: NbtTagType.Compound } regionsCompound &&
            root.Child("Version") is not null)
        {
            var version = TryGetInt(root, "Version");
            return ParseLitematica(regionsCompound, version, dataVersion, fingerprint, warnings);
        }

        // 2. Sponge Schematic v3 (Schematic compound) or v2/v1
        if (root.Child("Schematic") is { Type: NbtTagType.Compound } v3Root)
        {
            var v3Version = TryGetInt(v3Root, "Version") ?? 3;
            var v3DataVersion = TryGetInt(v3Root, "DataVersion") ?? dataVersion;
            return ParseSponge(v3Root, v3Version, v3DataVersion, fingerprint, warnings);
        }

        if (root.Child("Width") is not null && root.Child("Height") is not null && root.Child("Length") is not null &&
            (root.Child("Palette") is not null || root.Child("BlockData") is not null))
        {
            var spongeVersion = TryGetInt(root, "Version") ?? 2;
            return ParseSponge(root, spongeVersion, dataVersion, fingerprint, warnings);
        }

        // 3. MCEdit Schematic (Width/Height/Length + Blocks byte array)
        if (root.Child("Width") is not null && root.Child("Height") is not null && root.Child("Length") is not null &&
            root.Child("Blocks") is { Type: NbtTagType.ByteArray })
        {
            return ParseMcEdit(root, dataVersion, fingerprint, warnings);
        }

        // 4. Vanilla / Create NBT Structure (size + palette + blocks)
        if (root.Child("size") is { Type: NbtTagType.List } &&
            root.Child("palette") is { Type: NbtTagType.List } &&
            root.Child("blocks") is { Type: NbtTagType.List })
        {
            return ParseVanillaStructure(root, dataVersion, fingerprint, warnings);
        }

        throw new InvalidOperationException($"schematic_preview.extension_mismatch: 无法识别 {extension} 对应的已知投影根结构（已读取 {compressedBytes} B，解压 {decompressedBytes} B）。");
    }

    private static ParsedSchematicDocument ParseLitematica(
        NbtTag regions,
        int? version,
        int? dataVersion,
        string fingerprint,
        List<string> warnings)
    {
        var regionCompounds = regions.Children.Where(c => c.Type == NbtTagType.Compound).ToArray();
        if (regionCompounds.Length == 0 || regionCompounds.Length > 4096)
        {
            throw new InvalidOperationException("schematic_preview.limit_structure: Litematica 区域数无效或超限。");
        }

        var firstRegion = regionCompounds[0];
        var sizeTag = firstRegion.Child("Size");
        var sx = Math.Abs(TryGetInt(sizeTag, "x") ?? 0);
        var sy = Math.Abs(TryGetInt(sizeTag, "y") ?? 0);
        var sz = Math.Abs(TryGetInt(sizeTag, "z") ?? 0);
        ValidateDimensions(sx, sy, sz);

        var palette = new List<string>();
        if (firstRegion.Child("BlockStatePalette") is { Type: NbtTagType.List } palList)
        {
            if (palList.Children.Count > MaxPaletteEntries)
            {
                throw new InvalidOperationException("schematic_preview.limit_structure: 调色板超出上限。");
            }

            foreach (var entry in palList.Children.Where(c => c.Type == NbtTagType.Compound))
            {
                palette.Add(FormatBlockState(entry));
            }
        }

        if (palette.Count == 0)
        {
            palette.Add("minecraft:air");
        }

        var volume = (long)sx * sy * sz;
        var indices = new int[volume];
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        long nonAir = 0;

        if (firstRegion.Child("BlockStates") is { Type: NbtTagType.LongArray, Value: long[] data })
        {
            var bits = Math.Max(2, (int)Math.Ceiling(Math.Log2(Math.Max(2, palette.Count))));
            var mask = (1L << bits) - 1L;
            for (var i = 0; i < volume; i++)
            {
                var bitIndex = (long)i * bits;
                var startLong = (int)(bitIndex / 64);
                var startBit = (int)(bitIndex % 64);
                if (startLong >= data.Length)
                {
                    break;
                }

                long value;
                if (startBit + bits <= 64)
                {
                    value = (data[startLong] >>> startBit) & mask;
                }
                else if (startLong + 1 < data.Length)
                {
                    var low = data[startLong] >>> startBit;
                    var high = data[startLong + 1] << (64 - startBit);
                    value = (low | high) & mask;
                }
                else
                {
                    value = 0;
                }

                var palIdx = value >= 0 && value < palette.Count ? (int)value : 0;
                indices[i] = palIdx;
                var state = palette[palIdx];
                if (!IsAirState(state))
                {
                    nonAir++;
                    counts[state] = counts.GetValueOrDefault(state) + 1;
                }
            }
        }

        var entities = firstRegion.Child("Entities") is { Type: NbtTagType.List } eList ? eList.Children.Count : 0;
        var blockEntities = firstRegion.Child("TileEntities") is { Type: NbtTagType.List } beList ? beList.Children.Count : 0;
        return new ParsedSchematicDocument(
            "litematica",
            version?.ToString(),
            dataVersion,
            fingerprint,
            sx,
            sy,
            sz,
            regionCompounds.Length,
            palette,
            indices,
            nonAir,
            entities,
            blockEntities,
            "Complete",
            BuildTopPalette(counts),
            warnings);
    }

    private static ParsedSchematicDocument ParseSponge(
        NbtTag root,
        int version,
        int? dataVersion,
        string fingerprint,
        List<string> warnings)
    {
        var sx = TryGetInt(root, "Width") ?? 0;
        var sy = TryGetInt(root, "Height") ?? 0;
        var sz = TryGetInt(root, "Length") ?? 0;
        ValidateDimensions(sx, sy, sz);

        if (version == 1)
        {
            warnings.Add("version.unvalidated: Sponge Schematic v1 仅支持结构摘要，不生成切片。");
            return new ParsedSchematicDocument(
                "sponge-schematic",
                "1",
                dataVersion,
                fingerprint,
                sx,
                sy,
                sz,
                1,
                [],
                null,
                0,
                0,
                0,
                "SummaryOnly",
                [],
                warnings);
        }

        var blocksContainer = version >= 3 && root.Child("Blocks") is { Type: NbtTagType.Compound } bc ? bc : root;
        var paletteByIndex = new Dictionary<int, string>();
        if (blocksContainer.Child("Palette") is { Type: NbtTagType.Compound } palCompound)
        {
            if (palCompound.Children.Count > MaxPaletteEntries)
            {
                throw new InvalidOperationException("schematic_preview.limit_structure: Sponge 调色板超出上限。");
            }

            foreach (var child in palCompound.Children)
            {
                var idx = TryConvertInt(child);
                if (idx is >= 0)
                {
                    paletteByIndex[idx.Value] = child.Name;
                }
            }
        }

        var maxPalIdx = paletteByIndex.Count > 0 ? paletteByIndex.Keys.Max() : 0;
        var palette = new string[maxPalIdx + 1];
        for (var i = 0; i < palette.Length; i++)
        {
            palette[i] = paletteByIndex.GetValueOrDefault(i, "minecraft:air");
        }

        var volume = (long)sx * sy * sz;
        var indices = new int[volume];
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        long nonAir = 0;

        var dataKey = version >= 3 ? "Data" : "BlockData";
        if (blocksContainer.Child(dataKey) is { Type: NbtTagType.ByteArray, Value: byte[] bytes })
        {
            var pos = 0;
            for (var i = 0; i < volume && pos < bytes.Length; i++)
            {
                var value = ReadVarIntBounded(bytes, ref pos);
                var palIdx = value >= 0 && value < palette.Length ? value : 0;
                indices[i] = palIdx;
                var state = palette[palIdx];
                if (!IsAirState(state))
                {
                    nonAir++;
                    counts[state] = counts.GetValueOrDefault(state) + 1;
                }
            }
        }

        var entities = root.Child("Entities") is { Type: NbtTagType.List } eList ? eList.Children.Count : 0;
        var blockEntities = blocksContainer.Child("BlockEntities") is { Type: NbtTagType.List } beList ? beList.Children.Count : 0;
        return new ParsedSchematicDocument(
            "sponge-schematic",
            version.ToString(),
            dataVersion,
            fingerprint,
            sx,
            sy,
            sz,
            1,
            palette,
            indices,
            nonAir,
            entities,
            blockEntities,
            "Complete",
            BuildTopPalette(counts),
            warnings);
    }

    private static ParsedSchematicDocument ParseMcEdit(
        NbtTag root,
        int? dataVersion,
        string fingerprint,
        List<string> warnings)
    {
        var sx = TryGetInt(root, "Width") ?? 0;
        var sy = TryGetInt(root, "Height") ?? 0;
        var sz = TryGetInt(root, "Length") ?? 0;
        ValidateDimensions(sx, sy, sz);

        var blocks = root.Child("Blocks")?.Value as byte[] ?? [];
        var data = root.Child("Data")?.Value as byte[] ?? [];
        var volume = (long)sx * sy * sz;
        if (blocks.Length < volume)
        {
            throw new InvalidOperationException("schematic_preview.corrupt: MCEdit Blocks 数组长度小于尺寸体积。");
        }

        var paletteMap = new Dictionary<string, int>(StringComparer.Ordinal) { ["minecraft:air"] = 0 };
        var palette = new List<string> { "minecraft:air" };
        var indices = new int[volume];
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        long nonAir = 0;

        for (var i = 0; i < volume; i++)
        {
            var id = blocks[i];
            if (id == 0)
            {
                indices[i] = 0;
                continue;
            }

            var meta = i < data.Length ? data[i] : (byte)0;
            var label = $"legacy_id:{id}:{meta}";
            if (!paletteMap.TryGetValue(label, out var palIdx))
            {
                palIdx = palette.Count;
                paletteMap[label] = palIdx;
                palette.Add(label);
            }

            indices[i] = palIdx;
            nonAir++;
            counts[label] = counts.GetValueOrDefault(label) + 1;
        }

        var entities = root.Child("Entities") is { Type: NbtTagType.List } eList ? eList.Children.Count : 0;
        var blockEntities = root.Child("TileEntities") is { Type: NbtTagType.List } beList ? beList.Children.Count : 0;
        return new ParsedSchematicDocument(
            "mcedit-schematic",
            "classic",
            dataVersion,
            fingerprint,
            sx,
            sy,
            sz,
            1,
            palette,
            indices,
            nonAir,
            entities,
            blockEntities,
            "Complete",
            BuildTopPalette(counts),
            warnings);
    }

    private static ParsedSchematicDocument ParseVanillaStructure(
        NbtTag root,
        int? dataVersion,
        string fingerprint,
        List<string> warnings)
    {
        var sizeList = root.Child("size")!;
        if (sizeList.Children.Count != 3)
        {
            throw new InvalidOperationException("schematic_preview.corrupt: NBT 结构 size 列表必须包含 3 个整数。");
        }

        var sx = TryConvertInt(sizeList.Children[0]) ?? 0;
        var sy = TryConvertInt(sizeList.Children[1]) ?? 0;
        var sz = TryConvertInt(sizeList.Children[2]) ?? 0;
        ValidateDimensions(sx, sy, sz);

        var palette = new List<string>();
        foreach (var entry in root.Child("palette")!.Children.Where(c => c.Type == NbtTagType.Compound))
        {
            palette.Add(FormatBlockState(entry));
        }

        if (palette.Count == 0)
        {
            palette.Add("minecraft:air");
        }

        var volume = (long)sx * sy * sz;
        var indices = new int[volume];
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        long nonAir = 0;

        foreach (var block in root.Child("blocks")!.Children.Where(c => c.Type == NbtTagType.Compound))
        {
            var posList = block.Child("pos");
            if (posList is null || posList.Type != NbtTagType.List || posList.Children.Count != 3)
            {
                continue;
            }

            var x = TryConvertInt(posList.Children[0]) ?? -1;
            var y = TryConvertInt(posList.Children[1]) ?? -1;
            var z = TryConvertInt(posList.Children[2]) ?? -1;
            var stateIdx = TryGetInt(block, "state") ?? 0;
            if (x < 0 || x >= sx || y < 0 || y >= sy || z < 0 || z >= sz || stateIdx < 0 || stateIdx >= palette.Count)
            {
                continue;
            }

            var flat = ((y * sz) + z) * sx + x;
            indices[flat] = stateIdx;
            var state = palette[stateIdx];
            if (!IsAirState(state))
            {
                nonAir++;
                counts[state] = counts.GetValueOrDefault(state) + 1;
            }
        }

        var entities = root.Child("entities") is { Type: NbtTagType.List } eList ? eList.Children.Count : 0;
        return new ParsedSchematicDocument(
            "nbt-structure",
            "1",
            dataVersion,
            fingerprint,
            sx,
            sy,
            sz,
            1,
            palette,
            indices,
            nonAir,
            entities,
            0,
            "Complete",
            BuildTopPalette(counts),
            warnings);
    }

    private static int ReadVarIntBounded(byte[] data, ref int pos)
    {
        var value = 0;
        var shift = 0;
        for (var count = 0; count < 5; count++)
        {
            if (pos >= data.Length)
            {
                throw new InvalidOperationException("schematic_preview.truncated: Sponge varint 数据被截断。");
            }

            var b = data[pos++];
            value |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }

            shift += 7;
        }

        throw new InvalidOperationException("schematic_preview.corrupt: Sponge varint 超过 5 字节上限。");
    }

    private static void ValidateDimensions(int sx, int sy, int sz)
    {
        if (sx <= 0 || sy <= 0 || sz <= 0 || sx > MaxAxisSize || sy > MaxAxisSize || sz > MaxAxisSize)
        {
            throw new InvalidOperationException($"schematic_preview.limit_structure: 尺寸 {sx}×{sy}×{sz} 超出单轴 1–{MaxAxisSize} 限制。");
        }

        var volume = (long)sx * sy * sz;
        if (volume > MaxVolumeBlocks)
        {
            throw new InvalidOperationException($"schematic_preview.limit_structure: 体积 {volume} 超过 {MaxVolumeBlocks} 方块预算。");
        }
    }

    private static byte[] DecompressIfGzippedBounded(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            try
            {
                using var input = new MemoryStream(bytes, writable: false);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                var buffer = new byte[16 * 1024];
                long total = 0;
                int read;
                while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > MaxDecompressedBytes)
                    {
                        throw new InvalidOperationException($"schematic_preview.limit_decompression: 解压输出超过 {MaxDecompressedBytes} 字节预算。");
                    }

                    output.Write(buffer, 0, read);
                }

                return output.ToArray();
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"schematic_preview.corrupt: GZip 解压失败：{exception.Message}");
            }
        }

        return bytes;
    }

    private static async Task<(byte[] Bytes, string Fingerprint)> ReadInstanceFileStreamedAsync(
        string instanceId,
        string relativePath,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        long offset = 0;
        long? expectedTotal = null;
        DateTimeOffset? expectedModified = null;

        while (true)
        {
            var slice = await context.ReadInstanceFileSliceAsync(instanceId, relativePath, offset, StreamChunkBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!slice.Success || slice.Content is null)
            {
                throw new InvalidOperationException($"{slice.ErrorCode ?? "schematic_preview.read_failed"}: {slice.ErrorMessage ?? "分块读取投影文件失败。"}");
            }

            if (slice.TotalBytes > MaxCompressedFileBytes)
            {
                throw new InvalidOperationException($"schematic_preview.file_too_large: 文件大小 {slice.TotalBytes} 字节超过 {MaxCompressedFileBytes} 字节上限。");
            }

            if (expectedTotal is null)
            {
                expectedTotal = slice.TotalBytes;
                expectedModified = slice.ModifiedAtUtc;
            }
            else if (expectedTotal != slice.TotalBytes || expectedModified != slice.ModifiedAtUtc)
            {
                throw new InvalidOperationException("schematic_preview.file_changed: 文件在读取过程中发生变更，已中止解析。");
            }

            output.Write(slice.Content, 0, slice.Content.Length);
            offset += slice.Content.Length;
            if (!slice.HasMore || slice.Content.Length == 0)
            {
                break;
            }
        }

        var data = output.ToArray();
        var fp = ComputeFingerprint($"{instanceId}:{relativePath}", expectedTotal ?? data.LongLength, expectedModified ?? default);
        return (data, fp);
    }

    private static async Task<(byte[] Bytes, string Fingerprint)> ReadWorkspaceFileAsync(
        string relativePath,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        long offset = 0;
        long? expectedTotal = null;
        DateTimeOffset? expectedModified = null;

        while (true)
        {
            var slice = await context.ReadTempWorkspaceFileAsync(relativePath, offset, StreamChunkBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!slice.Success || slice.Content is null)
            {
                throw new InvalidOperationException($"{slice.ErrorCode ?? "schematic_preview.read_failed"}: {slice.ErrorMessage ?? "读取工作区投影文件失败。"}");
            }

            if (slice.TotalBytes > MaxCompressedFileBytes)
            {
                throw new InvalidOperationException($"schematic_preview.file_too_large: 文件超过 {MaxCompressedFileBytes} 字节上限。");
            }

            expectedTotal ??= slice.TotalBytes;
            expectedModified ??= slice.ModifiedAtUtc;
            output.Write(slice.Content, 0, slice.Content.Length);
            offset += slice.Content.Length;
            if (!slice.HasMore || slice.Content.Length == 0)
            {
                break;
            }
        }

        var data = output.ToArray();
        var fp = ComputeFingerprint($"workspace:{relativePath}", expectedTotal ?? data.LongLength, expectedModified ?? default);
        return (data, fp);
    }

    private static string ComputeFingerprint(string pathKey, long totalBytes, DateTimeOffset modifiedAt) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{pathKey}|{totalBytes}|{modifiedAt.UtcTicks}|{ParserVersion}|{ModelSchemaVersion}")))[..24];

    private static string FormatBlockState(NbtTag entry)
    {
        var name = entry.Child("Name")?.GetString() ?? "minecraft:air";
        if (entry.Child("Properties") is { Type: NbtTagType.Compound } props && props.Children.Count > 0)
        {
            var pairs = props.Children
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .Select(c => $"{c.Name}={c.GetString() ?? c.Value?.ToString() ?? string.Empty}");
            return $"{name}[{string.Join(',', pairs)}]";
        }

        return name;
    }

    private static int? TryGetInt(NbtTag? compound, string key) =>
        compound is null ? null : TryConvertInt(compound.Child(key));

    private static int? TryConvertInt(NbtTag? tag) =>
        tag?.Value switch
        {
            int i => i,
            short s => s,
            sbyte sb => sb,
            byte b => b,
            long l => (int)l,
            _ => null,
        };

    private static bool IsAirState(string state) =>
        state.StartsWith("minecraft:air", StringComparison.OrdinalIgnoreCase) ||
        state.StartsWith("minecraft:cave_air", StringComparison.OrdinalIgnoreCase) ||
        state.StartsWith("minecraft:void_air", StringComparison.OrdinalIgnoreCase);

    private static (byte R, byte G, byte B, byte A) DeterministicBlockColor(string blockState)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(blockState));
        return ((byte)(64 + (hash[0] % 160)), (byte)(64 + (hash[1] % 160)), (byte)(64 + (hash[2] % 160)), 255);
    }

    private static IReadOnlyList<PaletteLegendRow> BuildTopPalette(Dictionary<string, long> counts) =>
        counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(32)
            .Select(kv =>
            {
                var (r, g, b, _) = DeterministicBlockColor(kv.Key);
                return new PaletteLegendRow(kv.Key, $"#{r:X2}{g:X2}{b:X2}", kv.Value);
            })
            .ToArray();

    private static T ParsePayload<T>(string? payload)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("schematic_preview.payload_missing: 命令缺少 JSON 参数。");
        }

        return JsonSerializer.Deserialize<T>(payload, EclJson.Default)
               ?? throw new InvalidOperationException("schematic_preview.payload_invalid: 命令参数无效。");
    }

    private sealed record DiscoverRequest(string InstanceId, string? RelativeDirectory = null);

    private sealed record InspectRequest(string? InstanceId, string RelativePath, string? SourceScope = null);

    private sealed record SliceRequest(string DocumentId, string? Axis = "y", int Index = 0);

    private sealed record VoxelRequest(string DocumentId);

    private sealed record PaletteLegendRow(string BlockState, string ColorHex, long Count);

    private sealed record ParsedSchematicDocument(
        string FormatId,
        string? FormatVersion,
        int? DataVersion,
        string Fingerprint,
        int SizeX,
        int SizeY,
        int SizeZ,
        int RegionCount,
        IReadOnlyList<string> Palette,
        int[]? BlockIndices,
        long NonAirCount,
        int EntityCount,
        int BlockEntityCount,
        string Completeness,
        IReadOnlyList<PaletteLegendRow> TopPalette,
        IReadOnlyList<string> Warnings)
    {
        public int GetBlockAt(int x, int y, int z)
        {
            if (BlockIndices is null)
            {
                return 0;
            }

            var index = ((y * SizeZ) + z) * SizeX + x;
            return index >= 0 && index < BlockIndices.Length ? BlockIndices[index] : 0;
        }
    }
}
