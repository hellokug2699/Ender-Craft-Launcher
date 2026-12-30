// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.PerformanceProfiler;

/// <summary>
/// Performance Profiler 的隔离运行时入口（ADR 0041 §4/§5/§6）。高级分析按需启动，
/// 不常驻、不联网、不直接注入游戏进程；当前版本提供：
/// 1）本地 Profile 证据导入分析（schema 1）；
/// 2）经宿主受控 Profiler 会话能力执行的实时 JVM 采样（如 JFR backend），
///    会话生命周期与工具执行由宿主管理，模块只读取宿主归一化后的证据并聚合热点、线程与调用树。
/// 没有可用实时 backend 时明确报告不可用，不伪造采样结果。
/// </summary>
public sealed class PerformanceProfilerModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string EvidenceSchema = "ecl-profile-evidence-v1";
    public const int MaxBytes = 512 * 1024;
    public const int MaxLiveEvidenceBytes = 16 * 1024 * 1024;
    public const int LiveChunkBytes = 256 * 1024;
    public const int MaxSamples = 20_000;
    public const int MaxStackDepth = 128;
    public const int MaxTopFrames = 50;
    public const int MaxTreeNodes = 200;
    public const int MinLiveDurationSeconds = 15;
    public const int MaxLiveDurationSeconds = 300;
    public const int DefaultLiveDurationSeconds = 60;

    private static readonly JsonSerializerOptions InputJson = new(EclJson.Default)
    {
        PropertyNameCaseInsensitive = true,
    };

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        switch (command)
        {
            case "status":
                return await StatusAsync(context, cancellationToken).ConfigureAwait(false);

            case "analyze":
                return await AnalyzeAsync(payload, context, cancellationToken).ConfigureAwait(false);

            case "live-backends":
                return await LiveBackendsAsync(context, cancellationToken).ConfigureAwait(false);

            case "live-start":
                return await LiveStartAsync(payload, context, cancellationToken).ConfigureAwait(false);

            case "live-stop":
                return await LiveSimpleAsync("stop", payload, context, cancellationToken).ConfigureAwait(false);

            case "live-status":
                return await LiveSimpleAsync("get", payload, context, cancellationToken).ConfigureAwait(false);

            case "live-analyze":
                return await LiveAnalyzeAsync(payload, context, cancellationToken).ConfigureAwait(false);

            default:
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_profiler.unknown_command",
                    ErrorMessage: $"未知命令：{command}");
        }
    }

    private static async Task<AdditionModuleCommandResult> StatusAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var backends = new List<object>
        {
            new
            {
                id = "ecl.profile-import",
                displayName = "本地 Profile 证据导入",
                available = true,
                liveCapture = false,
                description = "读取实例内的 ECL Profile Evidence JSON 并聚合热点、线程与调用树；不持续运行、不注入游戏进程。",
            },
            new
            {
                id = "spark",
                displayName = "Spark",
                available = false,
                liveCapture = true,
                description = "Spark 实时采样需要游戏侧桥接组件、许可证与版本兼容确认；当前版本未捆绑 Spark，不伪造可用性。",
            },
        };
        var seenBackendIds = new HashSet<string>(StringComparer.Ordinal) { "ecl.profile-import", "spark" };
        string? liveBackendNote = null;
        var host = await context.ExecuteProfilerOperationAsync("backends", null, cancellationToken).ConfigureAwait(false);
        if (host.Success && !string.IsNullOrWhiteSpace(host.PayloadJson))
        {
            try
            {
                using var document = JsonDocument.Parse(host.PayloadJson);
                if (document.RootElement.TryGetProperty("backends", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var id = item.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
                        if (string.IsNullOrWhiteSpace(id) || !seenBackendIds.Add(id))
                        {
                            continue;
                        }

                        backends.Add(new
                        {
                            id,
                            displayName = item.TryGetProperty("displayName", out var nameElement) ? nameElement.GetString() : id,
                            available = item.TryGetProperty("available", out var availableElement) && availableElement.GetBoolean(),
                            liveCapture = item.TryGetProperty("liveCapture", out var liveElement) && liveElement.GetBoolean(),
                            description = item.TryGetProperty("note", out var noteElement) ? noteElement.GetString() : null,
                        });
                    }
                }
            }
            catch (JsonException exception)
            {
                liveBackendNote = $"宿主返回的实时 backend 列表无法解析：{exception.Message}";
            }
        }
        else if (host.ErrorCode is "additions.capability_denied" or "additions.capability_unknown")
        {
            liveBackendNote = "未授予实时性能分析能力（ecl.instance.profiler.session），仅可使用离线证据导入。";
        }
        else
        {
            liveBackendNote = $"实时 backend 不可用：{host.ErrorMessage ?? host.ErrorCode ?? "unknown"}";
        }

        return new AdditionModuleCommandResult(
            true,
            JsonSerializer.Serialize(
                new
                {
                    id = context.Id.Value,
                    version = context.AdditionVersion,
                    coreApi = context.CoreApiVersion,
                    evidenceSchema = EvidenceSchema,
                    backends,
                    liveBackendNote,
                    limits = new
                    {
                        maxBytes = MaxBytes,
                        maxLiveEvidenceBytes = MaxLiveEvidenceBytes,
                        maxSamples = MaxSamples,
                        maxStackDepth = MaxStackDepth,
                        maxTopFrames = MaxTopFrames,
                        maxTreeNodes = MaxTreeNodes,
                    },
                },
                EclJson.Default));
    }

    private static async Task<AdditionModuleCommandResult> LiveBackendsAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var host = await context.ExecuteProfilerOperationAsync("backends", null, cancellationToken).ConfigureAwait(false);
        return host.Success
            ? new AdditionModuleCommandResult(true, host.PayloadJson ?? "{\"backends\":[]}")
            : new AdditionModuleCommandResult(
                false,
                ErrorCode: host.ErrorCode ?? "performance_profiler.live_backends_failed",
                ErrorMessage: host.ErrorMessage ?? "无法读取实时 Profiler backend 列表。");
    }

    private static async Task<AdditionModuleCommandResult> LiveStartAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.payload_missing",
                ErrorMessage: "需要传入包含 instanceId 与 backendId 的实时分析请求 JSON。");
        }

        LiveStartPayload? request;
        try
        {
            request = JsonSerializer.Deserialize<LiveStartPayload>(payload, InputJson);
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.payload_invalid",
                ErrorMessage: $"实时分析请求不是有效的 JSON：{exception.Message}");
        }

        if (string.IsNullOrWhiteSpace(request?.InstanceId) || string.IsNullOrWhiteSpace(request.BackendId))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.input_invalid",
                ErrorMessage: "需要提供 instanceId 与 backendId。");
        }

        var duration = request.DurationSeconds is null or <= 0
            ? DefaultLiveDurationSeconds
            : request.DurationSeconds.Value;
        if (duration is < MinLiveDurationSeconds or > MaxLiveDurationSeconds)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.input_invalid",
                ErrorMessage: $"实时采样时长需在 {MinLiveDurationSeconds}–{MaxLiveDurationSeconds} 秒之间。");
        }

        var forwarded = JsonSerializer.Serialize(
            new
            {
                instanceId = request.InstanceId.Trim(),
                backendId = request.BackendId.Trim(),
                durationSeconds = duration,
            },
            EclJson.Default);
        var host = await context.ExecuteProfilerOperationAsync("start", forwarded, cancellationToken).ConfigureAwait(false);
        return host.Success
            ? new AdditionModuleCommandResult(true, host.PayloadJson ?? "{}")
            : new AdditionModuleCommandResult(
                false,
                ErrorCode: host.ErrorCode ?? "performance_profiler.live_start_failed",
                ErrorMessage: host.ErrorMessage ?? "无法开始实时性能分析。");
    }

    private static async Task<AdditionModuleCommandResult> LiveSimpleAsync(
        string operation,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.payload_missing",
                ErrorMessage: "需要传入包含 sessionId 的请求 JSON。");
        }

        SessionPayload? request;
        try
        {
            request = JsonSerializer.Deserialize<SessionPayload>(payload, InputJson);
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.payload_invalid",
                ErrorMessage: $"会话请求不是有效的 JSON：{exception.Message}");
        }

        if (!IsValidSessionId(request?.SessionId))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.input_invalid",
                ErrorMessage: "需要提供有效的 sessionId。");
        }

        var forwarded = JsonSerializer.Serialize(new { sessionId = request!.SessionId }, EclJson.Default);
        var host = await context.ExecuteProfilerOperationAsync(operation, forwarded, cancellationToken).ConfigureAwait(false);
        return host.Success
            ? new AdditionModuleCommandResult(true, host.PayloadJson ?? "{}")
            : new AdditionModuleCommandResult(
                false,
                ErrorCode: host.ErrorCode ?? "performance_profiler.live_session_failed",
                ErrorMessage: host.ErrorMessage ?? "实时分析会话操作失败。");
    }

    private static async Task<AdditionModuleCommandResult> LiveAnalyzeAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.payload_missing",
                ErrorMessage: "需要传入包含 sessionId 的请求 JSON。");
        }

        LiveAnalyzePayload? request;
        try
        {
            request = JsonSerializer.Deserialize<LiveAnalyzePayload>(payload, InputJson);
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.payload_invalid",
                ErrorMessage: $"实时分析请求不是有效的 JSON：{exception.Message}");
        }

        if (!IsValidSessionId(request?.SessionId))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.input_invalid",
                ErrorMessage: "需要提供有效的 sessionId。");
        }

        var sessionId = request!.SessionId!;
        var statusRequest = JsonSerializer.Serialize(new { sessionId }, EclJson.Default);
        var status = await context.ExecuteProfilerOperationAsync("get", statusRequest, cancellationToken).ConfigureAwait(false);
        if (!status.Success || string.IsNullOrWhiteSpace(status.PayloadJson))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: status.ErrorCode ?? "performance_profiler.live_status_failed",
                ErrorMessage: status.ErrorMessage ?? "无法读取实时分析会话状态。");
        }

        string state;
        string instanceId;
        long outputBytes;
        string? outputSha256;
        try
        {
            using var document = JsonDocument.Parse(status.PayloadJson);
            var root = document.RootElement;
            state = root.TryGetProperty("state", out var stateElement) ? stateElement.GetString() ?? string.Empty : string.Empty;
            instanceId = root.TryGetProperty("instanceId", out var instanceElement) ? instanceElement.GetString() ?? string.Empty : string.Empty;
            outputBytes = root.TryGetProperty("outputBytes", out var bytesElement) && bytesElement.ValueKind == JsonValueKind.Number
                ? bytesElement.GetInt64()
                : 0;
            outputSha256 = root.TryGetProperty("outputSha256", out var shaElement) && shaElement.ValueKind == JsonValueKind.String
                ? shaElement.GetString()
                : null;
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.live_status_invalid",
                ErrorMessage: $"会话状态无法解析：{exception.Message}");
        }

        if (!string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.live_not_completed",
                ErrorMessage: $"会话尚未完成（当前状态：{(string.IsNullOrWhiteSpace(state) ? "unknown" : state)}），请先停止实时会话。");
        }

        if (outputBytes <= 0 || outputBytes > MaxLiveEvidenceBytes)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.live_output_invalid",
                ErrorMessage: $"实时会话输出大小无效或超出上限（{MaxLiveEvidenceBytes} 字节）：{outputBytes}。");
        }

        using var buffer = new MemoryStream((int)outputBytes);
        var offset = 0L;
        while (offset < outputBytes)
        {
            var want = (int)Math.Min(LiveChunkBytes, outputBytes - offset);
            var chunk = await context
                .ReadProfilerOutputAsync(sessionId, offset, want, cancellationToken)
                .ConfigureAwait(false);
            if (!chunk.Success)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: chunk.ErrorCode ?? "performance_profiler.live_read_failed",
                    ErrorMessage: chunk.ErrorMessage ?? "读取实时会话输出失败。");
            }

            if (chunk.Content is null || chunk.Content.Length == 0 || chunk.Content.Length > want)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_profiler.live_output_changed",
                    ErrorMessage: "实时会话输出分块长度与预期不一致。");
            }

            buffer.Write(chunk.Content, 0, chunk.Content.Length);
            offset += chunk.Content.Length;
        }

        var evidence = buffer.ToArray();
        if (evidence.Length != outputBytes)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.live_output_changed",
                ErrorMessage: "实时会话输出字节数与状态不一致。");
        }

        if (!string.IsNullOrWhiteSpace(outputSha256))
        {
            var actual = Convert.ToHexString(SHA256.HashData(evidence)).ToLowerInvariant();
            if (!string.Equals(actual, outputSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_profiler.evidence_hash_mismatch",
                    ErrorMessage: "实时会话输出的 SHA-256 与宿主状态不一致，拒绝分析。");
            }
        }

        var topFrames = request.TopFrames is >= 1 and <= MaxTopFrames ? request.TopFrames.Value : 20;
        return AnalyzeEvidence(evidence, instanceId, $"profiler-session/{sessionId}", topFrames, cancellationToken);
    }

    private static bool IsValidSessionId(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) &&
        sessionId.Length <= 80 &&
        sessionId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static async Task<AdditionModuleCommandResult> AnalyzeAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.payload_missing",
                ErrorMessage: "需要传入包含 instanceId 与 relativePath 的分析请求 JSON。");
        }

        AnalyzePayload? request;
        try
        {
            request = JsonSerializer.Deserialize<AnalyzePayload>(payload, InputJson);
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.payload_invalid",
                ErrorMessage: $"分析请求不是有效的 JSON：{exception.Message}");
        }

        if (string.IsNullOrWhiteSpace(request?.InstanceId) || string.IsNullOrWhiteSpace(request.RelativePath))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.input_invalid",
                ErrorMessage: "需要提供 instanceId 与 relativePath。");
        }

        var topFrames = request.TopFrames is >= 1 and <= MaxTopFrames ? request.TopFrames.Value : 20;
        var read = await context
            .ReadInstanceFileAsync(request.InstanceId, request.RelativePath, cancellationToken)
            .ConfigureAwait(false);
        if (!read.Success)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: read.ErrorCode,
                ErrorMessage: read.ErrorMessage);
        }

        if (read.Content is null || read.Content.Length == 0)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.input_empty",
                ErrorMessage: "Profile 证据文件为空。");
        }

        if (read.Content.Length > MaxBytes)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.input_too_large",
                ErrorMessage: "Profile 证据文件超出大小上限。");
        }

        return AnalyzeEvidence(read.Content, request.InstanceId, request.RelativePath, topFrames, cancellationToken);
    }

    private static AdditionModuleCommandResult AnalyzeEvidence(
        byte[] content,
        string instanceId,
        string relativePath,
        int topFrames,
        CancellationToken cancellationToken)
    {
        if (content.Length == 0)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.input_empty",
                ErrorMessage: "Profile 证据内容为空。");
        }

        ProfileDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<ProfileDocument>(
                Encoding.UTF8.GetString(content),
                InputJson);
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.profile_invalid",
                ErrorMessage: $"Profile 证据不是有效的 JSON：{exception.Message}");
        }

        if (document is null)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.profile_invalid",
                ErrorMessage: "Profile 证据内容为空。");
        }

        if (document.SchemaVersion != 1)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.schema_unsupported",
                ErrorMessage: $"Profile 证据 schemaVersion {document.SchemaVersion} 不受支持，当前支持 1。");
        }

        if (document.Samples is null || document.Samples.Count == 0)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.profile_invalid",
                ErrorMessage: "Profile 证据不包含 samples。");
        }

        if (document.Samples.Count > MaxSamples)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_profiler.too_many_samples",
                ErrorMessage: $"样本数量超过上限 {MaxSamples}。");
        }

        var samples = new List<ValidatedSample>(document.Samples.Count);
        for (var index = 0; index < document.Samples.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sample = document.Samples[index];
            if (sample?.Stack is null || sample.Stack.Count == 0)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_profiler.profile_invalid",
                    ErrorMessage: $"samples[{index}] 缺少 stack。");
            }

            if (sample.Stack.Count > MaxStackDepth)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_profiler.profile_invalid",
                    ErrorMessage: $"samples[{index}] 的栈深度超过上限 {MaxStackDepth}。");
            }

            var frames = new List<string>(sample.Stack.Count);
            foreach (var rawFrame in sample.Stack)
            {
                var frame = rawFrame?.Trim();
                if (string.IsNullOrEmpty(frame) || frame.Length > 300)
                {
                    return new AdditionModuleCommandResult(
                        false,
                        ErrorCode: "performance_profiler.profile_invalid",
                        ErrorMessage: $"samples[{index}] 包含空帧或超长帧。");
                }

                frames.Add(frame);
            }

            if (sample.Mspt is { } mspt && (!double.IsFinite(mspt) || mspt < 0))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_profiler.profile_invalid",
                    ErrorMessage: $"samples[{index}] 的 mspt 无效。");
            }

            samples.Add(new ValidatedSample(
                string.IsNullOrWhiteSpace(sample.Thread) ? "unknown" : sample.Thread.Trim(),
                frames,
                sample.Tick,
                sample.Mspt));
        }

        var total = samples.Count;
        var selfCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var totalCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var threads = new Dictionary<string, ThreadAccumulator>(StringComparer.Ordinal);
        var root = new CallNode("<root>");
        var msptValues = new List<double>();

        foreach (var sample in samples)
        {
            var top = sample.Frames[0];
            selfCounts[top] = selfCounts.GetValueOrDefault(top) + 1;
            foreach (var frame in sample.Frames.Distinct(StringComparer.Ordinal))
            {
                totalCounts[frame] = totalCounts.GetValueOrDefault(frame) + 1;
            }

            if (!threads.TryGetValue(sample.Thread, out var thread))
            {
                thread = new ThreadAccumulator(sample.Thread);
                threads[sample.Thread] = thread;
            }

            thread.Samples++;
            if (thread.TopFrame is null || selfCounts.GetValueOrDefault(top) > selfCounts.GetValueOrDefault(thread.TopFrame))
            {
                thread.TopFrame = top;
            }

            var node = root;
            node.Samples++;
            foreach (var frame in sample.Frames)
            {
                if (!node.Children.TryGetValue(frame, out var child))
                {
                    child = new CallNode(frame);
                    node.Children[frame] = child;
                }

                child.Samples++;
                node = child;
            }

            if (sample.Mspt is { } value)
            {
                msptValues.Add(value);
            }
        }

        var hotspotRows = totalCounts
            .OrderByDescending(pair => pair.Value)
            .ThenByDescending(pair => selfCounts.GetValueOrDefault(pair.Key))
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Take(topFrames)
            .Select(pair => new
            {
                frame = pair.Key,
                totalSamples = pair.Value,
                selfSamples = selfCounts.GetValueOrDefault(pair.Key),
                totalPercent = Math.Round(pair.Value * 100.0 / total, 2),
                selfPercent = Math.Round(selfCounts.GetValueOrDefault(pair.Key) * 100.0 / total, 2),
            })
            .ToArray();
        var threadRows = threads.Values
            .OrderByDescending(item => item.Samples)
            .ThenBy(item => item.Name, StringComparer.Ordinal)
            .Select(item => new
            {
                name = item.Name,
                samples = item.Samples,
                percent = Math.Round(item.Samples * 100.0 / total, 2),
                topFrame = item.TopFrame ?? string.Empty,
            })
            .ToArray();

        var treeBudget = MaxTreeNodes;
        var treeTruncated = false;
        var callTree = BuildTree(root, ref treeBudget, ref treeTruncated);
        var isLiveJfr = string.Equals(document.Backend, "jfr", StringComparison.OrdinalIgnoreCase);
        var result = JsonSerializer.Serialize(
            new
            {
                input = new
                {
                    instanceId,
                    relativePath,
                    bytes = content.Length,
                },
                profile = new
                {
                    backend = document.Backend ?? "unknown",
                    profileVersion = document.ProfileVersion ?? string.Empty,
                    capturedAtUtc = document.CapturedAtUtc,
                    instanceId = document.InstanceId,
                },
                sampling = document.Sampling,
                sampleCount = total,
                mspt = msptValues.Count == 0
                    ? null
                    : new
                    {
                        sampleCount = msptValues.Count,
                        average = Math.Round(msptValues.Average(), 2),
                        minimum = Math.Round(msptValues.Min(), 2),
                        maximum = Math.Round(msptValues.Max(), 2),
                    },
                hotspots = hotspotRows,
                threads = threadRows,
                callTree,
                treeTruncated,
                note = isLiveJfr
                    ? "JFR 实时采样证据只代表本次会话窗口内的线程 CPU 样本；不证明长期健康，也不把相关性表述为确定性因果结论。"
                    : "导入证据只聚合文件中的样本；不证明实时运行健康，也不把相关性表述为确定性因果结论。",
            },
            EclJson.Default);
        return new AdditionModuleCommandResult(true, result);
    }

    private static IReadOnlyList<object> BuildTree(CallNode root, ref int budget, ref bool truncated)
    {
        var nodes = new List<object>();
        foreach (var child in root.Children.Values
                     .OrderByDescending(node => node.Samples)
                     .ThenBy(node => node.Name, StringComparer.Ordinal)
                     .Take(8))
        {
            if (budget <= 0)
            {
                truncated = true;
                break;
            }

            budget--;
            var children = BuildTree(child, ref budget, ref truncated);
            nodes.Add(new
            {
                frame = child.Name,
                samples = child.Samples,
                children,
            });
        }

        return nodes;
    }

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    private sealed record ValidatedSample(string Thread, List<string> Frames, long? Tick, double? Mspt);

    private sealed class CallNode(string name)
    {
        public string Name { get; } = name;

        public int Samples { get; set; }

        public Dictionary<string, CallNode> Children { get; } = new(StringComparer.Ordinal);
    }

    private sealed class ThreadAccumulator(string name)
    {
        public string Name { get; } = name;

        public int Samples { get; set; }

        public string? TopFrame { get; set; }
    }

    private sealed class ProfileDocument
    {
        public int SchemaVersion { get; init; }

        public string? Backend { get; init; }

        public string? ProfileVersion { get; init; }

        public string? CapturedAtUtc { get; init; }

        public string? InstanceId { get; init; }

        public SamplingDto? Sampling { get; init; }

        public List<SampleDto>? Samples { get; init; }
    }

    private sealed class SamplingDto
    {
        public string? Source { get; init; }

        public int? TotalEvents { get; init; }

        public int? RetainedSamples { get; init; }

        public bool? Truncated { get; init; }

        public string? SamplingNote { get; init; }
    }

    private sealed class SampleDto
    {
        public string? Timestamp { get; init; }

        public long? Tick { get; init; }

        public double? Mspt { get; init; }

        public string? Thread { get; init; }

        public List<string?>? Stack { get; init; }
    }

    private sealed class AnalyzePayload
    {
        public string? InstanceId { get; init; }

        public string? RelativePath { get; init; }

        public int? TopFrames { get; init; }
    }

    private sealed class LiveStartPayload
    {
        public string? InstanceId { get; init; }

        public string? BackendId { get; init; }

        public int? DurationSeconds { get; init; }
    }

    private sealed class SessionPayload
    {
        public string? SessionId { get; init; }
    }

    private sealed class LiveAnalyzePayload
    {
        public string? SessionId { get; init; }

        public int? TopFrames { get; init; }
    }
}
