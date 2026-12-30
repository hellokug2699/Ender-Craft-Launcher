// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using Ecl.Core;
using Ecl.Core.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.Minecraft.Performance;

/// <summary>一次真实游戏侧 Tick 遥测采集的结果；不包含实例绝对路径。</summary>
public sealed record GameTickTelemetryCollectionResult(
    string InstanceId,
    string RelativePath,
    int Samples,
    double? AverageMspt,
    double? AverageTps,
    string Source,
    DateTimeOffset CollectedAtUtc);

/// <summary>
/// 受管游戏侧 Tick 遥测：由宿主在运行中实例上以短时 JFR 录制采集 Minecraft 内置的
/// <c>minecraft.ServerTickTime</c> 事件（每 1 秒一次的实际平均 Tick 耗时），把 MSPT 与
/// 由 MSPT 估算的 TPS 追加到实例 <c>.ecl/telemetry/tick.jsonl</c>，供 Performance Monitor
/// 与诊断引擎消费。不要求安装 Spark，不注入字节码或安装 Mod，也不修改游戏文件。
/// 版本不提供该 JFR 事件时明确失败（<c>telemetry.no_tick_samples</c>），不猜测 TPS/MSPT。
/// </summary>
public interface IGameTickTelemetryCollector
{
    Task<Result<GameTickTelemetryCollectionResult>> CollectAsync(
        string instanceId,
        int durationSeconds = 5,
        CancellationToken cancellationToken = default);
}

public sealed class MinecraftJfrTickTelemetryCollector(
    IPerformanceMonitorService monitor,
    IAppPaths paths,
    IJfrToolLocator toolLocator,
    IJfrProcessInspector processInspector,
    IJfrCommandRunner commandRunner,
    ILogger<MinecraftJfrTickTelemetryCollector>? logger = null) : IGameTickTelemetryCollector
{
    public const string SourceName = "minecraft.ServerTickTime (JFR)";
    public const string TelemetryRelativePath = ".ecl/telemetry/tick.jsonl";
    public const int MinDurationSeconds = 3;
    public const int MaxDurationSeconds = 30;
    public const int MaxRetainedLines = 2000;
    public const int MaxSamplesPerCollection = 3600;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private readonly ILogger<MinecraftJfrTickTelemetryCollector> _logger =
        logger ?? NullLogger<MinecraftJfrTickTelemetryCollector>.Instance;

    // 只启用 Minecraft 内置的 ServerTickTime 周期事件（@Period 1 s），保持录制开销尽量低。
    public const string SettingsJfc =
        """
        <?xml version="1.0" encoding="UTF-8"?>
        <configuration version="2.0" label="ECL Tick Telemetry" description="Minecraft ServerTickTime JFR event" provider="ECL">
          <event name="minecraft.ServerTickTime">
            <setting name="enabled">true</setting>
            <setting name="period">1 s</setting>
          </event>
        </configuration>
        """;

    public async Task<Result<GameTickTelemetryCollectionResult>> CollectAsync(
        string instanceId,
        int durationSeconds = 5,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return Result<GameTickTelemetryCollectionResult>.Fail("telemetry.instance_invalid", "实例 ID 不能为空。");
        }

        var duration = Math.Clamp(durationSeconds, MinDurationSeconds, MaxDurationSeconds);
        var snapshot = monitor.GetSnapshot(instanceId);
        if (snapshot is null)
        {
            return Result<GameTickTelemetryCollectionResult>.Fail(
                "telemetry.not_monitored",
                "实例未在运行或尚未纳入性能监控；请先启动实例。");
        }

        if (!processInspector.IsRunning(snapshot.ProcessId))
        {
            return Result<GameTickTelemetryCollectionResult>.Fail(
                "telemetry.instance_not_running",
                "实例进程已退出，无法采集游戏侧 Tick 指标。");
        }

        var gameDirectory = snapshot.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return Result<GameTickTelemetryCollectionResult>.Fail(
                "telemetry.game_directory_missing",
                "性能监控快照缺少实例游戏目录，无法写入游戏侧 Tick 遥测。");
        }

        var tools = toolLocator.Locate(snapshot.ProcessId);
        if (tools is null)
        {
            return Result<GameTickTelemetryCollectionResult>.Fail(
                "telemetry.jfr_tools_missing",
                "未找到目标实例 JDK 的 jcmd/jfr；游戏侧 Tick 遥测需要包含 jfr 的完整 JDK（Java 11+）。");
        }

        var workDirectory = Path.Combine(
            paths.Root,
            "telemetry",
            "tick-jfr",
            $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..32]);
        var jfcPath = Path.Combine(workDirectory, "tick-settings.jfc");
        var recordingPath = Path.Combine(workDirectory, "tick.jfr");
        var recordingName = $"eclTick{Guid.NewGuid():N}"[..20];

        try
        {
            Directory.CreateDirectory(workDirectory);
            await File.WriteAllTextAsync(jfcPath, SettingsJfc, new UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);

            var start = await commandRunner.RunAsync(
                tools.JcmdPath,
                [
                    snapshot.ProcessId.ToString(CultureInfo.InvariantCulture),
                    "JFR.start",
                    $"name={recordingName}",
                    $"settings={jfcPath}",
                    $"duration={duration.ToString(CultureInfo.InvariantCulture)}s",
                    "disk=true",
                    $"filename={recordingPath}",
                ],
                TimeSpan.FromSeconds(20),
                64 * 1024,
                cancellationToken).ConfigureAwait(false);
            if (!start.Success)
            {
                return Result<GameTickTelemetryCollectionResult>.Fail(
                    "telemetry.jfr_start_failed",
                    $"无法启动游戏侧 Tick JFR 录制：{start.Detail}");
            }

            var ready = await WaitForRecordingAsync(
                recordingPath,
                TimeSpan.FromSeconds(duration + 15),
                snapshot.ProcessId,
                cancellationToken).ConfigureAwait(false);
            if (!ready)
            {
                return Result<GameTickTelemetryCollectionResult>.Fail(
                    "telemetry.recording_missing",
                    "JFR 录制未生成文件；实例可能提前退出或当前 JVM 不支持该录制配置。");
            }

            var print = await commandRunner.RunAsync(
                tools.JfrPath,
                [
                    "print",
                    "--json",
                    "--events",
                    "minecraft.ServerTickTime",
                    recordingPath,
                ],
                TimeSpan.FromSeconds(60),
                8 * 1024 * 1024,
                cancellationToken).ConfigureAwait(false);
            if (!print.Success)
            {
                return Result<GameTickTelemetryCollectionResult>.Fail(
                    "telemetry.jfr_parse_failed",
                    $"无法读取 Tick JFR 录制：{print.Detail}");
            }

            var parsed = JfrTickEvidenceBuilder.Parse(print.StandardOutput, MaxSamplesPerCollection);
            if (!parsed.IsSuccess)
            {
                return Result<GameTickTelemetryCollectionResult>.Fail(parsed.Error!);
            }

            var samples = parsed.Value!;
            var written = await AppendTelemetryAsync(gameDirectory, samples, cancellationToken).ConfigureAwait(false);
            if (!written.IsSuccess)
            {
                return Result<GameTickTelemetryCollectionResult>.Fail(written.Error!);
            }

            var averageMspt = Math.Round(samples.Average(sample => sample.Mspt), 2);
            var averageTps = Math.Round(samples.Average(sample => sample.Tps), 2);
            _logger.LogInformation(
                "已为实例 {InstanceId} 采集 {Count} 个游戏侧 Tick 样本（平均 MSPT {Mspt}）。",
                instanceId,
                samples.Count,
                averageMspt);
            return Result<GameTickTelemetryCollectionResult>.Ok(new GameTickTelemetryCollectionResult(
                instanceId,
                TelemetryRelativePath,
                samples.Count,
                averageMspt,
                averageTps,
                SourceName,
                DateTimeOffset.UtcNow));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Result<GameTickTelemetryCollectionResult>.Fail(
                "telemetry.tick_collection_failed",
                $"游戏侧 Tick 遥测失败：{exception.Message}");
        }
        finally
        {
            TryDeleteDirectory(workDirectory);
        }
    }

    private async Task<bool> WaitForRecordingAsync(
        string recordingPath,
        TimeSpan timeout,
        int processId,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(recordingPath))
            {
                try
                {
                    var info = new FileInfo(recordingPath);
                    if (info.Length > 0)
                    {
                        // 录制文件在 duration 结束或 JVM 退出时才会完整写出；等待写入稳定。
                        await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(false);
                        info.Refresh();
                        if (File.Exists(recordingPath) && info.Length > 0)
                        {
                            return true;
                        }
                    }
                }
                catch (IOException)
                {
                    // 文件正在被写入，下一次轮询重试。
                }
            }

            if (!processInspector.IsRunning(processId))
            {
                return File.Exists(recordingPath) && new FileInfo(recordingPath).Length > 0;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private static async Task<Result> AppendTelemetryAsync(
        string gameDirectory,
        IReadOnlyList<GameTickSample> samples,
        CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(gameDirectory))
        {
            return Result.Fail("telemetry.directory_invalid", "实例游戏目录无效。");
        }

        var directory = Path.Combine(gameDirectory, ".ecl", "telemetry");
        var target = Path.Combine(directory, "tick.jsonl");
        try
        {
            Directory.CreateDirectory(directory);
            var existing = new List<string>();
            if (File.Exists(target))
            {
                var info = new FileInfo(target);
                if (info.Length <= 2 * 1024 * 1024)
                {
                    existing.AddRange(await File.ReadAllLinesAsync(target, cancellationToken).ConfigureAwait(false));
                }
            }

            var added = samples.Select(sample => JsonSerializer.Serialize(
                new
                {
                    timestamp = sample.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    mspt = sample.Mspt,
                    tps = sample.Tps,
                    source = "minecraft.ServerTickTime",
                },
                EclJson.Default));
            existing.AddRange(added);
            if (existing.Count > MaxRetainedLines)
            {
                existing = existing.TakeLast(MaxRetainedLines).ToList();
            }

            var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllLinesAsync(temporary, existing, new UTF8Encoding(false), cancellationToken)
                    .ConfigureAwait(false);
                File.Move(temporary, target, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }

            return Result.Ok();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result.Fail("telemetry.write_failed", $"写入游戏侧 Tick 遥测失败：{exception.Message}");
        }
    }

    private void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "清理 Tick JFR 临时目录失败。");
        }
    }
}

public sealed record GameTickSample(DateTimeOffset Timestamp, double Mspt, double Tps);

/// <summary>
/// 解析 <c>jfr print --json --events minecraft.ServerTickTime</c>：只接受 Minecraft 内置事件；
/// 过滤非正/异常巨大耗时，并无事件时明确失败（版本不支持或实例未进入世界时不猜测数据）。
/// </summary>
public static class JfrTickEvidenceBuilder
{
    public static Result<IReadOnlyList<GameTickSample>> Parse(string json, int maxSamples)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Result<IReadOnlyList<GameTickSample>>.Fail("telemetry.jfr_parse_failed", "Tick JFR 解析输出为空。");
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (!JfrJsonOutput.TryGetEvents(document.RootElement, out var events))
            {
                return Result<IReadOnlyList<GameTickSample>>.Fail(
                    "telemetry.jfr_parse_failed",
                    "Tick JFR 解析输出不包含 events 数组（顶层或 recording.events）。");
            }

            var samples = new List<GameTickSample>();
            foreach (var item in events.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("type", out var typeElement) ||
                    typeElement.ValueKind != JsonValueKind.String ||
                    !string.Equals(typeElement.GetString(), "minecraft.ServerTickTime", StringComparison.Ordinal) ||
                    !item.TryGetProperty("values", out var values) ||
                    values.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!TryReadMspt(values, out var mspt))
                {
                    continue;
                }

                var timestamp = values.TryGetProperty("startTime", out var startTime) &&
                                startTime.ValueKind == JsonValueKind.String &&
                                DateTimeOffset.TryParse(
                                    startTime.GetString(),
                                    CultureInfo.InvariantCulture,
                                    DateTimeStyles.AssumeUniversal,
                                    out var parsed)
                    ? parsed
                    : DateTimeOffset.UtcNow;
                var tps = Math.Min(20d, 1000d / Math.Max(mspt, 50d));
                samples.Add(new GameTickSample(timestamp, Math.Round(mspt, 2), Math.Round(tps, 2)));
            }

            if (samples.Count == 0)
            {
                return Result<IReadOnlyList<GameTickSample>>.Fail(
                    "telemetry.no_tick_samples",
                    "未采集到 minecraft.ServerTickTime 事件：该版本可能不包含内置 JFR Tick 事件，或实例当时未处于世界/服务器运行状态。");
            }

            if (samples.Count > maxSamples)
            {
                samples = samples.TakeLast(maxSamples).ToList();
            }

            return Result<IReadOnlyList<GameTickSample>>.Ok(samples);
        }
        catch (JsonException exception)
        {
            return Result<IReadOnlyList<GameTickSample>>.Fail(
                "telemetry.jfr_parse_failed",
                $"Tick JFR JSON 输出无法解析：{exception.Message}");
        }
    }

    private static bool TryReadMspt(JsonElement values, out double mspt)
    {
        mspt = 0;
        if (values.TryGetProperty("averageTickDurationNanos", out var nanosElement) &&
            nanosElement.ValueKind == JsonValueKind.Number &&
            nanosElement.TryGetDouble(out var nanos))
        {
            mspt = nanos / 1_000_000d;
            return mspt is > 0 and <= 60_000;
        }

        // JDK 17 的 jfr print 会把 Java Duration 输出为 ISO-8601 字符串（例如 "PT0.004629773S"）。
        if (values.TryGetProperty("averageTickDuration", out var durationElement))
        {
            if (durationElement.ValueKind == JsonValueKind.String &&
                TryParseIsoDuration(durationElement.GetString(), out var duration))
            {
                mspt = duration.TotalMilliseconds;
                return mspt is > 0 and <= 60_000;
            }

            if (durationElement.ValueKind == JsonValueKind.Number &&
                durationElement.TryGetDouble(out var durationNanos))
            {
                mspt = durationNanos / 1_000_000d;
                return mspt is > 0 and <= 60_000;
            }
        }

        return false;
    }

    private static bool TryParseIsoDuration(string? text, out TimeSpan duration)
    {
        duration = default;
        if (string.IsNullOrWhiteSpace(text) || text[0] != 'P')
        {
            return false;
        }

        try
        {
            duration = XmlConvert.ToTimeSpan(text);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        {
            return false;
        }
    }
}
