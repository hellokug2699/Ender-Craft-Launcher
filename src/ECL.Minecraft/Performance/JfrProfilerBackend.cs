// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Core;
using Ecl.Core.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.Minecraft.Performance;

/// <summary>定位到的 JDK 诊断工具（jcmd / jfr）。</summary>
public sealed record JfrToolPaths(string JcmdPath, string JfrPath);

/// <summary>探测目标 JVM 使用的 JDK 目录中的 jcmd/jfr；找不到时返回 null。</summary>
public interface IJfrToolLocator
{
    JfrToolPaths? Locate(int? processId);
}

/// <summary>进程探测抽象：用于确认目标实例进程存活与定位其 Java 可执行文件目录。</summary>
public interface IJfrProcessInspector
{
    bool IsRunning(int processId);

    string? TryGetExecutablePath(int processId);
}

public sealed record JfrCommandResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Success => ExitCode == 0;

    public string Detail
    {
        get
        {
            var text = string.IsNullOrWhiteSpace(StandardError) ? StandardOutput : StandardError;
            text = text.Trim();
            return text.Length <= 500 ? text : text[..500] + "…";
        }
    }
}

/// <summary>执行 JDK 诊断命令行工具的受限运行器（测试可替换）。</summary>
public interface IJfrCommandRunner
{
    Task<JfrCommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        int maxOutputChars,
        CancellationToken cancellationToken = default);
}

public sealed class JfrProcessInspector : IJfrProcessInspector
{
    public bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException or Win32Exception)
        {
            return false;
        }
    }

    public string? TryGetExecutablePath(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return null;
            }

            var modulePath = process.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(modulePath) && File.Exists(modulePath))
            {
                return modulePath;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException or Win32Exception or UnauthorizedAccessException)
        {
        }

        // Linux 下 /proc/<pid>/exe 指向目标 JVM 可执行文件。
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var link = new FileInfo($"/proc/{processId}/exe").ResolveLinkTarget(returnFinalTarget: true);
                if (link is not null && File.Exists(link.FullName))
                {
                    return link.FullName;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
            }
        }

        return null;
    }
}

/// <summary>
/// 优先从目标进程同目录查找 jcmd/jfr（目标 Minecraft 所用 JDK），再回退到 JAVA_HOME 与 PATH。
/// 不依赖用户安装 Spark；但要求目标 Java 运行时是包含 jcmd/jfr 的完整 JDK（通常 Java 11+）。
/// </summary>
public sealed class JfrToolLocator(IJfrProcessInspector processInspector) : IJfrToolLocator
{
    public JfrToolPaths? Locate(int? processId)
    {
        var directories = new List<string>();
        if (processId is { } pid)
        {
            var executable = processInspector.TryGetExecutablePath(pid);
            if (!string.IsNullOrWhiteSpace(executable))
            {
                var directory = Path.GetDirectoryName(executable);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    directories.Add(directory);
                }
            }
        }

        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            directories.Add(Path.Combine(javaHome, "bin"));
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            directories.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        }

        foreach (var directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var jcmd = FindTool(directory, "jcmd");
            var jfr = FindTool(directory, "jfr");
            if (jcmd is not null && jfr is not null)
            {
                return new JfrToolPaths(jcmd, jfr);
            }
        }

        return null;
    }

    private static string? FindTool(string directory, string name)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var exe = Path.Combine(directory, name + ".exe");
                if (File.Exists(exe))
                {
                    return exe;
                }

                var cmd = Path.Combine(directory, name + ".cmd");
                return File.Exists(cmd) ? cmd : null;
            }

            var path = Path.Combine(directory, name);
            return File.Exists(path) ? path : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>受限子进程执行器：不经过 shell、限制输出与时长，超时/取消时终止进程树。</summary>
public sealed class SystemJfrCommandRunner : IJfrCommandRunner
{
    public async Task<JfrCommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        int maxOutputChars,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new JfrCommandResult(-1, string.Empty, "无法启动 JDK 诊断工具。");
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return new JfrCommandResult(-1, string.Empty, exception.Message);
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, maxOutputChars, timeoutSource.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, maxOutputChars, timeoutSource.Token);

        var timedOut = false;
        var cancelled = false;
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = cancellationToken.IsCancellationRequested;
            timedOut = !cancelled;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
            {
            }
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (cancelled)
        {
            return new JfrCommandResult(-4, stdout.Text, "命令已取消。");
        }

        if (timedOut)
        {
            return new JfrCommandResult(-2, stdout.Text, $"命令执行超时（{timeout.TotalSeconds:0} 秒）：{Path.GetFileName(fileName)}");
        }

        if (stdout.Exceeded || stderr.Exceeded)
        {
            return new JfrCommandResult(-3, stdout.Text, "命令输出超出允许上限。");
        }

        return new JfrCommandResult(process.ExitCode, stdout.Text, stderr.Text);
    }

    private static async Task<(string Text, bool Exceeded)> ReadBoundedAsync(
        StreamReader reader,
        int maxChars,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder(Math.Min(maxChars, 16 * 1024));
        var buffer = new char[8192];
        var exceeded = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (builder.Length + read > maxChars)
                {
                    exceeded = true;
                    continue;
                }

                builder.Append(buffer, 0, read);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }

        return (builder.ToString(), exceeded);
    }
}

/// <summary>
/// 真实 JVM 实时采样 backend：使用目标实例所用 JDK 的 <c>jcmd</c> 启动 JFR 记录，
/// 停止后通过 <c>jfr print --json</c> 读取 CPU 采样事件（ExecutionSample / NativeMethodSample），
/// 归一化为 ECL Profile Evidence schema 1 供隔离的 Performance Profiler Addition 分析。
/// 不需要用户安装 Spark、不修改实例文件、不常驻、不上传；工具缺失或采样失败时明确失败。
/// </summary>
public sealed class JfrProfilerBackend : IProfilerSessionController
{
    public const string BackendId = "jfr";
    public const int DefaultDurationSeconds = 60;
    public const int MinDurationSeconds = 15;
    public const int MaxDurationSeconds = 300;
    public const int MaxEvidenceBytes = 16 * 1024 * 1024;
    public const int MaxRetainedSamples = 5_000;
    public const int MaxStackFrames = 64;

    private readonly IAppPaths _paths;
    private readonly IJfrToolLocator _toolLocator;
    private readonly IJfrProcessInspector _processInspector;
    private readonly IJfrCommandRunner _commandRunner;
    private readonly ILogger<JfrProfilerBackend> _logger;
    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);

    public JfrProfilerBackend(
        IAppPaths paths,
        IJfrToolLocator toolLocator,
        IJfrProcessInspector processInspector,
        IJfrCommandRunner commandRunner,
        ILogger<JfrProfilerBackend>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(toolLocator);
        ArgumentNullException.ThrowIfNull(processInspector);
        ArgumentNullException.ThrowIfNull(commandRunner);
        _paths = paths;
        _toolLocator = toolLocator;
        _processInspector = processInspector;
        _commandRunner = commandRunner;
        _logger = logger ?? NullLogger<JfrProfilerBackend>.Instance;
    }

    public string Id => BackendId;

    public string DisplayName => "JVM Flight Recorder (JFR)";

    public bool IsAvailable => true;

    public ProfilerBackendDescriptor Describe() => new(
        BackendId,
        DisplayName,
        Available: true,
        LiveCapture: true,
        Note: "使用目标实例所用 JDK 的 jcmd/jfr 做实时 CPU 采样；需要 Java 11+ 且包含 jcmd 与 jfr 的完整 JDK；无需安装 Spark。");

    public async Task<Result<ProfilerSession>> StartAsync(
        string instanceId,
        ProfilerStartOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result<ProfilerSession>.Fail("profiler.instance_invalid", "实例 ID 无效。");
        }

        if (options.ProcessId is not { } processId || processId <= 0)
        {
            return Result<ProfilerSession>.Fail(
                "profiler.process_unavailable",
                "实时 JFR 采样需要运行中的实例进程；请先启动游戏实例，再开始实时分析。");
        }

        if (!_processInspector.IsRunning(processId))
        {
            return Result<ProfilerSession>.Fail(
                "profiler.process_not_running",
                "目标实例进程未运行，无法开始实时 JFR 采样。");
        }

        var tools = _toolLocator.Locate(processId);
        if (tools is null)
        {
            return Result<ProfilerSession>.Fail(
                "profiler.jfr_tools_unavailable",
                "未找到目标实例所用 JDK 的 jcmd/jfr 工具；请确认该实例使用完整的 Java 11+ JDK 启动。");
        }

        var duration = Math.Clamp(
            options.DurationSeconds <= 0 ? DefaultDurationSeconds : options.DurationSeconds,
            MinDurationSeconds,
            MaxDurationSeconds);
        var startedAt = DateTimeOffset.UtcNow;
        var sessionId = $"{startedAt:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..32];
        var recordingName = $"ecl{Guid.NewGuid():N}"[..16];
        var sessionsRoot = Path.Combine(_paths.Root, "profiler", "sessions");
        var sessionDirectory = Path.Combine(sessionsRoot, sessionId);
        JfrSessionRetention.Prune(
            sessionsRoot,
            [.. _sessions.Values.Select(session => session.Directory), sessionDirectory],
            keep: JfrSessionRetention.DefaultKeep);
        var recordingPath = Path.Combine(sessionDirectory, "recording.jfr");
        var evidencePath = Path.Combine(sessionDirectory, "evidence.json");
        try
        {
            Directory.CreateDirectory(sessionDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<ProfilerSession>.Fail("profiler.output_unavailable", $"无法创建本地会话目录：{exception.Message}");
        }

        var arguments = new List<string>
        {
            processId.ToString(CultureInfo.InvariantCulture),
            "JFR.start",
            $"name={recordingName}",
            "settings=profile",
            $"duration={duration.ToString(CultureInfo.InvariantCulture)}s",
            "disk=true",
            $"filename={QuoteIfNeeded(recordingPath)}",
        };
        var started = await _commandRunner
            .RunAsync(tools.JcmdPath, arguments, TimeSpan.FromSeconds(20), 64 * 1024, cancellationToken)
            .ConfigureAwait(false);
        if (!started.Success)
        {
            TryDeleteDirectory(sessionDirectory);
            return Result<ProfilerSession>.Fail(
                "profiler.jfr_start_failed",
                $"JFR 启动失败：{started.Detail}");
        }

        var state = new SessionState(
            sessionId,
            instanceId,
            processId,
            tools,
            recordingName,
            sessionDirectory,
            recordingPath,
            evidencePath,
            duration,
            startedAt);
        _sessions[sessionId] = state;
        _logger.LogInformation(
            "已启动 JFR 实时分析会话 {SessionId}（实例 {InstanceId}，进程 {ProcessId}，时长 {Duration}s）。",
            sessionId,
            instanceId,
            processId,
            duration);
        return Result<ProfilerSession>.Ok(new ProfilerSession(
            sessionId,
            BackendId,
            instanceId,
            startedAt,
            OutputPath: null));
    }

    public async Task<Result> StopAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var state))
        {
            return Result.Fail("profiler.session_not_found", "未找到性能分析会话。");
        }

        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (state.State == "completed")
            {
                return Result.Ok();
            }

            if (state.State == "failed")
            {
                return Result.Fail(state.ErrorCode ?? "profiler.jfr_live_failed", state.ErrorMessage ?? "实时采样失败。");
            }

            var alive = _processInspector.IsRunning(state.ProcessId);
            var stopDetail = string.Empty;
            if (alive)
            {
                var stop = await _commandRunner
                    .RunAsync(
                        state.Tools.JcmdPath,
                        [
                            state.ProcessId.ToString(CultureInfo.InvariantCulture),
                            "JFR.stop",
                            $"name={state.RecordingName}",
                        ],
                        TimeSpan.FromSeconds(30),
                        64 * 1024,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!stop.Success)
                {
                    stopDetail = stop.Detail;
                }
            }

            if (!await WaitForRecordingAsync(state.RecordingPath, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false) &&
                alive)
            {
                // 某些 JDK 版本/状态下 JFR.stop 不写文件，退回到显式 dump。
                var dump = await _commandRunner
                    .RunAsync(
                        state.Tools.JcmdPath,
                        [
                            state.ProcessId.ToString(CultureInfo.InvariantCulture),
                            "JFR.dump",
                            $"name={state.RecordingName}",
                            $"filename={QuoteIfNeeded(state.RecordingPath)}",
                        ],
                        TimeSpan.FromSeconds(30),
                        64 * 1024,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!dump.Success && string.IsNullOrWhiteSpace(stopDetail))
                {
                    stopDetail = dump.Detail;
                }

                await WaitForRecordingAsync(state.RecordingPath, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }

            if (!File.Exists(state.RecordingPath) || new FileInfo(state.RecordingPath).Length == 0)
            {
                var message = alive
                    ? $"JFR 停止后未找到录制文件：{stopDetail}"
                    : "实例进程已退出且未找到 JFR 录制文件，无法生成实时样本。";
                return FailState(state, "profiler.recording_missing", message.Trim());
            }

            var print = await _commandRunner
                .RunAsync(
                    state.Tools.JfrPath,
                    [
                        "print",
                        "--json",
                        "--events",
                        "jdk.ExecutionSample,jdk.NativeMethodSample",
                        "--stack-depth",
                        MaxStackFrames.ToString(CultureInfo.InvariantCulture),
                        state.RecordingPath,
                    ],
                    TimeSpan.FromSeconds(60),
                    64 * 1024 * 1024,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!print.Success)
            {
                return FailState(state, "profiler.jfr_parse_failed", $"无法读取 JFR 录制：{print.Detail}");
            }

            var parsed = JfrEvidenceBuilder.Parse(print.StandardOutput, state.InstanceId, MaxRetainedSamples, MaxStackFrames);
            if (!parsed.IsSuccess)
            {
                return FailState(state, parsed.Error!.Code, parsed.Error.Message);
            }

            var built = BuildBoundedEvidence(parsed.Value!, DateTimeOffset.UtcNow);
            if (!built.IsSuccess)
            {
                return FailState(state, built.Error!.Code, built.Error.Message);
            }

            var bytes = built.Value!;
            try
            {
                var temporary = $"{state.EvidencePath}.{Guid.NewGuid():N}.tmp";
                await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, state.EvidencePath, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return FailState(state, "profiler.output_write_failed", $"写入归一化证据失败：{exception.Message}");
            }

            state.OutputBytes = bytes.Length;
            state.OutputSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            state.CompletedAt = DateTimeOffset.UtcNow;
            state.State = "completed";
            state.ErrorCode = null;
            state.ErrorMessage = null;
            _logger.LogInformation(
                "JFR 实时分析会话 {SessionId} 已完成：样本 {Samples}（原始事件 {Total}），输出 {Bytes} 字节。",
                state.SessionId,
                parsed.Value!.Sampling.RetainedSamples,
                parsed.Value.Sampling.TotalEvents,
                bytes.Length);
            return Result.Ok();
        }
        catch (OperationCanceledException)
        {
            return FailState(state, "profiler.cancelled", "实时分析停止被取消。", throwOnCancel: false);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return FailState(state, "profiler.jfr_live_failed", $"实时分析失败：{exception.Message}");
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public Task<ProfilerSessionSnapshot?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var state))
        {
            return Task.FromResult<ProfilerSessionSnapshot?>(null);
        }

        return Task.FromResult<ProfilerSessionSnapshot?>(new ProfilerSessionSnapshot(
            state.SessionId,
            BackendId,
            state.InstanceId,
            state.State,
            state.StartedAt,
            state.CompletedAt,
            state.OutputBytes,
            state.OutputSha256,
            state.ErrorCode,
            state.ErrorMessage,
            "JFR 实时采样由宿主 JDK 工具执行；仅保存原始录制与归一化证据在本机，不上传。",
            state.DurationSeconds));
    }

    public async Task<Result<byte[]>> ReadOutputAsync(
        string sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var state))
        {
            return Result<byte[]>.Fail("profiler.session_not_found", "未找到性能分析会话。");
        }

        if (!string.Equals(state.State, "completed", StringComparison.Ordinal) ||
            state.OutputBytes is not { } total ||
            !File.Exists(state.EvidencePath))
        {
            return Result<byte[]>.Fail("profiler.output_unavailable", "会话尚未完成或没有可读取的归一化证据。");
        }

        if (offset < 0 || offset >= total || length < 1 || length > ProfilerSessionCoordinator.MaxOutputChunkBytes)
        {
            return Result<byte[]>.Fail("profiler.read_invalid", "输出分块参数超出会话输出范围。");
        }

        try
        {
            var count = (int)Math.Min(length, total - offset);
            var buffer = new byte[count];
            await using var stream = new FileStream(
                state.EvidencePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                useAsync: true);
            stream.Seek(offset, SeekOrigin.Begin);
            var read = 0;
            while (read < count)
            {
                var next = await stream.ReadAsync(buffer.AsMemory(read, count - read), cancellationToken).ConfigureAwait(false);
                if (next == 0)
                {
                    return Result<byte[]>.Fail("profiler.output_changed", "会话输出在读取期间发生变化。");
                }

                read += next;
            }

            return Result<byte[]>.Ok(buffer);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<byte[]>.Fail("profiler.output_unavailable", $"读取会话输出失败：{exception.Message}");
        }
    }

    private static Result<byte[]> BuildBoundedEvidence(JfrEvidence evidence, DateTimeOffset capturedAtUtc)
    {
        var limit = evidence.Samples.Count;
        while (limit >= 1)
        {
            var selected = evidence.Samples.Count <= limit
                ? evidence.Samples
                : Downsample(evidence.Samples, limit);
            var truncated = selected.Count < evidence.Sampling.TotalEvents;
            var document = new
            {
                schemaVersion = 1,
                backend = BackendId,
                profileVersion = "jfr-1",
                capturedAtUtc = capturedAtUtc.ToString("O"),
                instanceId = evidence.InstanceId,
                sampling = new
                {
                    source = "jfr",
                    totalEvents = evidence.Sampling.TotalEvents,
                    retainedSamples = selected.Count,
                    truncated,
                    samplingNote = "JFR CPU 采样（ExecutionSample / NativeMethodSample）；无 MSPT、Tick 或模组级归因。",
                },
                samples = selected.Select(sample => new
                {
                    timestamp = sample.Timestamp,
                    thread = sample.Thread,
                    stack = sample.Stack,
                }),
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, EclJson.Default);
            if (bytes.Length <= MaxEvidenceBytes)
            {
                return Result<byte[]>.Ok(bytes);
            }

            limit /= 2;
        }

        return Result<byte[]>.Fail(
            "profiler.evidence_too_large",
            $"JFR 归一化证据超过宿主上限（{MaxEvidenceBytes} 字节）；请缩短采样时长后重试。");
    }

    private static IReadOnlyList<JfrSample> Downsample(IReadOnlyList<JfrSample> samples, int limit)
    {
        var result = new List<JfrSample>(limit);
        for (var i = 0; i < limit; i++)
        {
            var index = (int)((long)i * samples.Count / limit);
            result.Add(samples[index]);
        }

        return result;
    }

    private static async Task<bool> WaitForRecordingAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                return true;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return File.Exists(path) && new FileInfo(path).Length > 0;
    }

    private static Result FailState(SessionState state, string code, string message, bool throwOnCancel = false)
    {
        state.State = "failed";
        state.CompletedAt = DateTimeOffset.UtcNow;
        state.ErrorCode = code;
        state.ErrorMessage = message;
        if (throwOnCancel)
        {
            throw new OperationCanceledException();
        }

        return Result.Fail(code, message);
    }

    private static string QuoteIfNeeded(string path) =>
        path.Any(char.IsWhiteSpace) ? $"\"{path}\"" : path;

    private static void TryDeleteDirectory(string directory)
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
        }
    }

    private sealed class SessionState(
        string sessionId,
        string instanceId,
        int processId,
        JfrToolPaths tools,
        string recordingName,
        string directory,
        string recordingPath,
        string evidencePath,
        int durationSeconds,
        DateTimeOffset startedAt)
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public string SessionId { get; } = sessionId;

        public string InstanceId { get; } = instanceId;

        public int ProcessId { get; } = processId;

        public JfrToolPaths Tools { get; } = tools;

        public string RecordingName { get; } = recordingName;

        public string Directory { get; } = directory;

        public string RecordingPath { get; } = recordingPath;

        public string EvidencePath { get; } = evidencePath;

        public int DurationSeconds { get; } = durationSeconds;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public string State { get; set; } = "running";

        public DateTimeOffset? CompletedAt { get; set; }

        public long? OutputBytes { get; set; }

        public string? OutputSha256 { get; set; }

        public string? ErrorCode { get; set; }

        public string? ErrorMessage { get; set; }
    }
}

public sealed record JfrSamplingSummary(int TotalEvents, int RetainedSamples, bool Truncated);

public sealed record JfrEvidence(
    string InstanceId,
    IReadOnlyList<JfrSample> Samples,
    JfrSamplingSummary Sampling);

public sealed record JfrSample(string? Timestamp, string Thread, IReadOnlyList<string> Stack);

/// <summary>
/// <c>jfr print --json</c> 输出结构补齐（JDK 17 起顶层为 <c>{"recording":{"events":[...]}}</c>，
/// 旧版/测试夹具也可能直接输出顶层 <c>events</c>）：两种结构都按事件数组处理。
/// </summary>
internal static class JfrJsonOutput
{
    public static bool TryGetEvents(JsonElement root, out JsonElement events)
    {
        events = default;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (root.TryGetProperty("events", out var direct) && direct.ValueKind == JsonValueKind.Array)
        {
            events = direct;
            return true;
        }

        if (root.TryGetProperty("recording", out var recording) &&
            recording.ValueKind == JsonValueKind.Object &&
            recording.TryGetProperty("events", out var nested) &&
            nested.ValueKind == JsonValueKind.Array)
        {
            events = nested;
            return true;
        }

        return false;
    }

    public static bool HasRecording(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("recording", out var recording) &&
        recording.ValueKind == JsonValueKind.Object;
}

/// <summary>解析 <c>jfr print --json</c> 的 CPU 采样事件并归一化为 ECL 证据样本。</summary>
public static class JfrEvidenceBuilder
{
    public static Result<JfrEvidence> Parse(
        string json,
        string instanceId,
        int maxSamples,
        int maxStackFrames)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Result<JfrEvidence>.Fail("profiler.jfr_parse_failed", "JFR 解析输出为空。");
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (!JfrJsonOutput.TryGetEvents(document.RootElement, out var events))
            {
                return JfrJsonOutput.HasRecording(document.RootElement)
                    ? Result<JfrEvidence>.Fail(
                        "profiler.jfr_no_samples",
                        "JFR 录制未产生 CPU 采样事件；请确认实例正在运行并且 JDK 支持 JFR（Java 11+）。")
                    : Result<JfrEvidence>.Fail(
                        "profiler.jfr_parse_failed",
                        "JFR 解析输出不包含 events 数组（顶层或 recording.events）。");
            }

            var samples = new List<JfrSample>();
            var totalEvents = 0;
            foreach (var item in events.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("type", out var typeElement) ||
                    typeElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var type = typeElement.GetString();
                if (!string.Equals(type, "jdk.ExecutionSample", StringComparison.Ordinal) &&
                    !string.Equals(type, "jdk.NativeMethodSample", StringComparison.Ordinal))
                {
                    continue;
                }

                totalEvents++;
                if (!item.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!values.TryGetProperty("stackTrace", out var stackTrace) ||
                    stackTrace.ValueKind != JsonValueKind.Object ||
                    !stackTrace.TryGetProperty("frames", out var frames) ||
                    frames.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var stack = new List<string>(Math.Min(maxStackFrames, 32));
                foreach (var frame in frames.EnumerateArray())
                {
                    if (stack.Count >= maxStackFrames)
                    {
                        break;
                    }

                    var name = FormatFrame(frame);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        stack.Add(name.Length <= 300 ? name : name[..300]);
                    }
                }

                if (stack.Count == 0)
                {
                    continue;
                }

                var thread = ReadThreadName(values);
                var timestamp = values.TryGetProperty("startTime", out var startTime) && startTime.ValueKind == JsonValueKind.String
                    ? startTime.GetString()
                    : null;
                samples.Add(new JfrSample(timestamp, thread, stack));
            }

            if (samples.Count == 0)
            {
                return Result<JfrEvidence>.Fail(
                    "profiler.jfr_no_samples",
                    "JFR 录制未产生 CPU 采样事件；请确认实例正在运行并且 JDK 支持 JFR（Java 11+）。");
            }

            var retained = samples.Count > maxSamples ? Downsample(samples, maxSamples) : samples;
            return Result<JfrEvidence>.Ok(new JfrEvidence(
                instanceId,
                retained,
                new JfrSamplingSummary(totalEvents, retained.Count, retained.Count < samples.Count)));
        }
        catch (JsonException exception)
        {
            return Result<JfrEvidence>.Fail("profiler.jfr_parse_failed", $"JFR JSON 输出无法解析：{exception.Message}");
        }
    }

    private static string ReadThreadName(JsonElement values)
    {
        if (values.TryGetProperty("sampledThread", out var thread) && thread.ValueKind == JsonValueKind.Object)
        {
            if (thread.TryGetProperty("javaName", out var javaName) &&
                javaName.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(javaName.GetString()))
            {
                return javaName.GetString()!.Trim();
            }

            if (thread.TryGetProperty("osName", out var osName) &&
                osName.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(osName.GetString()))
            {
                return osName.GetString()!.Trim();
            }
        }

        return "unknown";
    }

    private static string? FormatFrame(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object ||
            !frame.TryGetProperty("method", out var method) ||
            method.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var methodName = method.TryGetProperty("name", out var methodElement) && methodElement.ValueKind == JsonValueKind.String
            ? methodElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(methodName))
        {
            return null;
        }

        var typeName = method.TryGetProperty("type", out var typeElement) &&
                       typeElement.ValueKind == JsonValueKind.Object &&
                       typeElement.TryGetProperty("name", out var typeNameElement) &&
                       typeNameElement.ValueKind == JsonValueKind.String
            ? typeNameElement.GetString()?.Replace('/', '.')
            : null;
        return string.IsNullOrWhiteSpace(typeName) ? methodName : $"{typeName}.{methodName}";
    }

    private static IReadOnlyList<JfrSample> Downsample(IReadOnlyList<JfrSample> samples, int limit)
    {
        var result = new List<JfrSample>(limit);
        for (var i = 0; i < limit; i++)
        {
            var index = (int)((long)i * samples.Count / limit);
            result.Add(samples[index]);
        }

        return result;
    }
}

/// <summary>
/// Profiler 本地会话目录的保留策略（阶段 1 边界补齐）：只清理 ECL 数据目录
/// <c>profiler/sessions/</c> 下的旧会话目录，保留最新会话与当前活动会话，避免原始 .jfr 无限增长。
/// 不清理实例目录或任何用户文件。
/// </summary>
public static class JfrSessionRetention
{
    public const int DefaultKeep = 10;

    public static int Prune(string sessionsRoot, IEnumerable<string> protectedDirectories, int keep = DefaultKeep)
    {
        if (string.IsNullOrWhiteSpace(sessionsRoot) || !Directory.Exists(sessionsRoot))
        {
            return 0;
        }

        keep = Math.Max(1, keep);
        var protectedSet = new HashSet<string>(
            protectedDirectories.Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath),
            StringComparer.OrdinalIgnoreCase);
        var all = Directory.GetDirectories(sessionsRoot)
            .Select(directory => new DirectoryInfo(directory))
            .ToArray();
        var protectedInRoot = all.Count(directory => protectedSet.Contains(directory.FullName));
        var remainingSlots = Math.Max(0, keep - protectedInRoot);
        var candidates = all
            .Where(directory => !protectedSet.Contains(directory.FullName))
            .OrderByDescending(directory => directory.LastWriteTimeUtc)
            .ToArray();
        var removed = 0;
        foreach (var directory in candidates.Skip(remainingSlots))
        {
            try
            {
                directory.Delete(recursive: true);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }
}
