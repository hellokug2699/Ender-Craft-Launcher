// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.Minecraft.Engine;
using Ecl.Minecraft.Performance;

namespace Ecl.PerformanceMonitor;

/// <summary>
/// 基础性能监控 Addition 的隔离运行时入口（ADR 0041 §2/§3）。负责运行卡死评估状态机：
/// 调用方按时间顺序提供观测，或提供实例中的游戏侧 telemetry 文件（经受控实例文件读取）。
/// 不可用指标必须以 null 表示，模块不会伪造 TPS/MSPT 或把“进程仍存在”当作健康。
/// </summary>
public sealed class PerformanceMonitorModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const int MaxObservations = 500;
    public const int MaxTelemetrySamples = 200;
    public const int MaxTelemetryBytes = 512 * 1024;
    public const string DefaultTelemetryPath = ".ecl/telemetry/tick.jsonl";

    private static readonly JsonSerializerOptions InputJson = new(EclJson.Default)
    {
        PropertyNameCaseInsensitive = true,
    };

    public async ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var marker = JsonSerializer.Serialize(
            new
            {
                id = context.Id.Value,
                version = context.AdditionVersion,
                coreApi = context.CoreApiVersion,
            },
            EclJson.Default);
        var written = await context
            .WriteSelfDataAsync("initialized.json", Encoding.UTF8.GetBytes(marker), cancellationToken)
            .ConfigureAwait(false);
        if (!written.Success)
        {
            throw new InvalidOperationException($"{written.ErrorCode}: {written.ErrorMessage}");
        }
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
                var read = await context.ReadSelfDataAsync("initialized.json", cancellationToken).ConfigureAwait(false);
                return read.Success
                    ? new AdditionModuleCommandResult(true, Encoding.UTF8.GetString(read.Content ?? []))
                    : new AdditionModuleCommandResult(false, ErrorCode: read.ErrorCode, ErrorMessage: read.ErrorMessage);

            case "assess":
                return Assess(payload);

            case "telemetry":
                return await AssessTelemetryAsync(payload, context, cancellationToken).ConfigureAwait(false);

            default:
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_monitor.unknown_command",
                    ErrorMessage: $"未知命令：{command}");
        }
    }

    private static AdditionModuleCommandResult Assess(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_monitor.payload_missing",
                ErrorMessage: "需要传入包含 observations 的评估请求 JSON。");
        }

        AssessPayload? request;
        try
        {
            request = JsonSerializer.Deserialize<AssessPayload>(payload, InputJson);
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_monitor.payload_invalid",
                ErrorMessage: $"评估请求不是有效的 JSON：{exception.Message}");
        }

        if (request?.Observations is null || request.Observations.Count == 0)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_monitor.observations_missing",
                ErrorMessage: "至少需要一条性能观测。");
        }

        if (request.Observations.Count > MaxObservations)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_monitor.observations_too_many",
                ErrorMessage: $"单次评估最多接受 {MaxObservations} 条观测。");
        }

        if (!TryBuildThresholds(request.Thresholds, out var thresholds, out var thresholdError))
        {
            return new AdditionModuleCommandResult(false, ErrorCode: "performance_monitor.threshold_invalid", ErrorMessage: thresholdError);
        }

        var observations = new List<PerformanceObservation>(request.Observations.Count);
        for (var index = 0; index < request.Observations.Count; index++)
        {
            var item = request.Observations[index];
            if (item is null || item.Timestamp == default)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_monitor.observation_invalid",
                    ErrorMessage: $"observations[{index}] 缺少有效 timestamp。");
            }

            if (!IsValidNumber(item.CpuPercent) ||
                !IsValidNumber(item.Mspt) ||
                !IsValidNumber(item.Tps) ||
                item.WorkingSetBytes is < 0 ||
                item.PrivateBytes is < 0 ||
                item.TickCount is < 0)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "performance_monitor.observation_invalid",
                    ErrorMessage: $"observations[{index}] 包含负数或非有限数值。");
            }

            observations.Add(new PerformanceObservation(
                item.Timestamp,
                item.ProcessAlive,
                item.CpuPercent,
                item.WorkingSetBytes,
                item.PrivateBytes,
                item.TickCount,
                item.Mspt,
                item.Tps,
                item.WindowResponsive));
        }

        var detector = new HangDetector(thresholds);
        var assessments = observations.Select(observation => detector.Observe(observation)).ToArray();
        var last = assessments[^1];
        var result = JsonSerializer.Serialize(
            new
            {
                observationCount = observations.Count,
                assessments = assessments.Select((assessment, index) => new
                {
                    index,
                    phase = assessment.Phase,
                    reason = assessment.Reason,
                    evidence = assessment.Evidence,
                    requiresAttention = assessment.RequiresAttention,
                    evidenceConfidence = assessment.EvidenceConfidence,
                }),
                finalPhase = last.Phase,
                requiresAttention = assessments.Any(item => item.RequiresAttention),
                lastReason = last.Reason,
            },
            EclJson.Default);
        return new AdditionModuleCommandResult(true, result);
    }

    private static async Task<AdditionModuleCommandResult> AssessTelemetryAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_monitor.payload_missing",
                ErrorMessage: "需要传入包含 instanceId 的 telemetry 请求 JSON。");
        }

        TelemetryPayload? request;
        try
        {
            request = JsonSerializer.Deserialize<TelemetryPayload>(payload, InputJson);
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_monitor.payload_invalid",
                ErrorMessage: $"telemetry 请求不是有效的 JSON：{exception.Message}");
        }

        if (string.IsNullOrWhiteSpace(request?.InstanceId))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_monitor.instance_required",
                ErrorMessage: "需要提供 instanceId。");
        }

        var relativePath = string.IsNullOrWhiteSpace(request.RelativePath)
            ? DefaultTelemetryPath
            : request.RelativePath;
        var maxSamples = request.MaxSamples is >= 1 and <= MaxTelemetrySamples ? request.MaxSamples.Value : 20;
        if (!TryBuildThresholds(request.Thresholds, out var thresholds, out var thresholdError))
        {
            return new AdditionModuleCommandResult(false, ErrorCode: "performance_monitor.threshold_invalid", ErrorMessage: thresholdError);
        }

        var read = await context
            .ReadInstanceFileAsync(request.InstanceId, relativePath, cancellationToken)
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
                ErrorCode: "performance_monitor.telemetry_unavailable",
                ErrorMessage: "实例未提供游戏侧 Tick telemetry；TPS/MSPT 保持不可用。");
        }

        if (read.Content.Length > MaxTelemetryBytes)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_monitor.telemetry_too_large",
                ErrorMessage: "telemetry 文件超出读取上限。");
        }

        var text = Encoding.UTF8.GetString(read.Content);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var observations = new List<PerformanceObservation>(maxSamples);
        foreach (var line in lines[^Math.Min(lines.Length, maxSamples * 2)..])
        {
            if (observations.Count >= maxSamples)
            {
                break;
            }

            if (TryParseTelemetryLine(line, out var observation) && observation is not null)
            {
                observations.Add(observation);
            }
        }

        if (observations.Count == 0)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "performance_monitor.telemetry_unavailable",
                ErrorMessage: "telemetry 中没有可解析的 Tick 采样行；不能据此声称性能健康。");
        }

        var detector = new HangDetector(thresholds);
        var assessments = observations.Select(observation => detector.Observe(observation)).ToArray();
        var last = assessments[^1];
        var result = JsonSerializer.Serialize(
            new
            {
                instanceId = request.InstanceId,
                relativePath,
                sampleCount = observations.Count,
                warning = "telemetry 只包含游戏侧采样，不包含进程/CPU/内存指标；结论仅覆盖已记录的 Tick 观测窗口。",
                assessments = assessments.Select((assessment, index) => new
                {
                    index,
                    phase = assessment.Phase,
                    reason = assessment.Reason,
                    evidence = assessment.Evidence,
                    requiresAttention = assessment.RequiresAttention,
                    evidenceConfidence = assessment.EvidenceConfidence,
                }),
                finalPhase = last.Phase,
                requiresAttention = assessments.Any(item => item.RequiresAttention),
                lastReason = last.Reason,
            },
            EclJson.Default);
        return new AdditionModuleCommandResult(true, result);
    }

    private static bool TryParseTelemetryLine(string line, out PerformanceObservation? observation)
    {
        observation = null;
        var trimmed = line.Trim().TrimStart('\uFEFF');
        if (trimmed.Length == 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("timestamp", out var timeElement) ||
                !timeElement.TryGetDateTimeOffset(out var timestamp))
            {
                return false;
            }

            long? tick = root.TryGetProperty("tick", out var tickElement) && tickElement.TryGetInt64(out var tickValue) && tickValue >= 0
                ? tickValue
                : null;
            double? mspt = root.TryGetProperty("mspt", out var msptElement) && msptElement.TryGetDouble(out var msptValue) && double.IsFinite(msptValue) && msptValue >= 0
                ? msptValue
                : null;
            double? tps = root.TryGetProperty("tps", out var tpsElement) && tpsElement.TryGetDouble(out var tpsValue) && double.IsFinite(tpsValue) && tpsValue >= 0
                ? tpsValue
                : null;
            observation = new PerformanceObservation(timestamp, ProcessAlive: true, TickCount: tick, Mspt: mspt, Tps: tps);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryBuildThresholds(
        ThresholdsPayload? input,
        out HangThresholds thresholds,
        out string? error)
    {
        thresholds = HangThresholds.Default;
        error = null;
        if (input is null)
        {
            return true;
        }

        var startup = input.StartupGraceSeconds ?? thresholds.StartupGrace.TotalSeconds;
        var degraded = input.DegradedMspt ?? thresholds.DegradedMspt;
        var stall = input.StallMspt ?? thresholds.StallMspt;
        var hangAfter = input.SuspectedHangAfterSeconds ?? thresholds.SuspectedHangAfter.TotalSeconds;
        var consecutive = input.ConsecutiveSamples ?? thresholds.ConsecutiveSamples;
        if (!IsRange(startup, 0, 86_400) ||
            !IsRange(degraded, 0, 100_000) ||
            !IsRange(stall, 0, 100_000) ||
            !IsRange(hangAfter, 0, 86_400) ||
            consecutive is < 1 or > 100)
        {
            error = "阈值超出合法范围。";
            return false;
        }

        if (stall < degraded)
        {
            error = "StallMspt 不得小于 DegradedMspt。";
            return false;
        }

        thresholds = new HangThresholds(
            TimeSpan.FromSeconds(startup),
            degraded,
            stall,
            TimeSpan.FromSeconds(hangAfter),
            consecutive);
        return true;
    }

    private static bool IsValidNumber(double? value) =>
        value is null || (double.IsFinite(value.Value) && value.Value >= 0);

    private static bool IsRange(double value, double min, double max) =>
        double.IsFinite(value) && value >= min && value <= max;

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    private sealed class AssessPayload
    {
        public List<ObservationPayload>? Observations { get; init; }

        public ThresholdsPayload? Thresholds { get; init; }
    }

    private sealed class ObservationPayload
    {
        public DateTimeOffset Timestamp { get; init; }

        public bool ProcessAlive { get; init; }

        public double? CpuPercent { get; init; }

        public long? WorkingSetBytes { get; init; }

        public long? PrivateBytes { get; init; }

        public long? TickCount { get; init; }

        public double? Mspt { get; init; }

        public double? Tps { get; init; }

        public bool? WindowResponsive { get; init; }
    }

    private sealed class TelemetryPayload
    {
        public string? InstanceId { get; init; }

        public string? RelativePath { get; init; }

        public int? MaxSamples { get; init; }

        public ThresholdsPayload? Thresholds { get; init; }
    }

    private sealed class ThresholdsPayload
    {
        public double? StartupGraceSeconds { get; init; }

        public double? DegradedMspt { get; init; }

        public double? StallMspt { get; init; }

        public double? SuspectedHangAfterSeconds { get; init; }

        public int? ConsecutiveSamples { get; init; }
    }
}
