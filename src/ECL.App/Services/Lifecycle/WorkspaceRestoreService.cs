// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core.Workspace.Session;
using Ecl.Minecraft.Instances;
using Microsoft.Extensions.Logging;

namespace Ecl.App.Services.Lifecycle;

/// <summary>会话快照对“现在能不能恢复”的结论。UI 只在 <see cref="Available"/> 时询问用户。</summary>
public enum WorkspaceRestoreAvailability
{
    Available,
    None,
    Unreadable,
    Incompatible,
}

/// <summary>
/// 单个条目的恢复候选。<see cref="CanRestore"/> 为 false 时 <see cref="Reason"/> 是稳定的
/// 原因代码（<c>workspace.restore.reason.*</c>），由界面本地化，不是用户可见的整句。
/// </summary>
public sealed record WorkspaceRestoreCandidate(
    string? ToolId,
    string? InstanceId,
    string? Destination,
    bool CanRestore,
    string? Reason)
{
    public WorkspaceSessionEntry? Entry { get; init; }
}

public sealed record WorkspaceRestorePlan(
    WorkspaceRestoreAvailability Availability,
    IReadOnlyList<WorkspaceRestoreCandidate> Candidates,
    int Skipped)
{
    public WorkspaceSessionSnapshot? Snapshot { get; init; }
}

public sealed record WorkspaceRestoreFailure(
    string? ToolId,
    string? InstanceId,
    string? Destination,
    string Reason);

/// <summary>
/// 恢复结果。逐项失败不会让整批失败：成功的条目已经恢复，失败项按原因列出，
/// 界面可以只提示失败的那部分。
/// </summary>
public sealed record WorkspaceRestoreResult(
    int Restored,
    int Skipped,
    IReadOnlyList<WorkspaceRestoreFailure> Failures)
{
    public bool IsComplete => Failures.Count == 0;
}

/// <summary>
/// 真正的导航目标（打开标签/页面）由 UI 提供：领域层只决定“恢复哪些条目”，
/// 不创建视图、不操作 Shell。宿主未注册时恢复会逐项记录
/// <c>workspace.restore.target_unavailable</c>，而不是假装已恢复。
/// </summary>
public interface IWorkspaceRestoreTarget
{
    void Restore(WorkspaceSessionEntry entry);

    bool CanRestoreDestination(string destination) => true;

    Task<bool> CompleteAsync(
        WorkspaceSessionSnapshot snapshot,
        IReadOnlyList<int> restoredIndexes,
        CancellationToken cancellationToken) => Task.FromResult(true);
}

/// <summary>
/// 启动时的会话恢复询问（F-12 最小切片）。
///
/// 边界：
/// - 只读会话快照与实例记录，不修改工作区、不创建实例、不打开游戏；
/// - 实例已不存在的条目不会静默跳过，而是标记为不可恢复并给出原因；
/// - 恢复失败逐项记录，不整批失败，也不回滚已经恢复的条目（回滚导航会再次打断用户）。
/// </summary>
public sealed class WorkspaceRestoreService(
    IWorkspaceSessionStore store,
    IInstanceService instances,
    IWorkspaceRestoreTarget? target = null,
    ILogger<WorkspaceRestoreService>? logger = null)
{
    public const string ReasonInstanceMissing = "workspace.restore.reason.instance_missing";
    public const string ReasonDestinationUnavailable = "workspace.restore.reason.destination_unavailable";
    public const string ReasonLayoutUnavailable = "workspace.restore.reason.layout_unavailable";
    public const string ReasonEntryEmpty = "workspace.restore.reason.entry_empty";
    public const string ReasonTargetUnavailable = "workspace.restore.reason.target_unavailable";
    public const string ReasonApplyFailed = "workspace.restore.reason.apply_failed";

    /// <summary>
    /// 检查快照。同步入口供启动流程（后台线程）使用：<see cref="IInstanceService"/> 的读取是
    /// 文件系统调用，阻塞时间以毫秒计；UI 线程请改用 <see cref="InspectAsync"/>。
    /// </summary>
    public WorkspaceRestorePlan Inspect(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = store.Load();
        if (snapshot is null)
        {
            return new WorkspaceRestorePlan(MapAvailability(store.LastLoadStatus), [], 0);
        }

        var candidates = new List<WorkspaceRestoreCandidate>(snapshot.Open.Count);
        foreach (var entry in snapshot.Open)
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidates.Add(BuildCandidate(entry, cancellationToken) with { Entry = entry });
        }

        return new WorkspaceRestorePlan(
            WorkspaceRestoreAvailability.Available,
            candidates,
            candidates.Count(candidate => !candidate.CanRestore))
        {
            Snapshot = snapshot,
        };
    }

    /// <summary>异步包装，供 UI 线程调用而不阻塞消息循环。</summary>
    public Task<WorkspaceRestorePlan> InspectAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Inspect(cancellationToken), cancellationToken);

    public async Task<WorkspaceRestoreResult> RestoreAsync(
        WorkspaceRestorePlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var restored = 0;
        var skipped = 0;
        var failures = new List<WorkspaceRestoreFailure>();

        var restoredIndexes = new List<int>();

        for (var index = 0; index < plan.Candidates.Count; index++)
        {
            var candidate = plan.Candidates[index];
            cancellationToken.ThrowIfCancellationRequested();

            if (!candidate.CanRestore)
            {
                skipped++;
                continue;
            }

            if (target is null)
            {
                failures.Add(Failure(candidate, ReasonTargetUnavailable));
                continue;
            }

            try
            {
                target.Restore(candidate.Entry ?? new WorkspaceSessionEntry(
                    candidate.ToolId,
                    candidate.InstanceId,
                    candidate.Destination));
                restored++;
                restoredIndexes.Add(index);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger?.LogWarning(exception, "恢复工作区条目失败：{InstanceId}", candidate.InstanceId);
                failures.Add(Failure(candidate, ReasonApplyFailed));
            }
        }

        if (target is not null && plan.Snapshot is { } snapshot && restored > 0)
        {
            try
            {
                if (!await target.CompleteAsync(snapshot, restoredIndexes, cancellationToken).ConfigureAwait(true))
                {
                    failures.Add(new WorkspaceRestoreFailure(null, null, null, ReasonLayoutUnavailable));
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 页面已经打开，不能把用户的恢复选择回滚或把成功项报告为失败；只报告布局未完成。
                logger?.LogWarning(exception, "完成工作区布局恢复失败。");
                failures.Add(new WorkspaceRestoreFailure(null, null, null, ReasonLayoutUnavailable));
            }
        }

        return new WorkspaceRestoreResult(restored, skipped, failures);
    }

    private WorkspaceRestoreCandidate BuildCandidate(WorkspaceSessionEntry? entry, CancellationToken cancellationToken)
    {
        if (entry is null || (string.IsNullOrWhiteSpace(entry.ToolId) &&
            string.IsNullOrWhiteSpace(entry.InstanceId) &&
            string.IsNullOrWhiteSpace(entry.Destination)))
        {
            // 空条目没有任何可恢复目标：跳过并计数，不把它当成“恢复成功”。
            return new WorkspaceRestoreCandidate(
                entry?.ToolId,
                entry?.InstanceId,
                entry?.Destination,
                CanRestore: false,
                ReasonEntryEmpty);
        }

        if (string.IsNullOrWhiteSpace(entry.InstanceId))
        {
            var destination = string.IsNullOrWhiteSpace(entry.Destination) ? entry.ToolId : entry.Destination;
            var available = destination is not null && (target?.CanRestoreDestination(destination) ?? true);
            return new WorkspaceRestoreCandidate(
                entry.ToolId,
                entry.InstanceId,
                entry.Destination,
                CanRestore: available,
                Reason: available ? null : ReasonDestinationUnavailable);
        }

        var instance = instances.GetAsync(entry.InstanceId, cancellationToken).GetAwaiter().GetResult();
        return instance is null
            ? new WorkspaceRestoreCandidate(
                entry.ToolId,
                entry.InstanceId,
                entry.Destination,
                CanRestore: false,
                ReasonInstanceMissing)
            : new WorkspaceRestoreCandidate(
                entry.ToolId,
                entry.InstanceId,
                entry.Destination,
                CanRestore: true,
                Reason: null);
    }

    private static WorkspaceRestoreFailure Failure(WorkspaceRestoreCandidate candidate, string reason) =>
        new(candidate.ToolId, candidate.InstanceId, candidate.Destination, reason);

    private static WorkspaceRestoreAvailability MapAvailability(WorkspaceSessionLoadStatus status) => status switch
    {
        WorkspaceSessionLoadStatus.Available => WorkspaceRestoreAvailability.Available,
        WorkspaceSessionLoadStatus.Unreadable => WorkspaceRestoreAvailability.Unreadable,
        WorkspaceSessionLoadStatus.Incompatible => WorkspaceRestoreAvailability.Incompatible,
        _ => WorkspaceRestoreAvailability.None,
    };
}
