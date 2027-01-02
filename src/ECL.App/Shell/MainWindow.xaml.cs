// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Ecl.App.Services;
using Ecl.App.Views;

namespace Ecl.App.Shell;

public partial class MainWindow : Window
{
    private const int WmAppCommand = 0x0319;
    private const int AppCommandMediaNextTrack = 11;
    private const int AppCommandMediaPreviousTrack = 12;
    private const int AppCommandMediaStop = 13;
    private const int AppCommandMediaPlayPause = 14;
    private const int AppCommandMediaPlay = 46;
    private const int AppCommandMediaPause = 47;

    // 设计令牌读取失败时的保守回退值；正常路径始终读取 Theme.xaml 中的令牌。
    private const double FallbackSidebarWidth = 248;
    private const double FallbackInspectorWidth = 296;
    private const double FallbackRailIconWidth = 48;
    private const double FallbackMinimumWorkspaceWidth = 520;

    private bool _dialogHostAttached;
    private DownloadTasksWindow? _downloadTasksWindow;
    private HwndSource? _hwndSource;

    public MainWindow(ShellViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.DownloadTasks.OpenTasksWindow = OpenOrActivateDownloadTasksWindow;
        viewModel.BringMainWindowToFront = BringToFront;
        viewModel.CommandPalette.Opened += OnCommandPaletteOpened;
        InitializeWorkspacePresentation();
        PreviewKeyDown += OnPreviewKeyDown;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
        SizeChanged += OnSizeChanged;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        _hwndSource?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmAppCommand && ViewModel.MusicCloud.HasTrack)
        {
            var command = (int)(((long)lParam >> 16) & 0x0FFF);
            switch (command)
            {
                case AppCommandMediaPlayPause:
                case AppCommandMediaPlay when !ViewModel.MusicCloud.IsPlaying:
                case AppCommandMediaPause when ViewModel.MusicCloud.IsPlaying:
                    ViewModel.MusicCloud.TogglePlayPauseCommand.Execute(null);
                    handled = true;
                    break;
                case AppCommandMediaNextTrack when ViewModel.MusicCloud.CanNext:
                    ViewModel.MusicCloud.NextTrackCommand.Execute(null);
                    handled = true;
                    break;
                case AppCommandMediaPreviousTrack when ViewModel.MusicCloud.CanPrevious:
                    ViewModel.MusicCloud.PreviousTrackCommand.Execute(null);
                    handled = true;
                    break;
                case AppCommandMediaStop when ViewModel.MusicCloud.CanStop:
                    ViewModel.MusicCloud.StopCommand.Execute(null);
                    handled = true;
                    break;
            }
        }

        return IntPtr.Zero;
    }

    private ShellViewModel ViewModel => (ShellViewModel)DataContext;

    /// <summary>
    /// 弹窗宿主附加到主窗口后，统一弹窗才可用；在此之前调用方使用兼容路径。
    /// 隐藏到托盘再恢复会再次触发 Loaded，因此附加必须幂等（重复附加会让宿主计数失衡）。
    /// </summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateRailForWindowWidth(ActualWidth);

        if (_dialogHostAttached)
        {
            return;
        }

        _dialogHostAttached = true;
        ViewModel.Dialogs.AttachHost();
    }

    /// <summary>
    /// 窗口关闭时先关停弹窗层：打开的弹窗按 Closed 完成，等待中的嵌套消息循环退出，
    /// 然后才解除宿主关联，避免关闭流程被未完成的弹窗任务阻塞。
    /// </summary>
    private void OnClosed(object? sender, EventArgs e)
    {
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        if (_downloadTasksWindow is not null)
        {
            var window = _downloadTasksWindow;
            _downloadTasksWindow = null;
            window.Close();
        }

        DisposeWorkspacePresentation();
        ViewModel.Dialogs.Shutdown();
        if (_dialogHostAttached)
        {
            _dialogHostAttached = false;
            ViewModel.Dialogs.DetachHost();
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateRailForWindowWidth(e.NewSize.Width);

    /// <summary>
    /// ADR 0056 §4/验收：窄窗口优先折叠 Rail 展开面板，而不是把中央 Workspace 挤到不可用。
    /// 阈值由设计令牌推导；界面缩放通过内容 LayoutTransform 实现，先折算回 100% 逻辑宽度。
    /// 只隐藏面板，不改写用户保存的展开偏好。
    /// </summary>
    private void UpdateRailForWindowWidth(double windowWidth)
    {
        var scale = Content is FrameworkElement content && content.LayoutTransform is ScaleTransform transform
            ? Math.Max(transform.ScaleX, 0.01)
            : 1.0;
        var logicalWidth = windowWidth / scale;
        var threshold =
            ReadToken("SidebarWidth", FallbackSidebarWidth) +
            ReadToken("RailIconWidth", FallbackRailIconWidth) +
            ReadToken("InspectorWidth", FallbackInspectorWidth) +
            ReadToken("MinimumWorkspaceWidth", FallbackMinimumWorkspaceWidth);
        ViewModel.Rail.SetNarrowWindow(logicalWidth < threshold);
    }

    private double ReadToken(string key, double fallback) =>
        TryFindResource(key) is double value ? value : fallback;

    private void OpenOrActivateDownloadTasksWindow()
    {
        if (_downloadTasksWindow is not null)
        {
            if (_downloadTasksWindow.WindowState == WindowState.Minimized)
            {
                _downloadTasksWindow.WindowState = WindowState.Normal;
            }

            _downloadTasksWindow.Activate();
            return;
        }

        var window = new DownloadTasksWindow(ViewModel.DownloadTasks)
        {
            Owner = this,
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_downloadTasksWindow, window))
            {
                _downloadTasksWindow = null;
            }
        };
        _downloadTasksWindow = window;
        window.Show();
    }

    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void AnimatePageTransition()
    {
        if (PageHost.Content is null || !MotionSettings.TryBeginPageTransition(PageHost))
        {
            PageHost.Opacity = 1;
            PageHost.RenderTransform = Transform.Identity;
            return;
        }

        // 只做表现层转场：内容与 ViewModel 已由工作区切换决定，动画不参与生命周期。
        PageHost.Opacity = 0;
        var translate = new TranslateTransform(0, 6);
        PageHost.RenderTransform = translate;
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        PageHost.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, new Duration(MotionSettings.Normal)) { EasingFunction = easing });
        translate.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(6, 0, new Duration(MotionSettings.Normal)) { EasingFunction = easing });
    }

    /// <summary>
    /// 全局拖拽导入（instances.md §5.2）：接收能力不限于实例页面，
    /// 主动选择与拖拽共用同一个解析流程。
    /// </summary>
    private void OnFilesDropped(object sender, DragEventArgs e)
    {
        if (DataContext is not ShellViewModel viewModel
            || !e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetData(DataFormats.FileDrop) is not string[] files)
        {
            return;
        }

        e.Handled = true;
        _ = viewModel.HandleDroppedFilesAsync(files);
    }

    /// <summary>Ctrl+K 打开全局命令面板；Ctrl+1…9 直接激活对应导航目的地；其余快捷键由 XAML InputBindings 声明。</summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not ShellViewModel viewModel)
        {
            return;
        }

        if (e.Key == Key.Escape && viewModel.CommandPalette.IsOpen)
        {
            viewModel.CommandPalette.CloseCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (!ViewModel.Dialogs.IsShellInteractive || Keyboard.Modifiers != ModifierKeys.Control)
        {
            return;
        }

        if (e.Key == Key.K)
        {
            viewModel.CommandPalette.ToggleCommand.Execute(null);
            e.Handled = true;
            return;
        }

        var index = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 0,
            Key.D2 or Key.NumPad2 => 1,
            Key.D3 or Key.NumPad3 => 2,
            Key.D4 or Key.NumPad4 => 3,
            Key.D5 or Key.NumPad5 => 4,
            Key.D6 or Key.NumPad6 => 5,
            Key.D7 or Key.NumPad7 => 6,
            Key.D8 or Key.NumPad8 => 7,
            Key.D9 or Key.NumPad9 => 8,
            _ => -1,
        };

        if (index >= 0 && index < viewModel.NavigationItems.Count)
        {
            viewModel.SelectedNavigationItem = viewModel.NavigationItems[index];
            e.Handled = true;
        }
    }

    private void OnCommandPaletteOpened(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            CommandPaletteSearchBox.Focus();
            CommandPaletteSearchBox.SelectAll();
        });
    }

    private void OnCommandPaletteBackdropClick(object sender, MouseButtonEventArgs e) =>
        ViewModel.CommandPalette.CloseCommand.Execute(null);

    private void OnCommandPaletteKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                ViewModel.CommandPalette.MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                ViewModel.CommandPalette.MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                ViewModel.CommandPalette.ExecuteItemCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape:
                ViewModel.CommandPalette.CloseCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnCommandPaletteItemActivate(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.ListBoxItem item && item.DataContext is not null)
        {
            item.IsSelected = true;
            ViewModel.CommandPalette.ExecuteItemCommand.Execute(null);
            e.Handled = true;
        }
    }
}
