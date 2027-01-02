// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Dialogs;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Services;
using Ecl.App.Services.Downloads;
using Ecl.App.Services.Notifications;
using Ecl.App.Shell.Inspector;
using Ecl.App.Shell.Notifications;
using Ecl.App.Shell.Output;
using Ecl.App.Shell.RunningGames;
using Ecl.App.ViewModels;
using Ecl.App.ViewModels.Settings;
using Ecl.App.Workspace;
using Ecl.App.Workspace.ViewModels;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Core.Storage;
using Ecl.Core.Workspace;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Mods;
using Ecl.Minecraft.Storage;
using Microsoft.Extensions.Logging;

namespace Ecl.App.Shell;

/// <summary>
/// Application Shell 的 ViewModel：全局导航、工作区标签、Inspector、Output/Task 面板与弹窗层的组合。
/// 工作区身份与生命周期由 <see cref="IWorkspaceHost"/> 持有；这里只保存页面 ViewModel 与呈现状态。
/// 宿主状态变化通过 <see cref="IWorkspaceChangeSource"/> 推送，不轮询。
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly IWorkspaceHost _workspaces;
    private readonly IAppPaths _paths;
    private readonly IWorkspaceService _workspaceService;
    private readonly IDialogEngine _dialogs;
    private readonly ILocalizer _localizer;
    private readonly ILogger<ShellViewModel> _logger;
    private readonly INotificationService? _notificationService;
    private readonly IExternalInstanceImportService? _externalImport;
    private readonly IAdditionsService? _additionsService;
    private readonly IExternalLinkService _externalLinks;
    private readonly RunningGamesViewModel? _runningGames;
    private readonly bool _ownsMusicCloud;
    private readonly HomeViewModel _home;
    private readonly DownloadViewModel _download;
    private readonly InstancesViewModel _instances;
    private readonly LogSessionsViewModel _logs;
    private readonly ModsPageFactory _modsFactory;
    private readonly SettingsViewModel _settings;
    private readonly ToolsViewModel _tools;
    private readonly StorageViewModel _storage;
    private readonly Ecl.App.ViewModels.Security.SecurityViewModel _security;
    private readonly AboutViewModel _about;
    private readonly StorageAnalysisService _storageAnalysis;
    private readonly IMemoryPressureMonitor _memoryPressure;
    private readonly InstanceModifyPageFactory _modifyFactory;
    private readonly ContentPackPageFactory _contentPackFactory;
    private readonly DataPackPageFactory _dataPackFactory;
    private readonly ScreenshotPageFactory _screenshotFactory;
    private readonly SchematicPageFactory _schematicFactory;
    private readonly ExportPageFactory _exportFactory;
    private readonly IReadOnlyList<string> _navigationKeys;
    private readonly IDisposable _workspaceChanges;
    private readonly List<WorkspaceId> _tabHistory = [];
    private readonly SynchronizationContext? _ownerContext;
    private const int MaxTabHistoryDepth = 32;
    private object? _activePage;
    private WorkspaceId? _previousWorkspaceId;
    private bool _suppressNavigation;
    private bool _navigatingBack;

    public ShellViewModel(
        HomeViewModel home,
        DownloadViewModel download,
        InstancesViewModel instances,
        StorageViewModel storage,
        StorageAnalysisService storageAnalysis,
        ModsPageFactory modsFactory,
        InstanceModifyPageFactory modifyFactory,
        ContentPackPageFactory contentPackFactory,
        DataPackPageFactory dataPackFactory,
        ScreenshotPageFactory screenshotFactory,
        SchematicPageFactory schematicFactory,
        ExportPageFactory exportFactory,
        SettingsViewModel settings,
        LogSessionsViewModel logSessions,
        ToolsViewModel tools,
        Ecl.App.ViewModels.Security.SecurityViewModel security,
        AboutViewModel about,
        InspectorViewModel inspector,
        AuxiliaryRailViewModel rail,
        OutputPanelViewModel output,
        DialogLayerViewModel dialogLayer,
        NotificationHostViewModel notifications,
        IMemoryPressureMonitor memoryPressure,
        IWorkspaceHost workspaces,
        IWorkspaceService workspaceService,
        IDialogEngine dialogs,
        IAppPaths paths,
        ILocalizer localizer,
        ILogger<ShellViewModel> logger,
        RunningGamesViewModel? runningGames = null,
        IDownloadTaskManager? downloadTasks = null,
        MusicCloudViewModel? musicCloud = null,
        INotificationService? notificationService = null,
        IExternalInstanceImportService? externalImport = null,
        IAdditionsService? additionsService = null,
        IExternalLinkService? externalLinks = null)
    {
        _home = home;
        _about = about;
        _notificationService = notificationService;
        _externalImport = externalImport;
        _additionsService = additionsService;
        _externalLinks = externalLinks ?? new ExternalLinkService();
        CommandPalette = new CommandPaletteViewModel(BuildCommandPaletteItems);
        _download = download;
        _instances = instances;
        _logs = logSessions;
        _modsFactory = modsFactory;
        _modifyFactory = modifyFactory;
        _contentPackFactory = contentPackFactory;
        _dataPackFactory = dataPackFactory;
        _screenshotFactory = screenshotFactory;
        _schematicFactory = schematicFactory;
        _exportFactory = exportFactory;
        _settings = settings;
        _tools = tools;
        _storage = storage;
        _security = security;
        _storageAnalysis = storageAnalysis;
        _memoryPressure = memoryPressure;
        _localizer = localizer;
        _logger = logger;
        _runningGames = runningGames;
        DownloadTasks = downloadTasks ?? new DownloadTaskManager(localizer);
        DownloadTasks.OpenInstanceDetail = OpenInstanceDownloadDetail;
        _ownsMusicCloud = musicCloud is null;
        MusicCloud = musicCloud ?? new MusicCloudViewModel(localizer);
        MusicCloud.OpenMusicPlayer = () => _ = OpenToolByKeyInWorkspaceAsync("music-player", instanceId: null);
        MusicCloud.OpenAdditionsManagement = OpenAdditionsManagement;
        _workspaces = workspaces;
        _workspaces.LayoutChanged += OnHostLayoutChanged;
        _workspaceService = workspaceService;
        _paths = paths;
        _dialogs = dialogs;

        Inspector = inspector;
        Rail = rail;
        Output = output;
        Dialogs = dialogLayer;
        Notifications = notifications;
        // 通知点击复用 Shell 的统一目的地解析；通知层不自行构造导航。
        notifications.Navigate = ActivateDestination;

        var primaryGroup = localizer.Get("nav.group.primary");
        var toolGroup = localizer.Get("nav.group.tools");
        NavigationItems =
        [
            new ShellNavigationItem("home", "home", localizer.Get("nav.home"), primaryGroup, home),
            new ShellNavigationItem("instances", "instances", localizer.Get("nav.instances"), primaryGroup, instances),
            new ShellNavigationItem("download", "download", localizer.Get("nav.download"), primaryGroup, download),
            new ShellNavigationItem("settings", "settings", localizer.Get("nav.settings"), primaryGroup, settings),
            new ShellNavigationItem("tools", "tools", localizer.Get("nav.tools"), toolGroup, tools),
            new ShellNavigationItem("storage", "storage", localizer.Get("nav.storage"), toolGroup, storage),
            new ShellNavigationItem("logs", "logs", localizer.Get("nav.logs"), toolGroup, logSessions),
            // 维护者 D4-1：安全区域作为独立一级目的地；承载安全中心与状态中心。
            new ShellNavigationItem("security", "security", localizer.Get("nav.security"), toolGroup, _security),
            new ShellNavigationItem("about", "about", localizer.Get("nav.about"), toolGroup, about),
        ];

        NavigationView = CollectionViewSource.GetDefaultView(NavigationItems);
        NavigationView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ShellNavigationItem.Group)));

        _navigationKeys = NavigationItems.Select(item => item.Key).ToArray();

        Inspector.CloseWorkspaceCommand = CloseActiveWorkspaceCommand;

        // ADR 0056 §2/§5：Rail 的 Tools 模式只发现和启动工具，完整内容进入中央 Workspace；
        // 工具清单本身由 Rail 复用 ToolsViewModel 的同一登记结果。
        Rail.OpenToolInWorkspace = OpenToolInWorkspaceAsync;
        Rail.OpenToolsCenter = () => ActivateDestination("tools");

        _home.Navigate = key => ActivateDestination(key);
        _home.OpenInstanceWorkspace = instanceId => OpenInstanceWorkspace(instanceId);
        // home.md §3.3 + logs.md §7.1：错误日志入口打开同一个 Logs Workspace 并传入准确 SessionId。
        _home.Launch.OpenLogSession = OpenLogSession;
        // logs.md §7.2：实例工作区快捷入口打开同一个 Logs Workspace 并按实例筛选。
        _logs.InspectorSelectionChanged += OnLogsInspectorSelectionChanged;
        // 日志工作区「用诊断引擎分析此会话」：只传实例与会话标识，不传日志正文。
        _logs.OpenDiagnosis = (instanceId, sessionId) => _ = OpenDiagnosisForSessionAsync(instanceId, sessionId);
        // 日志工作区崩溃自动诊断的一键修复跳转委托。
        _logs.OpenInstanceRuntimeSettings = instanceId => OpenInstanceSubPage(instanceId, InstanceWorkspacePageKeys.BasicInfo);
        _logs.OpenJavaSettings = () =>
        {
            ActivateDestination("settings");
            _settings.Navigation.TryActivate(SettingsPageKeys.Java);
        };
        _logs.OpenInstanceModsBisect = instanceId => OpenInstanceSubPage(instanceId, InstanceWorkspacePageKeys.Mods);
        _logs.OpenDependencySearch = OpenModBrowser;
        _logs.OpenInstanceShaders = instanceId => OpenInstanceSubPage(instanceId, InstanceWorkspacePageKeys.Shaders);
        // 配方图鉴导出的模块化机械 .nbt 一键直达投影预览扩展并检查结构。
        foreach (var tool in _tools.Tools)
        {
            if (tool.Content is RecipeExplorerPageViewModel recipeExplorer)
            {
                recipeExplorer.OpenInSchematicPreview = (instanceId, relativePath) =>
                    _ = OpenSchematicFromRecipeExplorerAsync(instanceId, relativePath);
            }
        }
        // home.md §5.3：Multiplayer 卡片的管理入口进入设置 → 扩展管理。
        _home.OpenAdditionsManagement = OpenAdditionsManagement;
        // 主页扩展快捷卡片进入统一工具中心并自动带入当前选中实例上下文。
        _home.OpenToolForInstance = (toolKey, instanceId) => _ = OpenToolByKeyInWorkspaceAsync(toolKey, instanceId);
        _instances.OpenWebUrlAsync = OpenWebUrlAsync;
        // tools 目的地的扩展区域与管理入口进入设置 → 扩展管理；打开工具直接进独立中央 Workspace 标签。
        _tools.OpenAdditionsManagement = OpenAdditionsManagement;
        _tools.OpenAdditionInManagement = OpenAdditionInManagement;
        _tools.OpenToolInWorkspace = OpenToolInWorkspaceAsync;
        if (_settings.AdditionsPage is { } settingsAdditions)
        {
            settingsAdditions.CanOpenToolByAdditionId = addId =>
                _tools.Tools.Any(t => string.Equals(t.AdditionId, addId, StringComparison.OrdinalIgnoreCase));
            settingsAdditions.OpenInstalledToolByAdditionId = addId =>
            {
                var found = _tools.Tools.FirstOrDefault(t => string.Equals(t.AdditionId, addId, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                {
                    _ = OpenToolInWorkspaceAsync(found);
                }
            };
        }
        foreach (var tool in _tools.Tools)
        {
            if (tool.Content is Stage2AdditionPageViewModel stage2)
            {
                var targetId = stage2.AdditionId.Value;
                stage2.OpenAdditionsManagement = () => OpenAdditionInManagement(targetId);
            }
            else if (tool.Content is VanillaToolkitPageViewModel toolkitPage)
            {
                var targetId = tool.AdditionId ?? VanillaToolkitPageViewModel.DataAdditionId.Value;
                toolkitPage.OpenAdditionsManagement = () => OpenAdditionInManagement(targetId);
            }
            else if (tool.Content is DiagnosticEnginePageViewModel diagPage)
            {
                diagPage.OpenAdditionsManagement = () => OpenAdditionInManagement(DiagnosticEnginePageViewModel.EngineAdditionId.Value);
            }
            else if (tool.Content is KnowledgeBasePageViewModel kbPage)
            {
                kbPage.OpenAdditionsManagement = () => OpenAdditionInManagement(KnowledgeBasePageViewModel.DataAdditionId.Value);
            }
            else if (tool.Content is PerformanceMonitorPageViewModel perfMonPage)
            {
                perfMonPage.OpenAdditionsManagement = () => OpenAdditionInManagement(PerformanceMonitorPageViewModel.MonitorAdditionId.Value);
            }
            else if (tool.Content is PerformanceProfilerPageViewModel perfProfPage)
            {
                perfProfPage.OpenAdditionsManagement = () => OpenAdditionInManagement(PerformanceProfilerPageViewModel.ProfilerAdditionId.Value);
            }
            else if (tool.Content is NetworkDiagnosticsPageViewModel netDiagPage)
            {
                netDiagPage.OpenAdditionsManagement = () => OpenAdditionInManagement(NetworkDiagnosticsPageViewModel.NetworkAdditionId.Value);
            }
            else if (tool.Content is NbtExplorerPageViewModel nbtPage)
            {
                nbtPage.OpenAdditionsManagement = () => OpenAdditionInManagement(NbtExplorerPageViewModel.NbtAdditionId.Value);
            }
            else if (tool.Content is GitHubProjectCenterPageViewModel ghPage)
            {
                ghPage.OpenAdditionsManagement = () => OpenAdditionInManagement(GitHubProjectCenterPageViewModel.GitHubAdditionId.Value);
                ghPage.NotifyAuthConnected = statusText =>
                {
                    PublishToast(
                        _localizer.Get("additions.github.auth.title"),
                        statusText,
                        AppNotificationSeverity.Success);
                    BringMainWindowToFront?.Invoke();
                };
            }
        }
        // 关于页的「项目协作」未安装扩展时同样进入扩展管理，不跳转 GitHub 网页替代。
        about.OpenAdditionsManagement = OpenAdditionsManagement;
        instances.GetModHealthSummary = modsFactory.DescribeHealthAsync;
        modsFactory.OpenModBrowser = OpenModBrowser;
        contentPackFactory.OpenPackBrowser = OpenPackBrowser;
        dataPackFactory.OpenDatapackBrowser = OpenDatapackBrowser;
        instances.OpenModpackDeployment = OpenModpackDeploymentAsync;
        download.InstanceVersion.InstanceCreated = async instanceId =>
        {
            // 新建实例成功后立即出现在实例列表（Home 启动卡与实例页共用同一集合）。
            await _instances.ReloadInstanceAsync(instanceId).ConfigureAwait(true);
        };
        _exportFactory.OpenFolder = OpenExportFolder;
        instances.NavigateToDetails = instanceId => OpenInstanceWorkspace(instanceId);
        instances.NavigateBackFromDetails = NavigateToInstances;
        if (_settings.StoragePage is { } storageSettingsPage)
        {
            // 设置 → 存储与路径的「管理存储空间」跳转到既有存储中心；
            // 设置页不重复实现清理（settings-storage-paths.md §8）。
            storageSettingsPage.OpenStorage = OpenStorageCenter;
        }

        if (_settings.GeneralPage is { } generalSettingsPage)
        {
            // 设置 → 常规页的「打开 ECL 更新」跳转到关于页 Windows Update 面板。
            generalSettingsPage.OpenAboutUpdates = () => ActivateDestination("about");
            generalSettingsPage.OpenCrossBorderConsent = startOnDeclineWarning =>
            {
                if (System.Windows.Application.Current is App app)
                {
                    app.ShowCrossBorderConsentDialog(startOnDeclineWarning);
                    generalSettingsPage.RefreshCrossBorderStatus();
                }
            };
        }

        _settings.Navigation.PropertyChanged += OnSubPageNavigationChanged;
        _download.PropertyChanged += OnSubPageNavigationChanged;
        _tools.PropertyChanged += OnSubPageNavigationChanged;
        _security.PropertyChanged += OnSubPageNavigationChanged;

        VersionText = $"ECL {BuildInfo.Version}";
        BuildTimeText = string.IsNullOrWhiteSpace(BuildInfo.BuildTime)
            ? string.Empty
            : localizer.Get("app.buildTime", BuildInfo.BuildTime);
        DataDirectory = paths.Root;
        GameDirectory = paths.GameRoot;

        // ECL_START_PAGE 同时接受导航 Key、ToolId 与旧别名；无法解析时回退首个目的地并记录日志。
        var rawStartPage = Environment.GetEnvironmentVariable("ECL_START_PAGE");
        var startPage = NavigationAliases.ResolveStartPage(rawStartPage, _navigationKeys, out var usedFallback);
        if (usedFallback)
        {
            _logger.LogWarning(
                "ECL_START_PAGE 无法解析，已回退到 {Fallback}：{RawValue}",
                startPage,
                rawStartPage);
        }

        _selectedNavigationItem = NavigationItems.First(item =>
            string.Equals(item.Key, startPage, StringComparison.Ordinal));
        _workspaceChanges = workspaces.Subscribe(OnWorkspaceChanged);
        _workspaceService.Changed += OnWorkspaceServiceChanged;
        _instances.PropertyChanged += OnInstancesPropertyChanged;
        _ownerContext = SynchronizationContext.Current;
        Ecl.Minecraft.Instances.InstanceChangeEvents.InstanceUpdated += OnExternalInstanceUpdated;
        OpenDestination(_selectedNavigationItem);

        // 全局运行中实例监视：启动即扫描（含 ECL 上次退出后遗留的游戏进程）。
        _runningGames?.Start();
    }

    /// <summary>侧边栏「运行中的游戏」：所有页面可见，版本显示上方；为空时整块隐藏。</summary>
    public RunningGamesViewModel? RunningGames => _runningGames;

    /// <summary>全局并发下载任务管理器（在所有页面顶部可见入口，点击打开独立「下载任务」窗口）。</summary>
    public IDownloadTaskManager DownloadTasks { get; }

    /// <summary>全局顶部栏「流体云」音乐播放器胶囊与浮层控制器（在全部页面可见）。</summary>
    public MusicCloudViewModel MusicCloud { get; }

    /// <summary>从独立「下载任务」窗口跳转到实例详细下载页时由主窗口注入，用于将主窗口前置。</summary>
    public Action? BringMainWindowToFront { get; set; }

    public ObservableCollection<ShellNavigationItem> NavigationItems { get; }

    public ICollectionView NavigationView { get; }

    public ObservableCollection<WorkspaceTabViewModel> Workspaces { get; } = [];

    public InspectorViewModel Inspector { get; }

    /// <summary>右侧唯一辅助区域（ADR 0056）：Inspector/Tools 共用同一 Rail。</summary>
    public AuxiliaryRailViewModel Rail { get; }

    public OutputPanelViewModel Output { get; }

    /// <summary>弹窗层状态；主窗口用它控制遮罩与背景输入锁。</summary>
    public DialogLayerViewModel Dialogs { get; }

    /// <summary>应用内通知宿主；由主窗口右下角呈现，点击只做导航。</summary>
    public NotificationHostViewModel Notifications { get; }

    /// <summary>全局命令面板（Ctrl+K）：快速直达导航页、实例、25 个扩展工具与设置子页。</summary>
    public CommandPaletteViewModel CommandPalette { get; }

    [ObservableProperty]
    private ShellNavigationItem? _selectedNavigationItem;

    [ObservableProperty]
    private WorkspaceTabViewModel? _activeWorkspace;

    [ObservableProperty]
    private bool _isNavigationOpen = true;

    public bool HasWorkspaces => Workspaces.Count > 0;

    public bool HasActiveWorkspace => ActiveWorkspace is not null;

    /// <summary>能否返回上一个工作区标签，或从工具中心子页返回工具总览。</summary>
    public bool CanGoBack =>
        (ActiveWorkspace?.Page is ToolsViewModel tools && tools.HasSelectedTool) ||
        HasResolvableHistoryTab();

    public string HeaderTitle => ActiveWorkspace?.Title ?? _localizer.Get("shell.workspace.none");

    public string HeaderSubtitle
    {
        get
        {
            if (ActiveWorkspace is not { } workspace)
            {
                return _localizer.Get("shell.workspace.noneHint");
            }

            if (TryGetActiveSubPageTitle(workspace.Page) is { Length: > 0 } subTitle)
            {
                return subTitle;
            }

            return string.Equals(workspace.Title, workspace.ToolDisplayName, StringComparison.Ordinal)
                ? _localizer.Get("shell.workspace.subtitle")
                : workspace.ToolDisplayName;
        }
    }

    public string VersionText { get; }

    public string BuildTimeText { get; }

    public string DataDirectory { get; }

    /// <summary>
    /// 当前主工作区路径。工作区迁移会在运行期改变 <see cref="IAppPaths.GameRoot"/>，
    /// 页脚必须显示实际配置而不是启动时的快照（settings-storage-paths.md §7）。
    /// </summary>
    [ObservableProperty]
    private string _gameDirectory = string.Empty;

    public async Task InitializeAsync()
    {
        await _home.InitializeAsync().ConfigureAwait(true);
        await _home.Launcher.InitializeAsync().ConfigureAwait(true);
        await _download.InitializeAsync().ConfigureAwait(true);
        if (SelectedNavigationItem?.Page is ToolsViewModel tools)
        {
            await tools.ActivateAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void ToggleNavigation() => IsNavigationOpen = !IsNavigationOpen;

    [RelayCommand]
    private void ToggleOutput() => Output.IsOpen = !Output.IsOpen;

    [RelayCommand]
    private void OpenDownloadTasksWindow() => DownloadTasks.OpenTasksWindow?.Invoke();

    [RelayCommand]
    private void NextWorkspace() => CycleWorkspace(1);

    [RelayCommand]
    private void PreviousWorkspace() => CycleWorkspace(-1);

    /// <summary>
    /// 统一返回逻辑：若当前停留在工具中心内打开的子工具页，先退回工具总览；
    /// 否则按访问历史栈切回上一个仍打开的工作区标签，与多标签设计完全吻合。
    /// </summary>
    [RelayCommand]
    private void GoBack()
    {
        if (ActiveWorkspace?.Page is ToolsViewModel tools && tools.HasSelectedTool)
        {
            tools.BackToToolsCommand.Execute(null);
            OnPropertyChanged(nameof(CanGoBack));
            OnPropertyChanged(nameof(HeaderSubtitle));
            return;
        }

        while (_tabHistory.Count > 0)
        {
            var lastId = _tabHistory[^1];
            _tabHistory.RemoveAt(_tabHistory.Count - 1);
            var target = Workspaces.FirstOrDefault(tab => tab.Id == lastId);
            if (target is not null && !ReferenceEquals(target, ActiveWorkspace))
            {
                _navigatingBack = true;
                try
                {
                    ActiveWorkspace = target;
                }
                finally
                {
                    _navigatingBack = false;
                }

                OnPropertyChanged(nameof(CanGoBack));
                return;
            }
        }

        OnPropertyChanged(nameof(CanGoBack));
    }

    [RelayCommand]
    private Task CloseActiveWorkspaceAsync() => CloseWorkspaceAsync(ActiveWorkspace);

    [RelayCommand]
    private async Task CloseWorkspaceAsync(WorkspaceTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        var decision = _workspaces.RequestClose(tab.Id);
        if (!decision.CanClose)
        {
            return;
        }

        var confirmed = false;
        if (decision.RequiresConfirmation)
        {
            // 没有弹窗宿主时不允许静默丢弃未保存状态；保持工作区打开更安全。
            if (!_dialogs.IsAvailable)
            {
                return;
            }

            var result = await _dialogs.ShowAsync(new DialogRequest
            {
                Title = _localizer.Get("workspace.close.title"),
                Content = new MessageDialogViewModel(
                    _localizer.Get("workspace.close.message", tab.Title),
                    _localizer.Get("workspace.close.discard"),
                    cancelText: _localizer.Get("dialog.cancel"),
                    severity: DialogSeverity.Warning,
                    isDestructive: true),
                InitialFocus = DialogInitialFocus.Cancel,
                Severity = DialogSeverity.Warning,
            }).ConfigureAwait(true);

            if (!result.IsPrimary)
            {
                return;
            }

            confirmed = true;
        }

        if (!_workspaces.Close(tab.Id, confirmed).Closed)
        {
            return;
        }

        DetachWorkspaceDirtySource(tab.Id);
        _detached.Remove(tab.Id);
        _tabHistory.RemoveAll(id => id == tab.Id);
        var wasActive = ReferenceEquals(ActiveWorkspace, tab);
        Workspaces.Remove(tab);
        PublishWorkspacePresentation();
        OnPropertyChanged(nameof(HasWorkspaces));

        // 关闭即释放该工作区拥有的页面状态与订阅（ADR 0055 §4、迁移规划 §8.3）。
        if (tab.TargetResource is not null && tab.Page is IDisposable disposablePage)
        {
            disposablePage.Dispose();
        }

        // 关闭当前活动标签时优先回到用户最近访问过的仍打开标签，而不是落到任意相邻标签。
        if (wasActive && TryPopRecentOpenTab() is { } recentTab)
        {
            _navigatingBack = true;
            try
            {
                ActiveWorkspace = recentTab;
            }
            finally
            {
                _navigatingBack = false;
            }

            OnPropertyChanged(nameof(CanGoBack));
            return;
        }

        // 宿主不知道 Detached 归属：若它把分离工作区提升成了唯一可见布局，改选仍停靠的工作区；
        // 没有停靠项时保留分离项活动，但让主窗口布局保持为空，避免页面同屏出现两次。
        var hostActive = Workspaces.FirstOrDefault(candidate => candidate.Id == _workspaces.Active?.Id);
        if (hostActive is not null && _detached.ContainsKey(hostActive.Id))
        {
            _workspaces.TrySetLayout(WorkspaceLayout.Empty);
            ActiveWorkspace = Workspaces.FirstOrDefault(candidate => !_detached.ContainsKey(candidate.Id)) ?? hostActive;
        }
        else
        {
            ActiveWorkspace = hostActive;
        }

        OnPropertyChanged(nameof(CanGoBack));
    }

    private void CycleWorkspace(int delta)
    {
        if (Workspaces.Count == 0)
        {
            return;
        }

        var current = ActiveWorkspace is null ? -1 : Workspaces.IndexOf(ActiveWorkspace);
        var next = ((current + delta) % Workspaces.Count + Workspaces.Count) % Workspaces.Count;
        ActiveWorkspace = Workspaces[next];
    }

    /// <summary>
    /// 统一目的地入口（迁移规划 §5.8）：解析导航 Key / ToolId / 旧别名，选中导航项，
    /// 由其工作区承载内容；重复进入同一目的地只激活已有标签。
    /// </summary>
    public bool ActivateDestination(string key)
    {
        if (!NavigationAliases.TryResolve(key, _navigationKeys, out var resolved))
        {
            _logger.LogWarning("无法激活未知导航目的地：{Key}", key);
            return false;
        }

        var destination = NavigationItems.First(item =>
            string.Equals(item.Key, resolved, StringComparison.Ordinal));
        if (ReferenceEquals(SelectedNavigationItem, destination))
        {
            OpenDestination(destination);
        }
        else
        {
            SelectedNavigationItem = destination;
        }

        return true;
    }

    /// <summary>只同步导航高亮，不触发打开/切换（活动工作区已经决定内容）。</summary>
    private void SyncNavigationSelection(string? key)
    {
        _suppressNavigation = true;
        SelectedNavigationItem = key is null
            ? null
            : NavigationItems.FirstOrDefault(item => item.Key == key);
        _suppressNavigation = false;
    }

    private void NavigateToInstances() => ActivateDestination("instances");

    private void OpenModBrowser(string instanceId, string? query) =>
        _ = OpenModBrowserAsync(instanceId, query);

    /// <summary>
    /// 资源包/光影包页面的「下载 xxx」（resource-library-template.md §2）：
    /// 切到下载中心对应页签，并带入稳定实例 ID 作为已有实例目标。
    /// </summary>
    private void OpenPackBrowser(string instanceId, ContentPackKind kind) =>
        _ = OpenPackBrowserAsync(instanceId, kind);

    /// <summary>
    /// 数据包页面的「下载数据包」（resource-library-template.md §2）：
    /// 切到下载中心「数据包」页签；下载页自身要求再选择具体世界作为安装目标。
    /// </summary>
    private void OpenDatapackBrowser(string instanceId) =>
        _ = OpenDatapackBrowserAsync(instanceId);

    /// <summary>在系统文件管理器中打开导出所在目录；失败只记录日志，页面仍保留路径。</summary>
    private void OpenExportFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(exception, "无法打开导出目录：{Path}", path);
        }
    }

    private async Task OpenPackBrowserAsync(string instanceId, ContentPackKind kind)
    {
        // 页面使用资源包领域类型，下载中心使用内容类型；这里做唯一一次映射。
        var contentKind = kind == ContentPackKind.ShaderPack
            ? Ecl.Minecraft.Content.ContentKind.ShaderPack
            : Ecl.Minecraft.Content.ContentKind.ResourcePack;
        await _download
            .OpenContentBrowserAsync(CreateSearchContext(contentKind, instanceId, query: null))
            .ConfigureAwait(true);
        ActivateDestination("download");
    }

    private async Task OpenDatapackBrowserAsync(string instanceId)
    {
        await _download
            .OpenContentBrowserAsync(CreateSearchContext(
                Ecl.Minecraft.Content.ContentKind.DataPack,
                instanceId,
                query: null))
            .ConfigureAwait(true);
        ActivateDestination("download");
    }

    /// <summary>
    /// 本地整合包解析成功后进入统一部署流程（instances.md §5.4）：
    /// 先激活下载中心，再按归档路径进入实例版本页的整合包模式。
    /// </summary>
    private async Task OpenModpackDeploymentAsync(string archivePath)
    {
        ActivateDestination("download");
        await _download.OpenModpackDeploymentAsync(archivePath).ConfigureAwait(true);
    }

    /// <summary>
    /// 依赖搜索上下文（B4b）：目标实例使用稳定 InstanceId，版本与加载器取自已加载的实例记录。
    /// 实例记录缺失时仍传入 InstanceId，下载中心会重新读取实例并明确报告目标失效。
    /// </summary>
    private ContentSearchContext CreateSearchContext(
        Ecl.Minecraft.Content.ContentKind kind,
        string instanceId,
        string? query)
    {
        var instance = _instances.Instances.FirstOrDefault(item =>
            string.Equals(item.Model.Id, instanceId, StringComparison.Ordinal));
        return ContentSearchContext.ForExistingInstance(
            kind,
            instanceId,
            instance?.Model.GameVersion,
            instance?.Model.Loader,
            query);
    }

    /// <summary>
    /// 全局智能拖拽入口（instances.md §5.2 增强版）：
    /// 1) 拖入 Prism/MultiMC 实例目录（含 GTNH）→ 直接导入并提示；
    /// 2) 拖入 ECL 扩展包 .zip（含 addition.json）→ 跳转扩展管理执行三段安全校验导入；
    /// 3) 拖入 .jar 模组或 .litematic/.schem/.schematic 投影文件 → 写入当前活跃或选中的实例；
    /// 4) 拖入 .mrpack / 整合包 .zip → 沿用既有整合包导入流程。
    /// </summary>
    public async Task HandleDroppedFilesAsync(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
        {
            return;
        }

        // 1. Prism / MultiMC 实例目录拖拽导入（例如 GTNH 2.8.4 Java 17-25）
        var prismDirectory = files.FirstOrDefault(path =>
            Directory.Exists(path) && PrismInstanceParser.IsPrismInstanceDirectory(path));
        if (prismDirectory is not null && _externalImport is not null)
        {
            var imported = await _externalImport.ImportPrismDirectoryAsync(prismDirectory).ConfigureAwait(true);
            if (imported.IsSuccess)
            {
                await _instances.InitializeAsync().ConfigureAwait(true);
                PublishToast(
                    "已导入 Prism/MultiMC 实例",
                    $"{imported.Value!.Name}（MC {imported.Value.GameVersion}）已加入实例列表。",
                    AppNotificationSeverity.Success,
                    NotificationDestinations.Instances);
                OpenInstanceWorkspace(imported.Value.Id);
            }
            else
            {
                PublishToast(
                    "Prism 实例导入失败",
                    imported.Error?.Message ?? "无法导入该目录。",
                    AppNotificationSeverity.Error);
            }

            return;
        }

        // 2. ECL 扩展包 .zip（包内含 addition.json）
        var additionZips = files
            .Where(path => File.Exists(path) &&
                           string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase) &&
                           IsAdditionPackageZip(path))
            .ToArray();
        if (additionZips.Length > 0 && _settings.AdditionsPage is { } additionsPage)
        {
            ActivateDestination("settings");
            _settings.Navigation.SelectedItem = _settings.Navigation.Find(SettingsPageKeys.Additions);
            additionsPage.Activate();
            await additionsPage.ImportLocalPackageFilesAsync(additionZips).ConfigureAwait(true);
            return;
        }

        // 3. 模组 .jar 或投影文件直接拖入当前实例
        var modOrSchematicFiles = files
            .Where(path => File.Exists(path) && IsModOrSchematicFile(path))
            .ToArray();
        if (modOrSchematicFiles.Length > 0)
        {
            var targetInstance = ResolveActiveOrSelectedInstance();
            if (targetInstance is not null)
            {
                var installedCount = 0;
                var gameDir = InstancePaths.GetGameDirectory(_paths, targetInstance);
                foreach (var file in modOrSchematicFiles)
                {
                    var ext = Path.GetExtension(file);
                    var subFolder = string.Equals(ext, ".jar", StringComparison.OrdinalIgnoreCase)
                        ? "mods"
                        : "schematics";
                    var destDir = Path.Combine(gameDir, subFolder);
                    try
                    {
                        Directory.CreateDirectory(destDir);
                        File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
                        installedCount++;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(exception, "拖拽复制文件失败：{File}", file);
                    }
                }

                if (installedCount > 0)
                {
                    PublishToast(
                        "已通过拖拽添加文件",
                        $"已将 {installedCount} 个文件放入实例「{targetInstance.Name}」。",
                        AppNotificationSeverity.Success);
                }

                return;
            }
        }

        // 4. 标准整合包 .mrpack / .zip
        var archive = files.FirstOrDefault(file =>
        {
            var extension = System.IO.Path.GetExtension(file);
            return string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(extension, ".mrpack", StringComparison.OrdinalIgnoreCase);
        });

        if (archive is null)
        {
            _logger.LogInformation("拖入的文件不是受支持的整合包，已忽略：{Count} 个文件。", files.Count);
            return;
        }

        await _instances.ImportModpackFileAsync(archive).ConfigureAwait(true);
    }

    private IReadOnlyList<CommandPaletteItem> BuildCommandPaletteItems()
    {
        var items = new List<CommandPaletteItem>();

        foreach (var nav in NavigationItems)
        {
            var key = nav.Key;
            items.Add(new CommandPaletteItem(
                $"nav:{key}",
                "导航",
                nav.Title,
                $"前往「{nav.Title}」页面",
                $"{key} {nav.Group}",
                () => ActivateDestination(key)));
        }

        foreach (var inst in _instances.Instances)
        {
            var id = inst.Model.Id;
            var name = inst.Name;
            var meta = $"{inst.Model.GameVersion} · {inst.Model.Loader}";
            items.Add(new CommandPaletteItem(
                $"inst-open:{id}",
                "实例工作区",
                name,
                $"打开实例详情 · {meta}",
                $"{id} {meta} instance open",
                () => OpenInstanceWorkspace(id)));
            items.Add(new CommandPaletteItem(
                $"inst-launch:{id}",
                "快速启动",
                $"启动 {name}",
                $"立即启动实例 · {meta}",
                $"{id} {meta} launch play run 启动",
                () =>
                {
                    _instances.SelectedInstance = inst;
                    ActivateDestination("home");
                    if (_instances.LaunchCommand.CanExecute(null))
                    {
                        _instances.LaunchCommand.Execute(null);
                    }
                }));
        }

        foreach (var tool in _tools.Tools)
        {
            var entry = tool;
            items.Add(new CommandPaletteItem(
                $"tool:{entry.Key}",
                "工具中心",
                entry.Title,
                entry.Description,
                $"{entry.Key} tool 扩展",
                () =>
                {
                    ActivateDestination("tools");
                    if (_tools.OpenToolCommand.CanExecute(entry))
                    {
                        _tools.OpenToolCommand.Execute(entry);
                    }
                }));
        }

        foreach (var pageItem in _settings.Navigation.Items)
        {
            var key = pageItem.Key;
            var title = pageItem.Title;
            items.Add(new CommandPaletteItem(
                $"settings:{key}",
                "设置",
                $"设置 · {title}",
                $"打开设置分类「{title}」",
                $"{key} settings 设置",
                () =>
                {
                    ActivateDestination("settings");
                    _settings.Navigation.SelectedItem = _settings.Navigation.Find(key);
                }));
        }

        items.Add(new CommandPaletteItem(
            "action:downloads-window",
            "快捷操作",
            "打开下载任务窗口",
            "查看全部并行下载进度、重试或取消任务",
            "download task queue window 下载任务 进度",
            () => OpenDownloadTasksWindow()));
        items.Add(new CommandPaletteItem(
            "action:toggle-output",
            "快捷操作",
            "切换底部输出日志面板",
            "展开或收起全局运行输出与扩展日志栏",
            "output log console panel 输出 日志 面板",
            () => ToggleOutput()));
        items.Add(new CommandPaletteItem(
            "action:account-manager",
            "快捷操作",
            "打开账号管理",
            "切换、新增或管理 Microsoft / 离线 / 外置登录账号",
            "account login microsoft authlib 账号 登录",
            () =>
            {
                ActivateDestination("home");
                if (_home.OpenAccountManagerCommand.CanExecute(null))
                {
                    _home.OpenAccountManagerCommand.Execute(null);
                }
            }));
        items.Add(new CommandPaletteItem(
            "action:import-modpack",
            "快捷操作",
            "导入本地整合包",
            "选择 .mrpack 或 CurseForge .zip 整合包并进入部署流程",
            "import modpack zip mrpack 导入 整合包",
            () =>
            {
                ActivateDestination("instances");
                if (_instances.ImportModpackCommand.CanExecute(null))
                {
                    _instances.ImportModpackCommand.Execute(null);
                }
            }));
        items.Add(new CommandPaletteItem(
            "action:check-updates",
            "快捷操作",
            "检查 ECL 应用更新",
            "打开关于页并触发 Windows Update 风格版本检查",
            "update version check release 更新 检查版本",
            () =>
            {
                ActivateDestination("about");
                if (_about.CheckForUpdatesCommand.CanExecute(null))
                {
                    _about.CheckForUpdatesCommand.Execute(null);
                }
            }));

        return items;
    }

    private void OpenInstanceSubPage(string instanceId, string pageKey)
    {
        if (!OpenInstanceWorkspace(instanceId))
        {
            return;
        }

        if (_activePage is InstanceDetailPageViewModel detail && !string.IsNullOrWhiteSpace(pageKey))
        {
            detail.Navigation.TryActivate(pageKey);
        }
    }

    private async Task OpenSchematicFromRecipeExplorerAsync(string instanceId, string relativePath)
    {
        await OpenToolByKeyInWorkspaceAsync("schematic-preview", instanceId).ConfigureAwait(true);
        var schematicTool = _tools.Tools.FirstOrDefault(t => string.Equals(t.Key, "schematic-preview", StringComparison.Ordinal));
        if (schematicTool?.Content is SchematicPreviewPageViewModel schematicPage)
        {
            await schematicPage.OpenAndInspectSchematicAsync(instanceId, relativePath).ConfigureAwait(true);
        }
    }

    private GameInstance? ResolveActiveOrSelectedInstance()
    {
        if (_activePage is InstanceDetailPageViewModel detail)
        {
            return detail.State.Model;
        }

        return _instances.SelectedInstance?.Model;
    }

    private void PublishToast(
        string title,
        string message,
        AppNotificationSeverity severity = AppNotificationSeverity.Info,
        string? destination = null)
    {
        _notificationService?.Publish(new AppNotification(
            $"shell-toast:{Guid.NewGuid():N}",
            severity == AppNotificationSeverity.Error ? AppNotificationCategory.TaskFailed : AppNotificationCategory.TaskCompleted,
            severity,
            title,
            message,
            DateTimeOffset.UtcNow,
            NavigationDestination: destination));
    }

    private static bool IsAdditionPackageZip(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            return archive.Entries.Any(entry =>
                string.Equals(entry.FullName.Replace('\\', '/').TrimStart('/'), "addition.json", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsModOrSchematicFile(string path)
    {
        var ext = Path.GetExtension(path);
        return string.Equals(ext, ".jar", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".litematic", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".schem", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".schematic", StringComparison.OrdinalIgnoreCase);
    }

    private async Task OpenModBrowserAsync(string instanceId, string? query)
    {
        await _download
            .OpenContentBrowserAsync(CreateSearchContext(
                Ecl.Minecraft.Content.ContentKind.Mod,
                instanceId,
                query))
            .ConfigureAwait(true);
        ActivateDestination("download");
    }

    /// <summary>
    /// 实例工作区入口（迁移规划 §5.8）：组合 <c>instance</c> + 规范化实例身份 <c>instance:v1:&lt;id&gt;</c>。
    /// 裸实例 ID 与旧 <c>instance:&lt;id&gt;</c> 写法在解析时一次性规范化，等价身份不会打开两个标签。
    /// 页面状态的实例作用域隔离在 B2 步骤 1 完成。
    /// </summary>
    public bool OpenInstanceWorkspace(string instanceId)
    {
        if (!WorkspaceTargetSerializer.TryParse(instanceId, out var target)
            || target is not { Kind: WorkspaceTargetKind.Instance, StableInstanceId: { } stableInstanceId })
        {
            _logger.LogWarning("实例 ID 无法作为工作区目标解析：{InstanceId}", instanceId);
            return false;
        }

        // 实例工作区只按稳定 ID 打开；页面状态由工作区自有对象持有，
        // 不再把该实例写成全局“当前选中实例”（列表页与主页的选择同步由它们自己维护）。
        var instance = _instances.Instances.FirstOrDefault(item =>
            string.Equals(item.Model.Id, stableInstanceId, StringComparison.Ordinal));

        // 标签标题来自该实例的快照，不依赖全局 SelectedInstance 的更新顺序。
        var title = instance?.Name is { Length: > 0 } name ? name : stableInstanceId;
        return OpenWorkspace("instance", WorkspaceTargetSerializer.Serialize(target), title);
    }

    /// <summary>
    /// 通用工作区入口（迁移规划 §5.8）：去重键为 <c>(ToolId, 规范化 TargetResource)</c>；
    /// 语法错误、未知 ToolId 或没有页面工厂时返回 <c>false</c> 并记录原因，不创建空壳工作区。
    /// </summary>
    public bool OpenWorkspace(string toolId, string? targetResource, string title)
    {
        if (!WorkspaceToolId.TryNormalize(toolId, out var normalizedToolId))
        {
            _logger.LogWarning("ToolId 不合法，无法打开工作区：{ToolId}", toolId);
            return false;
        }

        var parsed = WorkspaceTargetSerializer.Parse(targetResource);
        if (!parsed.Success)
        {
            _logger.LogWarning(
                "工作区目标无法解析（{Error}），不打开工作区：{ToolId} / {TargetResource}",
                parsed.Error,
                normalizedToolId,
                targetResource);
            return false;
        }

        var key = WorkspaceDedupKey.Create(normalizedToolId, parsed.Target);
        if (FindWorkspace(key) is { } existing)
        {
            ActiveWorkspace = existing;
            return true;
        }

        if (!TryResolvePage(normalizedToolId, parsed.Target!, title, out var page, out var workspaceTitle, out var toolDisplayName))
        {
            _logger.LogWarning("没有可用的页面工厂，不打开工作区：{ToolId}", normalizedToolId);
            return false;
        }

        return OpenWorkspaceCore(key, normalizedToolId, parsed.Target!, workspaceTitle, toolDisplayName, page);
    }

    /// <summary>工作区页面由 Shell 统一解析；页面不得自行创建或缓存工作区。</summary>
    private bool TryResolvePage(
        string toolId,
        WorkspaceTarget target,
        string title,
        out object page,
        out string workspaceTitle,
        out string toolDisplayName)
    {
        page = null!;
        workspaceTitle = string.Empty;
        toolDisplayName = string.Empty;

        if (target.IsDestination)
        {
            if (toolId.StartsWith("tool.", StringComparison.Ordinal))
            {
                var toolKey = toolId["tool.".Length..];
                var foundTool = _tools.Tools.FirstOrDefault(t => string.Equals(t.Key, toolKey, StringComparison.Ordinal));
                if (foundTool is null)
                {
                    return false;
                }

                page = foundTool.Content;
                toolDisplayName = _localizer.Get("nav.tools");
                workspaceTitle = string.IsNullOrWhiteSpace(title) ? foundTool.Title : title;
                _ = ActivateToolSafeAsync(foundTool);
                return true;
            }

            if (NavigationItems.FirstOrDefault(item =>
                    string.Equals(item.ToolId, toolId, StringComparison.Ordinal)) is not { } destination)
            {
                return false;
            }

            page = destination.Page;
            toolDisplayName = destination.Title;
            workspaceTitle = string.IsNullOrWhiteSpace(title) ? destination.Title : title;
            return true;
        }

        if (string.Equals(toolId, "instance", StringComparison.Ordinal))
        {
            if (_instances.Instances.FirstOrDefault(item =>
                    string.Equals(item.Model.Id, target.StableInstanceId, StringComparison.Ordinal)) is not { } instance)
            {
                // 实例已不存在或尚未加载：工作区保持不可用，不伪造一个空白实例页。
                return false;
            }

            // 页面状态按实例作用域构造：身份快照与 Java/内存/JVM 编辑状态都由本工作区自有，
            // 两个实例同时打开时不共享可编辑字段（B2 步骤 1c）。
            var detail = new InstanceDetailPageViewModel(
                new InstanceWorkspaceState(instance),
                _instances,
                _modsFactory.Create(instance.Model.Id, instance.Name),
                _instances.CreateRuntimeSettings(instance.Model),
                _storageAnalysis,
                OpenStorageForInstance,
                OpenLogsForInstance,
                _memoryPressure,
                _modifyFactory,
                _contentPackFactory,
                _dataPackFactory,
                _screenshotFactory,
                _schematicFactory,
                _exportFactory,
                _localizer,
                openToolForInstance: (toolKey, instanceId) => _ = OpenToolByKeyInWorkspaceAsync(toolKey, instanceId),
                additions: _additionsService);
            _ = InitializeInstancePageAsync(detail);
            page = detail;
            toolDisplayName = _localizer.Get("nav.instances");
            workspaceTitle = string.IsNullOrWhiteSpace(title) ? target.StableInstanceId! : title;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 工作区页面初始化不是 Shell 就绪条件：显式跟踪并记录失败，避免未观察任务
    /// 在后台静默失败；页面自身的加载/错误状态仍由各页面文案表达。
    /// </summary>
    private async Task InitializeInstancePageAsync(InstanceDetailPageViewModel detail)
    {
        try
        {
            await detail.InitializeAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "实例工作区初始化失败：{InstanceId}", detail.InstanceId);
        }
    }

    /// <summary>
    /// 从实例基本信息页「管理存储空间」进入存储中心，并定位到当前实例
    /// （`instance-workspace.md` §5.2）。存储页首次进入时才扫描。
    /// </summary>
    private void OpenStorageForInstance(string instanceId)
    {
        _storage.FocusInstance(instanceId);
        ActivateDestination("storage");
        _ = ActivateStorageAsync(_storage);
    }

    /// <summary>
    /// 设置 → 存储与路径的「管理存储空间」：只进入存储中心，不指定实例。
    /// 分类切换与存储扫描的职责仍留在存储中心（ADR 0022）。
    /// </summary>
    private void OpenStorageCenter()
    {
        _storage.ClearInstanceFocus();
        ActivateDestination("storage");
        _ = ActivateStorageAsync(_storage);
    }

    private async Task ActivateStorageAsync(StorageViewModel storage)
    {
        try
        {
            await storage.ActivateAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "存储中心激活失败。");
        }
    }

    /// <summary>打开某个并发实例下载任务的详细下载页工作区标签（点击「下载任务」窗口中的朝右三角箭头触发）。</summary>
    public void OpenInstanceDownloadDetail(DownloadTaskItem task)
    {
        if (task is null || !task.IsInstanceTask || task.InstanceDetail is not { } detail)
        {
            return;
        }

        detail.OpenCreatedInstance = instanceId => OpenInstanceWorkspace(instanceId);
        if (!WorkspaceTargetSerializer.TryParse($"instance:v1:dl-{task.TaskId:N}", out var target) || target is null)
        {
            return;
        }

        const string toolId = "download-detail";
        var key = WorkspaceDedupKey.Create(toolId, target);
        var title = _localizer.Get("downloads.tasks.detail.tabPrefix", task.Title);
        var toolDisplayName = _localizer.Get("downloads.tasks.windowTitle");
        OpenWorkspaceCore(key, toolId, target, title, toolDisplayName, detail);
        BringMainWindowToFront?.Invoke();
    }

    private void OpenDestination(ShellNavigationItem destination)
    {
        var key = WorkspaceDedupKey.Create(destination.ToolId, WorkspaceTarget.Destination);
        if (FindWorkspace(key) is { } existing)
        {
            var wasAlreadyActive = ReferenceEquals(ActiveWorkspace, existing);
            ActiveWorkspace = existing;
            if (wasAlreadyActive && destination.Page is ToolsViewModel tools && tools.HasSelectedTool)
            {
                // 已停留在工具中心内的某个子工具页时，再次点击左侧「工具」导航直接退回工具总览。
                tools.BackToToolsCommand.Execute(null);
            }

            ActivateDestinationPage(destination.Page, isReenteringExistingTab: true);
            return;
        }

        OpenWorkspaceCore(key, destination.ToolId, WorkspaceTarget.Destination, destination.Title, destination.Title, destination.Page);
    }

    /// <summary>
    /// 进入目的地时的首次激活（迁移规划 C-03）：页面级的惰性加载只在这里触发，
    /// 切回已打开的设置工作区标签时保留用户当前所在的二级分类，不再粗暴重置回常规页。
    /// </summary>
    private void ActivateDestinationPage(object page, bool isReenteringExistingTab = false)
    {
        if (page is DownloadViewModel download)
        {
            _ = ActivateDownloadAsync(download);
        }
        else if (page is SettingsViewModel settings)
        {
            settings.Activate(preserveSelection: isReenteringExistingTab);
        }
        else if (page is LogSessionsViewModel logs)
        {
            // 日志页只有会话页自身负责刷新与实时跟随；进入时激活一次，不改变已选会话。
            logs.Activate();
        }
        else if (page is StorageViewModel storage)
        {
            // 存储页首次进入才扫描；页面切换不触发扫描，也不重置已完成的结果。
            _ = ActivateStorageAsync(storage);
        }
        else if (page is HomeViewModel home)
        {
            // 实例可能在 ECL 运行期间被外部删除、移动或导入：进入主页时以磁盘事实重新对账。
            _ = ActivateHomeAsync(home);
        }
        else if (page is ToolsViewModel tools)
        {
            // 进入工具中心只重读本机扩展安装记录；不请求官方目录、不发起网络。
            _ = ActivateToolsAsync(tools);
        }
        else if (page is AboutViewModel aboutPage)
        {
            // 关于页只刷新离线可读取的频道与扩展状态；检查更新只由用户显式触发。
            aboutPage.Activate();
        }
        else if (page is Ecl.App.ViewModels.Security.SecurityViewModel securityPage)
        {
            // 安全中心不因进入而重扫或读取历史结果；状态中心在首次进入时执行一次真实检查。
            securityPage.Activate();
        }
    }

    private async Task ActivateToolsAsync(ToolsViewModel tools)
    {
        try
        {
            await tools.ActivateAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "工具中心激活失败。");
        }
    }

    private async Task ActivateHomeAsync(HomeViewModel home)
    {
        try
        {
            await home.ActivateAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "主页刷新实例状态失败。");
        }
    }

    /// <summary>
    /// 打开 Logs Workspace 并定位到指定会话身份（home.md §3.3）。
    /// 传的是失败启动的 SessionId，不是实例 ID：页面不得默认打开“最新日志”。
    /// </summary>
    private void OpenLogSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            _logger.LogWarning("错误日志入口没有会话身份，已忽略。");
            return;
        }

        ActivateDestination("logs");
        _logs.FocusSession(sessionId);
    }

    /// <summary>
    /// 实例工作区日志快捷入口：打开全局 Logs Workspace 并传递 InstanceId 作为默认筛选，
    /// 不创建实例私有的第二套日志列表（instance-workspace.md §10、logs.md §7.2）。
    /// </summary>
    private void OpenLogsForInstance(string instanceId, string instanceName)
    {
        ActivateDestination("logs");
        _logs.FocusInstance(instanceId, instanceName);
    }

    private async Task OpenDiagnosisForSessionAsync(string? instanceId, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var tool = _tools.Tools.FirstOrDefault(item =>
            string.Equals(item.Key, "diagnostic-engine-addition", StringComparison.Ordinal));
        if (tool is null)
        {
            return;
        }

        ActivateDestination("tools");
        try
        {
            await _tools.OpenToolCommand.ExecuteAsync(tool).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "打开诊断引擎工具失败。");
        }

        if (tool.Content is DiagnosticEnginePageViewModel page)
        {
            page.FocusSession(instanceId, sessionId);
        }
    }

    /// <summary>设置 → 扩展管理（Multiplayer 卡片的可行管理入口）。</summary>
    private void OpenAdditionsManagement()
    {
        // 先进入设置目的地（其激活会把设置重置到默认“常规”），再切到扩展管理；
        // 反向顺序会被 ActivateDestination 的默认重置覆盖，导致落在常规页。
        ActivateDestination("settings");
        if (!_settings.Navigation.TryActivate(SettingsPageKeys.Additions))
        {
            _logger.LogWarning("无法激活设置页：{PageKey}", SettingsPageKeys.Additions);
        }
    }

    /// <summary>打开设置 → 扩展管理并自动筛选定位到指定扩展 ID。</summary>
    private void OpenAdditionInManagement(string additionId)
    {
        OpenAdditionsManagement();
        _settings.AdditionsPage?.FocusAddition(additionId);
    }

    private async Task ActivateToolSafeAsync(ToolsCenterTool tool)
    {
        try
        {
            await tool.ActivateAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "打开扩展工作区时激活失败：{ToolKey}", tool.Key);
        }
    }

    /// <summary>
    /// Rail 与工具中心打开工具时均在中央 Workspace 创建/激活独立 <c>tool.&lt;key&gt;</c> 标签页，
    /// 原生支持多标签并存、分屏对照与分离独立窗口（ADR 0055 / 0056）。
    /// </summary>
    /// <summary>
    /// 打开指定网页：优先使用已安装并就绪的内置浏览器扩展（ecl.browser），
    /// 未安装或未就绪时自动回退至系统默认浏览器。
    /// </summary>
    public async Task<WebOpenDestination> OpenWebUrlAsync(string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return WebOpenDestination.Failed;
        }

        var browserTool = _tools.Tools.FirstOrDefault(item => item.Content is BrowserPageViewModel);
        if (browserTool?.Content is BrowserPageViewModel browserPage)
        {
            try
            {
                if (await browserPage.TryOpenUrlAsync(uri.AbsoluteUri).ConfigureAwait(true))
                {
                    await OpenToolInWorkspaceAsync(browserTool).ConfigureAwait(true);
                    return WebOpenDestination.BuiltInBrowser;
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "内置浏览器打开网页失败，回退系统浏览器：{Host}", uri.Host);
            }
        }

        return _externalLinks.Open(uri.AbsoluteUri)
            ? WebOpenDestination.SystemBrowser
            : WebOpenDestination.Failed;
    }

    private Task OpenToolInWorkspaceAsync(ToolsCenterTool tool)
    {
        if (tool.NeedsInstallOrEnable && !string.IsNullOrWhiteSpace(tool.AdditionId))
        {
            OpenAdditionInManagement(tool.AdditionId);
            return Task.CompletedTask;
        }

        if (WorkspaceToolId.IsValid($"tool.{tool.Key}"))
        {
            OpenWorkspace($"tool.{tool.Key}", targetResource: null, tool.Title);
            return Task.CompletedTask;
        }

        ActivateDestination("tools");
        return _tools.OpenToolCommand.ExecuteAsync(tool);
    }

    /// <summary>
    /// 按工具键直接打开独立工具工作区标签，并可选将当前实例上下文预选到支持实例作用域的扩展页。
    /// </summary>
    public async Task OpenToolByKeyInWorkspaceAsync(string toolKey, string? instanceId = null)
    {
        if (string.IsNullOrWhiteSpace(toolKey))
        {
            return;
        }

        if (string.Equals(toolKey, "tools", StringComparison.Ordinal))
        {
            ActivateDestination("tools");
            return;
        }

        var tool = _tools.Tools.FirstOrDefault(t => string.Equals(t.Key, toolKey, StringComparison.Ordinal));
        if (tool is null)
        {
            ActivateDestination("tools");
            return;
        }

        if (!string.IsNullOrWhiteSpace(instanceId) && tool.Content is IInstanceScopedToolPage scoped)
        {
            scoped.FocusInstance(instanceId);
        }

        await OpenToolInWorkspaceAsync(tool).ConfigureAwait(true);
    }

    private async Task ActivateDownloadAsync(DownloadViewModel download)
    {
        try
        {
            await download.ActivateAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "下载中心激活失败。");
        }
    }

    private WorkspaceTabViewModel? FindWorkspace(WorkspaceDedupKey key) =>
        Workspaces.FirstOrDefault(tab =>
            WorkspaceDedupKey.TryCreate(tab.ToolId, tab.TargetResource, out var candidate, out _)
            && candidate == key);

    private bool OpenWorkspaceCore(
        WorkspaceDedupKey key,
        string toolId,
        WorkspaceTarget target,
        string title,
        string toolDisplayName,
        object page)
    {
        if (FindWorkspace(key) is { } existing)
        {
            ActiveWorkspace = existing;
            return true;
        }

        var entry = _workspaces.Open(
            WorkspaceDescriptor.Create(toolId, title, WorkspaceTargetSerializer.Serialize(target)));
        _workspaces.MarkReady(entry.Id);

        var tab = new WorkspaceTabViewModel(entry, page, toolDisplayName);
        Workspaces.Add(tab);
        AttachWorkspaceDirtySource(tab);
        OnPropertyChanged(nameof(HasWorkspaces));
        ActiveWorkspace = tab;
        if (target == WorkspaceTarget.Destination)
        {
            ActivateDestinationPage(page);
        }

        return true;
    }

    partial void OnSelectedNavigationItemChanged(ShellNavigationItem? value)
    {
        if (_suppressNavigation || value is null)
        {
            return;
        }

        OpenDestination(value);
    }

    partial void OnActiveWorkspaceChanged(WorkspaceTabViewModel? value)
    {
        if (!_navigatingBack && _previousWorkspaceId is { } previousId && value?.Id != previousId)
        {
            if (_tabHistory.Count == 0 || _tabHistory[^1] != previousId)
            {
                _tabHistory.Add(previousId);
                if (_tabHistory.Count > MaxTabHistoryDepth)
                {
                    _tabHistory.RemoveAt(0);
                }
            }
        }

        _previousWorkspaceId = value?.Id;

        // 离开日志页时停止它的刷新计时器；采集本身由会话服务负责，页面关闭不影响证据（ADR 0015）。
        if (!ReferenceEquals(_activePage, value?.Page))
        {
            if (_activePage is LogSessionsViewModel previous)
            {
                previous.Deactivate();
            }

            if (_activePage is InstanceDetailPageViewModel previousInstance)
            {
                previousInstance.Navigation.PropertyChanged -= OnSubPageNavigationChanged;
            }

            _activePage = value?.Page;

            if (_activePage is InstanceDetailPageViewModel nextInstance)
            {
                nextInstance.Navigation.PropertyChanged += OnSubPageNavigationChanged;
            }
        }

        OnPropertyChanged(nameof(HasActiveWorkspace));
        OnPropertyChanged(nameof(CanGoBack));
        if (value is null)
        {
            OnPropertyChanged(nameof(HeaderTitle));
            OnPropertyChanged(nameof(HeaderSubtitle));
            Inspector.Clear();

            // 清空导航选中态，否则再次点击同一目的地不会触发选择变化，无法重新打开工作区。
            SyncNavigationSelection(null);
            return;
        }

        value.SyncFromEntry();
        ActivateWorkspacePresentation(value);

        // 选择层属于页面上下文：切换工作区必须先清空，避免把上一工作区的选中对象显示到新工作区。
        Inspector.ClearSelection();
        Inspector.Show(value.Entry, value.ToolDisplayName);
        UpdateInspectorSelection();

        // 导航高亮跟随活动工作区；实例工作区没有独立导航项，因此清空高亮。
        SyncNavigationSelection(value.TargetResource is null ? value.ToolId : null);

        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(HeaderSubtitle));
    }

    /// <summary>
    /// 宿主状态推送：只更新对应标签的脏标记与活动工作区的 Inspector，不复制权威状态。
    /// 通知由宿主在 UI 线程同步发出，因此这里直接修改绑定属性。
    /// </summary>
    private void OnWorkspaceChanged(WorkspaceChangeNotification change)
    {
        if (Workspaces.FirstOrDefault(workspace => workspace.Id == change.WorkspaceId) is not { } tab)
        {
            return;
        }

        switch (change.Kind)
        {
            case WorkspaceChangeKind.DirtyStateChanged:
                tab.IsDirty = change.NewIsDirty;
                break;
            case WorkspaceChangeKind.LifecycleStateChanged
                when ReferenceEquals(tab, ActiveWorkspace) && change.NewState != WorkspaceLifecycleState.Disposed:
                Inspector.Show(tab.Entry, tab.ToolDisplayName);
                break;
        }
    }

    private void OnLogsInspectorSelectionChanged(object? sender, InspectorSelectionContext? context)
    {
        if (ActiveWorkspace is not { Page: LogSessionsViewModel })
        {
            return;
        }

        if (context is null)
        {
            Inspector.ClearSelection();
        }
        else
        {
            Inspector.ShowSelection(context);
        }
    }

    private void OnExternalInstanceUpdated(object? sender, string instanceId)
    {
        void Reload() => _ = _instances.ReloadInstanceAsync(instanceId);
        if (_ownerContext is null || ReferenceEquals(SynchronizationContext.Current, _ownerContext))
        {
            Reload();
        }
        else
        {
            _ownerContext.Post(_ => Reload(), null);
        }
    }

    public void Dispose()
    {
        Ecl.Minecraft.Instances.InstanceChangeEvents.InstanceUpdated -= OnExternalInstanceUpdated;
        DisposeWorkspaceDirtySources();
        _runningGames?.Dispose();
        if (_ownsMusicCloud)
        {
            MusicCloud.Dispose();
        }
        _settings.Navigation.PropertyChanged -= OnSubPageNavigationChanged;
        _download.PropertyChanged -= OnSubPageNavigationChanged;
        _tools.PropertyChanged -= OnSubPageNavigationChanged;
        _security.PropertyChanged -= OnSubPageNavigationChanged;
        if (_activePage is InstanceDetailPageViewModel activeInstance)
        {
            activeInstance.Navigation.PropertyChanged -= OnSubPageNavigationChanged;
        }

        _logs.InspectorSelectionChanged -= OnLogsInspectorSelectionChanged;
        _workspaceService.Changed -= OnWorkspaceServiceChanged;
        _instances.PropertyChanged -= OnInstancesPropertyChanged;
        _workspaceChanges.Dispose();
        _workspaces.LayoutChanged -= OnHostLayoutChanged;
    }

    private void OnSubPageNavigationChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(CanGoBack));
    }

    private bool HasResolvableHistoryTab() =>
        _tabHistory.Any(id =>
            id != ActiveWorkspace?.Id &&
            Workspaces.Any(tab => tab.Id == id));

    private WorkspaceTabViewModel? TryPopRecentOpenTab()
    {
        while (_tabHistory.Count > 0)
        {
            var lastId = _tabHistory[^1];
            _tabHistory.RemoveAt(_tabHistory.Count - 1);
            var tab = Workspaces.FirstOrDefault(item => item.Id == lastId);
            if (tab is not null && !_detached.ContainsKey(tab.Id))
            {
                return tab;
            }
        }

        return null;
    }

    private static string? TryGetActiveSubPageTitle(object? page) => page switch
    {
        SettingsViewModel settings => settings.Navigation.SelectedItem?.Title,
        DownloadViewModel download => download.SelectedTab?.Title,
        ToolsViewModel tools => tools.SelectedTool?.Title,
        Ecl.App.ViewModels.Security.SecurityViewModel security => security.SelectedPage?.Title,
        InstanceDetailPageViewModel instance => instance.Navigation.SelectedItem?.Title,
        InstanceDownloadDetailViewModel detail => detail.SummaryLine,
        _ => null,
    };

    /// <summary>
    /// 主工作区在运行期被迁移（存储与路径页）后刷新页脚路径；
    /// 其它路径消费者直接读取 <see cref="IAppPaths"/>，不需要重建容器。
    /// </summary>
    /// <remarks>
    /// <see cref="IWorkspaceService.Changed"/> 在 <see cref="WorkspaceService.InitializeAsync"/> 里
    /// 先于 <see cref="IAppPaths.SetGameRoot"/> 触发，因此这里读取服务的当前主工作区，
    /// 而不是当时的 <see cref="IAppPaths.GameRoot"/>，否则页脚会停在迁移前的位置。
    /// </remarks>
    private void OnWorkspaceServiceChanged(object? sender, EventArgs e)
    {
        var current = _workspaceService.Primary?.Path ?? _paths.GameRoot;
        if (!string.Equals(GameDirectory, current, StringComparison.OrdinalIgnoreCase))
        {
            GameDirectory = current;
        }
    }

    private void OnInstancesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstancesViewModel.SelectedInstance))
        {
            UpdateInspectorSelection();
        }
    }

    /// <summary>
    /// Inspector 选择层由 Shell 统一下发（ADR 0056 §3）：实例列表页只报告选中实例的只读摘要，
    /// 其它工作区切换时清空，避免跨工作区残留。
    /// </summary>
    private void UpdateInspectorSelection()
    {
        if (ActiveWorkspace is { Page: LogSessionsViewModel logsPage })
        {
            if (logsPage.BuildInspectorContext() is { } context)
            {
                Inspector.ShowSelection(context);
            }
            else
            {
                Inspector.ClearSelection();
            }

            return;
        }

        if (ActiveWorkspace is { TargetResource: null } workspace
            && string.Equals(workspace.ToolId, "instances", StringComparison.Ordinal)
            && _instances.SelectedInstance is { } instance)
        {
            Inspector.ShowSelection(new InspectorSelectionContext(
                instance.Name,
                instance.VersionText,
                [
                    new InspectorSelectionField(_localizer.Get("inspector.selection.loader"), instance.LoaderText),
                    new InspectorSelectionField(_localizer.Get("inspector.selection.created"), instance.CreatedText),
                    new InspectorSelectionField(_localizer.Get("inspector.selection.lastPlayed"), instance.LastPlayedText),
                ]));
            return;
        }

        Inspector.ClearSelection();
    }
}

