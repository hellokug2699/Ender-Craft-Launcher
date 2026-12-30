// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core;
using Ecl.Minecraft.Performance;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>真实 JVM 实时采样 backend（JFR）的编排、证据归一化与隔离模块端到端会话测试。</summary>
public sealed class PerformanceProfilerLiveSessionTests
{
    // JDK 17 的 jfr print --json 顶层为 recording.events；真实采样输出无根级 events。
    private const string JfrPrintFixture = """
        {
          "recording": {
            "startTime": "2026-12-27T15:00:00Z",
            "events": [
            {
              "type": "jdk.ExecutionSample",
              "values": {
                "startTime": "2026-12-27T15:00:01Z",
                "sampledThread": { "javaName": "Server thread" },
                "stackTrace": {
                  "frames": [
                    { "method": { "type": { "name": "net/minecraft/server/MinecraftServer" }, "name": "tick" } },
                    { "method": { "type": { "name": "net/minecraft/world/level/Level" }, "name": "tick" } }
                  ]
                }
              }
            },
            {
              "type": "jdk.NativeMethodSample",
              "values": {
                "startTime": "2026-12-27T15:00:01Z",
                "sampledThread": { "osName": "Render thread" },
                "stackTrace": {
                  "frames": [
                    { "method": { "type": { "name": "org/lwjgl/system" }, "name": "nativeCall" } }
                  ]
                }
              }
            },
            { "type": "jdk.CPULoad", "values": { } }
            ]
          }
        }
        """;

    [Fact]
    public void EvidenceParserAcceptsRecordingWrapperAndLegacyTopLevelAndReportsEmptyRecording()
    {
        const string nested = """
            {"recording":{"events":[
              {"type":"jdk.ExecutionSample","values":{"sampledThread":{"javaName":"Server thread"},"stackTrace":{"frames":[
                {"method":{"type":{"name":"net/minecraft/server/MinecraftServer"},"name":"tick"}}]}}}
            ]}}
            """;
        var wrapped = JfrEvidenceBuilder.Parse(nested, "inst-a", maxSamples: 100, maxStackFrames: 16);
        Assert.True(wrapped.IsSuccess, wrapped.Error?.ToString());
        var sample = Assert.Single(wrapped.Value!.Samples);
        Assert.Equal("Server thread", sample.Thread);
        Assert.Contains("net.minecraft.server.MinecraftServer.tick", sample.Stack);

        const string legacy = """
            {"recording":{"startTime":"2026-12-27T15:00:00Z"},"events":[
              {"type":"jdk.ExecutionSample","values":{"sampledThread":{"javaName":"Render thread"},"stackTrace":{"frames":[
                {"method":{"type":{"name":"net/minecraft/client/Minecraft"},"name":"run"}}]}}}
            ]}
            """;
        var topLevel = JfrEvidenceBuilder.Parse(legacy, "inst-a", maxSamples: 100, maxStackFrames: 16);
        Assert.True(topLevel.IsSuccess, topLevel.Error?.ToString());
        Assert.Equal("Render thread", Assert.Single(topLevel.Value!.Samples).Thread);

        var empty = JfrEvidenceBuilder.Parse("""{"recording":{"events":[]}}""", "inst-a", maxSamples: 100, maxStackFrames: 16);
        Assert.False(empty.IsSuccess);
        Assert.Equal("profiler.jfr_no_samples", empty.Error?.Code);
    }

    [Fact]
    public async Task JfrBackendStartsStopsNormalizesEvidenceAndReadsChunks()
    {
        var root = Path.Combine(Path.GetTempPath(), "ecl-jfr-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var runner = new FakeJfrCommandRunner();
            var inspector = new FakeJfrProcessInspector { Running = true };
            var tools = new FakeJfrToolLocator();
            runner.Handler = (file, args) =>
            {
                if (args.Contains("JFR.start"))
                {
                    var filenameArg = args.Single(item => item.StartsWith("filename=", StringComparison.Ordinal));
                    runner.RecordingPath = filenameArg["filename=".Length..].Trim('"');
                    return new JfrCommandResult(0, "Started recording", string.Empty);
                }

                if (args.Contains("JFR.stop"))
                {
                    if (runner.RecordingPath is not null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(runner.RecordingPath)!);
                        File.WriteAllBytes(runner.RecordingPath, Encoding.UTF8.GetBytes("fake-jfr-recording"));
                    }

                    return new JfrCommandResult(0, "Stopped recording", string.Empty);
                }

                if (args.Count > 0 && args[0] == "print")
                {
                    return new JfrCommandResult(0, JfrPrintFixture, string.Empty);
                }

                return new JfrCommandResult(1, string.Empty, "unexpected command");
            };
            var backend = new JfrProfilerBackend(new AppPaths(root), tools, inspector, runner);
            var coordinator = new ProfilerSessionCoordinator([backend]);

            var unavailableInspector = new FakeJfrProcessInspector { Running = false };
            var stopped = await new ProfilerSessionCoordinator([
                new JfrProfilerBackend(new AppPaths(root), tools, unavailableInspector, runner),
            ]).StartAsync("jfr", "inst-a", new ProfilerStartOptions(string.Empty, 4321));
            Assert.Equal("profiler.process_not_running", stopped.Error?.Code);

            var noTools = await new ProfilerSessionCoordinator([
                new JfrProfilerBackend(new AppPaths(root), new FakeJfrToolLocator { Tools = null }, inspector, runner),
            ]).StartAsync("jfr", "inst-a", new ProfilerStartOptions(string.Empty, 4321));
            Assert.Equal("profiler.jfr_tools_unavailable", noTools.Error?.Code);

            var started = await coordinator.StartAsync(
                "jfr",
                "inst-a",
                new ProfilerStartOptions(string.Empty, 4321) { DurationSeconds = 30 });
            Assert.True(started.IsSuccess, started.Error?.ToString());
            var session = started.Value!;
            Assert.Equal("running", session.State);
            Assert.Equal("jfr", session.BackendId);
            var startCall = runner.Calls.First(item => item.Arguments.Contains("JFR.start"));
            Assert.EndsWith("jcmd.exe", startCall.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("name=", startCall.Arguments.Single(item => item.StartsWith("name=", StringComparison.Ordinal)));
            Assert.Contains("settings=profile", startCall.Arguments);
            Assert.Contains("duration=30s", startCall.Arguments);
            Assert.Contains("disk=true", startCall.Arguments);

            var duplicate = await coordinator.StartAsync(
                "jfr",
                "inst-a",
                new ProfilerStartOptions(string.Empty, 4321));
            Assert.Equal("profiler.session_active", duplicate.Error?.Code);

            var stoppedResult = await coordinator.StopAsync(session.SessionId);
            Assert.True(stoppedResult.IsSuccess, stoppedResult.Error?.ToString());
            var snapshot = stoppedResult.Value!;
            Assert.Equal("completed", snapshot.State);
            Assert.True(snapshot.OutputBytes > 0);
            Assert.Equal(64, snapshot.OutputSha256!.Length);
            var printCall = runner.Calls.Single(item => item.Arguments.Count > 0 && item.Arguments[0] == "print");
            Assert.EndsWith("jfr.exe", printCall.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("jdk.ExecutionSample,jdk.NativeMethodSample", printCall.Arguments);

            var all = new MemoryStream();
            long offset = 0;
            while (offset < snapshot.OutputBytes)
            {
                var length = (int)Math.Min(64, snapshot.OutputBytes.Value - offset);
                var chunk = await coordinator.ReadOutputAsync(session.SessionId, offset, length);
                Assert.True(chunk.IsSuccess, chunk.Error?.ToString());
                all.Write(chunk.Value!);
                offset += chunk.Value!.Length;
            }

            using (var document = JsonDocument.Parse(all.ToArray()))
            {
                var rootElement = document.RootElement;
                Assert.Equal(1, rootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("jfr", rootElement.GetProperty("backend").GetString());
                Assert.Equal("inst-a", rootElement.GetProperty("instanceId").GetString());
                Assert.Equal(2, rootElement.GetProperty("sampling").GetProperty("totalEvents").GetInt32());
                Assert.False(rootElement.GetProperty("sampling").GetProperty("truncated").GetBoolean());
                var samples = rootElement.GetProperty("samples");
                Assert.Equal(2, samples.GetArrayLength());
                Assert.Equal("Server thread", samples[0].GetProperty("thread").GetString());
                Assert.Equal(
                    "net.minecraft.server.MinecraftServer.tick",
                    samples[0].GetProperty("stack")[0].GetString());
                Assert.Equal("Render thread", samples[1].GetProperty("thread").GetString());
                Assert.Equal("org.lwjgl.system.nativeCall", samples[1].GetProperty("stack")[0].GetString());
            }

            var outOfRange = await coordinator.ReadOutputAsync(session.SessionId, snapshot.OutputBytes.Value + 1, 10);
            Assert.Equal("profiler.read_invalid", outOfRange.Error?.Code);
            Assert.True((await coordinator.StopAsync(session.SessionId)).IsSuccess);
            Assert.Equal("profiler.session_not_found", (await coordinator.GetAsync("missing")).Error?.Code);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task JfrBackendReportsFailureExplicitlyWhenNoSamplesAreProduced()
    {
        var root = Path.Combine(Path.GetTempPath(), "ecl-jfr-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var runner = new FakeJfrCommandRunner();
            var inspector = new FakeJfrProcessInspector { Running = true };
            runner.Handler = (_, args) =>
            {
                if (args.Contains("JFR.start"))
                {
                    var filenameArg = args.Single(item => item.StartsWith("filename=", StringComparison.Ordinal));
                    runner.RecordingPath = filenameArg["filename=".Length..].Trim('"');
                    return new JfrCommandResult(0, "Started recording", string.Empty);
                }

                if (args.Contains("JFR.stop"))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(runner.RecordingPath!)!);
                    File.WriteAllBytes(runner.RecordingPath!, Encoding.UTF8.GetBytes("fake-jfr-recording"));
                    return new JfrCommandResult(0, "Stopped recording", string.Empty);
                }

                return new JfrCommandResult(0, """{ "events": [ { "type": "jdk.CPULoad", "values": {} } ] }""", string.Empty);
            };
            var backend = new JfrProfilerBackend(new AppPaths(root), new FakeJfrToolLocator(), inspector, runner);
            var coordinator = new ProfilerSessionCoordinator([backend]);
            var started = await coordinator.StartAsync("jfr", "inst-a", new ProfilerStartOptions(string.Empty, 99));
            Assert.True(started.IsSuccess, started.Error?.ToString());

            var stopped = await coordinator.StopAsync(started.Value!.SessionId);
            Assert.Equal("profiler.jfr_no_samples", stopped.Error?.Code);
            var snapshot = await coordinator.GetAsync(started.Value.SessionId);
            Assert.True(snapshot.IsSuccess);
            Assert.Equal("failed", snapshot.Value!.State);
            Assert.Equal("profiler.jfr_no_samples", snapshot.Value.ErrorCode);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PerformanceProfilerAdditionRunsLiveSessionThroughBrokerAndHostJfrBackend()
    {
        using var fixture = new ModuleAdditionFixture();
        var appRoot = Path.Combine(fixture.Root, "appdata");
        var runner = new FakeJfrCommandRunner();
        var inspector = new FakeJfrProcessInspector { Running = true };
        runner.Handler = (_, args) =>
        {
            if (args.Contains("JFR.start"))
            {
                var filenameArg = args.Single(item => item.StartsWith("filename=", StringComparison.Ordinal));
                runner.RecordingPath = filenameArg["filename=".Length..].Trim('"');
                return new JfrCommandResult(0, "Started recording", string.Empty);
            }

            if (args.Contains("JFR.stop"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(runner.RecordingPath!)!);
                File.WriteAllBytes(runner.RecordingPath!, Encoding.UTF8.GetBytes("fake-jfr-recording"));
                return new JfrCommandResult(0, "Stopped recording", string.Empty);
            }

            return new JfrCommandResult(0, JfrPrintFixture, string.Empty);
        };
        var backend = new JfrProfilerBackend(new AppPaths(appRoot), new FakeJfrToolLocator(), inspector, runner);
        var coordinator = new ProfilerSessionCoordinator([backend]);
        var monitor = new FakePerformanceMonitor
        {
            Snapshot = new PerformanceMonitorSnapshot(
                "inst-a",
                4321,
                DateTimeOffset.UtcNow,
                null,
                HangPhase.Running,
                "running",
                null,
                null,
                null),
        };
        var hostGateway = new HostManagedProfilerGateway(coordinator, monitor);
        var capabilities = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: true),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.ProfilerSession, "1.0.0", Required: false)
            {
                Targets = ["jfr"],
            },
        };
        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.performance-profiler",
            "0.1.0",
            ModuleAssemblyPath("ECL.PerformanceProfiler.dll"),
            capabilities,
            new AdditionRuntimeGateways(Profiler: hostGateway));
        await using var _ = runtime;
        var id = AdditionId.Parse("ecl.performance-profiler");

        var status = await runtime.ExecuteAsync(id, "status");
        Assert.True(status.IsSuccess, status.Error?.ToString());
        Assert.Contains("\"id\":\"jfr\"", status.Value);
        Assert.Contains("\"available\":true", status.Value);

        var backends = await runtime.ExecuteAsync(id, "live-backends");
        Assert.True(backends.IsSuccess, backends.Error?.ToString());
        Assert.Contains("\"id\":\"jfr\"", backends.Value);

        var targetDenied = await runtime.ExecuteAsync(id, "live-start", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            backendId = "spark",
        }));
        Assert.Equal("additions.capability_target_denied", targetDenied.Error?.Code);

        var started = await runtime.ExecuteAsync(id, "live-start", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            backendId = "jfr",
            durationSeconds = 30,
        }));
        Assert.True(started.IsSuccess, started.Error?.ToString());
        string sessionId;
        using (var document = JsonDocument.Parse(started.Value!))
        {
            sessionId = document.RootElement.GetProperty("sessionId").GetString()!;
            Assert.Equal("running", document.RootElement.GetProperty("state").GetString());
            Assert.Equal("jfr", document.RootElement.GetProperty("backendId").GetString());
        }

        var early = await runtime.ExecuteAsync(id, "live-analyze", JsonSerializer.Serialize(new { sessionId }));
        Assert.Equal("performance_profiler.live_not_completed", early.Error?.Code);

        var stopped = await runtime.ExecuteAsync(id, "live-stop", JsonSerializer.Serialize(new { sessionId }));
        Assert.True(stopped.IsSuccess, stopped.Error?.ToString());
        using (var document = JsonDocument.Parse(stopped.Value!))
        {
            var root = document.RootElement;
            Assert.Equal("completed", root.GetProperty("state").GetString());
            Assert.True(root.GetProperty("outputBytes").GetInt64() > 0);
            Assert.Equal(64, root.GetProperty("outputSha256").GetString()!.Length);
        }

        var analyzed = await runtime.ExecuteAsync(
            id,
            "live-analyze",
            JsonSerializer.Serialize(new { sessionId, topFrames = 20 }));
        Assert.True(analyzed.IsSuccess, analyzed.Error?.ToString());
        using (var document = JsonDocument.Parse(analyzed.Value!))
        {
            var root = document.RootElement;
            Assert.Equal(2, root.GetProperty("sampleCount").GetInt32());
            Assert.Equal("jfr", root.GetProperty("profile").GetProperty("backend").GetString());
            Assert.Equal("jfr", root.GetProperty("sampling").GetProperty("source").GetString());
            Assert.Equal(
                "net.minecraft.server.MinecraftServer.tick",
                root.GetProperty("hotspots")[0].GetProperty("frame").GetString());
            Assert.Contains("JFR 实时采样证据", root.GetProperty("note").GetString());
        }

        Assert.True(fixture.Manager.RevokeCapability(record, AdditionCapabilityCatalog.ProfilerSession).IsSuccess);
        var deniedStart = await runtime.ExecuteAsync(id, "live-start", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            backendId = "jfr",
        }));
        Assert.Equal("additions.capability_denied", deniedStart.Error?.Code);
        var deniedAnalyze = await runtime.ExecuteAsync(id, "live-analyze", JsonSerializer.Serialize(new { sessionId }));
        Assert.Equal("additions.capability_denied", deniedAnalyze.Error?.Code);
    }

    private static string ModuleAssemblyPath(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "additions", fileName);
        if (File.Exists(path))
        {
            return path;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ECL.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var matches = Directory.EnumerateFiles(
                Path.Combine(directory!.FullName, "additions"),
                fileName,
                SearchOption.AllDirectories)
            .Where(item => item.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToArray();
        Assert.NotEmpty(matches);
        return matches[0];
    }

    internal sealed class FakeJfrProcessInspector : IJfrProcessInspector
    {
        public bool Running { get; set; }

        public bool IsRunning(int processId) => Running;

        public string? TryGetExecutablePath(int processId) => Running ? @"C:\jdk\bin\java.exe" : null;
    }

    internal sealed class FakeJfrToolLocator : IJfrToolLocator
    {
        public JfrToolPaths? Tools { get; set; } = new(@"C:\jdk\bin\jcmd.exe", @"C:\jdk\bin\jfr.exe");

        public JfrToolPaths? Locate(int? processId) => Tools;
    }

    internal sealed class FakeJfrCommandRunner : IJfrCommandRunner
    {
        public List<(string FileName, IReadOnlyList<string> Arguments)> Calls { get; } = [];

        public string? RecordingPath { get; set; }

        public Func<string, IReadOnlyList<string>, JfrCommandResult> Handler { get; set; } =
            (_, _) => new JfrCommandResult(1, string.Empty, "not configured");

        public Task<JfrCommandResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            int maxOutputChars,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((fileName, arguments.ToArray()));
            return Task.FromResult(Handler(fileName, arguments));
        }
    }

    private sealed class FakePerformanceMonitor : IPerformanceMonitorService
    {
        public PerformanceMonitorSnapshot? Snapshot { get; set; }

        public PerformanceMonitorSnapshot Start(string instanceId, int processId, string gameDirectory) =>
            throw new NotSupportedException();

        public PerformanceMonitorSnapshot? GetSnapshot(string instanceId) =>
            Snapshot is not null && string.Equals(Snapshot.InstanceId, instanceId, StringComparison.Ordinal)
                ? Snapshot
                : null;

        public IReadOnlyList<PerformanceMonitorSnapshot> List() => Snapshot is null ? [] : [Snapshot];

        public void Stop(string instanceId)
        {
        }
    }
}
