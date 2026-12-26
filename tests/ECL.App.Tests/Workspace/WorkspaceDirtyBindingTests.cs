// SPDX-License-Identifier: GPL-3.0-only

using Ecl.App.Workspace;
using Ecl.App.Workspace.ViewModels;
using Ecl.Core.Workspace;
using Xunit;

namespace Ecl.App.Tests.Workspace;

/// <summary>页面未保存状态必须进入 Workspace Host，而不只是标签或页面自己的局部布尔值。</summary>
public sealed class WorkspaceDirtyBindingTests
{
    [Fact]
    public void PageChangesDriveHostDirtyStateAndCloseGuardUntilDisposed()
    {
        var host = new WorkspaceHost();
        var entry = host.Open(WorkspaceDescriptor.Create("packs", "资源包"));
        host.MarkReady(entry.Id);
        host.Activate(entry.Id);
        var source = new DirtySource();
        var binding = new WorkspaceDirtyBinding(host, entry.Id, source);

        Assert.False(entry.IsDirty);
        source.SetDirty(true);
        Assert.True(entry.IsDirty);
        Assert.True(host.RequestClose(entry.Id).RequiresConfirmation);

        source.SetDirty(false);
        Assert.False(entry.IsDirty);
        Assert.False(host.RequestClose(entry.Id).RequiresConfirmation);

        source.SetDirty(true);
        binding.Dispose();
        source.SetDirty(false);
        Assert.True(entry.IsDirty);
        binding.Dispose();
    }

    [Fact]
    public void BindingAnAlreadyDirtyPageMarksTheWorkspaceImmediately()
    {
        var host = new WorkspaceHost();
        var entry = host.Open(WorkspaceDescriptor.Create("packs", "资源包"));
        host.MarkReady(entry.Id);
        var source = new DirtySource { IsDirty = true };

        using var binding = new WorkspaceDirtyBinding(host, entry.Id, source);

        Assert.True(entry.IsDirty);
        Assert.Equal(WorkspaceCloseReason.UnsavedChanges, host.RequestClose(entry.Id).Reason);
    }

    private sealed class DirtySource : IWorkspaceDirtySource
    {
        public bool IsDirty { get; set; }

        public bool HasUnsavedChanges => IsDirty;

        public event EventHandler? UnsavedChangesChanged;

        public void SetDirty(bool value)
        {
            IsDirty = value;
            UnsavedChangesChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
