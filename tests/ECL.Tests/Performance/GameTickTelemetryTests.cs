// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Minecraft.Performance;
using Xunit;

namespace Ecl.Tests.Performance;

public sealed class GameTickTelemetryTests
{
    private const string TwoTickEvents =
        """
        {"events":[
          {"type":"jdk.ExecutionSample","values":{"startTime":"2026-12-28T00:00:00Z"}},
          {"type":"minecraft.ServerTickTime","values":{"startTime":"2026-12-28T00:00:01Z","averageTickDurationNanos":12345678}},
          {"type":"minecraft.ServerTickTime","values":{"startTime":"2026-12-28T00:00:02Z","averageTickDurationNanos":66666667}}
        ]}
        """;

    [Fact]
    public void ParserReadsMinecraftServerTickTimeAndEstimatesTpsWithoutOtherEvents()
    {
        var parsed = JfrTickEvidenceBuilder.Parse(TwoTickEvents, maxSamples: 100);

        Assert.True(parsed.IsSuccess, parsed.Error?.ToString());
        Assert.Equal(2, parsed.Value!.Count);
        Assert.Equal(12.35, parsed.Value[0].Mspt);
        Assert.Equal(20, parsed.Value[0].Tps);
        Assert.Equal(66.67, parsed.Value[1].Mspt);
        Assert.Equal(15, parsed.Value[1].Tps);
    }

    [Fact]
    public void ParserReadsJdk17RecordingWrapperAndIsoDuration()
    {
        const string json = """
            {
              "recording": {
                "events": [
                  {
                    "type": "minecraft.ServerTickTime",
                    "values": {
                      "startTime": "2026-12-28T10:31:35.983287133+08:00",
                      "duration": "PT0S",
                      "averageTickDuration": "PT0.004629773S"
                    }
                  },
                  {
                    "type": "minecraft.ServerTickTime",
                    "values": {
                      "startTime": "2026-12-28T10:31:36.981318105+08:00",
                      "duration": "PT0S",
                      "averageTickDuration": "PT0.050000000S"
                    }
                  },
                  {
                    "type": "minecraft.ServerTickTime",
                    "values": {
                      "startTime": "2026-12-28T10:31:37.979716002+08:00",
                      "averageTickDuration": "not-a-duration"
                    }
                  }
                ]
              }
            }
            """;

        var parsed = JfrTickEvidenceBuilder.Parse(json, maxSamples: 100);

        Assert.True(parsed.IsSuccess, parsed.Error?.ToString());
        Assert.Equal(2, parsed.Value!.Count);
        Assert.Equal(4.63, parsed.Value[0].Mspt);
        Assert.Equal(20, parsed.Value[0].Tps);
        Assert.Equal(50, parsed.Value[1].Mspt);
        Assert.Equal(20, parsed.Value[1].Tps);
        Assert.Equal(DateTimeOffset.Parse("2026-12-28T10:31:35.983287133+08:00"), parsed.Value[0].Timestamp);
    }

    [Fact]
    public void ParserFailsExplicitlyWhenVersionHasNoServerTickEvent()
    {
        var parsed = JfrTickEvidenceBuilder.Parse(
            """{"events":[{"type":"jdk.ExecutionSample","values":{}}]}""",
            maxSamples: 100);

        Assert.False(parsed.IsSuccess);
        Assert.Equal("telemetry.no_tick_samples", parsed.Error?.Code);
    }

    [Fact]
    public async Task CollectorStartsShortJfrRecordingWritesJsonlAndCleansTemporaryFiles()
    {
        using var environment = new TestEnvironment();
        var gameDirectory = Path.Combine(environment.Root, "instances", "inst-a", "minecraft");
        Directory.CreateDirectory(gameDirectory);
        var monitor = new FakeMonitor(new PerformanceMonitorSnapshot(
            "inst-a",
            4321,
            DateTimeOffset.UtcNow,
            null,
            HangPhase.Running,
            "running",
            null,
            null,
            null,
            gameDirectory));
        var runner = new FakeRunner();
        var collector = new MinecraftJfrTickTelemetryCollector(
            monitor,
            environment.Paths,
            new FakeToolLocator(),
            new FakeInspector(),
            runner);

        var result = await collector.CollectAsync("inst-a", 3);

        Assert.True(result.IsSuccess, result.Error?.ToString());
        Assert.Equal(2, result.Value!.Samples);
        Assert.Equal(39.51, result.Value.AverageMspt);
        Assert.Equal(17.5, result.Value.AverageTps);
        Assert.Equal(".ecl/telemetry/tick.jsonl", result.Value.RelativePath);

        var start = Assert.Single(runner.Calls, call => call.Arguments.Contains("JFR.start"));
        Assert.Contains(start.Arguments, argument => argument.StartsWith("settings=", StringComparison.Ordinal));
        Assert.Contains(start.Arguments, argument => argument.StartsWith("duration=3s", StringComparison.Ordinal));
        Assert.Contains(start.Arguments, argument => argument.StartsWith("filename=", StringComparison.Ordinal));
        var settingsArgument = start.Arguments.Single(argument => argument.StartsWith("settings=", StringComparison.Ordinal));
        Assert.NotNull(runner.JfcContent);
        Assert.Contains("minecraft.ServerTickTime", runner.JfcContent, StringComparison.Ordinal);
        Assert.Contains("<setting name=\"enabled\">true</setting>", runner.JfcContent, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(settingsArgument));

        var print = Assert.Single(runner.Calls, call => call.Arguments.Contains("print"));
        Assert.Contains("minecraft.ServerTickTime", print.Arguments);

        var lines = await File.ReadAllLinesAsync(Path.Combine(gameDirectory, ".ecl", "telemetry", "tick.jsonl"));
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"mspt\":12.35", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"tps\":20", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"source\":\"minecraft.ServerTickTime\"", lines[0], StringComparison.Ordinal);

        var workRoot = Path.Combine(environment.Root, "telemetry", "tick-jfr");
        Assert.True(!Directory.Exists(workRoot) || Directory.GetDirectories(workRoot).Length == 0);
    }

    [Fact]
    public async Task CollectorReportsMissingEventsWithoutWritingTelemetry()
    {
        using var environment = new TestEnvironment();
        var gameDirectory = Path.Combine(environment.Root, "instances", "inst-a", "minecraft");
        Directory.CreateDirectory(gameDirectory);
        var monitor = new FakeMonitor(new PerformanceMonitorSnapshot(
            "inst-a",
            4321,
            DateTimeOffset.UtcNow,
            null,
            HangPhase.Running,
            "running",
            null,
            null,
            null,
            gameDirectory));
        var runner = new FakeRunner { PrintJson = """{"events":[]}""" };
        var collector = new MinecraftJfrTickTelemetryCollector(
            monitor,
            environment.Paths,
            new FakeToolLocator(),
            new FakeInspector(),
            runner);

        var result = await collector.CollectAsync("inst-a", 3);

        Assert.False(result.IsSuccess);
        Assert.Equal("telemetry.no_tick_samples", result.Error?.Code);
        Assert.False(File.Exists(Path.Combine(gameDirectory, ".ecl", "telemetry", "tick.jsonl")));
    }

    [Fact]
    public async Task CollectorRequiresRunningMonitoredInstance()
    {
        using var environment = new TestEnvironment();
        var collector = new MinecraftJfrTickTelemetryCollector(
            new FakeMonitor(null),
            environment.Paths,
            new FakeToolLocator(),
            new FakeInspector(),
            new FakeRunner());

        var result = await collector.CollectAsync("missing", 3);

        Assert.False(result.IsSuccess);
        Assert.Equal("telemetry.not_monitored", result.Error?.Code);
    }

    private sealed class FakeMonitor(PerformanceMonitorSnapshot? snapshot) : IPerformanceMonitorService
    {
        public PerformanceMonitorSnapshot Start(string instanceId, int processId, string gameDirectory) =>
            throw new NotSupportedException();

        public PerformanceMonitorSnapshot? GetSnapshot(string instanceId) => snapshot;

        public IReadOnlyList<PerformanceMonitorSnapshot> List() => snapshot is null ? [] : [snapshot];

        public void Stop(string instanceId)
        {
        }
    }

    private sealed class FakeToolLocator : IJfrToolLocator
    {
        public JfrToolPaths? Locate(int? processId) => new("jcmd", "jfr");
    }

    private sealed class FakeInspector : IJfrProcessInspector
    {
        public bool IsRunning(int processId) => true;

        public string? TryGetExecutablePath(int processId) => null;
    }

    private sealed class FakeRunner : IJfrCommandRunner
    {
        public List<RecordedCall> Calls { get; } = [];

        public string? JfcContent { get; private set; }

        public string PrintJson { get; set; } =
            """
            {"events":[
              {"type":"minecraft.ServerTickTime","values":{"startTime":"2026-12-28T00:00:01Z","averageTickDurationNanos":12345678}},
              {"type":"minecraft.ServerTickTime","values":{"startTime":"2026-12-28T00:00:02Z","averageTickDurationNanos":66666667}}
            ]}
            """;

        public Task<JfrCommandResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            int maxOutputChars,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(new RecordedCall(fileName, [.. arguments]));
            if (arguments.Contains("JFR.start"))
            {
                var settings = arguments.Single(argument => argument.StartsWith("settings=", StringComparison.Ordinal))["settings=".Length..];
                JfcContent = File.ReadAllText(settings);
                var recording = arguments.Single(argument => argument.StartsWith("filename=", StringComparison.Ordinal))["filename=".Length..];
                File.WriteAllBytes(recording, [1, 2, 3, 4]);
                return Task.FromResult(new JfrCommandResult(0, "Started recording", string.Empty));
            }

            return Task.FromResult(new JfrCommandResult(0, PrintJson, string.Empty));
        }
    }

    private sealed record RecordedCall(string FileName, IReadOnlyList<string> Arguments);
}
