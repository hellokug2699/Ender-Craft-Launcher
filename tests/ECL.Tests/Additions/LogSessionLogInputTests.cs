// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core;
using Ecl.Deployment;
using Ecl.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>
/// 日志会话读取能力：宿主网关的来源/归属矩阵、实例与会话绑定、证据读取，
/// 以及诊断引擎通过隔离运行时和 Broker 读取会话日志的端到端链路。
/// </summary>
public sealed class LogSessionLogInputTests
{
    private static readonly AdditionCapabilityDeclaration[] DiagnosticCapabilities =
    [
        new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: true),
        new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.InstanceLogSessionRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.AdditionsDataRead, "1.0.0", Required: false)
        {
            Targets = ["ecl.diagnostic-knowledge-base"],
        },
    ];

    [Fact]
    public async Task GatewayReadsDirectSessionLogStreamsAndEnforcesBindingAndLimits()
    {
        using var fixture = new LogSessionFixture();
        var session = fixture.CreateSession(
            "inst-a",
            SessionLogIsolationModes.Direct,
            gameLog: string.Join('\n', Enumerable.Range(0, 120).Select(index => $"line {index:D3} abcdefghijklmnopqrstuvwxyz")),
            stdout: "stdout line\n");
        var caller = AdditionId.Parse("ecl.diagnostic-engine");

        var read = await fixture.Gateway.ReadAsync(
            caller,
            "inst-a",
            session.SessionId,
            "game_log",
            null,
            64 * 1024);
        Assert.True(read.IsSuccess, read.Error?.ToString());
        Assert.Equal("Direct", read.Value!.Ownership);
        Assert.Equal(SessionLogIsolationModes.Direct, read.Value.LogIsolation);
        Assert.False(read.Value.Truncated);
        Assert.Contains("line 119 abcdefghijklmnopqrstuvwxyz", Encoding.UTF8.GetString(read.Value.Content));
        Assert.Equal($"session/{session.SessionId}/game_log", read.Value.SourceName);

        var stdout = await fixture.Gateway.ReadAsync(caller, "inst-a", session.SessionId, "stdout", null, 1024);
        Assert.True(stdout.IsSuccess, stdout.Error?.ToString());
        Assert.Equal("Direct", stdout.Value!.Ownership);
        Assert.Contains("stdout line", Encoding.UTF8.GetString(stdout.Value.Content));

        var truncated = await fixture.Gateway.ReadAsync(caller, "inst-a", session.SessionId, "game_log", null, 4096);
        Assert.True(truncated.IsSuccess, truncated.Error?.ToString());
        Assert.True(truncated.Value!.Truncated);
        Assert.True(truncated.Value.TotalBytes > truncated.Value.Content.Length);
        Assert.True(truncated.Value.Content.Length <= 4096);

        Assert.Equal(
            "log_sessions.session_instance_mismatch",
            (await fixture.Gateway.ReadAsync(caller, "inst-b", session.SessionId, "game_log", null, 1024)).Error?.Code);
        Assert.Equal(
            "log_sessions.session_not_found",
            (await fixture.Gateway.ReadAsync(caller, "inst-a", "../other", "game_log", null, 1024)).Error?.Code);
        Assert.Equal(
            "log_sessions.source_invalid",
            (await fixture.Gateway.ReadAsync(caller, "inst-a", session.SessionId, "manifest", null, 1024)).Error?.Code);
        Assert.Equal(
            "log_sessions.source_unavailable",
            (await fixture.Gateway.ReadAsync(caller, "inst-a", session.SessionId, "stderr", null, 1024)).Error?.Code);
    }

    [Fact]
    public async Task GatewayDerivesSharedAndUnavailableSourcesHonestly()
    {
        using var fixture = new LogSessionFixture();
        var caller = AdditionId.Parse("ecl.diagnostic-engine");
        var shared = fixture.CreateSession(
            "inst-a",
            SessionLogIsolationModes.Shared,
            stdout: "captured stdout\n");
        var latest = Path.Combine(shared.Manifest.GameDirectory!, "logs", "latest.log");
        Directory.CreateDirectory(Path.GetDirectoryName(latest)!);
        File.WriteAllText(latest, "shared latest line\n");
        File.SetLastWriteTimeUtc(latest, DateTime.UtcNow.AddSeconds(10));

        // 未隔离的共享最新日志只能经显式 shared_game_log 读取，并标注归属不确定；game_log 不被冒充为会话专属。
        Assert.Equal(
            "log_sessions.source_unavailable",
            (await fixture.Gateway.ReadAsync(caller, "inst-a", shared.SessionId, "game_log", null, 1024)).Error?.Code);
        var sharedRead = await fixture.Gateway.ReadAsync(caller, "inst-a", shared.SessionId, "shared_game_log", null, 1024);
        Assert.True(sharedRead.IsSuccess, sharedRead.Error?.ToString());
        Assert.Equal("SharedOrAmbiguous", sharedRead.Value!.Ownership);
        Assert.Contains("shared latest line", Encoding.UTF8.GetString(sharedRead.Value.Content));
        Assert.Contains(sharedRead.Value.Warnings, warning => warning.Contains("latest.log", StringComparison.Ordinal));
        var stdout = await fixture.Gateway.ReadAsync(caller, "inst-a", shared.SessionId, "stdout", null, 1024);
        Assert.True(stdout.IsSuccess, stdout.Error?.ToString());

        // 无文件日志且无 stdio 的控制台会话：明确不可用，不静默读取实例 latest.log。
        var console = fixture.CreateSession("inst-a", SessionLogIsolationModes.Unavailable);
        Assert.Equal(
            "log_sessions.source_unavailable",
            (await fixture.Gateway.ReadAsync(caller, "inst-a", console.SessionId, "game_log", null, 1024)).Error?.Code);
        Assert.Equal(
            "log_sessions.source_unavailable",
            (await fixture.Gateway.ReadAsync(caller, "inst-a", console.SessionId, "stdout", null, 1024)).Error?.Code);
    }

    [Fact]
    public async Task GatewayReadsRegisteredCrashEvidenceFromHeadAndRejectsUnknownArtifacts()
    {
        using var fixture = new LogSessionFixture();
        var caller = AdditionId.Parse("ecl.diagnostic-engine");
        var session = fixture.CreateSession("inst-a", SessionLogIsolationModes.Direct, gameLog: "game\n");
        Directory.CreateDirectory(session.ArtifactsDirectory);
        var crashPath = Path.Combine(session.ArtifactsDirectory, "crash-2026-12-28_10.30.00-client.txt");
        var crashText = "---- Minecraft Crash Report ----\nDescription: Test crash\n" + string.Join('\n', Enumerable.Range(0, 300).Select(i => $"stack-{i:D3}-abcdefghijklmnopqrstuvwxyz"));
        File.WriteAllText(crashPath, crashText);
        fixture.Sessions.RegisterArtifact(session.SessionId, new SessionArtifact
        {
            Id = "crash-1",
            Kind = SessionArtifactKinds.ClientCrashReport,
            CapturedPath = crashPath,
            Size = new FileInfo(crashPath).Length,
            Ownership = ArtifactOwnership.Direct,
        });
        fixture.Sessions.RegisterArtifact(session.SessionId, new SessionArtifact
        {
            Id = "rolled-1",
            Kind = SessionArtifactKinds.RotatedLog,
            CapturedPath = crashPath,
            Ownership = ArtifactOwnership.Direct,
        });

        var read = await fixture.Gateway.ReadAsync(caller, "inst-a", session.SessionId, "evidence", "crash-1", 4096);
        Assert.True(read.IsSuccess, read.Error?.ToString());
        Assert.Equal(SessionArtifactKinds.ClientCrashReport, read.Value!.ArtifactKind);
        Assert.Equal("Direct", read.Value.Ownership);
        Assert.StartsWith("---- Minecraft Crash Report ----", Encoding.UTF8.GetString(read.Value.Content));
        Assert.True(read.Value.Truncated);
        Assert.Contains("crash-2026-12-28_10.30.00-client.txt", read.Value.SourceName);

        Assert.Equal(
            "log_sessions.source_invalid",
            (await fixture.Gateway.ReadAsync(caller, "inst-a", session.SessionId, "evidence", "../crash-1", 128)).Error?.Code);
        Assert.Equal(
            "log_sessions.source_invalid",
            (await fixture.Gateway.ReadAsync(caller, "inst-a", session.SessionId, "evidence", "rolled-1", 128)).Error?.Code);
        Assert.Equal(
            "log_sessions.source_unavailable",
            (await fixture.Gateway.ReadAsync(caller, "inst-a", session.SessionId, "evidence", "missing", 128)).Error?.Code);
    }

    [Fact]
    public async Task DiagnosticEngineReadsSessionLogsAndEvidenceThroughHostGatewayAndEnforcesCapability()
    {
        using var moduleFixture = new ModuleAdditionFixture();
        using var sessionFixture = new LogSessionFixture(moduleFixture.Root);
        var repositoryRoot = FindRepositoryRoot();
        Assert.NotNull(repositoryRoot);
        var knowledgePackage = AdditionsTestData.CreateDataPackage(
            moduleFixture.PackageDirectory,
            "ecl.diagnostic-knowledge-base",
            "1.0.0",
            dataSchemaVersion: 1,
            new Dictionary<string, byte[]>
            {
                ["data/knowledge.json"] = await File.ReadAllBytesAsync(Path.Combine(
                    repositoryRoot!,
                    "additions",
                    "diagnostic-knowledge-base",
                    "data",
                    "knowledge.json")),
            });
        Assert.True((await moduleFixture.Installer.InstallAsync(knowledgePackage.Entry, publisherKeyId: "ecl-additions")).IsSuccess);
        var session = sessionFixture.CreateSession(
            "inst-a",
            SessionLogIsolationModes.Direct,
            gameLog: string.Join('\n',
            [
                "[12:00:00] [Render thread/ERROR]: Encountered an unexpected exception",
                "java.lang.OutOfMemoryError: Java heap space",
                "\tat net.minecraft.client.Minecraft.run(Minecraft.java:1)",
            ]));
        Directory.CreateDirectory(session.ArtifactsDirectory);
        var crashPath = Path.Combine(session.ArtifactsDirectory, "crash-session.txt");
        File.WriteAllText(crashPath, "---- Minecraft Crash Report ----\nDescription: Session crash\n");
        sessionFixture.Sessions.RegisterArtifact(session.SessionId, new SessionArtifact
        {
            Id = "crash-session",
            Kind = SessionArtifactKinds.ClientCrashReport,
            CapturedPath = crashPath,
            Ownership = ArtifactOwnership.Direct,
        });

        var (runtime, record) = await moduleFixture.InstallGrantAndActivateAsync(
            "ecl.diagnostic-engine",
            "0.1.0",
            ModuleAssemblyPath("ECL.DiagnosticEngine.dll"),
            DiagnosticCapabilities,
            new AdditionRuntimeGateways(
                Data: new AdditionDataStore(moduleFixture.StateStore),
                LogSessions: sessionFixture.Gateway));
        await using var _ = runtime;
        var id = AdditionId.Parse("ecl.diagnostic-engine");

        var request = JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            logSessionId = session.SessionId,
            logSourceKind = "game_log",
        });
        var analyzed = await runtime.ExecuteAsync(id, "analyze", request);
        Assert.True(analyzed.IsSuccess, analyzed.Error?.ToString());
        Assert.Contains("\"ruleId\":\"jvm.out-of-memory\"", analyzed.Value);
        Assert.Contains("\"instanceId\":\"inst-a\"", analyzed.Value);
        Assert.DoesNotContain("relativePath", analyzed.Value);

        var evidence = await runtime.ExecuteAsync(id, "analyze", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            logSessionId = session.SessionId,
            logSourceKind = "evidence",
            logEvidenceArtifactId = "crash-session",
        }));
        Assert.True(evidence.IsSuccess, evidence.Error?.ToString());
        Assert.Contains("\"schemaVersion\":2", evidence.Value);
        Assert.Contains("\"instanceId\":\"inst-a\"", evidence.Value);

        // 互斥输入与参数校验：不猜来源、不把会话日志与实例文件混用。
        Assert.Equal(
            "diagnostic_engine.input_conflict",
            (await runtime.ExecuteAsync(id, "analyze", JsonSerializer.Serialize(new
            {
                instanceId = "inst-a",
                logSessionId = session.SessionId,
                logSourceKind = "game_log",
                relativePath = "logs/latest.log",
            }))).Error?.Code);
        Assert.Equal(
            "diagnostic_engine.input_invalid",
            (await runtime.ExecuteAsync(id, "analyze", JsonSerializer.Serialize(new
            {
                instanceId = "inst-a",
                logSessionId = session.SessionId,
                logSourceKind = "evidence",
            }))).Error?.Code);
        Assert.Equal(
            "log_sessions.session_instance_mismatch",
            (await runtime.ExecuteAsync(id, "analyze", JsonSerializer.Serialize(new
            {
                instanceId = "inst-b",
                logSessionId = session.SessionId,
                logSourceKind = "game_log",
            }))).Error?.Code);

        // 撤销能力后后续读取立即被 Broker 拒绝。
        Assert.True(moduleFixture.Manager.RevokeCapability(record, AdditionCapabilityCatalog.InstanceLogSessionRead).IsSuccess);
        var revoked = await runtime.ExecuteAsync(id, "analyze", request);
        Assert.Equal("additions.capability_denied", revoked.Error?.Code);
    }

    private static string? FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ECL.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }

    private static string ModuleAssemblyPath(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "additions", fileName);
        if (File.Exists(path))
        {
            return path;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ECL.sln")))
            {
                var candidates = Directory
                    .EnumerateFiles(Path.Combine(directory.FullName, "additions"), fileName, SearchOption.AllDirectories)
                    .Where(item => item.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .ToArray();
                return candidates.FirstOrDefault() ?? path;
            }

            directory = directory.Parent;
        }

        return path;
    }

    private sealed class LogSessionFixture : IDisposable
    {
        public LogSessionFixture(string? root = null)
        {
            Root = root is null
                ? Path.Combine(Path.GetTempPath(), "ecl-log-session-tests", Guid.NewGuid().ToString("N"))
                : Path.Combine(root, "session-appdata-" + Guid.NewGuid().ToString("N")[..8]);
            Paths = new AppPaths(Root);
            Paths.EnsureCreated();
            Sessions = new GameSessionService(Paths, NullLogger<GameSessionService>.Instance);
            Gateway = new HostManagedLogSessionGateway(Sessions, new SessionLogReader());
        }

        public string Root { get; }

        public AppPaths Paths { get; }

        public GameSessionService Sessions { get; }

        public HostManagedLogSessionGateway Gateway { get; }

        public GameLogSession CreateSession(
            string instanceId,
            string isolation,
            string? gameLog = null,
            string? stdout = null,
            string? stderr = null)
        {
            var gameDirectory = Path.Combine(Root, "instances", instanceId, "minecraft");
            var session = Sessions.Create(new SessionCreateRequest
            {
                InstanceId = instanceId,
                InstanceName = instanceId,
                GameDirectory = gameDirectory,
                LogIsolation = isolation,
            });
            Sessions.SetLogIsolation(session.SessionId, isolation, "fp-test", null);
            if (gameLog is not null)
            {
                File.WriteAllText(Path.Combine(session.DirectoryPath, "game.log"), gameLog);
            }

            if (stdout is not null)
            {
                File.WriteAllText(session.StdoutPath, stdout);
            }

            if (stderr is not null)
            {
                File.WriteAllText(session.StderrPath, stderr);
            }

            return Sessions.Get(session.SessionId)!;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
