// SPDX-License-Identifier: GPL-3.0-only

using Ecl.App.Workspace.ViewModels;
using Ecl.Core.Workspace;

namespace Ecl.App.Workspace;

/// <summary>把一个页面工作区的未保存状态同步到 Workspace Host，并随工作区关闭解除订阅。</summary>
internal sealed class WorkspaceDirtyBinding : IDisposable
{
    private readonly IWorkspaceHost _host;
    private readonly WorkspaceId _workspaceId;
    private readonly IWorkspaceDirtySource _source;
    private bool _disposed;

    public WorkspaceDirtyBinding(IWorkspaceHost host, WorkspaceId workspaceId, IWorkspaceDirtySource source)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _workspaceId = workspaceId;
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _source.UnsavedChangesChanged += OnUnsavedChangesChanged;
        _host.MarkDirty(_workspaceId, _source.HasUnsavedChanges);
    }

    private void OnUnsavedChangesChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            _host.MarkDirty(_workspaceId, _source.HasUnsavedChanges);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _source.UnsavedChangesChanged -= OnUnsavedChangesChanged;
    }
}
