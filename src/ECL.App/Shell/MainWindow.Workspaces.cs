// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Ecl.App.Dialogs;
using Ecl.App.Workspace.ViewModels;
using Ecl.Core.Workspace;
using Ecl.Core.Workspace.Session;
using Microsoft.Win32;
using Screen = System.Windows.Forms.Screen;

namespace Ecl.App.Shell;

public partial class MainWindow
{
    // Usable space per pane in layout DIPs, before the Windows DPI transform.
    private const double PaneWidth = 360;
    private const double PaneHeight = 240;
    private const double Divider = 8;

    private readonly Dictionary<WorkspaceId, Window> _workspaceWindows = [];
    private WorkspaceLayout? _renderedSplit;
    private WorkspaceTabViewModel? _previousWindowSelection;
    private bool _renderQueued;
    private bool _presentationClosed;
    private bool _rendering;

    private void InitializeWorkspacePresentation()
    {
        ViewModel.WorkspacePresentationChanged += OnWorkspacePresentationChanged;
        SystemEvents.DisplaySettingsChanged += OnWorkspaceDisplaysChanged;
        QueueWorkspaceRender();
    }

    private void DisposeWorkspacePresentation()
    {
        _presentationClosed = true;
        ViewModel.WorkspacePresentationChanged -= OnWorkspacePresentationChanged;
        SystemEvents.DisplaySettingsChanged -= OnWorkspaceDisplaysChanged;
        _workspaceWindows.Clear();
    }

    private void OnWorkspacePresentationChanged(object? sender, EventArgs e) => QueueWorkspaceRender();

    private void OnWorkspaceViewportChanged(object sender, SizeChangedEventArgs e) => QueueWorkspaceRender();

    private void QueueWorkspaceRender()
    {
        if (_renderQueued || _presentationClosed)
        {
            return;
        }

        _renderQueued = true;
        Dispatcher.InvokeAsync(RenderWorkspaces, DispatcherPriority.Loaded);
    }

    private void RenderWorkspaces()
    {
        _renderQueued = false;
        if (_presentationClosed || _rendering)
        {
            return;
        }

        _rendering = true;
        try
        {
            foreach (var id in _workspaceWindows.Keys.Where(id => !ViewModel.DetachedWorkspaces.ContainsKey(id)).ToArray())
            {
                var window = _workspaceWindows[id];
                _workspaceWindows.Remove(id);
                window.Close();
            }

            var layout = ViewModel.WorkspaceLayout;
            var split = layout.LeafCount > 1 && FitsViewport(layout) ? layout : null;
            if (!ReferenceEquals(split, _renderedSplit))
            {
                SplitHost.Content = null;
                if (split?.Root is { } root)
                {
                    PageHost.Content = null;
                    SplitHost.Content = BuildPane(root);
                }

                _renderedSplit = split;
            }

            var selected = ViewModel.ActiveWorkspace;
            var single = selected is not null && layout.Contains(selected.Id) &&
                         !ViewModel.DetachedWorkspaces.ContainsKey(selected.Id)
                ? selected
                : ViewModel.Workspaces.FirstOrDefault(tab => layout.Contains(tab.Id) &&
                                                          !ViewModel.DetachedWorkspaces.ContainsKey(tab.Id));
            var page = split is null ? single?.Page : null;
            if (!ReferenceEquals(PageHost.Content, page))
            {
                PageHost.Content = page;
                AnimatePageTransition();
            }

            EmptyWorkspace.Visibility = page is null && split is null ? Visibility.Visible : Visibility.Collapsed;
            foreach (var (id, placement) in ViewModel.DetachedWorkspaces.ToArray())
            {
                if (!_workspaceWindows.ContainsKey(id) &&
                    ViewModel.Workspaces.FirstOrDefault(tab => tab.Id == id) is { } tab)
                {
                    OpenDetachedWindow(tab, placement);
                }
            }

            if (!ReferenceEquals(selected, _previousWindowSelection) && selected is not null &&
                _workspaceWindows.TryGetValue(selected.Id, out var detached))
            {
                if (detached.WindowState == WindowState.Minimized)
                {
                    detached.WindowState = WindowState.Normal;
                }

                detached.Activate();
            }

            _previousWindowSelection = selected;
        }
        finally
        {
            _rendering = false;
        }
    }

    private FrameworkElement BuildPane(WorkspaceLayoutNode node)
    {
        if (node is WorkspaceLeafNode leaf)
        {
            var tab = ViewModel.Workspaces.First(item => item.Id == leaf.WorkspaceId);
            var content = CreateWorkspaceContent(tab);
            content.PreviewGotKeyboardFocus += (_, _) => ViewModel.ActiveWorkspace = tab;
            content.PreviewMouseDown += (_, _) => ViewModel.ActiveWorkspace = tab;
            return content;
        }

        var split = (WorkspaceSplitNode)node;
        var horizontal = split.Orientation == WorkspaceSplitOrientation.Horizontal;
        var grid = new Grid();
        var first = BuildPane(split.First);
        var second = BuildPane(split.Second);
        var splitter = new GridSplitter
        {
            Focusable = true,
            KeyboardIncrement = 16,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ResizeDirection = horizontal ? GridResizeDirection.Columns : GridResizeDirection.Rows,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        AutomationProperties.SetName(splitter, ViewModel.WorkspaceText("workspace.layout.splitter"));
        splitter.SetResourceReference(BackgroundProperty, "MdOutlineBrush");

        var firstSize = RequiredPaneSize(split.First);
        var secondSize = RequiredPaneSize(split.Second);
        if (horizontal)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = Star(split.Ratio), MinWidth = firstSize.Width });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Divider) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = Star(1 - split.Ratio), MinWidth = secondSize.Width });
            Grid.SetColumn(splitter, 1);
            Grid.SetColumn(second, 2);
        }
        else
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = Star(split.Ratio), MinHeight = firstSize.Height });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(Divider) });
            grid.RowDefinitions.Add(new RowDefinition { Height = Star(1 - split.Ratio), MinHeight = secondSize.Height });
            Grid.SetRow(splitter, 1);
            Grid.SetRow(second, 2);
        }

        void SaveRatio()
        {
            var firstExtent = horizontal ? grid.ColumnDefinitions[0].ActualWidth : grid.RowDefinitions[0].ActualHeight;
            var secondExtent = horizontal ? grid.ColumnDefinitions[2].ActualWidth : grid.RowDefinitions[2].ActualHeight;
            if (firstExtent + secondExtent <= 0 || _renderedSplit is null)
            {
                return;
            }

            var firstIds = split.First.EnumerateWorkspaces().ToArray();
            var secondIds = split.Second.EnumerateWorkspaces().ToArray();
            var changed = ResizeSplit(_renderedSplit.Root!, firstIds, secondIds, firstExtent / (firstExtent + secondExtent));
            _renderedSplit = WorkspaceLayout.FromRoot(changed);
            ViewModel.ApplyWorkspaceLayout(_renderedSplit);
        }

        void QueueRatioSave() => Dispatcher.InvokeAsync(SaveRatio, DispatcherPriority.Loaded);

        splitter.DragCompleted += (_, e) =>
        {
            if (!e.Canceled)
            {
                QueueRatioSave();
            }
        };
        splitter.KeyUp += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                QueueRatioSave();
            }
        };

        grid.Children.Add(first);
        grid.Children.Add(second);
        grid.Children.Add(splitter);
        return grid;
    }

    private ContentControl CreateWorkspaceContent(WorkspaceTabViewModel tab)
    {
        var content = new ContentControl
        {
            Content = tab.Page,
            Margin = (Thickness)FindResource("PageInset"),
        };
        AutomationProperties.SetName(content, tab.Title);
        return content;
    }

    private static GridLength Star(double value) => new(value, GridUnitType.Star);

    private static WorkspaceLayoutNode ResizeSplit(
        WorkspaceLayoutNode node,
        IReadOnlyList<WorkspaceId> first,
        IReadOnlyList<WorkspaceId> second,
        double ratio)
    {
        if (node is not WorkspaceSplitNode split)
        {
            return node;
        }

        if (split.First.EnumerateWorkspaces().SequenceEqual(first) &&
            split.Second.EnumerateWorkspaces().SequenceEqual(second))
        {
            return split.WithRatio(ratio);
        }

        return split.WithChildren(ResizeSplit(split.First, first, second, ratio),
            ResizeSplit(split.Second, first, second, ratio));
    }

    private bool FitsViewport(WorkspaceLayout layout)
    {
        if (layout.Root is not { } root)
        {
            return true;
        }

        var required = RequiredPaneSize(root);
        return SplitHost.ActualWidth >= required.Width && SplitHost.ActualHeight >= required.Height;
    }

    private static System.Windows.Size RequiredPaneSize(WorkspaceLayoutNode node)
    {
        if (node is not WorkspaceSplitNode split)
        {
            return new System.Windows.Size(PaneWidth, PaneHeight);
        }

        var first = RequiredPaneSize(split.First);
        var second = RequiredPaneSize(split.Second);
        return split.Orientation == WorkspaceSplitOrientation.Horizontal
            ? new System.Windows.Size(first.Width + Divider + second.Width, Math.Max(first.Height, second.Height))
            : new System.Windows.Size(Math.Max(first.Width, second.Width), first.Height + Divider + second.Height);
    }

    private static WorkspaceTabViewModel? WorkspaceFromMenu(object sender) =>
        (ItemsControl.ItemsControlFromItemContainer((MenuItem)sender) as ContextMenu)?.PlacementTarget is
            FrameworkElement { DataContext: WorkspaceTabViewModel tab } ? tab : null;

    private void OnWorkspaceTabLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListBoxItem { ContextMenu: null } item)
        {
            return;
        }

        var menu = new ContextMenu();
        void Add(string key, RoutedEventHandler click)
        {
            var action = new MenuItem { Header = ViewModel.WorkspaceText(key) };
            action.Click += click;
            menu.Items.Add(action);
        }

        Add("workspace.layout.splitHorizontal", OnSplitHorizontal);
        Add("workspace.layout.splitVertical", OnSplitVertical);
        Add("workspace.layout.single", OnSingleWorkspace);
        Add("workspace.layout.detach", OnDetachWorkspace);
        Add("workspace.layout.dock", OnDockWorkspace);
        menu.Opened += OnWorkspaceMenuOpened;
        item.ContextMenu = menu;
    }

    /// <summary>
    /// 右键用于指定“要被放到活动标签旁的工作区”。不能让 ListBox 的默认右键行为先改选目标，
    /// 否则活动项和目标项相同，Split 永远会被当作重复工作区拒绝。
    /// </summary>
    private void OnWorkspaceTabStripRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(WorkspaceTabs, source) is ListBoxItem
            {
                ContextMenu: { } menu,
                DataContext: WorkspaceTabViewModel,
            } target &&
            ViewModel.Dialogs.IsShellInteractive)
        {
            menu.PlacementTarget = target;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnWorkspaceMenuOpened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        if (menu.PlacementTarget is not FrameworkElement { DataContext: WorkspaceTabViewModel tab })
        {
            return;
        }

        var detached = ViewModel.DetachedWorkspaces.ContainsKey(tab.Id);
        ((MenuItem)menu.Items[0]).IsEnabled = ViewModel.TryPlanSplit(tab, WorkspaceSplitOrientation.Horizontal, out _);
        ((MenuItem)menu.Items[1]).IsEnabled = ViewModel.TryPlanSplit(tab, WorkspaceSplitOrientation.Vertical, out _);
        ((MenuItem)menu.Items[2]).IsEnabled = !detached && ViewModel.WorkspaceLayout.LeafCount > 1;
        ((MenuItem)menu.Items[3]).IsEnabled = !detached;
        ((MenuItem)menu.Items[4]).IsEnabled = detached;
    }

    private void OnSplitHorizontal(object sender, RoutedEventArgs e) =>
        _ = SplitWorkspaceAsync(sender, WorkspaceSplitOrientation.Horizontal);

    private void OnSplitVertical(object sender, RoutedEventArgs e) =>
        _ = SplitWorkspaceAsync(sender, WorkspaceSplitOrientation.Vertical);

    private async Task SplitWorkspaceAsync(object sender, WorkspaceSplitOrientation orientation)
    {
        if (WorkspaceFromMenu(sender) is not { } tab || !ViewModel.TryPlanSplit(tab, orientation, out var layout))
        {
            return;
        }

        if (!FitsViewport(layout))
        {
            if (ViewModel.Dialogs.IsShellInteractive)
            {
                await ViewModel.ShowWorkspaceSpaceMessageAsync().ConfigureAwait(true);
            }

            return;
        }

        ViewModel.ApplyWorkspaceLayout(layout);
        ViewModel.ActiveWorkspace = tab;
    }

    private void OnSingleWorkspace(object sender, RoutedEventArgs e)
    {
        if (WorkspaceFromMenu(sender) is { } tab)
        {
            ViewModel.ActiveWorkspace = tab;
            ViewModel.ApplyWorkspaceLayout(WorkspaceLayout.Single(tab.Id));
        }
    }

    private void OnDetachWorkspace(object sender, RoutedEventArgs e)
    {
        if (WorkspaceFromMenu(sender) is { } tab)
        {
            ViewModel.ActiveWorkspace = tab;
            ViewModel.DetachWorkspace(tab);
        }
    }

    private void OnDockWorkspace(object sender, RoutedEventArgs e)
    {
        if (WorkspaceFromMenu(sender) is { } tab)
        {
            ViewModel.DockWorkspace(tab);
        }
    }

    private void OpenDetachedWindow(WorkspaceTabViewModel tab, WorkspaceWindowPlacement? placement)
    {
        var content = CreateWorkspaceContent(tab);
        if (Content is FrameworkElement root)
        {
            content.SetBinding(LayoutTransformProperty, new System.Windows.Data.Binding(nameof(LayoutTransform))
            {
                Source = root,
            });
        }

        var window = new Window
        {
            Title = tab.Title,
            Owner = this,
            Content = content,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 900,
            Height = 680,
            MinWidth = PaneWidth,
            MinHeight = PaneHeight,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            ShowInTaskbar = false,
        };
        window.SetResourceReference(BackgroundProperty, "MdSurfaceBrush");
        window.SetResourceReference(FontFamilyProperty, "UiFontFamily");
        BindingOperations.SetBinding(window, IsEnabledProperty, new System.Windows.Data.Binding(nameof(DialogLayerViewModel.IsShellInteractive))
        {
            Source = ViewModel.Dialogs,
        });
        window.Activated += (_, _) =>
        {
            if (!_rendering)
            {
                ViewModel.ActiveWorkspace = tab;
            }
        };

        var closing = false;
        window.Closing += async (_, e) =>
        {
            if (_presentationClosed || !_workspaceWindows.ContainsKey(tab.Id))
            {
                return;
            }

            e.Cancel = true;
            if (closing || !ViewModel.Dialogs.IsShellInteractive)
            {
                return;
            }

            closing = true;
            try
            {
                if (ViewModel.NeedsWorkspaceCloseConfirmation(tab))
                {
                    Activate();
                }

                await ViewModel.CloseWorkspaceCommand.ExecuteAsync(tab);
                if (ViewModel.DetachedWorkspaces.ContainsKey(tab.Id))
                {
                    window.Activate();
                }
            }
            finally
            {
                closing = false;
            }
        };

        _workspaceWindows.Add(tab.Id, window);
        window.ShowActivated = false;
        window.Show();
        if (placement is { Width: > 0 and <= 16000, Height: > 0 and <= 16000 } && IsOnScreen(placement))
        {
            MoveWindow(window, placement);
        }

        void SavePlacement()
        {
            if (!_presentationClosed && window.WindowState == WindowState.Normal &&
                ReadPlacement(window) is { } current && IsOnScreen(current))
            {
                ViewModel.UpdateWorkspacePlacement(tab.Id, current);
            }
        }

        window.LocationChanged += (_, _) => SavePlacement();
        window.SizeChanged += (_, _) => SavePlacement();
        window.DpiChanged += (_, _) => Dispatcher.InvokeAsync(FitDetachedWindows, DispatcherPriority.Loaded);
        SavePlacement();
    }

    private void OnWorkspaceDisplaysChanged(object? sender, EventArgs e) =>
        Dispatcher.InvokeAsync(FitDetachedWindows, DispatcherPriority.Loaded);

    private void FitDetachedWindows()
    {
        if (_presentationClosed)
        {
            return;
        }

        var safeArea = Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
        foreach (var window in _workspaceWindows.Values)
        {
            if (window.WindowState != WindowState.Normal || ReadPlacement(window) is not { } placement ||
                IsOnScreen(placement))
            {
                continue;
            }

            var width = Math.Min(placement.Width, safeArea.Width);
            var height = Math.Min(placement.Height, safeArea.Height);
            MoveWindow(window, new WorkspaceWindowPlacement(
                safeArea.Left + (safeArea.Width - width) / 2,
                safeArea.Top + (safeArea.Height - height) / 2, width, height));
        }
    }

    private static bool IsOnScreen(WorkspaceWindowPlacement placement) => Screen.AllScreens.Any(screen =>
        placement.Left >= screen.WorkingArea.Left && placement.Top >= screen.WorkingArea.Top &&
        (long)placement.Left + placement.Width <= screen.WorkingArea.Right &&
        (long)placement.Top + placement.Height <= screen.WorkingArea.Bottom);

    private static WorkspaceWindowPlacement? ReadPlacement(Window window) =>
        GetWindowRect(new WindowInteropHelper(window).Handle, out var rect)
            ? new WorkspaceWindowPlacement(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top)
            : null;

    private static void MoveWindow(Window window, WorkspaceWindowPlacement placement) =>
        SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero, placement.Left, placement.Top,
            placement.Width, placement.Height, 0x0014); // SWP_NOZORDER | SWP_NOACTIVATE

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out WindowRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
