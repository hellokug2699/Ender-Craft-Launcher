// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.App.Workspace.ViewModels;

/// <summary>
/// 页面存在尚未写入磁盘的编辑时向 Workspace Host 报告。页面只描述自己的状态，
/// 是否阻止关闭、如何询问用户仍由宿主决定。
/// </summary>
public interface IWorkspaceDirtySource
{
    bool HasUnsavedChanges { get; }

    event EventHandler? UnsavedChangesChanged;
}
