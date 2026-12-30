// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core;
using Ecl.Minecraft.Engine;

namespace Ecl.Minecraft.Performance;

/// <summary>
/// 卡死判定阶段（ADR 0041 §3）。启动、正常、退化、短暂 Stall、疑似 Hang 与退出必须分开，
/// 不能以“进程仍存在”作为唯一健康判断。
/// </summary>
public enum HangPhase
{
    NotStarted,
    Starting,
    Running,
    Degraded,
    Stalled,
    SuspectedHang,
    Exited,
}

/// <summary>
/// 一次性能观测。无法可靠取得的指标保持 <c>null</c>，不得用猜测值填充。
/// </summary>
public sealed record PerformanceObservation(
    DateTimeOffset Timestamp,
    bool ProcessAlive,
    double? CpuPercent = null,
    long? WorkingSetBytes = null,
    long? PrivateBytes = null,
    long? TickCount = null,
    double? Mspt = null,
    double? Tps = null,
    bool? WindowResponsive = null);

public sealed record HangThresholds(
    TimeSpan StartupGrace,
    double DegradedMspt,
    double StallMspt,
    TimeSpan SuspectedHangAfter,
    int ConsecutiveSamples)
{
    public static HangThresholds Default { get; } = new(
        StartupGrace: TimeSpan.FromMinutes(2),
        DegradedMspt: 50,
        StallMspt: 200,
        SuspectedHangAfter: TimeSpan.FromSeconds(30),
        ConsecutiveSamples: 3);
}

public sealed record HangAssessment(
    HangPhase Phase,
    string Reason,
    IReadOnlyList<string> Evidence,
    bool RequiresAttention,
    EvidenceConfidence EvidenceConfidence);

public sealed record PerformanceSample(
    DateTimeOffset Timestamp,
    bool ProcessAlive,
    double? CpuPercent,
    long? WorkingSetBytes,
    long? PrivateBytes,
    long? TickCount,
    double? Mspt,
    double? Tps,
    HangPhase Phase,
    string Reason);

public sealed record PerformanceMonitorSnapshot(
    string InstanceId,
    int ProcessId,
    DateTimeOffset StartedAt,
    DateTimeOffset? LastSampleAt,
    HangPhase Phase,
    string Reason,
    PerformanceSample? LastSample,
    string? SampleLogPath,
    string? Warning,
    string? GameDirectory = null);

public interface IPerformanceMonitorService
{
    PerformanceMonitorSnapshot Start(string instanceId, int processId, string gameDirectory);

    PerformanceMonitorSnapshot? GetSnapshot(string instanceId);

    IReadOnlyList<PerformanceMonitorSnapshot> List();

    void Stop(string instanceId);
}

/// <summary>可替换的 profiler backend 契约。Core 不实现 JVM profiler，也不把第三方实现细节扩散到启动流程。</summary>
public interface IProfilerBackend
{
    string Id { get; }

    string DisplayName { get; }

    bool IsAvailable { get; }

    Task<Result<ProfilerSession>> StartAsync(
        string instanceId,
        ProfilerStartOptions options,
        CancellationToken cancellationToken = default);

    Task<Result> StopAsync(string sessionId, CancellationToken cancellationToken = default);
}

public sealed record ProfilerStartOptions(
    string GameDirectory,
    int? ProcessId,
    bool CaptureSlowTicksOnly = true,
    double SlowTickMspt = 50)
{
    /// <summary>实时会话的最长采样时长（秒）；backend 会在实现边界内再次夹取。</summary>
    public int DurationSeconds { get; init; } = 60;
}

/// <summary>宿主向扩展暴露的 backend 描述；不包含宿主路径或实现细节。</summary>
public sealed record ProfilerBackendDescriptor(
    string Id,
    string DisplayName,
    bool Available,
    bool LiveCapture,
    string? Note = null);

/// <summary>实时会话状态快照；输出只描述元数据与哈希，不暴露宿主路径。</summary>
public sealed record ProfilerSessionSnapshot(
    string SessionId,
    string BackendId,
    string InstanceId,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    long? OutputBytes,
    string? OutputSha256,
    string? ErrorCode,
    string? ErrorMessage,
    string? Note = null,
    int? DurationSeconds = null);

/// <summary>
/// 可选能力：由宿主管理的实时 backend 能报告会话状态并提供已归一化的证据输出（分块读取）。
/// 未实现该接口的普通 backend 仍可按开始/停止使用，但不能通过扩展读取证据。
/// </summary>
public interface IProfilerSessionController : IProfilerBackend
{
    ProfilerBackendDescriptor Describe();

    Task<ProfilerSessionSnapshot?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<Result<byte[]>> ReadOutputAsync(
        string sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default);
}

public sealed record ProfilerSession(
    string SessionId,
    string BackendId,
    string InstanceId,
    DateTimeOffset StartedAt,
    string? OutputPath);

public sealed class ProfilerSessionManager(IEnumerable<IProfilerBackend> backends)
{
    private readonly IReadOnlyDictionary<string, IProfilerBackend> _backends =
        backends.ToDictionary(backend => backend.Id, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<IProfilerBackend> Backends => _backends.Values.ToArray();

    public Task<Result<ProfilerSession>> StartAsync(
        string backendId,
        string instanceId,
        ProfilerStartOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!_backends.TryGetValue(backendId, out var backend))
        {
            return Task.FromResult(Result<ProfilerSession>.Fail(
                "profiler.unknown_backend",
                $"未知的 profiler backend：{backendId}"));
        }

        if (!backend.IsAvailable)
        {
            return Task.FromResult(Result<ProfilerSession>.Fail(
                "profiler.unavailable",
                $"profiler backend {backend.DisplayName} 当前不可用；基础性能监控不受影响。"));
        }

        return backend.StartAsync(instanceId, options, cancellationToken);
    }
}


/// <summary>
/// 实时 Profiler 会话协调器：只管理 backend 的生命周期与输出读取，不解释 backend 细节。
/// 同一实例同一时刻只允许一个进行中的会话；会话与输出读取均经能力校验后由宿主调用。
/// </summary>
public sealed class ProfilerSessionCoordinator(IEnumerable<IProfilerBackend> backends)
{
    public const int MaxOutputChunkBytes = 256 * 1024;
    public const int MinDurationSeconds = 15;
    public const int MaxDurationSeconds = 300;

    private readonly IReadOnlyDictionary<string, IProfilerBackend> _backends =
        backends.ToDictionary(backend => backend.Id, StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _sessionBackends = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _instanceSessions = new(StringComparer.Ordinal);

    public IReadOnlyList<IProfilerBackend> Backends => _backends.Values.ToArray();

    public IReadOnlyList<ProfilerBackendDescriptor> DescribeBackends() =>
        _backends.Values
            .OrderBy(backend => backend.Id, StringComparer.Ordinal)
            .Select(backend => backend is IProfilerSessionController controller
                ? controller.Describe()
                : new ProfilerBackendDescriptor(
                    backend.Id,
                    backend.DisplayName,
                    backend.IsAvailable,
                    LiveCapture: true))
            .ToArray();

    public async Task<Result<ProfilerSessionSnapshot>> StartAsync(
        string backendId,
        string instanceId,
        ProfilerStartOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!_backends.TryGetValue(backendId, out var backend))
        {
            return Result<ProfilerSessionSnapshot>.Fail(
                "profiler.unknown_backend",
                $"未知的 profiler backend：{backendId}");
        }

        if (!backend.IsAvailable)
        {
            return Result<ProfilerSessionSnapshot>.Fail(
                "profiler.unavailable",
                $"profiler backend {backend.DisplayName} 当前不可用；基础性能监控不受影响。");
        }

        string? previousSession;
        lock (_gate)
        {
            _instanceSessions.TryGetValue(instanceId, out previousSession);
        }

        if (previousSession is not null)
        {
            var previous = await GetAsync(previousSession, cancellationToken).ConfigureAwait(false);
            if (previous.IsSuccess && string.Equals(previous.Value!.State, "running", StringComparison.Ordinal))
            {
                var durationSeconds = previous.Value.DurationSeconds ?? 60;
                var stale = DateTimeOffset.UtcNow >
                            previous.Value.StartedAt + TimeSpan.FromSeconds(durationSeconds + 30);
                if (stale)
                {
                    await StopAsync(previousSession, cancellationToken).ConfigureAwait(false);
                    var refreshed = await GetAsync(previousSession, cancellationToken).ConfigureAwait(false);
                    if (refreshed.IsSuccess && string.Equals(refreshed.Value!.State, "running", StringComparison.Ordinal))
                    {
                        return Result<ProfilerSessionSnapshot>.Fail(
                            "profiler.session_active",
                            "该实例上一会话已超时但仍未完成清理；请先停止或刷新会话状态。");
                    }
                }
                else
                {
                    return Result<ProfilerSessionSnapshot>.Fail(
                        "profiler.session_active",
                        "该实例已有进行中的性能分析会话；请先停止后再开始新的会话。");
                }
            }
        }

        var started = await backend.StartAsync(instanceId, options, cancellationToken).ConfigureAwait(false);
        if (!started.IsSuccess)
        {
            return Result<ProfilerSessionSnapshot>.Fail(started.Error!);
        }

        var sessionId = started.Value!.SessionId;
        lock (_gate)
        {
            _sessionBackends[sessionId] = backend.Id;
            _instanceSessions[instanceId] = sessionId;
        }

        if (backend is IProfilerSessionController controller)
        {
            var snapshot = await controller.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (snapshot is not null)
            {
                return Result<ProfilerSessionSnapshot>.Ok(snapshot);
            }
        }

        return Result<ProfilerSessionSnapshot>.Ok(new ProfilerSessionSnapshot(
            sessionId,
            backend.Id,
            instanceId,
            "running",
            started.Value.StartedAt,
            null,
            null,
            null,
            null,
            null));
    }

    public async Task<Result<ProfilerSessionSnapshot>> StopAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Result<ProfilerSessionSnapshot>.Fail("profiler.session_invalid", "会话 ID 无效。");
        }

        var backend = FindBackend(sessionId);
        if (backend is null)
        {
            return Result<ProfilerSessionSnapshot>.Fail("profiler.session_not_found", "未找到性能分析会话。");
        }

        var stopped = await backend.StopAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (!stopped.IsSuccess)
        {
            // 失败状态仍写入 backend，由 Get 上报；此处把错误返回给调用方。
            return Result<ProfilerSessionSnapshot>.Fail(stopped.Error!);
        }

        if (backend is IProfilerSessionController controller)
        {
            var snapshot = await controller.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (snapshot is not null)
            {
                if (!string.Equals(snapshot.State, "running", StringComparison.Ordinal))
                {
                    lock (_gate)
                    {
                        if (_instanceSessions.TryGetValue(snapshot.InstanceId, out var current) && current == sessionId)
                        {
                            _instanceSessions.Remove(snapshot.InstanceId);
                        }
                    }
                }

                return Result<ProfilerSessionSnapshot>.Ok(snapshot);
            }
        }

        return Result<ProfilerSessionSnapshot>.Ok(new ProfilerSessionSnapshot(
            sessionId,
            backend.Id,
            string.Empty,
            "completed",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null,
            null,
            null,
            null));
    }

    public async Task<Result<ProfilerSessionSnapshot>> GetAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Result<ProfilerSessionSnapshot>.Fail("profiler.session_invalid", "会话 ID 无效。");
        }

        string? backendId;
        lock (_gate)
        {
            _sessionBackends.TryGetValue(sessionId, out backendId);
        }

        if (backendId is not null && _backends.TryGetValue(backendId, out var known) &&
            known is IProfilerSessionController controller)
        {
            var snapshot = await controller.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (snapshot is not null)
            {
                return Result<ProfilerSessionSnapshot>.Ok(snapshot);
            }
        }

        foreach (var candidate in _backends.Values.OfType<IProfilerSessionController>())
        {
            var snapshot = await candidate.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (snapshot is not null)
            {
                lock (_gate)
                {
                    _sessionBackends[sessionId] = candidate.Id;
                }

                return Result<ProfilerSessionSnapshot>.Ok(snapshot);
            }
        }

        return Result<ProfilerSessionSnapshot>.Fail("profiler.session_not_found", "未找到性能分析会话。");
    }

    public async Task<Result<byte[]>> ReadOutputAsync(
        string sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Result<byte[]>.Fail("profiler.session_invalid", "会话 ID 无效。");
        }

        if (offset < 0 || length is < 1 or > MaxOutputChunkBytes)
        {
            return Result<byte[]>.Fail("profiler.read_invalid", $"输出分块参数无效：offset={offset}，length={length}。");
        }

        var backend = FindBackend(sessionId);
        if (backend is not IProfilerSessionController controller)
        {
            return Result<byte[]>.Fail("profiler.output_unavailable", "该 Profiler backend 不提供可读取的会话输出。");
        }

        return await controller.ReadOutputAsync(sessionId, offset, length, cancellationToken).ConfigureAwait(false);
    }

    private IProfilerBackend? FindBackend(string sessionId)
    {
        lock (_gate)
        {
            if (_sessionBackends.TryGetValue(sessionId, out var backendId) &&
                _backends.TryGetValue(backendId, out var known))
            {
                return known;
            }
        }

        return _backends.Values.FirstOrDefault(backend =>
            backend is IProfilerSessionController controller &&
            controller.GetSessionAsync(sessionId, CancellationToken.None).GetAwaiter().GetResult() is not null);
    }
}
