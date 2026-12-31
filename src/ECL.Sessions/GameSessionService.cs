// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Ecl.Core;
using Microsoft.Extensions.Logging;

namespace Ecl.Sessions;

public interface IGameSessionService
{
    GameLogSession? Get(string sessionId);

    IReadOnlyList<GameLogSession> List();

    /// <summary>在启动游戏进程之前创建并持久化会话。</summary>
    GameLogSession Create(SessionCreateRequest request);

    void MarkState(string sessionId, GameSessionState state, string? detail = null);

    void AttachProcess(
        string sessionId,
        int processId,
        DateTimeOffset processStartedAtUtc,
        string executablePath,
        string workingDirectory,
        string? captureHost = null,
        int? captureHostProcessId = null);

    void RegisterArtifact(string sessionId, SessionArtifact artifact);

    void SetCaptureFault(string sessionId, string fault);

    /// <summary>
    /// 记录采集降级（独立 LogHost 不可用、改用进程内重定向）。降级不是故障：
    /// 本次会话仍有 stdout/stderr 证据，UI 必须与真正的采集故障区分展示。
    /// </summary>
    void MarkCaptureDegraded(string sessionId, string reason);

    /// <summary>记录日志隔离方式、配置指纹与降级原因。</summary>
    void SetLogIsolation(string sessionId, string mode, string? fingerprint, string? warning);

    /// <summary>采集宿主异常退出：只标记不完整，不终止游戏、不伪造正常完成。</summary>
    void MarkCaptureHostLost(string sessionId, string reason);

    /// <summary>
    /// 记录本次会话的采集方式与字节计量（F-09 S3/S9）。控制台模式没有重定向，
    /// 写入与丢弃都为 0，但必须显式记录“未采集”，不能让缺失伪装成完整采集。
    /// </summary>
    /// <param name="warning">可选警告代码（见 <see cref="SessionWarnings"/>），写入 manifest 警告列表。</param>
    void SetCaptureAccounting(
        string sessionId,
        string mode,
        long writtenBytes,
        long droppedBytes,
        string? warning = null);

    void SetExitCode(string sessionId, int exitCode);

    /// <summary>
    /// 记录一次结构化启动阶段事件（F-09 S1）。阶段事实落在会话 journal 中，
    /// UI 关闭/重启不丢失；不改变会话状态机。
    /// </summary>
    void AppendLaunchStage(string sessionId, LaunchStageEvent stage);

    /// <summary>启动步骤补齐 Java 路径与版本：会话在流水线开始前创建，此时 Java 尚未解析。</summary>
    void SetLaunchJava(string sessionId, string? javaPath, string? javaVersion);

    /// <summary>读取会话 journal 中的全部事件（含启动阶段事件）；损坏的行按既有 torn 语义处理。</summary>
    IReadOnlyList<SessionEvent> ReadEvents(string sessionId);

    /// <summary>ECL 启动后的恢复。幂等：重复执行不会重复登记文件或破坏证据。</summary>
    SessionRecoveryReport Recover();

    /// <summary>
    /// 删除已结束的游戏日志会话目录与缓存记录；拒绝删除仍在运行中的会话。
    /// </summary>
    Result DeleteSession(string sessionId) =>
        Result.Fail("session.delete.unsupported", "当前会话服务不支持删除会话。");
}

/// <summary>
/// 会话生命周期的唯一所有者。UI 与 CLI 只读取会话，不自行扫描目录推断归属。
/// </summary>
public sealed class GameSessionService : IGameSessionService
{
    private readonly GameSessionStore _store;
    private readonly ILogger<GameSessionService> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, GameLogSession> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sequences = new(StringComparer.Ordinal);

    public GameSessionService(IAppPaths paths, ILogger<GameSessionService> logger)
    {
        _store = new GameSessionStore(paths);
        _logger = logger;
    }

    public GameLogSession? Get(string sessionId)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(sessionId, out var cached))
            {
                return cached;
            }

            var loaded = _store.Load(sessionId);
            if (loaded is not null)
            {
                _cache[sessionId] = loaded;
                if (!_sequences.ContainsKey(sessionId))
                {
                    _sequences[sessionId] = SessionJournal.LastSequence(loaded.JournalPath);
                }
            }

            return loaded;
        }
    }

    public IReadOnlyList<GameLogSession> List()
    {
        var all = _store.LoadAll();
        lock (_gate)
        {
            foreach (var session in all)
            {
                _cache[session.SessionId] = session;
            }
        }

        return all;
    }

    public GameLogSession Create(SessionCreateRequest request)
    {
        var sessionId = GameSessionStore.CreateSessionId();
        var session = _store.Create(sessionId);
        var manifest = session.Manifest with
        {
            InstanceId = request.InstanceId,
            InstanceName = request.InstanceName,
            GameDirectory = request.GameDirectory,
            JavaPath = request.JavaPath,
            JavaVersion = request.JavaVersion,
            MinecraftVersion = request.MinecraftVersion,
            Loader = request.Loader,
            LogIsolation = request.LogIsolation,
            State = GameSessionState.Preparing,
            CaptureHost = "in-process",
        };

        session = new GameLogSession(manifest, session.DirectoryPath);
        _store.SaveManifest(session);

        lock (_gate)
        {
            _cache[sessionId] = session;
            _sequences[sessionId] = 0;
        }

        AppendEvent(session, "session.created", request.InstanceId);

        _logger.LogInformation("已创建游戏日志会话 {SessionId}（实例 {InstanceId}）。", sessionId, request.InstanceId);
        return session;
    }

    public void MarkState(string sessionId, GameSessionState state, string? detail = null)
    {
        var session = Require(sessionId);
        session = Update(session, session.Manifest with
        {
            State = state,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });

        AppendEvent(session, "state." + state.ToString().ToLowerInvariant(), detail);
    }

    public void AttachProcess(
        string sessionId,
        int processId,
        DateTimeOffset processStartedAtUtc,
        string executablePath,
        string workingDirectory,
        string? captureHost = null,
        int? captureHostProcessId = null)
    {
        var session = Require(sessionId);
        session = Update(session, session.Manifest with
        {
            ProcessId = processId,
            ProcessStartedAtUtc = processStartedAtUtc,
            ExecutablePath = executablePath,
            WorkingDirectory = workingDirectory,
            State = GameSessionState.Running,
            CaptureHost = captureHost ?? session.Manifest.CaptureHost,
            CaptureHostProcessId = captureHostProcessId ?? session.Manifest.CaptureHostProcessId,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });

        AppendEvent(
            session,
            "process.attached",
            $"pid={processId}; started={processStartedAtUtc:O}; exe={executablePath}");
    }

    public void RegisterArtifact(string sessionId, SessionArtifact artifact)
    {
        var session = Require(sessionId);
        var remaining = session.Manifest.Artifacts
            .Where(existing => !string.Equals(existing.Id, artifact.Id, StringComparison.Ordinal))
            .Append(artifact)
            .ToArray();

        session = Update(session, session.Manifest with
        {
            Artifacts = remaining,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });

        AppendEvent(session, "artifact.registered", $"{artifact.Kind}:{artifact.Ownership}:{artifact.CapturedPath}");
    }

    public void SetCaptureHost(string sessionId, string host)
    {
        var session = Require(sessionId);
        Update(session, session.Manifest with { CaptureHost = host });
    }

    public void SetLogIsolation(string sessionId, string mode, string? fingerprint, string? warning)
    {
        var session = Require(sessionId);
        session = Update(session, session.Manifest with
        {
            LogIsolation = mode,
            LogConfigFingerprint = fingerprint ?? session.Manifest.LogConfigFingerprint,
            Warnings = warning is null
                ? session.Manifest.Warnings
                : AppendWarning(session.Manifest.Warnings, warning),
        });

        AppendEvent(session, "log.isolation", $"{mode}; fingerprint={fingerprint ?? "-"}; warning={warning ?? "-"}");
    }

    public void MarkCaptureHostLost(string sessionId, string reason)
    {
        var session = Get(sessionId);
        if (session is null || session.Manifest.State != GameSessionState.Running)
        {
            return;
        }

        SetCaptureFault(sessionId, reason);
        MarkState(sessionId, GameSessionState.CaptureIncomplete, reason);
    }

    public void SetCaptureFault(string sessionId, string fault)
    {
        var session = Require(sessionId);
        session = Update(session, session.Manifest with
        {
            CaptureFault = fault,
            Warnings = AppendWarning(session.Manifest.Warnings, SessionWarnings.CaptureFault),
        });

        AppendEvent(session, "capture.fault", fault);
    }

    public void MarkCaptureDegraded(string sessionId, string reason)
    {
        var session = Require(sessionId);
        session = Update(session, session.Manifest with
        {
            CaptureDegraded = reason,
            Warnings = AppendWarning(session.Manifest.Warnings, SessionWarnings.CaptureDegraded),
        });

        AppendEvent(session, "capture.degraded", reason);
    }

    public void SetCaptureAccounting(
        string sessionId,
        string mode,
        long writtenBytes,
        long droppedBytes,
        string? warning = null)
    {
        var session = Require(sessionId);
        var warnings = session.Manifest.Warnings;
        if (warning is { Length: > 0 })
        {
            warnings = AppendWarning(warnings, warning);
        }

        if (droppedBytes > 0)
        {
            warnings = AppendWarning(warnings, SessionWarnings.CaptureDropped);
        }

        session = Update(session, session.Manifest with
        {
            CaptureMode = mode,
            CaptureWrittenBytes = Math.Max(0, writtenBytes),
            CaptureDroppedBytes = Math.Max(0, droppedBytes),
            CaptureAccountedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Warnings = warnings,
        });

        AppendEvent(
            session,
            "capture.accounting",
            $"mode={mode}; written={writtenBytes}; dropped={droppedBytes}");
    }

    public void SetExitCode(string sessionId, int exitCode)
    {
        var session = Require(sessionId);
        Update(session, session.Manifest with { ExitCode = exitCode });
    }

    public void AppendLaunchStage(string sessionId, LaunchStageEvent stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        var session = Require(sessionId);
        var type = stage.Phase switch
        {
            LaunchStageEvent.PhaseStarted => "launch.stage.started",
            LaunchStageEvent.PhaseCompleted => "launch.stage.completed",
            _ => "launch.stage." + stage.Phase,
        };
        AppendEvent(session, type, stage.Message, stage);
    }

    public void SetLaunchJava(string sessionId, string? javaPath, string? javaVersion)
    {
        if (string.IsNullOrWhiteSpace(javaPath) && string.IsNullOrWhiteSpace(javaVersion))
        {
            return;
        }

        var session = Require(sessionId);
        Update(session, session.Manifest with
        {
            JavaPath = javaPath ?? session.Manifest.JavaPath,
            JavaVersion = javaVersion ?? session.Manifest.JavaVersion,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });
    }

    public IReadOnlyList<SessionEvent> ReadEvents(string sessionId)
    {
        var session = Get(sessionId);
        return session is null ? [] : SessionJournal.ReadAll(session.JournalPath, out _);
    }

    public SessionRecoveryReport Recover()
    {
        var sessions = _store.LoadAll();
        var interrupted = 0;
        var reattached = 0;
        var unknown = 0;
        var warnings = new List<string>();

        foreach (var session in sessions)
        {
            if (session.Manifest.State is not (
                GameSessionState.Starting or
                GameSessionState.Running or
                GameSessionState.GameExitedDraining or
                GameSessionState.RecoveryPending))
            {
                continue;
            }

            var current = session;
            var probe = Probe(current.Manifest);
            if (probe.Alive && probe.IdentityMatch)
            {
                reattached++;
                var manifest = current.Manifest;
                var recoveredWarnings = manifest.Warnings;
                var hostLost = string.Equals(manifest.CaptureHost, "loghost", StringComparison.OrdinalIgnoreCase) &&
                               !IsProcessAlive(manifest.CaptureHostProcessId);
                if (hostLost)
                {
                    recoveredWarnings = AppendWarning(recoveredWarnings, "session.recovered.hostUnverified");
                }

                current = Update(current, current.Manifest with
                {
                    State = GameSessionState.Running,
                    Warnings = AppendWarning(recoveredWarnings, "session.recovered.reattached"),
                });
                AppendEvent(current, "recovery.reattached", $"pid={current.Manifest.ProcessId}");

                // 独立文件日志由游戏进程直接写入，宿主退出后仍可作为 Direct 证据。
                var isolated = Path.Combine(current.DirectoryPath, "game.log");
                if (hostLost && File.Exists(isolated))
                {
                    RegisterArtifact(current.SessionId, new SessionArtifact
                    {
                        Id = $"game_log:{Path.GetFileName(isolated)}",
                        Kind = SessionArtifactKinds.GameLog,
                        SourcePath = isolated,
                        CapturedPath = isolated,
                        Size = new FileInfo(isolated).Length,
                        Ownership = ArtifactOwnership.Direct,
                        Warning = "采集宿主已退出，使用会话独立文件日志作为证据。",
                    });
                }

                continue;
            }

            if (probe.Alive)
            {
                unknown++;
                warnings.Add($"{current.SessionId}: 进程仍存在但身份不匹配，标记为状态未知。");
                current = Update(current, current.Manifest with
                {
                    State = GameSessionState.ProcessStateUnknown,
                    Warnings = AppendWarning(current.Manifest.Warnings, "session.recovered.unknown"),
                });
                AppendEvent(current, "recovery.unknown", "PID 存在但启动时间或可执行文件不匹配");
                continue;
            }

            interrupted++;
            var state = current.Manifest.State == GameSessionState.GameExitedDraining
                ? GameSessionState.CaptureIncomplete
                : GameSessionState.Interrupted;
            current = Update(current, current.Manifest with
            {
                State = state,
                Warnings = AppendWarning(current.Manifest.Warnings, "session.recovered.interrupted"),
            });
            AppendEvent(current, "recovery.interrupted", "未观察到正常退出");
        }

        if (interrupted + reattached + unknown > 0)
        {
            _logger.LogInformation(
                "会话恢复：扫描 {Scanned}，中断 {Interrupted}，重连 {Reattached}，未知 {Unknown}。",
                sessions.Count,
                interrupted,
                reattached,
                unknown);
        }

        return new SessionRecoveryReport(sessions.Count, interrupted, reattached, unknown, warnings);
    }

    public Result DeleteSession(string sessionId)
    {
        if (!GameSessionStore.IsSafeSessionId(sessionId))
        {
            return Result.Fail("session.delete.invalidId", $"无效的会话标识：{sessionId}");
        }

        var current = Get(sessionId);
        if (current is not null && current.Manifest.State is
            GameSessionState.Preparing or
            GameSessionState.Starting or
            GameSessionState.Running or
            GameSessionState.GameExitedDraining)
        {
            return Result.Fail("session.delete.running", "无法删除正在运行中的游戏会话。");
        }

        try
        {
            var deleted = _store.Delete(sessionId);
            lock (_gate)
            {
                _cache.Remove(sessionId);
                _sequences.Remove(sessionId);
            }

            if (!deleted && current is null)
            {
                return Result.Fail("session.delete.notFound", $"会话不存在：{sessionId}");
            }

            _logger.LogInformation("已删除游戏日志会话 {SessionId}。", sessionId);
            return Result.Ok();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "删除游戏日志会话失败：{SessionId}", sessionId);
            return Result.Fail("session.delete.ioFailed", exception.Message);
        }
    }

    private GameLogSession Require(string sessionId)
    {
        // UI/LogHost/CLI 可能同时更新同一会话：修改前重新读取磁盘，
        // 避免用旧缓存覆盖其他进程刚写入的 PID 或状态。
        var fresh = _store.Load(sessionId)
                    ?? throw new InvalidOperationException($"会话不存在：{sessionId}");

        lock (_gate)
        {
            _cache[sessionId] = fresh;
            if (!_sequences.ContainsKey(sessionId))
            {
                _sequences[sessionId] = SessionJournal.LastSequence(fresh.JournalPath);
            }
        }

        return fresh;
    }

    private GameLogSession Update(GameLogSession session, SessionManifest manifest)
    {
        var updated = session with { Manifest = manifest };
        _store.SaveManifest(updated);
        lock (_gate)
        {
            _cache[updated.SessionId] = updated;
        }

        return updated;
    }

    private void AppendEvent(
        GameLogSession session,
        string type,
        string? detail,
        LaunchStageEvent? stage = null)
    {
        long sequence;
        lock (_gate)
        {
            _sequences.TryGetValue(session.SessionId, out var current);
            sequence = current + 1;
            _sequences[session.SessionId] = sequence;
        }

        try
        {
            SessionJournal.Append(
                session.JournalPath,
                new SessionEvent(
                    sequence,
                    DateTimeOffset.UtcNow,
                    type,
                    detail,
                    stage?.StepId,
                    stage?.Phase,
                    stage?.Index,
                    stage?.Total,
                    stage?.Status,
                    stage?.DurationMs));

            var refreshed = session with
            {
                Manifest = session.Manifest with { LastDurableSequence = sequence },
            };
            _store.SaveManifest(refreshed);
            lock (_gate)
            {
                _cache[refreshed.SessionId] = refreshed;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "写入会话事件失败：{SessionId} {Type}", session.SessionId, type);
        }
    }

    private static IReadOnlyList<string> AppendWarning(IReadOnlyList<string> warnings, string warning) =>
        warnings.Contains(warning, StringComparer.Ordinal) ? warnings : [.. warnings, warning];

    private static bool IsProcessAlive(int? processId)
    {
        if (processId is not { } id || id <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static (bool Alive, bool IdentityMatch) Probe(SessionManifest manifest)
    {
        if (manifest.ProcessId is not { } pid || pid <= 0)
        {
            return (false, false);
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return (false, false);
            }

            var startMatches = manifest.ProcessStartedAtUtc is not { } expected ||
                               Math.Abs((process.StartTime.ToUniversalTime() - expected.UtcDateTime).TotalSeconds) < 2;
            string? path = null;
            try
            {
                path = process.MainModule?.FileName;
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // 权限不足时无法读取路径，交由启动时间判断。
            }

            var pathMatches = string.IsNullOrWhiteSpace(manifest.ExecutablePath) ||
                              string.IsNullOrWhiteSpace(path) ||
                              string.Equals(
                                  Path.GetFullPath(path),
                                  Path.GetFullPath(manifest.ExecutablePath),
                                  StringComparison.OrdinalIgnoreCase);
            return (true, startMatches && pathMatches);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return (false, false);
        }
    }
}
