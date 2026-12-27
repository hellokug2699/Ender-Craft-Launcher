// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.PerformanceProfiler;

/// <summary>
/// Performance Profiler 的隔离运行时入口（ADR 0041 §4/§5/§6）。高级分析按需启动，
/// 不常驻、不联网、不注入游戏进程；当前版本提供可替换的本地 Profile 证据导入分析：
/// 读取实例中的 ECL Profile Evidence JSON（或等价转换后的 Spark 导出），返回热点、线程与调用树证据。
/// 没有真实的实时 profiler backend 时明确报告不可用，不伪造采样结果。
/// </summary>
public sealed class PerformanceProfilerModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string EvidenceSchema = "ecl-profile-evidence-v1";
    public const int MaxBytes = 512 * 1024;
    public const int MaxSamples = 20_000;
    public const int MaxStackDepth = 128;
    public const int MaxTopFrames = 50;
    public const int MaxTreeNodes = 200;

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
                return Status(context);

            case "analyze":
                return await AnalyzeAsync(payload, context, cancellationToken).ConfigureAwait(false);

            default:
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_profiler.unknown_command",
                    ErrorMessage: $"未知命令：{command}");
        }
    }

    private static AdditionModuleCommandResult Status(AdditionHostContext context) =>
        new(
            true,
            JsonSerializer.Serialize(
                new
                {
                    id = context.Id.Value,
                    version = context.AdditionVersion,
                    coreApi = context.CoreApiVersion,
                    evidenceSchema = EvidenceSchema,
                    backends = new object[]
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
                            description = "真实 Spark 实时采样需要独立的游戏侧/宿主集成与许可确认；当前版本未捆绑，不伪造可用性。",
                        },
                    },
                    limits = new
                    {
                        maxBytes = MaxBytes,
                        maxSamples = MaxSamples,
                        maxStackDepth = MaxStackDepth,
                        maxTopFrames = MaxTopFrames,
                        maxTreeNodes = MaxTreeNodes,
                    },
                },
                EclJson.Default));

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

        ProfileDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<ProfileDocument>(
                System.Text.Encoding.UTF8.GetString(read.Content),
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
        var result = JsonSerializer.Serialize(
            new
            {
                input = new
                {
                    instanceId = request.InstanceId,
                    relativePath = request.RelativePath,
                    bytes = read.Content.Length,
                },
                profile = new
                {
                    backend = document.Backend ?? "unknown",
                    profileVersion = document.ProfileVersion ?? string.Empty,
                    capturedAtUtc = document.CapturedAtUtc,
                    instanceId = document.InstanceId,
                },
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
                note = "导入证据只聚合文件中的样本；不证明实时运行健康，也不把相关性表述为确定性因果结论。",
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

        public List<SampleDto>? Samples { get; init; }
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
}
