// SPDX-License-Identifier: GPL-3.0-only

using Ecl.App.Services.Lifecycle;
using Ecl.App.Workspace.ViewModels;
using Ecl.Core.Workspace;
using Ecl.Core.Workspace.Session;
using Microsoft.Extensions.Logging;

namespace Ecl.App.Shell.Lifecycle;

public sealed class ShellWorkspaceRestoreTarget(
    ShellViewModel shell,
    ILogger<ShellWorkspaceRestoreTarget> logger) : IWorkspaceRestoreTarget
{
    public bool CanRestoreDestination(string destination) => shell.CanRestoreDestination(destination);

    public void Restore(WorkspaceSessionEntry entry)
    {
        var destination = entry.Destination ?? entry.ToolId;
        var opened = !string.IsNullOrWhiteSpace(entry.InstanceId)
            ? shell.OpenInstanceWorkspace(entry.InstanceId)
            : destination is not null && shell.ActivateDestination(destination);
        if (!opened)
        {
            throw new InvalidOperationException("无法打开保存的工作区。");
        }

        if (entry.InstancePage is { Length: > 0 } page &&
            shell.ActiveWorkspace?.Page is InstanceDetailPageViewModel detail &&
            detail.Navigation.Find(page) is { IsShortcut: false })
        {
            detail.Navigation.TryActivate(page);
        }
    }

    public async Task<bool> CompleteAsync(
        WorkspaceSessionSnapshot snapshot,
        IReadOnlyList<int> restoredIndexes,
        CancellationToken cancellationToken)
    {
        var restored = new Dictionary<int, WorkspaceTabViewModel>();
        foreach (var index in restoredIndexes)
        {
            var entry = snapshot.Open[index];
            var tab = string.IsNullOrWhiteSpace(entry.InstanceId)
                ? shell.FindRestoredDestination(entry.Destination ?? entry.ToolId)
                : shell.Workspaces.FirstOrDefault(item => item.Page is InstanceDetailPageViewModel detail &&
                                                          detail.InstanceId == entry.InstanceId);
            if (tab is not null)
            {
                restored.Add(index, tab);
            }
        }

        if (restored.Count == 0)
        {
            return false;
        }

        var keep = restored.Values.ToHashSet();
        foreach (var tab in shell.Workspaces.Where(tab => !keep.Contains(tab)).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await shell.CloseWorkspaceCommand.ExecuteAsync(tab).ConfigureAwait(true);
        }

        var position = 0;
        foreach (var tab in restored.Values.Distinct())
        {
            shell.Workspaces.Move(shell.Workspaces.IndexOf(tab), position++);
        }

        var docked = restored.Where(item => !snapshot.Open[item.Key].IsDetached)
            .ToDictionary(item => item.Key, item => item.Value.Id);
        var layout = WorkspaceLayout.Empty;
        var layoutValid = snapshot.Layout is null ||
                          WorkspaceSessionLayout.TryRestore(snapshot.Layout, docked, snapshot.Open.Count, out layout);
        var selected = restored.GetValueOrDefault(snapshot.ActiveIndex) ?? restored.Values.First();
        if (layout.IsEmpty && docked.Count > 0)
        {
            layout = WorkspaceLayout.Single(docked.GetValueOrDefault(snapshot.ActiveIndex) ?? docked.Values.First());
        }

        foreach (var (index, tab) in restored)
        {
            var entry = snapshot.Open[index];
            if (entry.IsDetached)
            {
                shell.DetachWorkspace(tab, entry.Placement);
            }
        }

        shell.ActiveWorkspace = selected;
        shell.ApplyWorkspaceLayout(layout);
        if (!layoutValid)
        {
            logger.LogWarning("工作区布局快照无效，已恢复为标签布局。");
        }

        return layoutValid;
    }
}
