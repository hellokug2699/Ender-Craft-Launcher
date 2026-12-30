// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using Ecl.Core;
using Ecl.LogHost;
using Ecl.LogHost.Contracts;
using Ecl.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.Tests.LogHost;

public sealed class LogHostTests : IDisposable
{
    private readonly string _root;
    private readonly AppPaths _paths;
    private readonly GameSessionService _sessions;

    public LogHostTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ecl-loghost-tests", Guid.NewGuid().ToString("N"));
        _paths = new AppPaths(_root);
        _paths.EnsureCreated();
        _sessions = new GameSessionService(_paths, NullLogger<GameSessionService>.Instance);
    }

    [Fact]
    public async Task ProtocolRoundTripsMessages()
    {
        using var stream = new MemoryStream();
        var message = new LogHostMessage
        {
            Type = LogHostMessageTypes.StartProcess,
            RequestId = "req-1",
            SessionId = "session-1",
            Executable = "java",
            WorkingDirectory = "/tmp",
            Arguments = ["-version"],
        };

        await LogHostProtocol.WriteAsync(stream, message);
        stream.Position = 0;
        var received = await LogHostProtocol.ReadAsync(stream);

        Assert.NotNull(received);
        Assert.Equal(message.Type, received.Type);
        Assert.Equal("req-1", received.RequestId);
        Assert.Equal("session-1", received.SessionId);
        Assert.Equal(["-version"], received.Arguments!);
    }

    [Fact]
    public async Task ProtocolRejectsOversizedFrame()
    {
        using var stream = new MemoryStream();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, LogHostProtocol.MaxFrameBytes + 1);
        stream.Write(header);
        stream.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() => LogHostProtocol.ReadAsync(stream));
    }

    [Fact]
    public async Task ServerStartsProcessAndCapturesSessionOutput()
    {
        var pipeName = "ecl-test-" + Guid.NewGuid().ToString("N")[..10];
        var artifacts = new SessionArtifactCollector(_sessions, NullLogger<SessionArtifactCollector>.Instance);
        var server = new LogHostServer(_sessions, artifacts, NullLogger<LogHostServer>.Instance, pipeName);
        using var cancellation = new CancellationTokenSource();
        var serverTask = server.RunAsync(cancellation.Token);

        var session = _sessions.Create(new SessionCreateRequest
        {
            InstanceId = "demo-abc123",
            InstanceName = "Demo",
            GameDirectory = Path.Combine(_root, "games"),
            LogIsolation = "direct",
        });
        Directory.CreateDirectory(Path.Combine(_root, "games"));

        var (executable, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", (IReadOnlyList<string>)["/c", "echo hello-out & echo hello-err 1>&2"])
            : ("/bin/sh", (IReadOnlyList<string>)["-c", "echo hello-out; echo hello-err >&2"]);

        await using var client = new NamedPipeLogHostClient(pipeName);
        await client.ConnectAsync();
        var started = await client.StartProcessAsync(new LogHostStartRequest(
            session.SessionId,
            "demo-abc123",
            executable,
            Path.Combine(_root, "games"),
            arguments));

        Assert.True(started.Success, started.Error);
        Assert.NotNull(started.ProcessId);

        var completed = await WaitForStateAsync(session.SessionId, GameSessionState.CaptureCompleted, TimeSpan.FromSeconds(15));

        Assert.True(completed, $"会话未完成，当前状态：{_sessions.Get(session.SessionId)?.Manifest.State}");
        var stdout = await File.ReadAllTextAsync(session.StdoutPath);
        Assert.Contains("hello-out", stdout);
        var stderr = await File.ReadAllTextAsync(session.StderrPath);
        Assert.Contains("hello-err", stderr);
        Assert.NotNull(_sessions.Get(session.SessionId)!.Manifest.ExitCode);

        cancellation.Cancel();
        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
    }

    [Fact]
    public async Task CaptureContinuesAfterUiClientDisconnects()
    {
        var pipeName = "ecl-test-" + Guid.NewGuid().ToString("N")[..10];
        var artifacts = new SessionArtifactCollector(_sessions, NullLogger<SessionArtifactCollector>.Instance);
        var server = new LogHostServer(_sessions, artifacts, NullLogger<LogHostServer>.Instance, pipeName);
        using var cancellation = new CancellationTokenSource();
        var serverTask = server.RunAsync(cancellation.Token);

        var session = _sessions.Create(new SessionCreateRequest
        {
            InstanceId = "demo-abc123",
            InstanceName = "Demo",
            GameDirectory = Path.Combine(_root, "games"),
            LogIsolation = "direct",
        });
        Directory.CreateDirectory(Path.Combine(_root, "games"));

        var (executable, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", (IReadOnlyList<string>)["/c", "ping -n 6 127.0.0.1 >nul & echo finished"])
            : ("/bin/sh", (IReadOnlyList<string>)["-c", "sleep 3; echo finished"]);

        var client = new NamedPipeLogHostClient(pipeName);
        await client.ConnectAsync();
        var started = await client.StartProcessAsync(new LogHostStartRequest(
            session.SessionId,
            "demo-abc123",
            executable,
            Path.Combine(_root, "games"),
            arguments));
        Assert.True(started.Success, started.Error);

        // 模拟 UI 退出：只断开控制连接，不通知 LogHost 结束会话。
        await client.DisposeAsync();
        await Task.Delay(150);
        Assert.Equal(GameSessionState.Running, _sessions.Get(session.SessionId)!.Manifest.State);

        var completed = await WaitForStateAsync(session.SessionId, GameSessionState.CaptureCompleted, TimeSpan.FromSeconds(20));
        Assert.True(completed, $"会话未完成，当前状态：{_sessions.Get(session.SessionId)?.Manifest.State}");
        Assert.Contains("finished", await File.ReadAllTextAsync(session.StdoutPath));

        cancellation.Cancel();
        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
    }

    [Fact]
    public async Task ShutdownFlushesAndMarksActiveSessionInterrupted()
    {
        var pipeName = "ecl-test-" + Guid.NewGuid().ToString("N")[..10];
        var artifacts = new SessionArtifactCollector(_sessions, NullLogger<SessionArtifactCollector>.Instance);
        var server = new LogHostServer(_sessions, artifacts, NullLogger<LogHostServer>.Instance, pipeName);
        using var cancellation = new CancellationTokenSource();
        var serverTask = server.RunAsync(cancellation.Token);

        var session = _sessions.Create(new SessionCreateRequest
        {
            InstanceId = "demo-abc123",
            InstanceName = "Demo",
            GameDirectory = Path.Combine(_root, "games"),
            LogIsolation = "direct",
        });
        Directory.CreateDirectory(Path.Combine(_root, "games"));

        var (executable, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", (IReadOnlyList<string>)["/c", "ping -n 8 127.0.0.1 >nul"])
            : ("/bin/sh", (IReadOnlyList<string>)["-c", "sleep 6"]);

        await using var client = new NamedPipeLogHostClient(pipeName);
        await client.ConnectAsync();
        var started = await client.StartProcessAsync(new LogHostStartRequest(
            session.SessionId,
            "demo-abc123",
            executable,
            Path.Combine(_root, "games"),
            arguments));
        Assert.True(started.Success, started.Error);

        await Task.Delay(600);
        await server.StopAsync();

        var manifest = _sessions.Get(session.SessionId)!.Manifest;
        Assert.Equal(GameSessionState.Interrupted, manifest.State);
        Assert.Contains("loghost.shutdown", manifest.CaptureFault);

        if (started.ProcessId is { } pid)
        {
            try { System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true); }
            catch (ArgumentException) { }
        }

        cancellation.Cancel();
        try { await serverTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task FlushForcesCapturedOutputToDiskBeforeExit()
    {
        var pipeName = "ecl-test-" + Guid.NewGuid().ToString("N")[..10];
        var artifacts = new SessionArtifactCollector(_sessions, NullLogger<SessionArtifactCollector>.Instance);
        var server = new LogHostServer(_sessions, artifacts, NullLogger<LogHostServer>.Instance, pipeName);
        using var cancellation = new CancellationTokenSource();
        var serverTask = server.RunAsync(cancellation.Token);

        var session = _sessions.Create(new SessionCreateRequest
        {
            InstanceId = "demo-abc123",
            InstanceName = "Demo",
            GameDirectory = Path.Combine(_root, "games"),
            LogIsolation = "direct",
        });
        Directory.CreateDirectory(Path.Combine(_root, "games"));

        var (executable, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", (IReadOnlyList<string>)["/c", "echo flush-me & ping -n 12 127.0.0.1 >nul"])
            : ("/bin/sh", (IReadOnlyList<string>)["-c", "echo flush-me; sleep 10"]);

        await using var client = new NamedPipeLogHostClient(pipeName);
        await client.ConnectAsync();
        var started = await client.StartProcessAsync(new LogHostStartRequest(
            session.SessionId,
            "demo-abc123",
            executable,
            Path.Combine(_root, "games"),
            arguments));
        Assert.True(started.Success, started.Error);

        // 高负载 CI 节点下 cmd.exe 冷启动可能超过固定等待时间；循环触发 Flush 直到输出落盘，
        // 同时确认子进程仍处于 Running（证明确在进程退出前落盘）。
        var content = string.Empty;
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await client.FlushAsync(session.SessionId);
            if (File.Exists(session.StdoutPath))
            {
                using var stream = new FileStream(session.StdoutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                content = await reader.ReadToEndAsync();
                if (content.Contains("flush-me", StringComparison.Ordinal))
                {
                    break;
                }
            }

            await Task.Delay(150);
        }

        Assert.True(File.Exists(session.StdoutPath));
        Assert.Contains("flush-me", content);
        Assert.Equal(GameSessionState.Running, _sessions.Get(session.SessionId)!.Manifest.State);

        if (started.ProcessId is { } pid)
        {
            try { System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true); }
            catch (ArgumentException) { }
        }

        cancellation.Cancel();
        try { await serverTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task TwoControlClientsObserveTheSameSession()
    {
        var pipeName = "ecl-test-" + Guid.NewGuid().ToString("N")[..10];
        var artifacts = new SessionArtifactCollector(_sessions, NullLogger<SessionArtifactCollector>.Instance);
        var server = new LogHostServer(_sessions, artifacts, NullLogger<LogHostServer>.Instance, pipeName);
        using var cancellation = new CancellationTokenSource();
        var serverTask = server.RunAsync(cancellation.Token);

        var session = _sessions.Create(new SessionCreateRequest
        {
            InstanceId = "demo-abc123",
            InstanceName = "Demo",
            GameDirectory = Path.Combine(_root, "games"),
            LogIsolation = "direct",
        });
        Directory.CreateDirectory(Path.Combine(_root, "games"));

        var (executable, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", (IReadOnlyList<string>)["/c", "ping -n 5 127.0.0.1 >nul"])
            : ("/bin/sh", (IReadOnlyList<string>)["-c", "sleep 4"]);

        await using var first = new NamedPipeLogHostClient(pipeName);
        await first.ConnectAsync();
        var started = await first.StartProcessAsync(new LogHostStartRequest(
            session.SessionId, "demo-abc123", executable, Path.Combine(_root, "games"), arguments));
        Assert.True(started.Success, started.Error);

        await using var second = new NamedPipeLogHostClient(pipeName);
        await second.ConnectAsync();
        var fromFirst = await first.GetStateAsync(session.SessionId);
        var fromSecond = await second.GetStateAsync(session.SessionId);

        Assert.NotNull(fromFirst);
        Assert.NotNull(fromSecond);
        Assert.Equal(started.ProcessId, fromFirst!.ProcessId);
        Assert.Equal(fromFirst.ProcessId, fromSecond!.ProcessId);
        Assert.Equal("Running", fromFirst.State);

        if (started.ProcessId is { } pid)
        {
            try { System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true); }
            catch (ArgumentException) { }
        }

        cancellation.Cancel();
        try { await serverTask; } catch (OperationCanceledException) { }
    }

    private async Task<bool> WaitForStateAsync(string sessionId, GameSessionState state, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (_sessions.Get(sessionId)?.Manifest.State == state)
            {
                return true;
            }

            await Task.Delay(100);
        }

        return false;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响测试结论。
        }
    }
}
