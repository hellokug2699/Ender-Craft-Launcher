// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Core;
using Ecl.Core.Json;

namespace Ecl.Additions;

/// <summary>宿主 Document Service 中的可编辑文档会话（不暴露内部绝对路径给 Addition）。</summary>
public sealed record AdditionDocumentSession(
    string SessionId,
    string DisplayName,
    int Revision,
    bool IsDirty,
    string ContentSha256,
    bool HasRecovery);

public sealed record AdditionDocumentRecoveryInfo(
    string SessionId,
    string DisplayName,
    int Revision,
    DateTimeOffset SavedAtUtc);

public interface IAdditionDocumentService
{
    Task<Result<AdditionDocumentSession>> OpenAsync(string absolutePath, CancellationToken cancellationToken = default);

    Task<Result<AdditionDocumentSession>> ReadAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<Result<AdditionDocumentSession>> UpdateAsync(string sessionId, byte[] content, CancellationToken cancellationToken = default);

    /// <summary>保存事务：校验会话修订与磁盘未发生外部变化后，以临时文件 + 原子替换写入并清除恢复草稿。</summary>
    Task<Result<AdditionDocumentSession>> SaveAsync(
        string sessionId,
        int expectedRevision,
        CancellationToken cancellationToken = default);

    Task<Result<AdditionDocumentSession>> RevertAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<Result> CloseAsync(string sessionId, bool discardChanges, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<AdditionDocumentRecoveryInfo>>> ListRecoverableAsync(CancellationToken cancellationToken = default);

    Task<Result<AdditionDocumentSession>> RecoverAsync(string sessionId, CancellationToken cancellationToken = default);
}

/// <summary>
/// ADR 0055 §11 的 Document Service 基础实现：Open、脏状态/修订跟踪、保存事务、磁盘冲突检测与草稿恢复。
/// 仅宿主可构造会话；Addition 不能直接获得写入权，需由宿主通过受控能力代理调用。
/// 每个会话的上限、并发锁与跨进程互斥可在后续服务化中扩展。
/// </summary>
public sealed class AdditionDocumentService : IAdditionDocumentService
{
    public const int MaxDocumentBytes = 32 * 1024 * 1024;

    private readonly string _recoveryDirectory;
    private readonly object _gate = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);

    public AdditionDocumentService(IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _recoveryDirectory = Path.Combine(paths.Root, "documents", "recovery");
    }

    public async Task<Result<AdditionDocumentSession>> OpenAsync(
        string absolutePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(absolutePath) || !Path.IsPathFullyQualified(absolutePath))
        {
            return Result<AdditionDocumentSession>.Fail("documents.path_invalid", "文档路径必须是宿主提供的绝对路径。");
        }

        var path = Path.GetFullPath(absolutePath);
        if (!File.Exists(path))
        {
            return Result<AdditionDocumentSession>.Fail("documents.not_found", "文档不存在。");
        }

        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxDocumentBytes)
            {
                return Result<AdditionDocumentSession>.Fail("documents.too_large", "文档超过 32 MiB 上限。");
            }

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var session = new SessionState(
                Guid.NewGuid().ToString("N"),
                Path.GetFileName(path),
                path,
                bytes,
                Sha256(bytes),
                revision: 0,
                isDirty: false);
            lock (_gate)
            {
                _sessions[session.SessionId] = session;
            }

            return Result<AdditionDocumentSession>.Ok(Session(session));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<AdditionDocumentSession>.Fail("documents.open_failed", $"无法打开文档：{exception.Message}");
        }
    }

    public Task<Result<AdditionDocumentSession>> ReadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        SessionState? session;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId ?? string.Empty, out session);
        }

        return Task.FromResult(session is null
            ? Result<AdditionDocumentSession>.Fail("documents.session_missing", "文档会话不存在或已关闭。")
            : Result<AdditionDocumentSession>.Ok(Session(session)));
    }

    public async Task<Result<AdditionDocumentSession>> UpdateAsync(
        string sessionId,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length > MaxDocumentBytes)
        {
            return Result<AdditionDocumentSession>.Fail("documents.too_large", "文档超过 32 MiB 上限。");
        }

        SessionState? session;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId ?? string.Empty, out session);
        }

        if (session is null)
        {
            return Result<AdditionDocumentSession>.Fail("documents.session_missing", "文档会话不存在或已关闭。");
        }

        session.Content = [.. content];
        session.Revision++;
        session.IsDirty = true;
        var recovery = await WriteRecoveryAsync(session, cancellationToken).ConfigureAwait(false);
        if (!recovery.IsSuccess)
        {
            return Result<AdditionDocumentSession>.Fail(recovery.Error!);
        }

        return Result<AdditionDocumentSession>.Ok(Session(session));
    }

    public async Task<Result<AdditionDocumentSession>> SaveAsync(
        string sessionId,
        int expectedRevision,
        CancellationToken cancellationToken = default)
    {
        SessionState? session;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId ?? string.Empty, out session);
        }

        if (session is null)
        {
            return Result<AdditionDocumentSession>.Fail("documents.session_missing", "文档会话不存在或已关闭。");
        }

        if (session.Revision != expectedRevision)
        {
            return Result<AdditionDocumentSession>.Fail(
                "documents.revision_conflict",
                $"会话修订已变化（期望 {expectedRevision}，当前 {session.Revision}）；请刷新后再保存。");
        }

        byte[] disk;
        try
        {
            disk = File.Exists(session.Path)
                ? await File.ReadAllBytesAsync(session.Path, cancellationToken).ConfigureAwait(false)
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<AdditionDocumentSession>.Fail("documents.save_failed", $"无法读取磁盘文档：{exception.Message}");
        }

        if (!string.Equals(Sha256(disk), session.DiskSha256, StringComparison.Ordinal))
        {
            return Result<AdditionDocumentSession>.Fail(
                "documents.disk_conflict",
                "磁盘上的文档已被其他程序修改；请重新打开或比较后再保存。");
        }

        try
        {
            var directory = Path.GetDirectoryName(session.Path)!;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, $".{Path.GetFileName(session.Path)}.{Guid.NewGuid():N}.ecltmp");
            try
            {
                await File.WriteAllBytesAsync(temporary, session.Content, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, session.Path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<AdditionDocumentSession>.Fail("documents.save_failed", $"保存文档失败：{exception.Message}");
        }

        session.DiskSha256 = Sha256(session.Content);
        session.Revision++;
        session.IsDirty = false;
        DeleteRecovery(session.SessionId);
        return Result<AdditionDocumentSession>.Ok(Session(session));
    }

    public async Task<Result<AdditionDocumentSession>> RevertAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        SessionState? session;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId ?? string.Empty, out session);
        }

        if (session is null)
        {
            return Result<AdditionDocumentSession>.Fail("documents.session_missing", "文档会话不存在或已关闭。");
        }

        try
        {
            var disk = File.Exists(session.Path)
                ? await File.ReadAllBytesAsync(session.Path, cancellationToken).ConfigureAwait(false)
                : [];
            session.Content = disk;
            session.DiskSha256 = Sha256(disk);
            session.Revision++;
            session.IsDirty = false;
            DeleteRecovery(session.SessionId);
            return Result<AdditionDocumentSession>.Ok(Session(session));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<AdditionDocumentSession>.Fail("documents.revert_failed", $"无法重新读取文档：{exception.Message}");
        }
    }

    public Task<Result> CloseAsync(string sessionId, bool discardChanges, CancellationToken cancellationToken = default)
    {
        SessionState? session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId ?? string.Empty, out session))
            {
                return Task.FromResult(Result.Fail("documents.session_missing", "文档会话不存在或已关闭。"));
            }

            if (session.IsDirty && !discardChanges)
            {
                return Task.FromResult(Result.Fail("documents.unsaved", "文档有未保存修改；请保存或明确放弃后再关闭。"));
            }

            var closedId = session.SessionId;
            _sessions.Remove(closedId);
            if (!discardChanges)
            {
                DeleteRecovery(closedId);
            }
        }

        return Task.FromResult(Result.Ok());
    }

    public Task<Result<IReadOnlyList<AdditionDocumentRecoveryInfo>>> ListRecoverableAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!Directory.Exists(_recoveryDirectory))
            {
                return Task.FromResult(Result<IReadOnlyList<AdditionDocumentRecoveryInfo>>.Ok([]));
            }

            var results = new List<AdditionDocumentRecoveryInfo>();
            foreach (var file in Directory.EnumerateFiles(_recoveryDirectory, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var draft = JsonSerializer.Deserialize<RecoveryDraft>(
                        File.ReadAllText(file),
                        EclJson.Default);
                    if (draft is not null && !string.IsNullOrWhiteSpace(draft.SessionId))
                    {
                        results.Add(new AdditionDocumentRecoveryInfo(
                            draft.SessionId,
                            draft.DisplayName ?? string.Empty,
                            draft.Revision,
                            draft.SavedAtUtc));
                    }
                }
                catch (Exception exception) when (exception is JsonException or IOException)
                {
                    // 损坏的草稿不阻塞其他恢复项列出。
                }
            }

            return Task.FromResult(Result<IReadOnlyList<AdditionDocumentRecoveryInfo>>.Ok(results));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(Result<IReadOnlyList<AdditionDocumentRecoveryInfo>>.Fail(
                "documents.recovery_read_failed",
                $"无法读取文档恢复草稿：{exception.Message}"));
        }
    }

    public async Task<Result<AdditionDocumentSession>> RecoverAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var draftPath = RecoveryPath(sessionId);
            if (!File.Exists(draftPath))
            {
                return Result<AdditionDocumentSession>.Fail("documents.recovery_missing", "找不到该文档的恢复草稿。");
            }

            var draft = JsonSerializer.Deserialize<RecoveryDraft>(
                await File.ReadAllTextAsync(draftPath, cancellationToken).ConfigureAwait(false),
                EclJson.Default);
            if (draft is null || string.IsNullOrWhiteSpace(draft.Path) || draft.ContentBase64 is null)
            {
                return Result<AdditionDocumentSession>.Fail("documents.recovery_corrupt", "文档恢复草稿损坏。");
            }

            var content = Convert.FromBase64String(draft.ContentBase64);
            if (content.Length > MaxDocumentBytes)
            {
                return Result<AdditionDocumentSession>.Fail("documents.too_large", "恢复草稿超过 32 MiB 上限。");
            }

            byte[] disk = File.Exists(draft.Path)
                ? await File.ReadAllBytesAsync(draft.Path, cancellationToken).ConfigureAwait(false)
                : [];
            var session = new SessionState(
                draft.SessionId!,
                Path.GetFileName(draft.Path),
                draft.Path,
                content,
                Sha256(disk),
                draft.Revision,
                isDirty: true);
            lock (_gate)
            {
                _sessions[session.SessionId] = session;
            }

            return Result<AdditionDocumentSession>.Ok(Session(session));
        }
        catch (Exception exception) when (exception is JsonException or FormatException or IOException or UnauthorizedAccessException)
        {
            return Result<AdditionDocumentSession>.Fail("documents.recovery_corrupt", $"无法恢复文档：{exception.Message}");
        }
    }

    private async Task<Result> WriteRecoveryAsync(SessionState session, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(_recoveryDirectory);
            var draft = new RecoveryDraft
            {
                SessionId = session.SessionId,
                DisplayName = session.DisplayName,
                Path = session.Path,
                Revision = session.Revision,
                SavedAtUtc = DateTimeOffset.UtcNow,
                ContentBase64 = Convert.ToBase64String(session.Content),
            };
            var target = RecoveryPath(session.SessionId);
            var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllTextAsync(
                    temporary,
                    JsonSerializer.Serialize(draft, EclJson.Default),
                    cancellationToken).ConfigureAwait(false);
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
            return Result.Fail("documents.recovery_write_failed", $"写入恢复草稿失败：{exception.Message}");
        }
    }

    private string RecoveryPath(string sessionId) =>
        Path.Combine(_recoveryDirectory, string.Concat(sessionId.Where(character => char.IsAsciiLetterOrDigit(character))) + ".json");

    private void DeleteRecovery(string sessionId)
    {
        try
        {
            var path = RecoveryPath(sessionId);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private AdditionDocumentSession Session(SessionState state) => new(
        state.SessionId,
        state.DisplayName,
        state.Revision,
        state.IsDirty,
        Sha256(state.Content),
        IsRecoverable(state.SessionId));

    private bool IsRecoverable(string sessionId)
    {
        try
        {
            return File.Exists(RecoveryPath(sessionId));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private sealed class SessionState(
        string sessionId,
        string displayName,
        string path,
        byte[] content,
        string diskSha256,
        int revision,
        bool isDirty)
    {
        public string SessionId { get; } = sessionId;

        public string DisplayName { get; } = displayName;

        public string Path { get; } = path;

        public byte[] Content { get; set; } = content;

        public string DiskSha256 { get; set; } = diskSha256;

        public int Revision { get; set; } = revision;

        public bool IsDirty { get; set; } = isDirty;
    }

    private sealed class RecoveryDraft
    {
        public string? SessionId { get; set; }

        public string? DisplayName { get; set; }

        public string? Path { get; set; }

        public int Revision { get; set; }

        public DateTimeOffset SavedAtUtc { get; set; }

        public string? ContentBase64 { get; set; }
    }
}
