// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core.Runtime;
using Ecl.Core.Workspace;
using Ecl.Operations;

namespace Ecl.App.Services.Lifecycle;

/// <summary>
/// 关闭前的真实状态快照。界面据此决定“直接退出 / 提示仍在进行 / 需要确认”，
/// 而不是自己统计任务或猜测有没有未保存内容。
/// </summary>
public sealed record CloseReadiness(
    int ActiveOperations,
    int ActiveBackgroundWork,
    bool HasDirtyWorkspaces,
    bool HasUnsafeToAbort);

public interface ICloseReadinessProbe
{
    CloseReadiness Read();
}

/// <summary>
/// 只读探测：活动任务取自任务中心快照，后台工作取自生命周期协调器计数。
///
/// 未保存状态来自工作区宿主。
/// </summary>
public sealed class CloseReadinessProbe(
    IOperationStore operations,
    IApplicationLifecycle lifecycle,
    IWorkspaceHost? workspaces = null)
    : ICloseReadinessProbe
{
    public CloseReadiness Read()
    {
        ArgumentNullException.ThrowIfNull(operations);

        var activeOperations = operations.Snapshots.Count(snapshot => !snapshot.IsTerminal);
        return new CloseReadiness(
            activeOperations,
            lifecycle.ActiveBackgroundWork,
            HasDirtyWorkspaces: workspaces?.Workspaces.Any(entry => entry.IsDirty) == true,
            HasUnsafeToAbort: false);
    }
}
