// SPDX-License-Identifier: GPL-3.0-only

using Ecl.App.Dialogs;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Workspace;
using Ecl.App.Workspace.ViewModels;
using Ecl.Core.Workspace;
using Ecl.Core.Workspace.Session;

namespace Ecl.App.Shell;

public sealed partial class ShellViewModel
{
    private readonly Dictionary<WorkspaceId, WorkspaceWindowPlacement?> _detached = [];
    private readonly Dictionary<WorkspaceId, WorkspaceDirtyBinding> _dirtyBindings = [];

    internal WorkspaceLayout WorkspaceLayout => _workspaces.Layout;

    internal IReadOnlyDictionary<WorkspaceId, WorkspaceWindowPlacement?> DetachedWorkspaces => _detached;

    internal event EventHandler? WorkspacePresentationChanged;

    internal string WorkspaceText(string key) => _localizer.Get(key);

    internal Task ShowWorkspaceSpaceMessageAsync() => _dialogs.ShowAsync(new DialogRequest
    {
        Title = _localizer.Get("workspace.layout.noRoomTitle"),
        Content = new MessageDialogViewModel(_localizer.Get("workspace.layout.noRoom"), _localizer.Get("dialog.ok")),
    });

    internal bool NeedsWorkspaceCloseConfirmation(WorkspaceTabViewModel tab) =>
        _workspaces.RequestClose(tab.Id).RequiresConfirmation;

    internal bool CanRestoreDestination(string destination) =>
        NavigationAliases.TryResolve(destination, _navigationKeys, out _);

    internal WorkspaceTabViewModel? FindRestoredDestination(string? destination) =>
        NavigationAliases.TryResolve(destination, _navigationKeys, out var key)
            ? Workspaces.FirstOrDefault(tab => tab.TargetResource is null &&
                tab.ToolId == NavigationItems.First(item => item.Key == key).ToolId)
            : null;

    internal void PublishWorkspacePresentation() => WorkspacePresentationChanged?.Invoke(this, EventArgs.Empty);

    private void OnHostLayoutChanged(object? sender, EventArgs e) => PublishWorkspacePresentation();

    private void ActivateWorkspacePresentation(WorkspaceTabViewModel tab)
    {
        if (_detached.ContainsKey(tab.Id))
        {
            _workspaces.Activate(tab.Id, keepLayout: true);
            PublishWorkspacePresentation();
            return;
        }

        var layout = WorkspaceLayout;
        if (layout.LeafCount > 1 && !layout.Contains(tab.Id))
        {
            var anchor = _workspaces.Active is { } previous && layout.Contains(previous.Id)
                ? previous.Id
                : layout.Workspaces[0];
            _workspaces.TrySetLayout(layout.Replace(anchor, tab.Id));
        }

        _workspaces.Activate(tab.Id);
        PublishWorkspacePresentation();
    }

    internal bool TryPlanSplit(
        WorkspaceTabViewModel tab,
        WorkspaceSplitOrientation orientation,
        out WorkspaceLayout layout)
    {
        layout = WorkspaceLayout;
        return Workspaces.Contains(tab) && !_detached.ContainsKey(tab.Id) &&
               ActiveWorkspace is { } anchor &&
               WorkspaceLayout.TryAddLeaf(anchor.Id, tab.Id, orientation, out layout, out _);
    }

    internal void ApplyWorkspaceLayout(WorkspaceLayout layout)
    {
        if (_workspaces.TrySetLayout(layout) && ActiveWorkspace is { } active)
        {
            _workspaces.Activate(active.Id, keepLayout: true);
        }
    }

    internal void DetachWorkspace(WorkspaceTabViewModel tab, WorkspaceWindowPlacement? placement = null)
    {
        if (!Workspaces.Contains(tab) || !_detached.TryAdd(tab.Id, placement))
        {
            return;
        }

        var remaining = WorkspaceLayout.Remove(tab.Id);
        if (remaining.IsEmpty && Workspaces.FirstOrDefault(item => !_detached.ContainsKey(item.Id)) is { } fallback)
        {
            remaining = Ecl.Core.Workspace.WorkspaceLayout.Single(fallback.Id);
        }

        ApplyWorkspaceLayout(remaining);
        PublishWorkspacePresentation();
    }

    internal void DockWorkspace(WorkspaceTabViewModel tab)
    {
        if (!_detached.Remove(tab.Id))
        {
            return;
        }

        ActiveWorkspace = tab;
        ActivateWorkspacePresentation(tab);
    }

    internal void UpdateWorkspacePlacement(WorkspaceId id, WorkspaceWindowPlacement placement)
    {
        if (_detached.TryGetValue(id, out var previous) && previous != placement)
        {
            _detached[id] = placement;
            PublishWorkspacePresentation();
        }
    }

    private void AttachWorkspaceDirtySource(WorkspaceTabViewModel tab)
    {
        if (tab.Page is IWorkspaceDirtySource source)
        {
            _dirtyBindings.Add(tab.Id, new WorkspaceDirtyBinding(_workspaces, tab.Id, source));
        }
    }

    private void DetachWorkspaceDirtySource(WorkspaceId id)
    {
        if (_dirtyBindings.Remove(id, out var binding))
        {
            binding.Dispose();
        }
    }

    private void DisposeWorkspaceDirtySources()
    {
        foreach (var binding in _dirtyBindings.Values)
        {
            binding.Dispose();
        }

        _dirtyBindings.Clear();
    }
}
