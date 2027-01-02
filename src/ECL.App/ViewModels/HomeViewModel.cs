// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Dialogs;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Services;
using Ecl.App.Shell.Output;
using Ecl.App.ViewModels.Home;
using Ecl.Configuration.Settings;
using Ecl.Core.Localization;
using Ecl.Minecraft.Launch;

namespace Ecl.App.ViewModels;

/// <summary>
/// 主页（home.md）：启动卡、中央实例切换栏，以及下方账号 / 入口卡片 / Multiplayer 三个等高区域。
///
/// 边界：
/// - 主页不是实例工作区：实例创建、复制、目录导入、模组与内容管理仍属于实例页、下载中心与实例工作区。
/// - 启动卡只呈现一次启动的真实流程与结果；启动状态按实例持久化（<see cref="ILaunchStatusStore"/>）。
/// - 账号区域只管理 ECL 全局账户注册表与当前默认账号，不在实例工作区复制第二套账号列表。
/// - 主页只链接已存在的目标；日志入口携带准确 SessionId（logs.md §7.1）。
/// </summary>
public sealed partial class HomeViewModel : ObservableObject
{
    /// <summary>主页 Multiplayer 区域只服务这一个 Addition（home.md §5.3）。</summary>
    public const string MultiplayerAdditionId = "ecl.multiplayer";
    public const string MusicPlayerAdditionId = "ecl.music-player";
    public const string PerformanceProfilerAdditionId = "ecl.performance-profiler";
    public const string PerformanceMonitorAdditionId = "ecl.performance-monitor";

    private readonly IAdditionsService _additions;
    private readonly ICoreAudioPlaybackService? _audioPlayback;
    private readonly ILocalizer _localizer;
    private readonly Dispatcher _dispatcher;
    private readonly IDialogEngine _dialogEngine;
    private AccountItemViewModel? _observedAccount;

    public HomeViewModel(
        InstancesViewModel launcher,
        ILaunchService launchService,
        ILaunchStatusStore launchStatuses,
        IHomeLayoutStore layoutStore,
        AppLogBuffer logBuffer,
        IAdditionsService additions,
        ILocalizer localizer,
        ISettingsService settings,
        Dispatcher dispatcher,
        IDialogEngine dialogEngine,
        ICoreAudioPlaybackService? audioPlayback = null)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(dialogEngine);

        Launcher = launcher;
        _additions = additions;
        _audioPlayback = audioPlayback;
        _localizer = localizer;
        _dispatcher = dispatcher;
        _dialogEngine = dialogEngine;

        Launch = new HomeLaunchCardViewModel(
            new InstancesLaunchHost(launcher),
            launchService,
            launchStatuses,
            settings,
            logBuffer,
            localizer,
            dispatcher);
        Switcher = new HomeInstanceSwitcherViewModel(
            new InstancesInstanceSource(launcher),
            layoutStore,
            localizer);
        Launch.PropertyChanged += OnLaunchPropertyChanged;
        Launcher.PropertyChanged += OnLauncherPropertyChanged;
        Launcher.Accounts.CollectionChanged += (_, _) => RaiseAccountStateChanged();
        ObserveSelectedAccount(Launcher.SelectedAccount);
        _additions.StateChanged += OnAdditionsStateChanged;
        if (_audioPlayback is not null)
        {
            _audioPlayback.StateChanged += OnAudioStateChanged;
        }

        RefreshMultiplayerState();
        RefreshExtensionHighlights();
    }

    /// <summary>共享的实例与账户状态（主页与实例页使用同一份来源，不复制第二套）。</summary>
    public InstancesViewModel Launcher { get; }

    public HomeLaunchCardViewModel Launch { get; }

    public HomeInstanceSwitcherViewModel Switcher { get; }

    public ObservableCollection<AccountItemViewModel> Accounts => Launcher.Accounts;

    /// <summary>由主窗口注入页面导航行为，避免主页依赖主窗口 ViewModel。</summary>
    public Action<string>? Navigate { get; set; }

    /// <summary>打开指定实例的工作区。</summary>
    public Action<string>? OpenInstanceWorkspace { get; set; }

    /// <summary>打开设置中心的扩展管理页（Multiplayer 卡片的管理入口）。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    /// <summary>打开工具中心指定扩展，并携带当前选中实例的 ID（若存在）。</summary>
    public Action<string, string?>? OpenToolForInstance { get; set; }

    [ObservableProperty]
    private string _homeProfilerBadgeText = string.Empty;

    [ObservableProperty]
    private string _homeProfilerDetailText = string.Empty;

    [ObservableProperty]
    private string _homeMusicTitle = string.Empty;

    [ObservableProperty]
    private string _homeMusicStateText = string.Empty;

    [ObservableProperty]
    private string _homeMusicToggleText = string.Empty;

    [ObservableProperty]
    private bool _showHomeMusicToggle;

    [ObservableProperty]
    private string _homeMusicInstalledBadgeText = string.Empty;

    /// <summary>
    /// 窄窗口（例如 1080×720 且侧栏与 Inspector 同时展开）下的紧凑布局：
    /// 三个下方区域改为纵向排列并保持等高，实例切换栏改为两列，避免文字被裁切到不可读。
    /// 由视图在尺寸变化时设置；布局偏好不进入持久化状态。
    /// </summary>
    [ObservableProperty]
    private bool _isCompactLayout;

    [ObservableProperty]
    private string _multiplayerStatus = string.Empty;

    [ObservableProperty]
    private string _multiplayerDetail = string.Empty;

    [ObservableProperty]
    private bool _showMultiplayerManagement;

    public bool HasAccount => Launcher.SelectedAccount is not null;

    public string CurrentAccountName => Launcher.SelectedAccount?.Model.Name ?? _localizer.Get("home.account.none");

    public string CurrentAccountTypeText => Launcher.SelectedAccount?.TypeText ?? string.Empty;

    public ImageSource? CurrentSkinImage => Launcher.SelectedAccount?.SkinImage;

    public ImageSource? CurrentFullSkinImage => Launcher.SelectedAccount?.FullSkinImage;

    public bool HasCurrentFullSkin => CurrentFullSkinImage is not null;

    public bool IsCurrentSkinSlim => Launcher.SelectedAccount?.SkinModel == Ecl.Auth.AccountSkinModel.Slim;

    public string CurrentAvatarHint => Launcher.SelectedAccount?.AvatarHint
                                       ?? _localizer.Get("home.account.avatar.noAccount");

    public bool HasAccounts => Accounts.Count > 0;

    public string AvatarPlaceholder => "?";

    public string SwitcherTitle => _localizer.Get("home.switcher.title");

    public string OpenWorkspaceText => _localizer.Get("home.entry.workspace");

    public string OpenWorkspaceDescription => _localizer.Get("home.entry.workspaceDesc");

    public string OpenDownloadsText => _localizer.Get("home.entry.downloads");

    public string OpenDownloadsDescription => _localizer.Get("home.entry.downloadsDesc");

    public string MultiplayerTitle => _localizer.Get("home.multiplayer.title");

    public string MultiplayerSubtitle => _localizer.Get("home.multiplayer.subtitle");

    public string MultiplayerDescription => _localizer.Get("home.multiplayer.description");

    public string MultiplayerManageText => _localizer.Get("home.multiplayer.manage");

    public string OpenAccountManagerText => _localizer.Get("home.account.open");

    public async Task InitializeAsync()
    {
        // 先建立排列骨架：实例列表随后由 Shell 初始化，CollectionChanged 会把它对齐进来。
        Switcher.Load();
        Launch.Bind(Launcher.SelectedInstance);
        RefreshMultiplayerState();
        RefreshExtensionHighlights();
        RaiseAccountStateChanged();
        await Task.CompletedTask;
    }

    /// <summary>重新进入主页时刷新（启动可能由实例页或 CLI 发起）。</summary>
    public void Activate()
    {
        Switcher.Load();
        Launch.Activate();
        RefreshMultiplayerState();
        RefreshExtensionHighlights();
        RaiseAccountStateChanged();
    }

    /// <summary>重新进入主页时从磁盘重新对账实例；外部删除/移动后不能继续显示旧卡片。</summary>
    public async Task ActivateAsync(CancellationToken cancellationToken = default)
    {
        await Switcher.RefreshAsync(cancellationToken).ConfigureAwait(true);
        Launch.Activate();
        RefreshMultiplayerState();
        RefreshExtensionHighlights();
        RaiseAccountStateChanged();
    }

    /// <summary>
    /// 账号选择与管理在统一 Dialog Engine 中显示（ADR 0052 / 0070）。弹窗内容直接绑定共享的账户状态，
    /// 因此离线、Microsoft 与 Authlib 的原有添加/编辑/移除流程及其结果都不需要复制。
    /// </summary>
    [RelayCommand]
    private async Task OpenAccountManagerAsync()
    {
        try
        {
            await _dialogEngine.ShowAsync(new DialogRequest
            {
                Title = _localizer.Get("home.account.dialog.title"),
                Content = new AccountManagerDialogViewModel(Launcher, _localizer),
                MinWidth = 540,
                MaxWidth = 640,
                MinHeight = 360,
                MaxHeight = 700,
                InitialFocus = DialogInitialFocus.FirstFocusable,
            }).ConfigureAwait(true);
        }
        catch (DialogHostUnavailableException)
        {
            Launcher.StatusMessage = _localizer.Get("instances.dialogUnavailable");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Launcher.StatusMessage = _localizer.Get("home.account.dialog.failed", exception.Message);
        }
    }

    [RelayCommand]
    private void OpenWorkspace()
    {
        if (Launcher.SelectedInstance is { } instance)
        {
            OpenInstanceWorkspace?.Invoke(instance.Model.Id);
            return;
        }

        Navigate?.Invoke("instances");
    }

    [RelayCommand]
    private void OpenDownloads() => Navigate?.Invoke("download");

    [RelayCommand]
    private void OpenInstances() => Navigate?.Invoke("instances");

    [RelayCommand]
    private void OpenMultiplayerManagement()
    {
        if (ShowMultiplayerManagement)
        {
            OpenAdditionsManagement?.Invoke();
        }
    }

    [RelayCommand]
    private void OpenHomeTool(string? toolKey)
    {
        if (string.IsNullOrWhiteSpace(toolKey))
        {
            return;
        }

        if (string.Equals(toolKey, "tools", StringComparison.Ordinal))
        {
            Navigate?.Invoke("tools");
            return;
        }

        OpenToolForInstance?.Invoke(toolKey, Launcher.SelectedInstance?.Model.Id);
    }

    [RelayCommand]
    private async Task ToggleHomeMusicAsync()
    {
        if (_audioPlayback is null)
        {
            OpenToolForInstance?.Invoke("music-player", Launcher.SelectedInstance?.Model.Id);
            return;
        }

        var snapshot = _audioPlayback.GetSnapshot();
        if (string.Equals(snapshot.State, "playing", StringComparison.OrdinalIgnoreCase))
        {
            var paused = await _audioPlayback.QuickPauseAsync().ConfigureAwait(true);
            if (paused.IsSuccess)
            {
                ApplyAudioSnapshot(paused.Value!);
            }

            return;
        }

        if (snapshot.HasTrack)
        {
            var resumed = await _audioPlayback.QuickResumeAsync().ConfigureAwait(true);
            if (resumed.IsSuccess)
            {
                ApplyAudioSnapshot(resumed.Value!);
            }

            return;
        }

        OpenToolForInstance?.Invoke("music-player", Launcher.SelectedInstance?.Model.Id);
    }

    private void OnAdditionsStateChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
        {
            RefreshMultiplayerState();
            RefreshExtensionHighlights();
        }
        else
        {
            _dispatcher.BeginInvoke(() =>
            {
                RefreshMultiplayerState();
                RefreshExtensionHighlights();
            });
        }
    }

    private void OnAudioStateChanged(object? sender, CoreAudioPlaybackSnapshot snapshot)
    {
        if (_dispatcher.CheckAccess())
        {
            ApplyAudioSnapshot(snapshot);
        }
        else
        {
            _dispatcher.BeginInvoke(() => ApplyAudioSnapshot(snapshot));
        }
    }

    [ObservableProperty]
    private bool _showExtensionsWorkbench;

    private void RefreshExtensionHighlights()
    {
        var profilerReady = false;
        var monitorReady = false;
        var musicReady = false;
        try
        {
            var load = _additions.LoadState();
            if (!load.IsCorrupt)
            {
                foreach (var item in load.Document.Additions)
                {
                    if (!item.Enabled)
                    {
                        continue;
                    }

                    if (string.Equals(item.Id.Value, PerformanceProfilerAdditionId, StringComparison.Ordinal))
                    {
                        profilerReady = true;
                    }
                    else if (string.Equals(item.Id.Value, PerformanceMonitorAdditionId, StringComparison.Ordinal))
                    {
                        monitorReady = true;
                    }
                    else if (string.Equals(item.Id.Value, MusicPlayerAdditionId, StringComparison.Ordinal))
                    {
                        musicReady = true;
                    }
                }
            }
        }
        catch (Exception)
        {
            // 状态读取异常时保持安全默认展示。
        }

        HomeProfilerBadgeText = profilerReady || monitorReady
            ? _localizer.Get("home.extensions.status.ready")
            : _localizer.Get("home.extensions.status.notInstalled");
        HomeProfilerDetailText = profilerReady && monitorReady
            ? _localizer.Get("home.extensions.profiler.bothReady")
            : profilerReady || monitorReady
                ? _localizer.Get("home.extensions.profiler.partialReady")
                : _localizer.Get("home.extensions.profiler.desc");

        HomeMusicInstalledBadgeText = musicReady
            ? _localizer.Get("home.extensions.status.ready")
            : _localizer.Get("home.extensions.status.notInstalled");
        ShowExtensionsWorkbench = profilerReady || monitorReady || musicReady;

        ApplyAudioSnapshot(_audioPlayback?.GetSnapshot() ?? new CoreAudioPlaybackSnapshot("stopped", null, 0.8, 0, 0, false));
    }

    private void ApplyAudioSnapshot(CoreAudioPlaybackSnapshot snapshot)
    {
        var playing = string.Equals(snapshot.State, "playing", StringComparison.OrdinalIgnoreCase);
        var paused = string.Equals(snapshot.State, "paused", StringComparison.OrdinalIgnoreCase);
        HomeMusicTitle = string.IsNullOrWhiteSpace(snapshot.TrackTitle)
            ? _localizer.Get("music.cloud.idleTitle")
            : snapshot.TrackTitle.Trim();
        HomeMusicStateText = playing
            ? _localizer.Get("music.cloud.state.playing")
            : paused
                ? _localizer.Get("music.cloud.state.paused")
                : _localizer.Get("home.extensions.music.desc");
        HomeMusicToggleText = playing
            ? _localizer.Get("music.cloud.pause")
            : snapshot.HasTrack
                ? _localizer.Get("music.cloud.play")
                : _localizer.Get("home.extensions.music.openPlayer");
        ShowHomeMusicToggle = playing || snapshot.HasTrack;
    }

    private void OnLauncherPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(InstancesViewModel.SelectedInstance):
                Launch.Bind(Launcher.SelectedInstance);
                break;
            case nameof(InstancesViewModel.SelectedAccount):
                ObserveSelectedAccount(Launcher.SelectedAccount);
                RaiseAccountStateChanged();
                break;
        }
    }

    private void OnLaunchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HomeLaunchCardViewModel.IsLaunching))
        {
            // 启动进行中禁止在主页切换实例：主页只呈现一个实例的启动状态（home.md §3.4）。
            Switcher.CanSwitch = !Launch.IsLaunching;
        }
    }

    private void RaiseAccountStateChanged()
    {
        OnPropertyChanged(nameof(HasAccount));
        OnPropertyChanged(nameof(CurrentAccountName));
        OnPropertyChanged(nameof(CurrentAccountTypeText));
        OnPropertyChanged(nameof(CurrentSkinImage));
        OnPropertyChanged(nameof(CurrentFullSkinImage));
        OnPropertyChanged(nameof(HasCurrentFullSkin));
        OnPropertyChanged(nameof(IsCurrentSkinSlim));
        OnPropertyChanged(nameof(CurrentAvatarHint));
        OnPropertyChanged(nameof(HasAccounts));
    }

    private void ObserveSelectedAccount(AccountItemViewModel? account)
    {
        if (ReferenceEquals(_observedAccount, account))
        {
            return;
        }

        if (_observedAccount is not null)
        {
            _observedAccount.PropertyChanged -= OnSelectedAccountPropertyChanged;
        }

        _observedAccount = account;
        if (_observedAccount is not null)
        {
            _observedAccount.PropertyChanged += OnSelectedAccountPropertyChanged;
        }
    }

    private void OnSelectedAccountPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AccountItemViewModel.SkinImage)
            or nameof(AccountItemViewModel.FullSkinImage)
            or nameof(AccountItemViewModel.SkinModel)
            or nameof(AccountItemViewModel.AvatarHint)
            or nameof(AccountItemViewModel.IsDefault))
        {
            RaiseAccountStateChanged();
        }
    }

    /// <summary>
    /// Multiplayer 卡片状态（home.md §5.3）。只陈述能核实的事实：
    /// 当前没有可验证的正式发布资产，因此不提供安装操作；已安装的本地版本按集成状态如实呈现，
    /// 但 Addition Runtime 还没有可打开的功能入口，所以不伪造目标页面。
    /// </summary>
    private void RefreshMultiplayerState()
    {
        InstalledAddition? installed = null;
        try
        {
            var load = _additions.LoadState();
            installed = load.Document.Additions.FirstOrDefault(addition =>
                string.Equals(addition.Id.Value, MultiplayerAdditionId, StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 扩展状态读取失败不能变成虚假的“未安装”或“已安装”。
            MultiplayerStatus = _localizer.Get("home.multiplayer.stateUnknown");
            MultiplayerDetail = exception.Message;
            ShowMultiplayerManagement = false;
            return;
        }

        if (installed is null)
        {
            MultiplayerStatus = _localizer.Get("home.multiplayer.notReleased");
            MultiplayerDetail = _localizer.Get("home.multiplayer.notReleasedHint");
            ShowMultiplayerManagement = false;
            return;
        }

        ShowMultiplayerManagement = true;
        if (!installed.Enabled)
        {
            MultiplayerStatus = _localizer.Get("home.multiplayer.disabled", installed.Version.ToString());
            MultiplayerDetail = _localizer.Get("home.multiplayer.disabledHint");
            return;
        }

        var apiVersion = AdditionCoreApi.Version;
        var minimum = installed.CoreApiMin;
        var maximum = installed.CoreApiMax;
        var compatible = (minimum is null || apiVersion.CompareTo(minimum) >= 0)
                         && (maximum is null || apiVersion.CompareTo(maximum) <= 0);
        if (!compatible)
        {
            MultiplayerStatus = _localizer.Get("home.multiplayer.incompatible", installed.Version.ToString());
            MultiplayerDetail = _localizer.Get(
                "home.multiplayer.incompatibleHint",
                $"{minimum?.ToString() ?? "-"} – {maximum?.ToString() ?? "-"}",
                apiVersion.ToString());
            return;
        }

        MultiplayerStatus = _localizer.Get("home.multiplayer.installed", installed.Version.ToString());
        MultiplayerDetail = _localizer.Get("home.multiplayer.noEntry");
    }
}
