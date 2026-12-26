// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using Ecl.App.Workspace.ViewModels;
using Ecl.Core.Workspace;
using Ecl.Core.Workspace.Session;
using Microsoft.Extensions.Logging;

namespace Ecl.App.Shell.Lifecycle;

public sealed class WorkspaceSessionTracker : IDisposable
{
    private readonly ShellViewModel _shell;
    private readonly IWorkspaceSessionStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WorkspaceSessionTracker> _logger;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly HashSet<InstanceWorkspaceNavigationViewModel> _navigation = [];
    private readonly object _writerGate = new();
    private WorkspaceSessionSnapshot? _pending;
    private Task? _writer;
    private bool _captureEnabled;
    private bool _disposed;

    public WorkspaceSessionTracker(
        ShellViewModel shell,
        IWorkspaceSessionStore store,
        TimeProvider timeProvider,
        ILogger<WorkspaceSessionTracker> logger)
    {
        _shell = shell;
        _store = store;
        _timeProvider = timeProvider;
        _logger = logger;
        _shell.Workspaces.CollectionChanged += OnTabsChanged;
        _shell.WorkspacePresentationChanged += OnLayoutChanged;
        _timer.Tick += OnSaveTick;
        SyncNavigationSubscriptions();
    }

    // Keep the old snapshot available until the startup choice has been applied.
    public void EnableCapture()
    {
        if (_captureEnabled || _disposed)
        {
            return;
        }

        _captureEnabled = true;
        _ = SaveAsync();
    }

    public Task SaveAsync()
    {
        _timer.Stop();
        if (!_captureEnabled || _disposed)
        {
            return Task.CompletedTask;
        }

        var snapshot = Capture();
        lock (_writerGate)
        {
            _pending = snapshot;
            return _writer ??= Task.Run(WritePendingSnapshots);
        }
    }

    private void WritePendingSnapshots()
    {
        while (true)
        {
            WorkspaceSessionSnapshot? snapshot;
            lock (_writerGate)
            {
                snapshot = _pending;
                _pending = null;
                if (snapshot is null)
                {
                    _writer = null;
                    return;
                }
            }

            try
            {
                _store.Save(snapshot);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "保存工作区会话快照失败。");
            }
        }
    }

    public WorkspaceSessionSnapshot Capture()
    {
        var open = new List<WorkspaceSessionEntry>();
        var indexes = new Dictionary<WorkspaceId, int>();
        foreach (var tab in _shell.Workspaces)
        {
            WorkspaceSessionEntry entry;
            if (tab.Page is InstanceDetailPageViewModel detail)
            {
                entry = new WorkspaceSessionEntry("instance", detail.InstanceId, null)
                {
                    InstancePage = detail.Navigation.CurrentPageKey,
                };
            }
            else if (tab.TargetResource is null && _shell.CanRestoreDestination(tab.ToolId))
            {
                entry = new WorkspaceSessionEntry(tab.ToolId, null, tab.ToolId);
            }
            else
            {
                continue;
            }

            if (_shell.DetachedWorkspaces.TryGetValue(tab.Id, out var placement))
            {
                entry = entry with { IsDetached = true, Placement = placement };
            }

            indexes.Add(tab.Id, open.Count);
            open.Add(entry);
        }

        var activeIndex = _shell.ActiveWorkspace is { } active && indexes.TryGetValue(active.Id, out var index)
            ? index
            : -1;
        return new WorkspaceSessionSnapshot(
            WorkspaceSessionSnapshot.CurrentSchemaVersion,
            open,
            activeIndex,
            _shell.SelectedNavigationItem?.Key,
            _timeProvider.GetUtcNow())
        {
            Layout = WorkspaceSessionLayout.Capture(_shell.WorkspaceLayout.Root, indexes),
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnSaveTick;
        _shell.Workspaces.CollectionChanged -= OnTabsChanged;
        _shell.WorkspacePresentationChanged -= OnLayoutChanged;
        foreach (var navigation in _navigation)
        {
            navigation.PropertyChanged -= OnInstanceNavigationChanged;
        }

        _navigation.Clear();
    }

    private void OnSaveTick(object? sender, EventArgs e) => _ = SaveAsync();

    private void OnLayoutChanged(object? sender, EventArgs e) => ScheduleSave();

    private void OnInstanceNavigationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstanceWorkspaceNavigationViewModel.CurrentPageKey))
        {
            ScheduleSave();
        }
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncNavigationSubscriptions();
        ScheduleSave();
    }

    private void SyncNavigationSubscriptions()
    {
        var active = _shell.Workspaces.Select(tab => tab.Page).OfType<InstanceDetailPageViewModel>()
            .Select(detail => detail.Navigation).ToHashSet();
        foreach (var navigation in _navigation.Except(active).ToArray())
        {
            navigation.PropertyChanged -= OnInstanceNavigationChanged;
            _navigation.Remove(navigation);
        }

        foreach (var navigation in active)
        {
            if (_navigation.Add(navigation))
            {
                navigation.PropertyChanged += OnInstanceNavigationChanged;
            }
        }
    }

    private void ScheduleSave()
    {
        if (_captureEnabled && !_disposed && !_timer.IsEnabled)
        {
            _timer.Start();
        }
    }
}
