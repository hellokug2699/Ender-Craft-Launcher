// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Dialogs;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Services;
using Ecl.App.Services.Confirmation;
using Ecl.App.Views;
using Ecl.App.Workspace.ViewModels;
using Ecl.Auth;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Download;
using Ecl.Java;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.Diagnostics;
using Ecl.Minecraft.Engine.Lifecycle;
using Ecl.Minecraft.Eula;
using Ecl.Minecraft.Install;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Java;
using Ecl.Minecraft.Launch;
using Ecl.Minecraft.Loaders;
using Ecl.Minecraft.Versions;
using Microsoft.Extensions.Logging;

namespace Ecl.App.ViewModels;

public sealed partial class InstancesViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan InstanceReconciliationInterval = TimeSpan.FromSeconds(5);

    private readonly IInstanceService _instances;
    private readonly IAccountService _accounts;
    private readonly IAuthServerService _authServers;
    private readonly IMicrosoftLoginSessionService _microsoftLoginSessions;
    private readonly ILaunchService _launchService;
    private readonly IVersionInstallService _installService;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _localizer;
    private readonly IAppPaths _paths;
    private readonly IJavaLocator _javaLocator;
    private readonly IJavaSelectionService _javaSelection;
    private readonly IMemoryAllocationService _memoryAllocation;
    private readonly IJavaInstallService _javaInstall;
    private readonly IVersionResolver _versionResolver;
    private readonly IEulaService _eula;
    private readonly IDownloadController _downloads;
    private readonly ICrashReportService _crashReports;
    private readonly IDiagnosticPackageService _diagnostics;
    private readonly Ecl.Minecraft.World.WorldWorkbenchService _worldWorkbench;
    private readonly Ecl.Core.Storage.InstanceSourceService _instanceSources;
    private readonly Ecl.Core.Storage.Discovery.IInstanceDiscoveryService? _discovery;
    private readonly Ecl.Core.Storage.IWorkspaceService _workspace;
    private readonly IDialogEngine _dialogsEngine;
    private readonly Ecl.Operations.IOperationService _operations;
    private readonly Ecl.App.Services.IExternalLinkService _links;
    private readonly Ecl.App.Services.SecurityRiskConsent _securityConsent;
    private readonly Ecl.Minecraft.Engine.Lifecycle.IInstanceDeletionService _deletions;
    private readonly IResultDialogService? _resultDialogs;
    private readonly IExternalInstanceImportService? _externalImport;
    private readonly Microsoft.Extensions.Logging.ILogger<InstancesViewModel>? _logger;
    private readonly IAccountAppearanceService? _appearances;
    private readonly IAccountSkinImageLoader? _skinImages;
    private CancellationTokenSource? _appearanceCancellation;
    private int _appearanceGeneration;
    private bool _initialized;
    private bool _suppressAccountSelection;
    private bool _hasCompletedInstanceRead;
    private readonly SemaphoreSlim _instanceRefreshGate = new(1, 1);
    private readonly DispatcherTimer _instanceReconciliationTimer;

    /// <summary>当前正在进行的 Microsoft 登录会话；取消按钮通过它终止登录。</summary>
    private IMicrosoftLoginSession? _activeMicrosoftLogin;

    /// <summary>打开当前实例的独立工作区页面。</summary>
    public Action<string>? NavigateToDetails { get; set; }

    /// <summary>从实例工作区返回实例列表。</summary>
    public Action? NavigateBackFromDetails { get; set; }

    public Func<string, Task<string>>? GetModHealthSummary { get; set; }

    /// <summary>
    /// 本地整合包解析成功后的统一出口（instances.md §5.4）：由 Shell 接线到
    /// “下载中心 → 实例版本 · 整合包模式”。主动选择与全局拖拽共用本入口。
    /// </summary>
    public Func<string, Task>? OpenModpackDeployment { get; set; }

    public ObservableCollection<InstanceItemViewModel> Instances { get; } = [];

    public ObservableCollection<InstanceSourceGroupViewModel> SourceGroups { get; } = [];

    public bool HasSourceGroups => SourceGroups.Count > 0;

    public ObservableCollection<AccountItemViewModel> Accounts { get; } = [];

    public ObservableCollection<AuthServerItemViewModel> AuthServers { get; } = [];

    /// <summary>只有第三方账户才有“账户设置”可编辑（服务器地址与注册链接）。</summary>
    public bool CanOpenAccountSettings => SelectedAccount?.Model.Type == AccountType.ThirdParty;

    public ObservableCollection<LaunchStepItemViewModel> LaunchSteps => Operation.LaunchSteps;

    /// <summary>
    /// 主页启动面板与实例列表页共用的操作结果显示状态。
    /// 实例工作区不使用这一份，而是各自持有 <see cref="InstanceOperationState"/>（B2 步骤 1c）。
    /// </summary>
    public InstanceOperationState Operation { get; } = new();

    [ObservableProperty]
    private InstanceItemViewModel? _selectedInstance;

    [ObservableProperty]
    private AccountItemViewModel? _selectedAccount;

    /// <summary>打开网页的统一回调（由 Shell 注入：优先内置浏览器扩展，未安装则回退系统浏览器）。</summary>
    public Func<string, Task<WebOpenDestination>>? OpenWebUrlAsync { get; set; }

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _statusActionText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusAction))]
    private string _statusActionUrl = string.Empty;

    public bool HasStatusAction => !string.IsNullOrWhiteSpace(StatusActionUrl);

    [RelayCommand]
    private async Task OpenStatusActionAsync()
    {
        if (string.IsNullOrWhiteSpace(StatusActionUrl))
        {
            return;
        }

        await OpenWebUrlCoreAsync(StatusActionUrl).ConfigureAwait(true);
    }

    private Task<WebOpenDestination> OpenWebUrlCoreAsync(string url)
    {
        if (OpenWebUrlAsync is not null)
        {
            return OpenWebUrlAsync(url);
        }

        return Task.FromResult(_links.Open(url) ? WebOpenDestination.SystemBrowser : WebOpenDestination.Failed);
    }

    private void ClearStatusAction()
    {
        StatusActionText = string.Empty;
        StatusActionUrl = string.Empty;
    }

    private void SetMicrosoftStatusAction(string? errorCode)
    {
        (string TextKey, string Url)? action = errorCode switch
        {
            "auth.no_entitlement" => ("instances.microsoftAction.buyMinecraft", OfflineAccountDialogViewModel.OfficialMinecraftWebsiteUrl),
            "auth.no_minecraft_profile" => ("instances.microsoftAction.createProfile", "https://www.minecraft.net/msaprofile"),
            "auth.xsts_no_xbox_account" or "auth.xsts_adult_verification" or "auth.xsts_child_account"
                => ("instances.microsoftAction.openXbox", "https://www.xbox.com/"),
            "auth.microsoft_denied" or "auth.microsoft_token"
                => ("instances.microsoftAction.recoverPassword", "https://account.live.com/password/reset"),
            _ => null,
        };

        if (action is { } value)
        {
            StatusActionText = _localizer.Get(value.TextKey);
            StatusActionUrl = value.Url;
        }
    }

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>实例列表正在读取（首次进入或刷新）；用于加载态，不表示任何长任务。</summary>
    [ObservableProperty]
    private bool _isLoadingInstances;

    /// <summary>实例读取失败原因；仅在没有可展示实例时呈现错误态。</summary>
    [ObservableProperty]
    private string _instanceLoadError = string.Empty;

    /// <summary>Microsoft 登录进行中：仅用于显示“取消登录”，不参与启动等其它忙碌判定。</summary>
    [ObservableProperty]
    private bool _isMicrosoftSignInActive;

    [ObservableProperty]
    private bool _isInstalling;

    [ObservableProperty]
    private bool _installIndeterminate;

    [ObservableProperty]
    private double _installProgressValue;

    [ObservableProperty]
    private string _javaStatus = string.Empty;

    [ObservableProperty]
    private string _downloadSpeedText = string.Empty;

    [ObservableProperty]
    private string _downloadPauseButtonText = string.Empty;

    [ObservableProperty]
    private bool _isDownloadPaused;

    [ObservableProperty]
    private bool _canPauseDownload;

    [ObservableProperty]
    private bool _isCheckingHealth;

    [ObservableProperty]
    private bool _isAnalyzingCrash;

    public bool HasSelection => SelectedInstance is not null;

    public bool IsEmpty => Instances.Count == 0;

    /// <summary>实例列表加载中（此时不显示空态文案）。</summary>
    public bool ShowLoadingState => IsLoadingInstances && Instances.Count == 0;

    /// <summary>读取失败且没有任何可展示实例；失败原因通过 <see cref="InstanceLoadError"/> 呈现。</summary>
    public bool ShowErrorState => !IsLoadingInstances && HasInstanceLoadError && Instances.Count == 0;

    public bool HasInstanceLoadError => !string.IsNullOrWhiteSpace(InstanceLoadError);

    public bool HasCompletedInstanceRead => _hasCompletedInstanceRead;

    /// <summary>真正的空列表：读取完成、没有错误、也没有实例。</summary>
    public bool ShowEmptyState => !IsLoadingInstances && !HasInstanceLoadError && Instances.Count == 0;

    public string InstanceCountText => _localizer.Get("instances.count", Instances.Count);

    public string SelectedInstanceName => SelectedInstance?.Name ?? string.Empty;

    public string SelectedInstanceMeta => SelectedInstance?.VersionText ?? string.Empty;

    public string SelectedInstancePath => SelectedInstance is null
        ? string.Empty
        : InstancePaths.GetGameDirectory(_paths, SelectedInstance.Model);

    public string SelectedInstanceCreated => SelectedInstance is null
        ? string.Empty
        : _localizer.Get("instances.createdAt", SelectedInstance.Model.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd"));

    public string SelectedInstanceComponents => SelectedInstance is null
        ? string.Empty
        : GetInstanceComponents(SelectedInstance.Model);

    /// <summary>
    /// 组件摘要的统一入口；格式化实现见 <see cref="InstanceComponentsPresentation"/>，
    /// 实例列表、基本信息与修改页共用同一套文案。
    /// </summary>
    public string GetInstanceComponents(GameInstance model) =>
        InstanceComponentsPresentation.Describe(model, _localizer);

    public InstancesViewModel(
        IInstanceService instances,
        IAccountService accounts,
        IAuthServerService authServers,
        IMicrosoftLoginSessionService microsoftLoginSessions,
        ILaunchService launchService,
        IVersionInstallService installService,
        ISettingsService settings,
        IDialogService dialogs,
        ILocalizer localizer,
        IAppPaths paths,
        IJavaLocator javaLocator,
        IJavaSelectionService javaSelection,
        IMemoryAllocationService memoryAllocation,
        IJavaInstallService javaInstall,
        IVersionResolver versionResolver,
        IEulaService eula,
        IDownloadController downloads,
        ICrashReportService crashReports,
        IDiagnosticPackageService diagnostics,
        Ecl.Minecraft.World.WorldWorkbenchService worldWorkbench,
        Ecl.Core.Storage.InstanceSourceService instanceSources,
        Ecl.Core.Storage.IWorkspaceService workspace,
        IDialogEngine dialogsEngine,
        Ecl.Operations.IOperationService operations,
        Ecl.App.Services.IExternalLinkService links,
        Ecl.Minecraft.Engine.Lifecycle.IInstanceDeletionService deletions,
        Ecl.App.Services.SecurityRiskConsent securityConsent,
        IAccountAppearanceService? appearances = null,
        IAccountSkinImageLoader? skinImages = null,
        Ecl.Core.Storage.Discovery.IInstanceDiscoveryService? discovery = null,
        IResultDialogService? resultDialogs = null,
        Microsoft.Extensions.Logging.ILogger<InstancesViewModel>? logger = null,
        IExternalInstanceImportService? externalImport = null)
    {
        _instances = instances;
        _externalImport = externalImport;
        _accounts = accounts;
        _authServers = authServers;
        _microsoftLoginSessions = microsoftLoginSessions;
        _launchService = launchService;
        _installService = installService;
        _settings = settings;
        _dialogs = dialogs;
        _localizer = localizer;
        _paths = paths;
        _javaLocator = javaLocator;
        _javaSelection = javaSelection;
        _memoryAllocation = memoryAllocation;
        _javaInstall = javaInstall;
        _versionResolver = versionResolver;
        _eula = eula;
        _downloads = downloads;
        _crashReports = crashReports;
        _diagnostics = diagnostics;
        _worldWorkbench = worldWorkbench;
        _instanceSources = instanceSources;
        _workspace = workspace;
        _dialogsEngine = dialogsEngine;
        _operations = operations;
        _links = links;
        _deletions = deletions;
        _securityConsent = securityConsent;
        _appearances = appearances;
        _skinImages = skinImages;
        _discovery = discovery;
        _resultDialogs = resultDialogs;
        _logger = logger;

        DownloadPauseButtonText = _localizer.Get("instances.download.pause");
        _instanceReconciliationTimer = new DispatcherTimer(
            DispatcherPriority.Background,
            Dispatcher.CurrentDispatcher)
        {
            Interval = InstanceReconciliationInterval,
        };
        _instanceReconciliationTimer.Tick += OnInstanceReconciliationTick;
    }

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        await RefreshAuthServersAsync().ConfigureAwait(true);
        await RefreshAccountsAsync().ConfigureAwait(true);
        await RefreshInstancesAsync().ConfigureAwait(true);
        await UpdateJavaStatusAsync().ConfigureAwait(true);
        if (!_instanceReconciliationTimer.IsEnabled)
        {
            _instanceReconciliationTimer.Start();
        }
    }

    partial void OnIsLoadingInstancesChanged(bool value) => RaiseInstanceStateChanged();

    partial void OnInstanceLoadErrorChanged(string value) => RaiseInstanceStateChanged();

    private void RaiseInstanceStateChanged()
    {
        OnPropertyChanged(nameof(ShowLoadingState));
        OnPropertyChanged(nameof(ShowErrorState));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasInstanceLoadError));
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await RefreshAuthServersAsync().ConfigureAwait(true);
        await RefreshAccountsAsync().ConfigureAwait(true);
        await RefreshInstancesAsync().ConfigureAwait(true);
        await UpdateJavaStatusAsync().ConfigureAwait(true);
        await RefreshSourceGroupsAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// “添加MC目录”（instances.md §4）：打开“已经选择的目录”弹窗。
    /// 弹窗内的解绑/删除都由领域服务执行；本方法只负责打开与刷新。
    /// </summary>
    [RelayCommand]
    private async Task AddDirectoryAsync()
    {
        if (!_dialogsEngine.IsAvailable)
        {
            return;
        }

        var dialog = new InstanceDirectoryDialogViewModel(
            _workspace,
            _instanceSources,
            _dialogsEngine,
            _dialogs,
            _localizer,
            DeleteInstancesInDirectoryAsync,
            _discovery,
            _instances);

        await dialog.LoadAsync().ConfigureAwait(true);
        await _dialogsEngine.ShowAsync(new DialogRequest
        {
            Title = dialog.Title,
            Content = dialog,
            MinWidth = 520,
            MaxWidth = 680,
            MaxHeight = 640,
            InitialFocus = DialogInitialFocus.FirstFocusable,
        }).ConfigureAwait(true);

        await RefreshSourceGroupsAsync().ConfigureAwait(true);
        await RefreshInstancesAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// 目录行的“删除实例”：逐个使用实例卡片同一条删除计划与确认流程，
    /// 用户对每个实例都可以取消；外部只读版本不会被删除。
    /// </summary>
    private async Task DeleteInstancesInDirectoryAsync(string directoryPath)
    {
        var targets = Instances
            .Where(item => IsUnderDirectory(directoryPath, item.PathText))
            .ToArray();

        if (targets.Length == 0)
        {
            StatusMessage = _localizer.Get("instanceDirectories.noManagedInstances", directoryPath);
            return;
        }

        foreach (var target in targets)
        {
            SelectedInstance = target;
            await DeleteInstanceAsync(target).ConfigureAwait(true);
        }
    }

    private static bool IsUnderDirectory(string directoryPath, string candidatePath)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
            var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            return string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase)
                   || candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                   || candidate.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// “导入整合包”（instances.md §5.1）：只允许 .zip / .mrpack，读取清单后给出失败或成功状态。
    /// 解析成功后统一进入“下载中心 → 实例版本”的整合包模式（§5.4），与在线下载共用同一部署流程；
    /// 本页不建立第二套安装表单，也不直接把整合包写入任何一个已有实例。
    /// </summary>
    [RelayCommand]
    private async Task ImportModpackAsync()
    {
        var archive = _dialogs.PickOpenFile(
            _localizer.Get("instances.modpack.pickTitle"),
            _localizer.Get("instances.modpack.filter"));
        if (string.IsNullOrWhiteSpace(archive))
        {
            return;
        }

        await ImportModpackFileAsync(archive).ConfigureAwait(true);
    }

    /// <summary>直接导入 Prism Launcher / MultiMC 实例目录（含 GTNH Java 17-25 + LWJGL3ify）。</summary>
    [RelayCommand]
    private async Task ImportPrismInstanceAsync()
    {
        if (_externalImport is null)
        {
            StatusMessage = "当前环境未启用 Prism 实例导入服务。";
            return;
        }

        var folder = _dialogs.PickFolder("选择 Prism / MultiMC 实例目录（包含 mmc-pack.json 或 instance.cfg）");
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        var imported = await _externalImport.ImportPrismDirectoryAsync(folder).ConfigureAwait(true);
        if (!imported.IsSuccess)
        {
            StatusMessage = imported.Error?.Message ?? "导入 Prism 实例失败。";
            _dialogs.ShowError("导入 Prism/MultiMC 实例失败", StatusMessage);
            return;
        }

        await RefreshAsync().ConfigureAwait(true);
        StatusMessage = $"已导入 Prism/MultiMC 实例：{imported.Value!.Name}（MC {imported.Value.GameVersion}）。";
        NavigateToDetails?.Invoke(imported.Value.Id);
    }

    /// <summary>为指定实例在桌面创建双击直启快捷方式。</summary>
    [RelayCommand]
    private void CreateInstanceShortcut(InstanceItemViewModel? item)
    {
        var target = item ?? SelectedInstance;
        if (target is null)
        {
            return;
        }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            StatusMessage = "无法定位 ECL 可执行文件，未创建快捷方式。";
            return;
        }

        var result = Ecl.Deployment.ShortcutService.CreateInstanceDesktopShortcut(
            target.Model.Name,
            target.Model.Id,
            exe,
            target.Model.IconPath);
        StatusMessage = result.IsSuccess
            ? $"已在桌面创建直启快捷方式：{Path.GetFileName(result.Value!)}"
            : result.Error?.Message ?? "创建快捷方式失败。";
    }

    /// <summary>在文件资源管理器中打开指定实例的游戏目录。</summary>
    [RelayCommand]
    private void OpenInstanceDirectory(InstanceItemViewModel? item)
    {
        var target = item ?? SelectedInstance;
        if (target is null)
        {
            return;
        }

        try
        {
            var dir = InstancePaths.GetGameDirectory(_paths, target.Model);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception exception)
        {
            StatusMessage = $"打开实例目录失败：{exception.Message}";
        }
    }

    /// <summary>直接启动指定实例（供实例卡片右键菜单调用）。</summary>
    [RelayCommand]
    private async Task LaunchSpecificInstanceAsync(InstanceItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        SelectedInstance = item;
        if (LaunchCommand.CanExecute(null))
        {
            await LaunchCommand.ExecuteAsync(null).ConfigureAwait(true);
        }
    }

    /// <summary>主动选择与全局拖拽共用的解析入口。</summary>
    public async Task ImportModpackFileAsync(string archivePath)
    {
        var inspection = ModpackArchiveInspector.Read(archivePath);
        if (!inspection.IsSuccess)
        {
            _dialogs.ShowError(
                _localizer.Get("instances.modpack.title"),
                _localizer.Get("instances.modpack.notFound"));
            return;
        }

        if (OpenModpackDeployment is null)
        {
            // 只可能发生在页面接线缺失时；明确报错，不伪造进入部署模式或直接创建实例。
            StatusMessage = _localizer.Get("instances.modpack.deploymentUnavailable");
            return;
        }

        await OpenModpackDeployment(archivePath).ConfigureAwait(true);
    }

    private async Task RefreshSourceGroupsAsync()
    {
        try
        {
            SourceGroups.Clear();
            if (_discovery is not null)
            {
                // F-02：来源分组以持久发现目录为准，扫描只刷新证据，不用内存结果冒充身份。
                await _discovery.ScanAsync().ConfigureAwait(true);
                var catalog = await _discovery.GetCatalogAsync(includeInactive: true).ConfigureAwait(true);
                if (!catalog.IsSuccess)
                {
                    StatusMessage = catalog.Error!.Message;
                    OnPropertyChanged(nameof(HasSourceGroups));
                    return;
                }

                var primaryId = _workspace.Primary?.Id;
                foreach (var root in _workspace.Roots.Where(root =>
                             !string.Equals(root.Id, primaryId, StringComparison.Ordinal)))
                {
                    var samples = catalog.Value!.Entries
                        .Where(entry => string.Equals(entry.RootId, root.Id, StringComparison.Ordinal))
                        .Where(entry => entry.Status is not (
                            Ecl.Core.Storage.Discovery.DiscoveryEntryStatus.Missing or
                            Ecl.Core.Storage.Discovery.DiscoveryEntryStatus.Unbound or
                            Ecl.Core.Storage.Discovery.DiscoveryEntryStatus.SourceMissing))
                        .ToArray();
                    var accessible = root.Status is not (
                        Ecl.Core.Storage.WorkspaceStatus.Missing or
                        Ecl.Core.Storage.WorkspaceStatus.NotAccessible or
                        Ecl.Core.Storage.WorkspaceStatus.Unavailable);
                    SourceGroups.Add(new InstanceSourceGroupViewModel(
                        root.Name,
                        root.Path,
                        accessible,
                        samples.Select(entry => new InstanceSourceItemViewModel(
                            entry.DisplayName,
                            entry.GameVersion ?? _localizer.Get("instances.source.versionUnknown"),
                            entry.Loader,
                            false)
                        {
                            Availability = entry.ImportedInstanceId is not null
                                ? _localizer.Get("instances.source.managed")
                                : _localizer.Get("instances.source.readOnly"),
                        }).ToArray(),
                        _localizer));
                }

                OnPropertyChanged(nameof(HasSourceGroups));
                return;
            }

            var legacy = await _instanceSources.ScanAllAsync().ConfigureAwait(true);
            foreach (var group in legacy.Groups)
            {
                SourceGroups.Add(new InstanceSourceGroupViewModel(
                    group.Source.Name,
                    group.Source.Path,
                    group.IsAccessible,
                    group.Instances.Select(instance => new InstanceSourceItemViewModel(
                        instance.Name,
                        instance.GameVersion ?? _localizer.Get("instances.source.versionUnknown"),
                        instance.Loader,
                        instance.CanLaunch)
                    {
                        Availability = instance.CanLaunch
                            ? _localizer.Get("instances.source.managed")
                            : _localizer.Get("instances.source.readOnly"),
                    }).ToArray(),
                    _localizer));
            }

            OnPropertyChanged(nameof(HasSourceGroups));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"实例来源扫描失败：{exception.Message}";
        }
    }

    [RelayCommand]
    private void ToggleDownloadPause()
    {
        if (!CanPauseDownload)
        {
            return;
        }

        if (IsDownloadPaused)
        {
            _downloads.Resume();
            IsDownloadPaused = false;
            DownloadPauseButtonText = _localizer.Get("instances.download.pause");
        }
        else
        {
            _downloads.Pause();
            IsDownloadPaused = true;
            DownloadPauseButtonText = _localizer.Get("instances.download.resume");
            DownloadSpeedText = _localizer.Get("instances.download.paused");
        }
    }

    private void BeginDownloadUi()
    {
        _downloads.Resume();
        CanPauseDownload = true;
        IsDownloadPaused = false;
        DownloadSpeedText = string.Empty;
        DownloadPauseButtonText = _localizer.Get("instances.download.pause");
    }

    private void EndDownloadUi()
    {
        _downloads.Resume();
        CanPauseDownload = false;
        IsDownloadPaused = false;
        DownloadSpeedText = string.Empty;
        DownloadPauseButtonText = _localizer.Get("instances.download.pause");
    }

    private static string FormatSpeed(double bytesPerSecond) => bytesPerSecond switch
    {
        >= 1024 * 1024 => $"{bytesPerSecond / 1024 / 1024:F1} MB/s",
        >= 1024 => $"{bytesPerSecond / 1024:F0} KB/s",
        > 0 => $"{bytesPerSecond:F0} B/s",
        _ => string.Empty,
    };

    [RelayCommand]
    private async Task DeleteInstanceAsync(InstanceItemViewModel? instance)
    {
        instance ??= SelectedInstance;
        if (instance is null || IsBusy)
        {
            return;
        }

        var planResult = await _deletions
            .PlanAsync(instance.Model.Id, deleteSnapshots: false, InstanceDeletionMode.DeleteManagedData)
            .ConfigureAwait(true);
        if (!planResult.IsSuccess)
        {
            StatusMessage = planResult.Error?.Message ?? string.Empty;
            return;
        }

        var plan = planResult.Value!;
        var mode = plan.Mode;
        if (_settings.Get<bool>("launcher.confirmBeforeDelete"))
        {
            var hasManagedData = plan.Entries.Any(entry =>
                entry.Role == InstanceDeletionEntryRole.ManagedGameData &&
                entry.Exists &&
                entry.CanDelete);
            var choice = _dialogs.ChooseInstanceDeletion(
                _localizer.Get("instances.deletePlanTitle"),
                BuildDeletionMessage(plan),
                hasManagedData);

            if (choice == InstanceDeletionChoice.Cancel)
            {
                return;
            }

            mode = choice == InstanceDeletionChoice.DeleteManagedData
                ? InstanceDeletionMode.DeleteManagedData
                : InstanceDeletionMode.RemoveRecordOnly;
            var replanned = await _deletions
                .PlanAsync(instance.Model.Id, deleteSnapshots: false, mode)
                .ConfigureAwait(true);
            if (!replanned.IsSuccess)
            {
                StatusMessage = replanned.Error?.Message ?? string.Empty;
                return;
            }

            plan = replanned.Value!;
        }

        if (plan.Blockers.Count > 0)
        {
            StatusMessage = string.Join("; ", plan.Blockers);
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _deletions.DeleteAsync(plan).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                StatusMessage = result.Error?.Message ?? string.Empty;
                return;
            }

            if (result.Value!.Journal.State != InstanceDeletionState.Purged)
            {
                StatusMessage = result.Value.Journal.ErrorMessage
                    ?? $"实例已隔离，但清理未完成：{result.Value.Journal.ErrorCode}";
                return;
            }

            await RefreshInstancesAsync().ConfigureAwait(true);
            StatusMessage = mode == InstanceDeletionMode.DeleteManagedData
                ? _localizer.Get("instances.deleted", instance.Name)
                : _localizer.Get("instances.deletedRecordOnly", instance.Name);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>把结构化删除计划转成用户可读的影响预览，而不是只确认实例名称。</summary>
    private string BuildDeletionMessage(InstanceDeletionPlanV2 plan)
    {
        var builder = new StringBuilder();
        builder.AppendLine(_localizer.Get("instances.deletePlanHeader", plan.InstanceName));
        builder.AppendLine();
        foreach (var entry in plan.Entries.Where(item => item.Exists))
        {
            builder.AppendLine($"[{entry.Role}] {entry.Path}");
        }

        builder.AppendLine();
        builder.AppendLine($"预计：{plan.EstimatedFiles} 文件 / {plan.EstimatedBytes} 字节");
        if (plan.IncludesWorldSaves)
        {
            builder.AppendLine(_localizer.Get("instances.deletePlanManagedData", plan.InstanceId));
        }

        if (plan.Snapshots.SnapshotCount > 0)
        {
            builder.AppendLine($"快照：{plan.Snapshots.SnapshotCount} 个，默认保留。");
        }

        if (plan.Blockers.Count > 0)
        {
            builder.AppendLine(string.Join("；", plan.Blockers));
        }

        return builder.ToString();
    }

    [RelayCommand]
    private Task LaunchAsync() => LaunchForAsync(SelectedInstance, Operation, dryRun: false);

    [RelayCommand]
    private Task DryRunAsync() => LaunchForAsync(SelectedInstance, Operation, dryRun: true);

    [RelayCommand]
    private Task AnalyzeCrashAsync() => AnalyzeCrashForAsync(SelectedInstance, Operation);

    /// <summary>
    /// 分析指定实例最近一次崩溃；进度写入调用方自己的状态，
    /// 因此实例工作区与主页/列表页同时使用时互不覆盖。
    /// </summary>
    internal async Task AnalyzeCrashForAsync(InstanceItemViewModel? item, InstanceOperationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (item is null)
        {
            StatusMessage = _localizer.Get("instances.selectFirst");
            return;
        }

        if (IsAnalyzingCrash)
        {
            return;
        }

        IsAnalyzingCrash = true;
        state.CrashAnalysisText = _localizer.Get("diagnostics.analyzing");
        try
        {
            var result = await _crashReports
                .AnalyzeLatestAsync(item.Model.Id)
                .ConfigureAwait(true);

            if (!result.IsSuccess)
            {
                state.CrashAnalysisText = result.Error?.ToString() ?? _localizer.Get("diagnostics.failed");
                return;
            }

            if (result.Value is null)
            {
                state.CrashAnalysisText = _localizer.Get("diagnostics.noCrash");
                return;
            }

            var analysis = result.Value;
            var builder = new System.Text.StringBuilder();
            builder.AppendLine(analysis.Summary);
            if (!string.IsNullOrWhiteSpace(analysis.SourcePath))
            {
                builder.AppendLine(_localizer.Get("diagnostics.source", analysis.SourcePath));
            }

            if (analysis.Suspects.Count > 0)
            {
                builder.AppendLine(_localizer.Get("diagnostics.suspects"));
                foreach (var suspect in analysis.Suspects)
                {
                    builder.AppendLine($"  {suspect.Name ?? suspect.ModId} ({suspect.ModId}) · {suspect.Score}");
                    foreach (var evidence in suspect.Evidence.Take(2))
                    {
                        builder.AppendLine($"    {evidence}");
                    }
                }
            }

            if (analysis.KeyLines.Count > 0)
            {
                builder.AppendLine(_localizer.Get("diagnostics.keyLines"));
                foreach (var line in analysis.KeyLines.Take(6))
                {
                    builder.AppendLine($"  {line}");
                }
            }

            state.CrashAnalysisText = builder.ToString().TrimEnd();
        }
        catch (Exception exception)
        {
            state.CrashAnalysisText = exception.Message;
        }
        finally
        {
            IsAnalyzingCrash = false;
        }
    }

    [RelayCommand]
    private Task ExportDiagnosticsAsync() => ExportDiagnosticsForAsync(SelectedInstance, Operation);

    [RelayCommand]
    private Task RepairFilesAsync() => RepairForAsync(SelectedInstance, Operation);

    [RelayCommand]
    private Task CheckHealthAsync() => CheckHealthForAsync(SelectedInstance, Operation);

    /// <summary>导出指定实例的诊断包；结果写入调用方自己的状态。</summary>
    internal async Task ExportDiagnosticsForAsync(InstanceItemViewModel? item, InstanceOperationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (item is null)
        {
            StatusMessage = _localizer.Get("instances.selectFirst");
            return;
        }

        state.DiagnosticStatus = _localizer.Get("diagnostics.exporting");
        try
        {
            var result = await _diagnostics
                .ExportAsync(item.Model.Id)
                .ConfigureAwait(true);

            state.DiagnosticStatus = result.IsSuccess
                ? _localizer.Get("diagnostics.exported", result.Value!.OutputPath, result.Value.Entries)
                : result.Error?.ToString() ?? _localizer.Get("diagnostics.exportFailed");
        }
        catch (Exception exception)
        {
            state.DiagnosticStatus = exception.Message;
        }
    }

    /// <summary>补全/修复指定实例：确认后走与安装相同的受控流程。</summary>
    internal Task UpdateModpackInPlaceForAsync(InstanceItemViewModel? item, InstanceOperationState state)
    {
        if (item is null)
        {
            StatusMessage = _localizer.Get("instances.selectFirst");
            return Task.CompletedTask;
        }

        var archivePath = _dialogs.PickOpenFile(
            "选择新版整合包归档",
            "整合包 (*.mrpack;*.zip)|*.mrpack;*.zip|所有文件 (*.*)|*.*");
        if (string.IsNullOrWhiteSpace(archivePath))
        {
            return Task.CompletedTask;
        }

        var gameDir = InstancePaths.GetGameDirectory(_paths, item.Model);
        var planResult = Ecl.Minecraft.Content.ModpackInPlaceUpdater.BuildPlan(gameDir, archivePath);
        if (!planResult.IsSuccess)
        {
            state.DiagnosticStatus = $"原地升级计划失败：{planResult.Error?.Message}";
            _logger?.LogWarning("实例 {Instance} 构建原地升级计划失败：{Error}", item.Name, planResult.Error?.Message);
            _dialogs.ShowInfo("无法原地升级整合包", planResult.Error?.Message ?? "无法解析该整合包归档。");
            return Task.CompletedTask;
        }

        var plan = planResult.Value!;
        var versionLabel = string.IsNullOrWhiteSpace(plan.NewPackVersion) ? string.Empty : $"（{plan.NewPackVersion}）";
        var summary =
            $"即将把实例「{item.Name}」原地升级至 {plan.NewPackName}{versionLabel}：\n\n" +
            $"• 清单新增托管模组：{plan.AddedManagedFiles.Count} 个\n" +
            $"• 清单移除旧托管模组：{plan.RemovedManagedFiles.Count} 个\n" +
            $"• 覆写配置文件：{plan.UpdatedOverrideFiles.Count} 个\n" +
            $"• 保留玩家自加模组：{plan.PreservedUserMods.Count} 个\n" +
            "• 所有世界存档（saves/）将严格保留，不会被覆盖。\n\n" +
            "注：新增的远端托管模组可通过「下载中心」或手动补充；现在先移除旧托管模组、应用覆写并更新托管清单。是否继续？";

        if (!_dialogs.Confirm("确认原地升级整合包", summary))
        {
            return Task.CompletedTask;
        }

        var applyResult = Ecl.Minecraft.Content.ModpackInPlaceUpdater.ApplyOverridesAndRecordManifest(
            gameDir,
            archivePath,
            plan);
        if (!applyResult.IsSuccess)
        {
            state.DiagnosticStatus = $"原地升级失败：{applyResult.Error?.Message}";
            _logger?.LogWarning("实例 {Instance} 原地升级失败：{Error}", item.Name, applyResult.Error?.Message);
            _dialogs.ShowInfo("原地升级失败", applyResult.Error?.Message ?? "应用覆写时出错。");
            return Task.CompletedTask;
        }

        var message = $"已完成原地升级至 {plan.NewPackName}{versionLabel}：已处理 {applyResult.Value} 项移除/覆写，保留 {plan.PreservedUserMods.Count} 个自加模组与全部存档。";
        state.DiagnosticStatus = message;
        StatusMessage = message;
        _logger?.LogInformation("实例 {Instance}：{Message}", item.Name, message);
        _dialogs.ShowInfo("原地升级完成", message);
        return Task.CompletedTask;
    }

    internal async Task RepairForAsync(InstanceItemViewModel? item, InstanceOperationState state)
    {
        if (item is null)
        {
            StatusMessage = _localizer.Get("instances.selectFirst");
            return;
        }

        if (!_dialogs.Confirm(
                _localizer.Get("instances.repairTitle"),
                _localizer.Get("instances.repairConfirm", item.Name),
                acknowledgementToken: null,
                kind: ConfirmationKind.Ordinary))
        {
            return;
        }

        if (!await InstallForAsync(item, state).ConfigureAwait(true))
        {
            return;
        }

        await ShowRepairResultAsync(item).ConfigureAwait(true);
    }

    /// <summary>
    /// 修复成功的非关键结果弹窗：受 <c>launcher.autoCloseSuccessDialogs</c> 影响，
    /// 且以 <see cref="DialogOutcome.Closed"/> 结束自动关闭（不伪造用户确认）。
    /// 弹窗失败只记录日志，页面状态已经写入任务状态。
    /// </summary>
    private async Task ShowRepairResultAsync(InstanceItemViewModel item)
    {
        if (_resultDialogs is null)
        {
            return;
        }

        try
        {
            await _resultDialogs.ShowResultAsync(new ResultDialogRequest(
                    _localizer.Get("instances.repair.done.title"),
                    _localizer.Get("instances.repair.done.message", item.Name),
                    IsCritical: false))
                .ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "展示实例修复结果失败。");
        }
    }

    /// <summary>对指定实例做启动前健康检查（试运行 + 账户 + 模组摘要）。</summary>
    internal async Task CheckHealthForAsync(InstanceItemViewModel? item, InstanceOperationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (item is null)
        {
            StatusMessage = _localizer.Get("instances.selectFirst");
            return;
        }

        if (IsBusy || IsCheckingHealth)
        {
            return;
        }

        IsCheckingHealth = true;
        IsBusy = true;
        state.HealthReportText = _localizer.Get("instances.healthChecking");
        try
        {
            var account = await _accounts.GetDefaultAccountAsync().ConfigureAwait(true);
            var report = await _launchService
                .LaunchAsync(item.Model.Id, dryRun: true)
                .ConfigureAwait(true);
            state.LaunchSteps.Clear();
            foreach (var step in report.Steps)
            {
                state.LaunchSteps.Add(new LaunchStepItemViewModel(step, _localizer));
            }

            // 命令预览会展示给用户（也可能被截图），token 只保留两端、中间脱敏。
            state.LaunchCommandPreview = SecretRedaction.CommandLine(report.CommandLine ?? string.Empty);
            var launchReady = report.Success && report.Steps.All(step => step.Status is LaunchStepStatus.Success or LaunchStepStatus.Skipped);
            state.LaunchStatus = _localizer.Get(launchReady ? "instances.healthLaunchReady" : "instances.healthLaunchIssues");
            var modSummary = GetModHealthSummary is null
                ? _localizer.Get("instances.healthModsUnavailable")
                : await GetModHealthSummary(item.Model.Id).ConfigureAwait(true);
            var accountStatus = account is null
                ? _localizer.Get("instances.healthAccountMissing")
                : _localizer.Get("instances.healthAccountReady", account.Name);
            state.HealthReportText = $"{accountStatus}{Environment.NewLine}{modSummary}";
        }
        catch (Exception exception)
        {
            state.HealthReportText = _localizer.Get("instances.healthFailed", exception.Message);
        }
        finally
        {
            IsCheckingHealth = false;
            IsBusy = false;
        }
    }

    /// <summary>
    /// 对指定实例执行版本/加载器补全安装；进度写入调用方自己的状态。
    /// 入口是实例工作区的「补全/修复」（<see cref="RepairForAsync"/>）：既有实例的安装不经过
    /// 下载中心的新建实例流程，两者只共用领域安装服务。
    /// </summary>
    internal async Task<bool> InstallForAsync(InstanceItemViewModel? item, InstanceOperationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (item is null)
        {
            StatusMessage = _localizer.Get("instances.selectFirst");
            return false;
        }

        if (IsBusy)
        {
            return false;
        }

        IsBusy = true;
        IsInstalling = true;
        InstallIndeterminate = true;
        InstallProgressValue = 0;
        state.InstallStatus = _localizer.Get("instances.installing");
        BeginDownloadUi();

        var progress = new Progress<InstallProgress>(update =>
        {
            InstallIndeterminate = update.IsIndeterminate;
            InstallProgressValue = update.Percent;
            var progressMessage = string.IsNullOrWhiteSpace(update.CurrentFileCategory)
                ? update.Message
                : $"{update.Message} · {update.CurrentFileCategory}";
            state.InstallStatus = update.TotalFiles > 0
                ? $"{progressMessage} ({update.CompletedFiles}/{update.TotalFiles})"
                : progressMessage;
            if (update.BytesPerSecond > 0)
            {
                DownloadSpeedText = FormatSpeed(update.BytesPerSecond);
            }
        });

        try
        {
            var result = await _installService
                .InstallAsync(item.Model.Id, progress)
                .ConfigureAwait(true);

            if (!result.IsSuccess)
            {
                state.InstallStatus = result.Error?.Message ?? _localizer.Get("instances.installFailed");
                StatusMessage = state.InstallStatus;
                return false;
            }

            InstallIndeterminate = false;
            InstallProgressValue = 100;
            state.InstallStatus = _localizer.Get("instances.installSucceeded");
            StatusMessage = state.InstallStatus;
            await UpdateJavaStatusAsync().ConfigureAwait(true);
            return true;
        }
        catch (Exception exception)
        {
            state.InstallStatus = _localizer.Get("instances.installFailed");
            StatusMessage = _localizer.Get("install.failed", exception.Message);
            return false;
        }
        finally
        {
            IsInstalling = false;
            IsBusy = false;
            EndDownloadUi();
        }
    }

    /// <summary>
    /// 添加离线账户与 Microsoft/Authlib 一样由独立按钮发起；用户名输入在统一 Dialog Engine
    /// 的内容弹窗中完成，不再占用主页或账号管理弹窗的内联输入区。
    /// </summary>
    [RelayCommand]
    private async Task AddOfflineAccountAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            var result = await _dialogsEngine.ShowAsync(new DialogRequest
            {
                Title = _localizer.Get("home.account.offline.title"),
                Content = new OfflineAccountDialogViewModel(
                    _accounts,
                    _localizer,
                    makeDefault: Accounts.Count == 0,
                    existingAccounts: Accounts.Select(item => item.Model).ToArray(),
                    openWebUrl: OpenWebUrlCoreAsync),
                MinWidth = 420,
                MaxWidth = 520,
                InitialFocus = DialogInitialFocus.Primary,
            }).ConfigureAwait(true);

            if (!result.IsPrimary || result.Value is not Account added)
            {
                return;
            }

            await RefreshAccountsAsync().ConfigureAwait(true);
            SelectedAccount = Accounts.FirstOrDefault(item => item.Id == added.Id) ?? SelectedAccount;
            StatusMessage = _localizer.Get("instances.accountAdded", added.Name);
        }
        catch (DialogHostUnavailableException)
        {
            StatusMessage = _localizer.Get("instances.dialogUnavailable");
        }
        catch (Exception exception)
        {
            StatusMessage = _localizer.Get("instances.accountAddFailed", exception.Message);
        }
    }

    /// <summary>
    /// 实机验证入口：只有用户主动点击才会打开浏览器并开始 Microsoft 登录。
    /// 启动器不会在启动时自动登录，也不会代替用户输入凭据。
    /// 登录期间可以取消（ADR 0065）：取消与提交互斥，未提交的账户永远不会写入。
    /// </summary>
    [RelayCommand]
    private async Task SignInMicrosoftAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ClearStatusAction();
        StatusMessage = _localizer.Get("instances.microsoftSigningIn");
        try
        {
            var started = _microsoftLoginSessions.BeginSignIn(
                new MicrosoftAuthenticationOptions { ClientId = MicrosoftClientIdentity.DefaultClientId },
                OpenBrowserAsync);

            if (!started.IsSuccess)
            {
                StatusMessage = DescribeMicrosoftSignInStartFailure(started.Error!);
                SetMicrosoftStatusAction(started.Error?.Code);
                return;
            }

            using var session = started.Value!;
            _activeMicrosoftLogin = session;
            IsMicrosoftSignInActive = true;

            MicrosoftLoginOutcome outcome;
            try
            {
                outcome = await session.Completion.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                StatusMessage = _localizer.Get("instances.microsoftSignInTimeout");
                return;
            }

            // 必须先提交再写账户：取消/超时发生在“令牌已取得、账户未写”的窗口时提交会失败，
            // 此时即使 outcome.Account 有值也必须丢弃，避免把已终止的登录结果落盘。
            if (!session.TryCommit() || outcome.Account is null)
            {
                StatusMessage = DescribeMicrosoftSignInOutcome(outcome);
                SetMicrosoftStatusAction(outcome.Error?.Code);
                return;
            }

            var added = await _accounts
                .AddAsync(outcome.Account, makeDefault: Accounts.Count == 0)
                .ConfigureAwait(true);
            if (!added.IsSuccess)
            {
                StatusMessage = added.Error!.Message;
                return;
            }

            await RefreshAccountsAsync().ConfigureAwait(true);
            SelectedAccount = Accounts.FirstOrDefault(item => item.Id == added.Value!.Id) ?? SelectedAccount;
            StatusMessage = _localizer.Get("instances.microsoftSignedIn", added.Value!.Name);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = _localizer.Get("instances.microsoftSignInCancelled");
        }
        catch (Exception exception)
        {
            StatusMessage = _localizer.Get(
                "instances.microsoftSignInFailed",
                "auth.exception",
                exception.Message);
        }
        finally
        {
            _activeMicrosoftLogin = null;
            IsMicrosoftSignInActive = false;
            IsBusy = false;
        }
    }

    /// <summary>取消进行中的 Microsoft 登录；终止成功后迟到的授权码不会再兑换成账户。</summary>
    [RelayCommand]
    private void CancelMicrosoftSignIn() =>
        _activeMicrosoftLogin?.Terminate(MicrosoftLoginStopReason.UserCancelled);

    private string DescribeMicrosoftSignInStartFailure(EclError error) => error.Code switch
    {
        "auth.callback_listener_unavailable" => _localizer.Get("instances.microsoftSignInListenerUnavailable"),
        _ => _localizer.Get("instances.microsoftSignInFailed", error.Code, error.Message),
    };

    private string DescribeMicrosoftSignInOutcome(MicrosoftLoginOutcome outcome) => outcome.StopReason switch
    {
        MicrosoftLoginStopReason.UserCancelled => _localizer.Get("instances.microsoftSignInCancelled"),
        MicrosoftLoginStopReason.TimedOut => _localizer.Get("instances.microsoftSignInTimeout"),
        MicrosoftLoginStopReason.CallbackRejected => _localizer.Get("instances.microsoftSignInDenied"),
        MicrosoftLoginStopReason.ProtocolViolation => _localizer.Get("instances.microsoftSignInRejected"),
        MicrosoftLoginStopReason.StateMismatch => string.Concat(
            _localizer.Get("instances.microsoftSignInStateMismatch"),
            " ",
            _localizer.Get("instances.microsoftSignInSecurityHint")),
        MicrosoftLoginStopReason.TokenExchangeFailed => _localizer.Get(
            "instances.microsoftSignInTokenFailed",
            outcome.Error is { Code.Length: > 0 } error
                ? $"{error.Code}：{error.Message}"
                : outcome.Error?.Message ?? _localizer.Get("instances.microsoftSignInTerminated")),
        MicrosoftLoginStopReason.ListenerUnavailable => _localizer.Get("instances.microsoftSignInListenerUnavailable"),
        _ => _localizer.Get("instances.microsoftSignInTerminated"),
    };

    /// <summary>
    /// 第三方账户只在这里创建：认证服务器地址（必填）与注册链接（可选）只出现在该对话框内。
    /// </summary>
    [RelayCommand]
    private async Task AddThirdPartyAccountAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            var result = await _dialogsEngine.ShowAsync(new DialogRequest
            {
                Title = _localizer.Get("authlib.dialog.newTitle"),
                Content = new AuthlibAccountDialogViewModel(
                    _authServers,
                    _accounts,
                    _links,
                    _localizer,
                    openWebUrl: OpenWebUrlCoreAsync),
                MinWidth = 460,
                MaxWidth = 560,
            }).ConfigureAwait(true);

            if (!result.IsPrimary || result.Value is not AuthlibAccountResult authenticated)
            {
                return;
            }

            await RefreshAuthServersAsync().ConfigureAwait(true);
            await RefreshAccountsAsync().ConfigureAwait(true);
            SelectedAccount = Accounts.FirstOrDefault(item => item.Id == authenticated.Account.Id)
                              ?? SelectedAccount;
            StatusMessage = _localizer.Get("instances.thirdPartySignedIn", authenticated.Account.Name);
        }
        catch (DialogHostUnavailableException)
        {
            StatusMessage = _localizer.Get("instances.dialogUnavailable");
        }
        catch (Exception exception)
        {
            StatusMessage = _localizer.Get("instances.thirdPartySignInFailed", "ui.exception", exception.Message);
        }
    }

    /// <summary>账户设置：编辑第三方账户所属服务器的地址与注册链接，可选重新登录。</summary>
    [RelayCommand]
    private async Task EditAccountSettingsAsync()
    {
        if (IsBusy || SelectedAccount is null || SelectedAccount.Model.Type != AccountType.ThirdParty)
        {
            return;
        }

        var account = SelectedAccount.Model;
        try
        {
            var server = string.IsNullOrWhiteSpace(account.AuthServerId)
                ? null
                : await _authServers.GetAsync(account.AuthServerId).ConfigureAwait(true);
            if (server is null)
            {
                StatusMessage = _localizer.Get("instances.authServerMissing");
                return;
            }

            var result = await _dialogsEngine.ShowAsync(new DialogRequest
            {
                Title = _localizer.Get("authlib.dialog.settingsTitle"),
                Content = new AuthlibAccountDialogViewModel(
                    _authServers,
                    _accounts,
                    _links,
                    _localizer,
                    server,
                    account,
                    openWebUrl: OpenWebUrlCoreAsync),
                MinWidth = 460,
                MaxWidth = 560,
            }).ConfigureAwait(true);

            if (!result.IsPrimary || result.Value is not AuthlibAccountResult)
            {
                return;
            }

            await RefreshAuthServersAsync().ConfigureAwait(true);
            await RefreshAccountsAsync().ConfigureAwait(true);
            SelectedAccount = Accounts.FirstOrDefault(item => item.Id == account.Id) ?? SelectedAccount;
            StatusMessage = _localizer.Get("instances.accountSettingsSaved");
        }
        catch (DialogHostUnavailableException)
        {
            StatusMessage = _localizer.Get("instances.dialogUnavailable");
        }
        catch (Exception exception)
        {
            StatusMessage = _localizer.Get("instances.thirdPartySignInFailed", "ui.exception", exception.Message);
        }
    }

    /// <summary>
    /// 移除账号（home.md §5.1 账号菜单）：确认后只删除账户注册记录与受保护凭据，
    /// 不触碰实例设置、实例目录或其它账户。
    /// </summary>
    [RelayCommand]
    private async Task RemoveAccountAsync()
    {
        if (IsBusy || SelectedAccount is not { } account)
        {
            return;
        }

        if (!_dialogs.Confirm(
                _localizer.Get("accounts.remove.title"),
                _localizer.Get("accounts.remove.message", account.DisplayName)))
        {
            return;
        }

        try
        {
            var result = await _accounts.RemoveAsync(account.Id).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                StatusMessage = result.Error?.Message ?? string.Empty;
                return;
            }

            await RefreshAccountsAsync().ConfigureAwait(true);
            StatusMessage = _localizer.Get("accounts.removed", account.DisplayName);
        }
        catch (Exception exception)
        {
            StatusMessage = _localizer.Get("instances.thirdPartySignInFailed", "ui.exception", exception.Message);
        }
    }

    /// <summary>扫描游戏目录的 versions 文件夹，把其它启动器安装的版本导入为实例。</summary>
    [RelayCommand]
    private async Task ImportVersionsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var detected = await _instances.ScanVersionsAsync().ConfigureAwait(true);
        if (detected.Count == 0)
        {
            StatusMessage = _localizer.Get("instances.importNone");
            return;
        }

        try
        {
            var result = await _dialogsEngine.ShowAsync(new DialogRequest
            {
                Title = _localizer.Get("instances.importTitle"),
                Content = new VersionImportDialogViewModel(_instances, _operations, _localizer, detected),
                MinWidth = 480,
                MaxWidth = 660,
                MinHeight = 360,
                MaxHeight = 560,
            }).ConfigureAwait(true);

            if (!result.IsPrimary || result.Value is not VersionImportResult imported)
            {
                return;
            }

            await RefreshInstancesAsync().ConfigureAwait(true);
            StatusMessage = _localizer.Get("instances.imported", imported.ImportedCount);
        }
        catch (DialogHostUnavailableException)
        {
            StatusMessage = _localizer.Get("instances.dialogUnavailable");
        }
    }

    private static Task OpenBrowserAsync(Uri uri)
    {
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    /// <summary>实例库只负责展示；打开工作区时才进入运行设置、模组、日志与诊断。</summary>
    [RelayCommand]
    private void OpenWorkspace(InstanceItemViewModel? instance)
    {
        instance ??= SelectedInstance;
        if (instance is null)
        {
            return;
        }

        SelectedInstance = instance;
        NavigateToDetails?.Invoke(instance.Model.Id);
    }

    [RelayCommand]
    private void BackToInstances() => NavigateBackFromDetails?.Invoke();

    [RelayCommand]
    private void OpenInstanceFolder() => OpenInstanceFolderFor(SelectedInstance);

    [RelayCommand]
    private void OpenModsFolder() => OpenModsFolderFor(SelectedInstance);

    [RelayCommand]
    private void ExportLatestLog()
    {
        var message = ExportLatestLogFor(SelectedInstance);
        if (message.Length > 0)
        {
            StatusMessage = message;
        }
    }

    /// <summary>打开指定实例的数据目录（实例工作区使用显式实例）。</summary>
    internal void OpenInstanceFolderFor(InstanceItemViewModel? item) =>
        OpenSelectedDirectory(GetInstanceFolderPath(_paths, item));

    /// <summary>
    /// “打开实例目录”指向游戏实际读写的数据目录：自建实例为托管 <c>minecraft</c>，
    /// 导入或版本隔离实例为元数据记录的 <see cref="GameInstance.GameDirectory"/>。
    /// 不能返回 ECL 保存 <c>instance.json</c> 的实例记录目录。
    /// </summary>
    internal static string? GetInstanceFolderPath(IAppPaths paths, InstanceItemViewModel? item) =>
        item is null ? null : InstancePaths.GetGameDirectory(paths, item.Model);

    /// <summary>打开指定实例的模组目录。</summary>
    internal void OpenModsFolderFor(InstanceItemViewModel? item) =>
        OpenSelectedDirectory(item is null ? null : Path.Combine(InstancePaths.GetGameDirectory(_paths, item.Model), "mods"));

    /// <summary>
    /// 导出指定实例的 latest.log，返回给调用方显示的结果文案（空字符串表示用户取消或无操作）。
    /// </summary>
    internal string ExportLatestLogFor(InstanceItemViewModel? item)
    {
        if (item is null)
        {
            return string.Empty;
        }

        var source = Path.Combine(InstancePaths.GetGameDirectory(_paths, item.Model), "logs", "latest.log");
        if (!File.Exists(source))
        {
            return "该实例尚无 latest.log；请先运行一次游戏。";
        }

        if (!_dialogs.Confirm(
                "导出运行日志",
                "latest.log 可能包含服务器地址、玩家名称或其他运行环境信息。请确认目标文件仅分享给可信任的人。"))
        {
            return string.Empty;
        }

        var destination = _dialogs.PickSaveFile(
            "导出最近一次运行日志",
            "日志文件 (*.log)|*.log|所有文件 (*.*)|*.*",
            $"{item.Name}-latest.log");
        if (destination is null)
        {
            return string.Empty;
        }

        try
        {
            File.Copy(source, destination, overwrite: true);
            return $"日志已导出：{destination}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"导出日志失败：{exception.Message}";
        }
    }

    /// <summary>打开"世界与服务器"工作台（列表页与主页共用的全局选中实例入口）。</summary>
    [RelayCommand]
    private void OpenWorldWorkbench() => OpenWorldWorkbenchFor(SelectedInstance);

    /// <summary>打开指定实例的“世界与服务器”工作台（显式实例，不读全局选中状态）。</summary>
    internal void OpenWorldWorkbenchFor(InstanceItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var window = new WorldWorkbenchWindow(
            _worldWorkbench,
            _dialogs,
            item.Model.Id,
            item.Name,
            launchQuickPlay: target => LaunchForAsync(item, Operation, dryRun: false, quickPlay: target))
        {
            Owner = Application.Current.MainWindow,
        };
        window.ShowDialog();
    }

    private void OpenSelectedDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            StatusMessage = $"无法打开目录：{exception.Message}";
        }
    }

    partial void OnSelectedInstanceChanged(InstanceItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedInstanceName));
        OnPropertyChanged(nameof(SelectedInstanceMeta));
        OnPropertyChanged(nameof(SelectedInstancePath));
        OnPropertyChanged(nameof(SelectedInstanceCreated));
        OnPropertyChanged(nameof(SelectedInstanceComponents));

        Operation.ResetLaunchReport();
        InstallProgressValue = 0;
        InstallIndeterminate = false;

        _ = RefreshJavaSelectionAsync();
    }

    partial void OnSelectedAccountChanged(AccountItemViewModel? value)
    {
        OnPropertyChanged(nameof(CanOpenAccountSettings));

        if (_suppressAccountSelection || value is null || value.IsDefault)
        {
            return;
        }

        // 用户主动换号后，上一条“已添加 SecondPlayer”等操作结果不再对应当前账号。
        StatusMessage = string.Empty;
        _ = SetDefaultAccountAsync(value.Id);
    }

    private bool EnsureEulaConsent()
    {
        if (_eula.HasAccepted)
        {
            return true;
        }

        if (!_dialogs.Confirm(
                _localizer.Get("eula.title"),
                _localizer.Get("eula.prompt")))
        {
            return false;
        }

        var result = _eula.Accept();
        if (!result.IsSuccess)
        {
            _dialogs.ShowError(
                _localizer.Get("eula.saveFailedTitle"),
                result.Error?.Message ?? string.Empty);
            return false;
        }

        _dialogs.ShowInfo(
            _localizer.Get("eula.noticeTitle"),
            _localizer.Get("eula.multiplayerNotice"));

        return true;
    }

    private async Task<bool> ConfirmJavaBeforeLaunchAsync(GameInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var versionResult = await _versionResolver.ResolveAsync(instance.VersionId).ConfigureAwait(true);
        if (!versionResult.IsSuccess)
        {
            return true;
        }

        var selection = await _javaSelection
            .ResolveAsync(instance, versionResult.Value)
            .ConfigureAwait(true);

        if (selection.IsBlocked)
        {
            var blockedMessage = selection.Compatibility?.Status switch
            {
                JavaCompatibilityStatus.UnsupportedArchitecture => _localizer.Get(
                    "instances.java.unsupported32",
                    selection.Runtime?.DisplayName ?? "Java"),
                JavaCompatibilityStatus.RequirementsConflict => _localizer.Get(
                    "instances.java.conflict",
                    selection.Decision?.Requirements?.Explain() ?? string.Empty),
                _ => selection.BlockReason ?? _localizer.Get("instances.java.blocked"),
            };
            _dialogs.ShowError(_localizer.Get("instances.java.blockedTitle"), blockedMessage);
            return false;
        }

        if (selection.Runtime is null)
        {
            var shouldDownload = _dialogs.Confirm(
                _localizer.Get("instances.java.downloadTitle"),
                _localizer.Get("instances.java.downloadPrompt"),
                acknowledgementToken: null,
                kind: ConfirmationKind.Ordinary);

            if (shouldDownload)
            {
                await DownloadJavaForLaunchAsync(instance).ConfigureAwait(true);
            }

            return false;
        }

        if (selection.Compatibility is null ||
            selection.Compatibility.IsCompatible)
        {
            return true;
        }

        // 未知要求不是不兼容；按优先级选择后只提示，不弹风险确认。
        if (selection.Compatibility.Status == JavaCompatibilityStatus.UnknownRequirement)
        {
            return true;
        }

        // 自动选择永远不应选中已知不兼容的运行时；如果出现，这是内部错误而不是用户风险。
        if (!selection.IsExplicitOverride)
        {
            _dialogs.ShowError(
                _localizer.Get("instances.java.blockedTitle"),
                _localizer.Get("instances.java.autoSelectionIncompatible"));
            return false;
        }

        var actual = selection.Runtime.Version?.Raw ?? selection.Runtime.DisplayName;
        var required = selection.Requirement?.Describe() ?? "Java";
        var message = selection.Compatibility.Status == JavaCompatibilityStatus.Unknown
            ? _localizer.Get("instances.java.unknownPrompt", actual)
            : _localizer.Get("instances.java.incompatiblePrompt", actual, required);
        return _dialogs.Confirm(
            _localizer.Get(
                selection.Compatibility.Status == JavaCompatibilityStatus.Unknown
                    ? "instances.java.unknownTitle"
                    : "instances.java.incompatibleTitle"),
            message,
            selection.CompatibilityAcknowledgementToken);
    }

    /// <summary>
    /// 启动前的 Java 补装：把当前实例需要的运行时安装到本机并写回该实例的覆盖路径。
    /// 页面上的“下载 Java”按钮属于实例工作区自有的运行设置（B2 步骤 1c），这里只服务启动流程。
    /// </summary>
    private async Task DownloadJavaForLaunchAsync(GameInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = _localizer.Get("instances.java.downloading");
        BeginDownloadUi();
        try
        {
            var progress = new Progress<JavaInstallProgress>(update =>
            {
                if (update.BytesPerSecond > 0)
                {
                    DownloadSpeedText = FormatSpeed(update.BytesPerSecond);
                }
            });
            StatusMessage = await ProvisionJavaAsync(instance, progress).ConfigureAwait(true);
            await UpdateJavaStatusAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            StatusMessage = exception.Message;
        }
        finally
        {
            IsBusy = false;
            EndDownloadUi();
        }
    }

    private async Task<string> ProvisionJavaAsync(GameInstance instance, IProgress<JavaInstallProgress>? progress)
    {
        var versionResult = await _versionResolver.ResolveAsync(instance.VersionId).ConfigureAwait(true);
        var version = versionResult.IsSuccess ? versionResult.Value : null;
        var requirements = await _javaSelection
            .ResolveRequirementsAsync(instance, version)
            .ConfigureAwait(true);
        if (requirements.HasConflicts)
        {
            return _localizer.Get("instances.java.conflict", requirements.Explain());
        }

        var result = await _javaInstall
            .EnsureAsync(requirements.ToRequirement(), progress)
            .ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            return result.Error?.Message ?? _localizer.Get("instances.java.downloadFailed");
        }

        if (result.Value is not null)
        {
            _settings.TrySetRaw("instance.java.executablePath", result.Value.ExecutablePath, instance.Id, out _);
        }

        return _localizer.Get("instances.java.downloadSucceeded");
    }

    /// <summary>
    /// 按工作区作用域创建该实例自有的 Java/内存/JVM 编辑状态（B2 步骤 1c）：
    /// 页面编辑不再写共享的 <see cref="SelectedInstance"/> 字段。
    /// </summary>
    internal InstanceRuntimeSettingsViewModel CreateRuntimeSettings(GameInstance instance) =>
        new(
            instance,
            _settings,
            _javaLocator,
            _javaSelection,
            _memoryAllocation,
            _javaInstall,
            _versionResolver,
            _downloads,
            _dialogs,
            _localizer,
            _instances,
            _paths);

    private async Task RefreshJavaSelectionAsync() => await UpdateJavaStatusAsync().ConfigureAwait(true);

    private async Task UpdateJavaStatusAsync()
    {
        if (SelectedInstance is null)
        {
            JavaStatus = string.Empty;
            return;
        }

        try
        {
            var instance = SelectedInstance.Model;
            var versionResult = await _versionResolver.ResolveAsync(instance.VersionId).ConfigureAwait(true);
            if (!versionResult.IsSuccess)
            {
                JavaStatus = _localizer.Get("instances.java.installFirst");
                return;
            }

            var selection = await _javaSelection
                .ResolveAsync(instance, versionResult.Value)
                .ConfigureAwait(true);
            JavaStatus = JavaSelectionPresentation.Describe(selection, _localizer);
        }
        catch (Exception exception)
        {
            JavaStatus = exception.Message;
        }
    }

    /// <summary>
    /// 启动指定实例（dryRun 只生成命令预览并校验），进度与结果写入调用方自己的状态。
    /// 实例工作区传入自己的实例与状态，因此两个工作区同时启动时结果不会互相覆盖。
    /// </summary>
    internal async Task LaunchForAsync(
        InstanceItemViewModel? item,
        InstanceOperationState state,
        bool dryRun,
        IProgress<LaunchStepProgress>? progress = null,
        Ecl.Minecraft.Launch.QuickPlayTarget? quickPlay = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (item is null)
        {
            StatusMessage = _localizer.Get("instances.selectFirst");
            return;
        }

        if (IsBusy)
        {
            return;
        }

        if (!dryRun && !EnsureEulaConsent())
        {
            return;
        }

        if (!dryRun && !await ConfirmJavaBeforeLaunchAsync(item.Model).ConfigureAwait(true))
        {
            return;
        }

        IsBusy = true;
        state.LaunchSteps.Clear();
        state.LaunchCommandPreview = string.Empty;
        state.LaunchStatus = _localizer.Get("instances.launching");

        try
        {
            var report = await _launchService
                .LaunchAsync(
                    item.Model.Id,
                    dryRun,
                    acceptJavaRisk: false,
                    acceptSecurityRisk: false,
                    quickPlay: quickPlay,
                    cancellationToken: default,
                    progress: progress,
                    // 启动前安全检查发现未接受的风险时由界面披露并取回决定（ADR 0043 §6）；
                    // Dry Run 不弹窗、也不代表用户同意任何风险。
                    confirmSecurityRisk: dryRun ? null : _securityConsent.ConfirmAsync)
                .ConfigureAwait(true);
            foreach (var step in report.Steps)
            {
                state.LaunchSteps.Add(new LaunchStepItemViewModel(step, _localizer));
            }

            state.LaunchCommandPreview = SecretRedaction.CommandLine(report.CommandLine ?? string.Empty);
            state.LaunchStatus = report.Success
                ? _localizer.Get(dryRun ? "instances.dryRunSucceeded" : "instances.launchSucceeded")
                : _localizer.Get("instances.launchFailed");
        }
        catch (Exception exception)
        {
            state.LaunchStatus = _localizer.Get("instances.launchException", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 重新读取单个实例并原地替换列表项（B2 步骤 3b-4b）：受控变更成功后实例的版本/加载器
    /// 已变化，工作区必须读到新记录；只替换目标实例，不清空其它实例卡片或当前选择。
    /// </summary>
    internal async Task<InstanceItemViewModel?> ReloadInstanceAsync(string instanceId)
    {
        var instance = await _instances.GetAsync(instanceId).ConfigureAwait(true);
        if (instance is null)
        {
            return null;
        }

        var item = new InstanceItemViewModel(instance, _localizer, _paths);
        var index = -1;
        for (var i = 0; i < Instances.Count; i++)
        {
            if (string.Equals(Instances[i].Model.Id, instanceId, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (index >= 0)
        {
            Instances[index] = item;
        }
        else
        {
            Instances.Add(item);
        }

        if (SelectedInstance is { } selected &&
            string.Equals(selected.Model.Id, instanceId, StringComparison.Ordinal))
        {
            SelectedInstance = item;
        }

        return item;
    }

    internal async Task RefreshInstancesAsync(
        CancellationToken cancellationToken = default,
        bool showLoading = true)
    {
        await _instanceRefreshGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            if (showLoading)
            {
                IsLoadingInstances = true;
            }

            InstanceLoadError = string.Empty;
            var selectedId = SelectedInstance?.Model.Id;
            var instances = await _instances.GetInstancesAsync(cancellationToken).ConfigureAwait(true);

            var unchanged = Instances.Count == instances.Count &&
                            Instances.Select(item => item.Model).SequenceEqual(instances);
            if (!unchanged)
            {
                Instances.Clear();
                foreach (var instance in instances)
                {
                    Instances.Add(new InstanceItemViewModel(instance, _localizer, _paths));
                }
            }

            SelectedInstance = Instances.FirstOrDefault(item => item.Model.Id == selectedId) ?? Instances.FirstOrDefault();
            if (!_hasCompletedInstanceRead)
            {
                _hasCompletedInstanceRead = true;
                OnPropertyChanged(nameof(HasCompletedInstanceRead));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // 读取失败时保留已有卡片：不得因为一次读取失败就清空用户看到的实例记录。
            InstanceLoadError = _localizer.Get("instances.loadFailed", exception.Message);
        }
        finally
        {
            IsLoadingInstances = false;
            _instanceRefreshGate.Release();
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(InstanceCountText));
            OnPropertyChanged(nameof(ShowLoadingState));
            OnPropertyChanged(nameof(ShowErrorState));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(HasInstanceLoadError));
        }
    }

    private int _reconciliationInFlight;
    private bool _disposed;

    private async void OnInstanceReconciliationTick(object? sender, EventArgs e)
    {
        if (_disposed || Interlocked.CompareExchange(ref _reconciliationInFlight, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await RefreshInstancesAsync(showLoading: false).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger?.LogWarning(exception, "主页运行期间对账实例列表失败。");
        }
        finally
        {
            Interlocked.Exchange(ref _reconciliationInFlight, 0);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _instanceReconciliationTimer.Stop();
        _instanceReconciliationTimer.Tick -= OnInstanceReconciliationTick;
        _appearanceGeneration++;
        _appearanceCancellation?.Cancel();
        _appearanceCancellation = null;
    }

    private async Task RefreshAuthServersAsync()
    {
        var servers = await _authServers.GetServersAsync().ConfigureAwait(true);

        AuthServers.Clear();
        foreach (var server in servers)
        {
            AuthServers.Add(new AuthServerItemViewModel(server));
        }
    }

    private async Task RefreshAccountsAsync()
    {
        _suppressAccountSelection = true;
        try
        {
            var accounts = await _accounts.GetAccountsAsync().ConfigureAwait(true);
            var defaultAccount = await _accounts.GetDefaultAccountAsync().ConfigureAwait(true);
            var serverNames = AuthServers.ToDictionary(
                server => server.Id,
                server => server.DisplayName,
                StringComparer.Ordinal);

            Accounts.Clear();
            foreach (var account in accounts)
            {
                var serverName = account.AuthServerId is { Length: > 0 } id && serverNames.TryGetValue(id, out var name)
                    ? name
                    : null;
                Accounts.Add(new AccountItemViewModel(account, account.Id == defaultAccount?.Id, _localizer, serverName));
            }

            SelectedAccount = Accounts.FirstOrDefault(item => item.IsDefault) ?? Accounts.FirstOrDefault();
            QueueAccountAppearanceRefresh();
        }
        finally
        {
            _suppressAccountSelection = false;
        }
    }

    /// <summary>最近一次账户头像读取；测试和无界面调用方可以等待它完成，不阻塞账户列表显示。</summary>
    public Task PendingAppearanceRefresh { get; private set; } = Task.CompletedTask;

    private void QueueAccountAppearanceRefresh()
    {
        var generation = ++_appearanceGeneration;
        var cancellation = new CancellationTokenSource();
        var previous = _appearanceCancellation;
        _appearanceCancellation = cancellation;
        previous?.Cancel();
        PendingAppearanceRefresh = RefreshAccountAppearancesAsync(
            Accounts.ToArray(),
            generation,
            cancellation);
    }

    private async Task RefreshAccountAppearancesAsync(
        IReadOnlyList<AccountItemViewModel> items,
        int generation,
        CancellationTokenSource cancellation)
    {
        try
        {
            await Task.WhenAll(items.Select(item =>
                LoadAccountAppearanceAsync(item, generation, cancellation.Token))).ConfigureAwait(true);
        }
        finally
        {
            cancellation.Dispose();
            if (generation == _appearanceGeneration && ReferenceEquals(_appearanceCancellation, cancellation))
            {
                _appearanceCancellation = null;
            }
        }
    }

    private async Task LoadAccountAppearanceAsync(
        AccountItemViewModel item,
        int generation,
        CancellationToken cancellationToken)
    {
        var source = item.Model.Type switch
        {
            AccountType.Microsoft => AccountAppearanceSource.Microsoft,
            AccountType.ThirdParty => AccountAppearanceSource.ThirdParty,
            _ => AccountAppearanceSource.Offline,
        };

        AccountAppearance appearance;
        if (_appearances is null)
        {
            appearance = AccountAppearance.Failed(source, "appearance.read_failed");
        }
        else
        {
            try
            {
                appearance = await _appearances.GetCurrentAsync(item.Model, cancellationToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                appearance = AccountAppearance.Failed(source, "appearance.read_failed");
            }
        }

        if (generation != _appearanceGeneration || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        ImageSource? image = null;
        ImageSource? fullSkinImage = null;
        if (appearance.State == AccountAppearanceState.Available && appearance.SkinPng is { Length: > 0 } png)
        {
            image = _skinImages?.Load(png);
            fullSkinImage = _skinImages?.LoadFullSkin(png);
            if (image is null)
            {
                appearance = AccountAppearance.Failed(source, "appearance.invalid_texture");
                fullSkinImage = null;
            }
        }

        item.ApplyAppearance(appearance, image, _localizer, fullSkinImage);
    }

    private async Task SetDefaultAccountAsync(string accountId)
    {
        try
        {
            var result = await _accounts.SetDefaultAsync(accountId).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                StatusMessage = result.Error?.Message ?? string.Empty;
                return;
            }

            foreach (var account in Accounts)
            {
                account.IsDefault = account.Id == accountId;
            }
        }
        catch (Exception exception)
        {
            StatusMessage = _localizer.Get("instances.launchException", exception.Message);
        }
    }
}

public sealed record InstanceSourceItemViewModel(string Name, string GameVersion, string Loader, bool CanLaunch)
{
    public string Meta => $"{GameVersion} · {Loader}";

    /// <summary>实例是否由 ECL 托管；文案已本地化，由调用方在构造前决定语言。</summary>
    public string Availability { get; init; } = string.Empty;
}

public sealed partial class InstanceSourceGroupViewModel : ObservableObject
{
    public InstanceSourceGroupViewModel(
        string name,
        string path,
        bool isAccessible,
        IReadOnlyList<InstanceSourceItemViewModel> instances,
        ILocalizer localizer)
    {
        Name = name;
        Path = path;
        Status = isAccessible
            ? localizer.Get("instances.source.accessible")
            : localizer.Get("instances.source.inaccessible");
        Instances = instances;
        CountText = localizer.Get("instances.source.count", instances.Count);
    }

    public string Name { get; }

    public string Path { get; }

    public string Status { get; }

    public IReadOnlyList<InstanceSourceItemViewModel> Instances { get; }

    public string CountText { get; }

    /// <summary>折叠只影响展示，不改变实例选择、扫描状态或清理目标。</summary>
    [ObservableProperty]
    private bool _isExpanded = true;
}

public sealed class InstanceItemViewModel
{
    public InstanceItemViewModel(GameInstance model, ILocalizer localizer, IAppPaths paths)
    {
        Model = model;
        Name = model.Name;
        MinecraftVersionText = localizer.Get("instances.minecraftVersion", model.GameVersion);
        LoaderName = FormatLoaderName(model, localizer);
        LoaderText = FormatLoader(model, localizer);
        LoaderShortText = string.IsNullOrWhiteSpace(model.LoaderVersion)
            ? LoaderName
            : $"{LoaderName} {model.LoaderVersion}";
        VersionText = $"{MinecraftVersionText} · {LoaderText}";
        LastPlayedText = model.LastPlayedAt is null
            ? localizer.Get("instances.neverPlayed")
            : localizer.Get("instances.lastPlayedLabel", model.LastPlayedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
        CreatedText = localizer.Get("instances.createdAt", model.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd"));
        PathText = InstancePaths.GetGameDirectory(paths, model);
        LoaderKind = model.Loader.ToLowerInvariant() switch
        {
            "fabric" => "fabric",
            "forge" => "forge",
            "neoforge" => "neoforge",
            "cleanroom" => "cleanroom",
            _ => "unknown",
        };
    }

    public GameInstance Model { get; }

    public string Name { get; }

    /// <summary>明确的 Minecraft 版本标记，例如“Minecraft 1.21.1”。</summary>
    public string MinecraftVersionText { get; }

    /// <summary>加载器名称（不含版本），例如“Fabric”；原版显示为“原版”。</summary>
    public string LoaderName { get; }

    /// <summary>加载器名称与版本，例如“Fabric 0.16.10”；原版显示为“原版”。</summary>
    public string LoaderText { get; }

    /// <summary>加载器简称与版本，用于主页切换栏等窄空间；Cleanroom 不附带兼容性说明。</summary>
    public string LoaderShortText { get; }

    /// <summary>加载器类型键：fabric / forge / neoforge / cleanroom / unknown（用于颜色标识）。</summary>
    public string LoaderKind { get; }

    public string VersionText { get; }

    public string LastPlayedText { get; }

    /// <summary>创建日期；按实例页规划作为卡片的独立信息行。</summary>
    public string CreatedText { get; }

    public string PathText { get; }

    private static string FormatLoaderName(GameInstance model, ILocalizer localizer) =>
        model.Loader.ToLowerInvariant() switch
        {
            "fabric" => localizer.Get("instances.loader.fabric"),
            "forge" => localizer.Get("instances.loader.forge"),
            "neoforge" => localizer.Get("instances.loader.neoforge"),
            "cleanroom" => localizer.Get("instances.loader.cleanroomShort"),
            "vanilla" => localizer.Get("instances.loader.vanilla"),
            _ => model.Loader,
        };

    private static string FormatLoader(GameInstance model, ILocalizer localizer)
    {
        var loaderName = model.Loader.ToLowerInvariant() switch
        {
            "fabric" => localizer.Get("instances.loader.fabric"),
            "forge" => localizer.Get("instances.loader.forge"),
            "neoforge" => localizer.Get("instances.loader.neoforge"),
            "cleanroom" => localizer.Get("instances.loader.cleanroomShort"),
            "vanilla" => localizer.Get("instances.loader.vanilla"),
            _ => model.Loader,
        };

        return string.IsNullOrWhiteSpace(model.LoaderVersion)
            ? loaderName
            : $"{loaderName} {model.LoaderVersion}";
    }
}

public sealed partial class AccountItemViewModel : ObservableObject
{
    public AccountItemViewModel(Account model, bool isDefault, ILocalizer localizer, string? authServerName = null)
    {
        Model = model;
        Id = model.Id;
        IsDefault = isDefault;
        var typeLabel = localizer.Get(model.Type switch
        {
            AccountType.Microsoft => "accounts.microsoft",
            AccountType.ThirdParty => "accounts.thirdParty",
            _ => "accounts.offline",
        });
        TypeText = typeLabel;
        MetaText = model.Type == AccountType.ThirdParty && !string.IsNullOrWhiteSpace(authServerName)
            ? $"{typeLabel} · {authServerName}"
            : typeLabel;
        DisplayName = model.Type == AccountType.ThirdParty && !string.IsNullOrWhiteSpace(authServerName)
            ? $"{model.Name} · {typeLabel}（{authServerName}）"
            : $"{model.Name} · {typeLabel}";
        AvatarHint = localizer.Get("home.account.avatar.loading");
    }

    public Account Model { get; }

    public string Id { get; }

    /// <summary>账户类型标签（离线 / Microsoft / 第三方），用于主页账号卡片的类型行。</summary>
    public string TypeText { get; }

    /// <summary>类型与（第三方账户的）认证服务器摘要，用于较大的账号选择项。</summary>
    public string MetaText { get; }

    public string DisplayName { get; }

    public string Name => Model.Name;

    public string AvatarPlaceholder => "?";

    /// <summary>当前读取到的 2D 皮肤头像；为 null 时视图显示回退标记。</summary>
    [ObservableProperty]
    private ImageSource? _skinImage;

    /// <summary>当前读取到的完整 64×64 或 64×32 皮肤贴图；供主页 3D 人物皮肤预览使用。</summary>
    [ObservableProperty]
    private ImageSource? _fullSkinImage;

    /// <summary>皮肤模型体型（Classic / Slim）。</summary>
    [ObservableProperty]
    private AccountSkinModel _skinModel = AccountSkinModel.Unknown;

    /// <summary>明确的读取中 / 已显示 / 不可用 / 失败状态，不以空白代替。</summary>
    [ObservableProperty]
    private string _avatarHint = string.Empty;

    [ObservableProperty]
    private AccountAppearanceState _appearanceState = AccountAppearanceState.Loading;

    public bool HasSkinImage => SkinImage is not null;

    public bool HasFullSkinImage => FullSkinImage is not null;

    public bool IsSlimModel => SkinModel == AccountSkinModel.Slim;

    [ObservableProperty]
    private bool _isDefault;

    internal void ApplyAppearance(
        AccountAppearance appearance,
        ImageSource? image,
        ILocalizer localizer,
        ImageSource? fullSkinImage = null)
    {
        AppearanceState = appearance.State;
        SkinImage = appearance.State == AccountAppearanceState.Available ? image : null;
        FullSkinImage = appearance.State == AccountAppearanceState.Available ? fullSkinImage : null;
        SkinModel = appearance.State == AccountAppearanceState.Available ? appearance.Model : AccountSkinModel.Unknown;
        AvatarHint = appearance.State switch
        {
            AccountAppearanceState.Available => localizer.Get("home.account.avatar.available"),
            AccountAppearanceState.Unavailable when string.Equals(
                appearance.ReasonCode,
                "appearance.offline",
                StringComparison.Ordinal) => localizer.Get("home.account.avatar.offline"),
            AccountAppearanceState.Unavailable when string.Equals(
                appearance.ReasonCode,
                "appearance.cross_border_declined",
                StringComparison.Ordinal) => localizer.Get("home.account.avatar.crossBorderDeclined"),
            AccountAppearanceState.Unavailable => localizer.Get("home.account.avatar.noSkin"),
            AccountAppearanceState.Loading => localizer.Get("home.account.avatar.loading"),
            _ => appearance.ReasonCode switch
            {
                "appearance.texture_url_rejected" => localizer.Get("home.account.avatar.failedRejected"),
                "appearance.profile_unavailable" or "appearance.texture_unavailable" or "appearance.server_unavailable"
                    => localizer.Get("home.account.avatar.failedUnavailable"),
                "appearance.invalid_texture" or "appearance.invalid_profile"
                    => localizer.Get("home.account.avatar.failedInvalidTexture"),
                _ => localizer.Get("home.account.avatar.failed"),
            },
        };
    }

    partial void OnSkinImageChanged(ImageSource? value) => OnPropertyChanged(nameof(HasSkinImage));

    partial void OnFullSkinImageChanged(ImageSource? value) => OnPropertyChanged(nameof(HasFullSkinImage));
}

public sealed class AuthServerItemViewModel
{
    public AuthServerItemViewModel(AuthServer server)
    {
        Id = server.Id;
        var host = Uri.TryCreate(server.Url, UriKind.Absolute, out var uri) ? uri.Host : server.Url;
        DisplayName = $"{server.Name} · {host}";
    }

    public string Id { get; }

    public string DisplayName { get; }
}

public sealed record JavaOptionViewModel(JavaRuntime? Runtime, string DisplayName);

public sealed record JvmPresetOptionViewModel(string Value, string DisplayName);

public sealed record LoaderChoiceViewModel(string Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record GameVersionTypeChoice(MinecraftVersionKind Kind, string Title)
{
    public override string ToString() => Title;
}

public sealed record VersionChoiceViewModel(string? Value, string DisplayName)
{
    /// <summary>UIA/无障碍名称只使用本地化显示名，不暴露记录类型的 ToString()（B2 3b-4a 约定）。</summary>
    public override string ToString() => DisplayName;
}

public sealed class LaunchStepItemViewModel
{
    public LaunchStepItemViewModel(LaunchStepResult step, ILocalizer localizer)
    {
        Status = step.Status;
        Title = localizer.Get(step.TitleKey);
        Message = step.Message;
        StatusText = localizer.Get($"launch.status.{step.Status.ToString().ToLowerInvariant()}");
        DurationText = $"{step.Duration.TotalMilliseconds:F0} ms";
    }

    public LaunchStepStatus Status { get; }

    public string Title { get; }

    public string Message { get; }

    public string StatusText { get; }

    public string DurationText { get; }
}

