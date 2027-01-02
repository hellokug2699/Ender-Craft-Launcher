// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Dialogs;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Services;
using Ecl.App.Services.Downloads;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Core.Storage;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.Install;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Loaders;
using Ecl.Minecraft.Versions;
using Microsoft.Extensions.Logging;

namespace Ecl.App.ViewModels;

/// <summary>
/// 下载中心「实例版本」页（`download-instance-versions.md`）：新建一个 Minecraft 实例并完成部署。
///
/// 边界：
/// - 本页只创建新实例；既有实例的版本/加载器变更走实例工作区的 Modify 页（ADR 0045/0047）。
/// - 游戏版本只能从版本清单选择；加载器/组件版本来自领域目录，不提供手输。
/// - 单项进度只映射安装服务真实上报的阶段（<see cref="InstallStage"/>），不虚构固定阶段或百分比。
/// - 文件大小只在领域提供时显示（Fabric API 目录带大小），其余显示「大小未知」，不估算。
/// - 安装位置固定为主工作区（`IAppPaths.GameRoot`）；已登记的其他 Minecraft 目录是只读来源
///   （ADR 0018/0046），本页如实说明，不提供会悄悄写到别处的假选择。
/// </summary>
public sealed partial class InstanceVersionPageViewModel : ObservableObject
{
    private readonly IInstanceService _instances;
    private readonly IVersionInstallService _install;
    private readonly IContentInstallService _contentInstall;
    private readonly IVersionDownloadSizeEstimator _sizeEstimator;
    private readonly IVersionCatalog _versionCatalog;
    private readonly ILoaderCatalog _loaderCatalog;
    private readonly IWorkspaceService _workspace;
    private readonly InstanceSourceService _sources;
    private readonly IDialogEngine _dialogEngine;
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _localizer;
    private readonly IAppPaths _paths;
    private readonly IDownloadTaskManager? _downloadTasks;
    private readonly ISettingsService? _settings;
    private readonly ILogger<InstanceVersionPageViewModel>? _logger;
    private readonly List<Task> _concurrentDeployTasks = [];

    private IReadOnlyList<MinecraftGameVersion> _allVersions = [];
    private Dictionary<string, long?> _fabricApiSizes = new(StringComparer.Ordinal);
    private List<string> _existingNames = [];
    private bool _initialized;
    private bool _suppressVersionReload;
    private int _componentGeneration;
    private CancellationTokenSource? _componentCancellation;
    private int _gameSizeGeneration;
    private int _loaderSizeGeneration;
    private long? _gameDownloadSize;
    private long? _loaderDownloadSize;
    private string? _createdInstanceId;

    private ModpackDeploymentSource? _modpackSource;
    private ModpackPreparation? _modpackPreparation;
    private int? _modpackInstalledMods;
    private string? _modpackInstanceId;
    private string _lastAutoModpackName = string.Empty;
    private bool _userToggledCleanroomOverride;
    private int _modpackCleanroomGeneration;

    public InstanceVersionPageViewModel(
        IInstanceService instances,
        IVersionInstallService install,
        IContentInstallService contentInstall,
        IVersionDownloadSizeEstimator sizeEstimator,
        IVersionCatalog versionCatalog,
        ILoaderCatalog loaderCatalog,
        IWorkspaceService workspace,
        InstanceSourceService sources,
        IDialogEngine dialogEngine,
        IDialogService dialogs,
        ILocalizer localizer,
        IAppPaths paths,
        IDownloadTaskManager? downloadTasks = null,
        ISettingsService? settings = null,
        ILogger<InstanceVersionPageViewModel>? logger = null)
    {
        _instances = instances;
        _install = install;
        _contentInstall = contentInstall;
        _sizeEstimator = sizeEstimator;
        _versionCatalog = versionCatalog;
        _loaderCatalog = loaderCatalog;
        _workspace = workspace;
        _sources = sources;
        _dialogEngine = dialogEngine;
        _dialogs = dialogs;
        _localizer = localizer;
        _paths = paths;
        _downloadTasks = downloadTasks;
        _settings = settings;
        _logger = logger;

        VersionTypes.Add(new GameVersionTypeChoice(
            MinecraftVersionKind.Release,
            localizer.Get("instances.versionType.release")));
        VersionTypes.Add(new GameVersionTypeChoice(
            MinecraftVersionKind.Snapshot,
            localizer.Get("instances.versionType.snapshot")));
        VersionTypes.Add(new GameVersionTypeChoice(
            MinecraftVersionKind.AprilFools,
            localizer.Get("instances.versionType.aprilFools")));
        _selectedVersionType = VersionTypes[0];

        // Cleanroom 只在选择 Minecraft 1.12.2 时可用；其余版本的加载器选项随版本重建。
        LoaderChoices.Add(new LoaderKindOption(LoaderKinds.Vanilla, localizer.Get("instances.loader.vanilla")));
        LoaderChoices.Add(new LoaderKindOption(LoaderKinds.Forge, localizer.Get("instances.loader.forge")));
        LoaderChoices.Add(new LoaderKindOption(LoaderKinds.NeoForge, localizer.Get("instances.loader.neoforge")));
        LoaderChoices.Add(new LoaderKindOption(LoaderKinds.Fabric, localizer.Get("instances.loader.fabric")));
        _selectedLoader = LoaderChoices[0];

        GameItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.GameItem,
            localizer.Get("downloads.deploy.item.game"),
            localizer);
        LoaderItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.LoaderItem,
            localizer.Get("downloads.deploy.item.loader"),
            localizer);
        FabricApiItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.FabricApiItem,
            localizer.Get("downloads.deploy.item.fabricApi"),
            localizer);
        OptiFineItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.OptiFineItem,
            localizer.Get("downloads.deploy.item.optifine"),
            localizer);
        ModpackItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.ModpackItem,
            localizer.Get("downloads.deploy.item.modpack"),
            localizer);

        // 初次进入时还没有选择版本/加载器：四个下载项都是「未选择」，由选择变化逐个启用。
        GameItem.MarkNotSelected();
        LoaderItem.MarkNotSelected();
        FabricApiItem.MarkNotSelected();
        OptiFineItem.MarkNotSelected();
        ModpackItem.MarkNotSelected();
        InstallLocationText = localizer.Get("downloads.deploy.installLocationValue", paths.GameRoot);
    }

    public ObservableCollection<GameVersionTypeChoice> VersionTypes { get; } = [];

    public ObservableCollection<VersionChoiceViewModel> GameVersions { get; } = [];

    public ObservableCollection<LoaderKindOption> LoaderChoices { get; } = [];

    public ObservableCollection<VersionChoiceViewModel> LoaderVersions { get; } = [];

    public ObservableCollection<VersionChoiceViewModel> FabricApiVersions { get; } = [];

    public ObservableCollection<VersionChoiceViewModel> OptiFineVersions { get; } = [];

    public ObservableCollection<WorkspaceLocationRow> InstallLocations { get; } = [];

    public DeploymentItemViewModel GameItem { get; }

    public DeploymentItemViewModel LoaderItem { get; }

    public DeploymentItemViewModel FabricApiItem { get; }

    public DeploymentItemViewModel OptiFineItem { get; }

    /// <summary>整合包归档；只在整合包模式下参与本次部署。</summary>
    public DeploymentItemViewModel ModpackItem { get; }

    /// <summary>下载项按页面顺序排列；视图用同一顺序呈现状态线。</summary>
    public IReadOnlyList<DeploymentItemViewModel> DownloadItems =>
        [GameItem, LoaderItem, FabricApiItem, OptiFineItem, ModpackItem];

    public string Title => _localizer.Get("downloads.version.title");

    public string Subtitle => _localizer.Get("downloads.version.subtitle");

    public string GameVersionLabel => _localizer.Get("downloads.deploy.gameVersion");

    public string VersionTypeLabel => _localizer.Get("downloads.deploy.type");

    public string InstanceNameLabel => _localizer.Get("instances.name");

    public string InstanceNamePlaceholder => _localizer.Get("instances.namePlaceholder");

    public string InstallLocationLabel => _localizer.Get("downloads.deploy.installLocation");

    public string InstallLocationText { get; }

    public string InstallLocationHint => _localizer.Get("downloads.deploy.installLocationHint");

    public string InstallLocationLimitText => _localizer.Get("downloads.deploy.installLocationLimit");

    public string AddDirectoryText => _localizer.Get("instances.addDirectory");

    public string LoaderLabel => _localizer.Get("instances.loader.title");

    public string LoaderHistoryText => _localizer.Get("downloads.deploy.versionHistory");

    public string FabricApiNoticeText => _localizer.Get("downloads.deploy.fabricApiHint");

    public string OptiFineLabel => _localizer.Get("instances.optifine.title");

    public string StartDownloadText => _localizer.Get("downloads.deploy.start");

    public string RetryText => _localizer.Get("downloads.deploy.retry");

    public string ResetText => _localizer.Get("downloads.deploy.reset");

    public string ResetHintText => _localizer.Get("downloads.deploy.resetHint");

    public string ViewErrorText => _localizer.Get("downloads.deploy.viewError");

    public string RefreshVersionsText => _localizer.Get("instances.version.refresh");



    public string DeploymentStateText => IsModpackPreparing
        ? _localizer.Get("downloads.deploy.modpack.state.prepare")
        : InstanceDeploymentPresentation.DescribeState(DeploymentState, _localizer);

    /// <summary>最近一次加载器/组件列表刷新；视图与测试可以等待它完成。</summary>
    public Task PendingComponentRefresh { get; private set; } = Task.CompletedTask;

    /// <summary>最近一次产物大小刷新；测试可以等待它完成（大小只是辅助信息，失败不阻塞部署）。</summary>
    public Task PendingSizeRefresh { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    private GameVersionTypeChoice? _selectedVersionType;

    [ObservableProperty]
    private VersionChoiceViewModel? _selectedGameVersion;

    [ObservableProperty]
    private LoaderKindOption? _selectedLoader;

    [ObservableProperty]
    private VersionChoiceViewModel? _selectedLoaderVersion;

    [ObservableProperty]
    private VersionChoiceViewModel? _selectedFabricApiVersion;

    [ObservableProperty]
    private VersionChoiceViewModel? _selectedOptiFineVersion;

    [ObservableProperty]
    private string _instanceName = string.Empty;

    [ObservableProperty]
    private bool _isNameDuplicate;

    [ObservableProperty]
    private bool _isLoadingVersions;

    [ObservableProperty]
    private string _versionStatus = string.Empty;

    [ObservableProperty]
    private bool _isLoadingComponents;

    [ObservableProperty]
    private string _componentStatus = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isDeploying;

    [ObservableProperty]
    private InstanceDeploymentState _deploymentState = InstanceDeploymentState.Configuring;

    [ObservableProperty]
    private bool _showProgress;

    [ObservableProperty]
    private bool _progressIndeterminate;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    private string _progressPercentText = string.Empty;

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private bool _showErrorInfo;

    /// <summary>部署已经开始且可以被重新布置（成功）或重试（创建成功后的失败）。</summary>
    public bool ShowResetButton => DeploymentState == InstanceDeploymentState.Succeeded;

    /// <summary>成功后页面只保留「重新布置」，不再显示开始下载。</summary>
    public bool ShowStartButton => DeploymentState != InstanceDeploymentState.Succeeded;

    public bool CanRetry => DeploymentState == InstanceDeploymentState.Failed
                            && (IsModpackMode
                                ? _modpackSource is not null
                                : _createdInstanceId is not null);

    public bool IsConfigEnabled => !IsDeploying && !IsModpackPreparing
                                   && DeploymentState != InstanceDeploymentState.Succeeded;

    public bool ShowFabricApi => string.Equals(SelectedLoader?.Id, LoaderKinds.Fabric, StringComparison.Ordinal);

    /// <summary>只有目录确实返回了加载器版本时才显示版本下拉，避免空控件。</summary>
    public bool HasLoaderVersions => LoaderVersions.Count > 0;

    public bool ShowOptiFine =>
        string.Equals(SelectedLoader?.Id, LoaderKinds.Forge, StringComparison.Ordinal)
        || string.Equals(SelectedLoader?.Id, LoaderKinds.Cleanroom, StringComparison.Ordinal);

    /// <summary>普通模式下才显示条件组件行；整合包模式的组件由清单决定。</summary>
    public bool ShowFabricApiRow => ShowFabricApi && ShowNormalConfiguration;

    public bool ShowOptiFineRow => ShowOptiFine && ShowNormalConfiguration;

    /// <summary>整合包部署成功后回调（由 Shell 接到实例列表刷新）；InstanceId 稳定不变。</summary>
    public Func<string, Task>? InstanceCreated { get; set; }

    /// <summary>整合包模式：普通配置区隐藏，改为由清单驱动的只读配置区（§5.2）。</summary>
    [ObservableProperty]
    private bool _isModpackMode;

    [ObservableProperty]
    private ModpackModeState _modpackState;

    [ObservableProperty]
    private bool _isModpackPreparing;

    [ObservableProperty]
    private string _modpackName = string.Empty;

    [ObservableProperty]
    private string _modpackVersion = string.Empty;

    [ObservableProperty]
    private string _modpackGameVersion = string.Empty;

    [ObservableProperty]
    private string _modpackGameType = string.Empty;

    [ObservableProperty]
    private string _modpackLoader = string.Empty;

    [ObservableProperty]
    private string _modpackLoaderVersion = string.Empty;

    [ObservableProperty]
    private string _modpackArchiveSize = string.Empty;

    /// <summary>模组数量文案：清单数量 / 安装中的真实完成计数 / 未知。</summary>
    [ObservableProperty]
    private string _modpackModCountText = string.Empty;

    [ObservableProperty]
    private string _modpackStatus = string.Empty;

    // ── 整合包随附配置导入 & 1.12.2 Cleanroom 一键切换建议 ──
    [ObservableProperty]
    private bool _hasEmbeddedConfig;

    [ObservableProperty]
    private bool _hasSafeEmbeddedSettings;

    [ObservableProperty]
    private string _embeddedConfigSourceText = string.Empty;

    [ObservableProperty]
    private string _embeddedConfigSummary = string.Empty;

    [ObservableProperty]
    private bool _importEmbeddedConfig = true;

    [ObservableProperty]
    private string _embeddedJvmJavaNotice = string.Empty;

    [ObservableProperty]
    private bool _hasEmbeddedJavaAgents;

    [ObservableProperty]
    private string _embeddedJavaAgentsSummary = string.Empty;

    [ObservableProperty]
    private bool _approveEmbeddedJavaAgents;

    [ObservableProperty]
    private string _embeddedRiskyHooksNotice = string.Empty;

    [ObservableProperty]
    private bool _showCleanroomSuggestion;

    [ObservableProperty]
    private string _cleanroomSuggestionReason = string.Empty;

    [ObservableProperty]
    private bool _useCleanroomForModpack;

    [ObservableProperty]
    private bool _isLoadingModpackCleanroomVersions;

    [ObservableProperty]
    private string _modpackCleanroomStatus = string.Empty;

    [ObservableProperty]
    private VersionChoiceViewModel? _selectedModpackCleanroomVersion;

    public ObservableCollection<VersionChoiceViewModel> ModpackCleanroomVersions { get; } = [];

    public bool HasModpackCleanroomVersions => ModpackCleanroomVersions.Count > 0;

    public bool ShowModpackCleanroomVersionPicker => ShowCleanroomSuggestion && UseCleanroomForModpack && HasModpackCleanroomVersions;

    /// <summary>最近一次整合包 Cleanroom 版本目录拉取任务（供测试等待）。</summary>
    public Task PendingModpackCleanroomRefresh { get; private set; } = Task.CompletedTask;

    public bool ShowNormalConfiguration => !IsModpackMode;

    public bool ShowModpackConfiguration => IsModpackMode;

    /// <summary>只有准备成功后才允许提交；准备中或失败时保持禁用。</summary>
    public bool IsModpackReady => IsModpackMode && ModpackState == ModpackModeState.Ready;

    /// <summary>清单声明了文件列表时才提供预览；数量未知时预览只说明未知原因。</summary>
    public bool CanPreviewModpackFiles => IsModpackMode && _modpackPreparation?.Metadata.ModFiles is not null;

    public bool ShowModpackExit => IsModpackMode && !IsDeploying && !IsModpackPreparing;

    public string ModpackModeNotice => _localizer.Get("downloads.deploy.modpack.mode");

    public string ModpackNameLabel => _localizer.Get("downloads.deploy.modpack.name");

    public string ModpackVersionLabel => _localizer.Get("downloads.deploy.modpack.version");

    public string ModpackGameVersionLabel => GameVersionLabel;

    public string ModpackGameTypeLabel => VersionTypeLabel;

    public string ModpackLoaderLabel => LoaderLabel;

    public string ModpackLoaderVersionLabel => _localizer.Get("downloads.deploy.modpack.loaderVersion");

    public string ModpackArchiveSizeLabel => _localizer.Get("downloads.deploy.modpack.archiveSize");

    public string ModpackModCountLabel => _localizer.Get("downloads.deploy.modpack.modCount");

    public string ModpackPreviewText => _localizer.Get("downloads.deploy.modpack.preview");

    public string ModpackComponentsNote => _localizer.Get("downloads.deploy.modpack.components");

    public string ModpackExitText => _localizer.Get("downloads.deploy.modpack.exit");

    public string ModpackUnknownText => _localizer.Get("downloads.deploy.modpack.unknown");


    public string DuplicateNameMessage => _localizer.Get("downloads.deploy.nameDuplicate");

    public bool CanStartDownload =>
        IsConfigEnabled
        && !IsNameDuplicate
        && !IsLoadingVersions
        && !IsLoadingComponents
        && (IsModpackMode
            ? IsModpackReady && (!ShowCleanroomSuggestion || !UseCleanroomForModpack || SelectedModpackCleanroomVersion?.Value is { Length: > 0 })
            : SelectedGameVersion?.Value is { Length: > 0 });

    /// <summary>首次进入下载中心时加载版本清单、实例名称与安装位置。</summary>
    public async Task EnsureLoadedAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        await RefreshInstanceNamesAsync().ConfigureAwait(true);
        await RefreshInstallLocationsAsync().ConfigureAwait(true);
        await LoadVersionsAsync().ConfigureAwait(true);
    }

    /// <summary>重新进入下载页时只刷新实例名称（同名校验）与位置登记，不重置已配置的选择。</summary>
    public async Task RefreshAsync()
    {
        await RefreshInstanceNamesAsync().ConfigureAwait(true);
        await RefreshInstallLocationsAsync().ConfigureAwait(true);
    }

    private async Task RefreshInstanceNamesAsync()
    {
        try
        {
            var instances = await _instances.GetInstancesAsync().ConfigureAwait(true);
            // 本次部署刚创建的实例不算“重名”：它正是当前配置的目标。
            _existingNames = instances
                .Where(instance => !string.Equals(instance.Id, _createdInstanceId, StringComparison.Ordinal))
                .Select(instance => instance.Name)
                .ToList();
        }
        catch (Exception)
        {
            // 名称列表读取失败时不阻止创建；提交时仍由领域层做同名校验。
            _existingNames = [];
        }

        ValidateName();
    }

    private async Task RefreshInstallLocationsAsync()
    {
        InstallLocations.Clear();
        foreach (var root in _workspace.Roots)
        {
            InstallLocations.Add(new WorkspaceLocationRow(
                root.Name,
                root.Path,
                string.Equals(_workspace.Primary?.Id, root.Id, StringComparison.Ordinal),
                root.Kind == WorkspaceKind.External,
                _localizer.Get("downloads.deploy.locationCurrent"),
                _localizer.Get("downloads.deploy.locationSource")));
        }
    }

    [RelayCommand]
    private Task RefreshVersionsAsync() => LoadVersionsAsync(refresh: true);

    private async Task LoadVersionsAsync(bool refresh = false)
    {
        if (IsLoadingVersions)
        {
            return;
        }

        IsLoadingVersions = true;
        VersionStatus = _localizer.Get("instances.version.loading");
        try
        {
            var result = await _versionCatalog.GetVersionsAsync(refresh).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                _allVersions = [];
                ApplyVersionFilter(keepSelection: false);
                VersionStatus = _localizer.Get("instances.version.failed", result.Error?.Message ?? string.Empty);
                return;
            }

            _allVersions = result.Value!;
            ApplyVersionFilter(keepSelection: false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _allVersions = [];
            ApplyVersionFilter(keepSelection: false);
            VersionStatus = _localizer.Get("instances.version.failed", exception.Message);
        }
        finally
        {
            IsLoadingVersions = false;
        }
    }

    private void ApplyVersionFilter(bool keepSelection)
    {
        var kind = SelectedVersionType?.Kind ?? MinecraftVersionKind.Release;
        var previous = keepSelection ? SelectedGameVersion?.Value : null;

        _suppressVersionReload = true;
        try
        {
            GameVersions.Clear();
            foreach (var version in _allVersions.Where(version => version.Kind == kind))
            {
                GameVersions.Add(new VersionChoiceViewModel(
                    version.Id,
                    FormatVersionWithDate(version.Id, version.ReleasedAt)));
            }

            SelectedGameVersion = previous is null
                ? GameVersions.FirstOrDefault()
                : GameVersions.FirstOrDefault(version =>
                      string.Equals(version.Value, previous, StringComparison.Ordinal))
                  ?? GameVersions.FirstOrDefault();

            RebuildLoaderChoices();

            VersionStatus = GameVersions.Count == 0
                ? _localizer.Get("instances.version.empty")
                : string.Empty;
        }
        finally
        {
            _suppressVersionReload = false;
        }

        UpdateGameItem();
        PendingComponentRefresh = ReloadComponentsAsync();
        PendingSizeRefresh = RefreshDownloadSizesAsync();
    }

    [RelayCommand]
    private Task RefreshComponentsAsync()
    {
        PendingComponentRefresh = ReloadComponentsAsync();
        return PendingComponentRefresh;
    }

    private async Task ReloadComponentsAsync()
    {
        var generation = ++_componentGeneration;
        var cancellation = new CancellationTokenSource();
        var previousCancellation = _componentCancellation;
        _componentCancellation = cancellation;
        previousCancellation?.Cancel();

        // 新选择立即接管加载状态；旧请求即使稍后才结束，也不得关闭新请求的进度或恢复其选项。
        IsLoadingComponents = false;
        try
        {
            ResetComponentChoices();
            var loader = SelectedLoader?.Id ?? LoaderKinds.Vanilla;
            var version = SelectedGameVersion?.Value;

            if (string.IsNullOrWhiteSpace(version))
            {
                ComponentStatus = _localizer.Get("instances.version.select");
                return;
            }

            if (loader == LoaderKinds.Vanilla)
            {
                ComponentStatus = string.Empty;
                return;
            }

            if (loader == LoaderKinds.Cleanroom && !SupportsCleanroom(version))
            {
                // 正常选择路径不会到达这里：Cleanroom 已从其它版本的选项中移除。
                ComponentStatus = string.Empty;
                return;
            }

            IsLoadingComponents = true;
            ComponentStatus = _localizer.Get("instances.components.loading");
            var token = cancellation.Token;

            if (loader == LoaderKinds.Fabric)
            {
                var loaders = await _loaderCatalog.GetFabricLoadersAsync(version, token).ConfigureAwait(true);
                if (!IsCurrent(generation))
                {
                    return;
                }

                if (!loaders.IsSuccess)
                {
                    ComponentStatus = _localizer.Get("instances.components.failed", loaders.Error?.Message ?? string.Empty);
                    return;
                }

                FillLoaderVersions(loaders.Value!);

                var apiVersions = await _loaderCatalog.GetFabricApiVersionsAsync(version, token).ConfigureAwait(true);
                if (!IsCurrent(generation))
                {
                    return;
                }

                if (!apiVersions.IsSuccess)
                {
                    ComponentStatus = _localizer.Get("instances.components.failed", apiVersions.Error?.Message ?? string.Empty);
                    return;
                }

                _fabricApiSizes = new Dictionary<string, long?>(StringComparer.Ordinal);
                foreach (var item in apiVersions.Value!)
                {
                    _fabricApiSizes[item.Version] = item.Size;
                    FabricApiVersions.Add(new VersionChoiceViewModel(
                        item.Version,
                        FormatVersionWithDate(item.Version, item.ReleasedAt)));
                }

                SelectedFabricApiVersion = FabricApiVersions.FirstOrDefault();
                UpdateFabricApiItem();
                ComponentStatus = LoaderVersions.Count == 0
                    ? _localizer.Get("instances.loader.noVersions")
                    : FabricApiVersions.Count == 0
                        ? _localizer.Get("instances.fabricApi.none")
                        : string.Empty;
                return;
            }

            if (loader is LoaderKinds.Forge or LoaderKinds.NeoForge)
            {
                var loaders = loader == LoaderKinds.Forge
                    ? await _loaderCatalog.GetForgeVersionsAsync(version, token).ConfigureAwait(true)
                    : await _loaderCatalog.GetNeoForgeVersionsAsync(version, token).ConfigureAwait(true);
                if (!IsCurrent(generation))
                {
                    return;
                }

                if (!loaders.IsSuccess)
                {
                    ComponentStatus = _localizer.Get("instances.components.failed", loaders.Error?.Message ?? string.Empty);
                    return;
                }

                FillLoaderVersions(loaders.Value!);

                if (loader == LoaderKinds.Forge)
                {
                    var optiFine = await _loaderCatalog.GetOptiFineVersionsAsync(version, token).ConfigureAwait(true);
                    if (!IsCurrent(generation))
                    {
                        return;
                    }

                    if (!optiFine.IsSuccess)
                    {
                        ComponentStatus = _localizer.Get("instances.components.failed", optiFine.Error?.Message ?? string.Empty);
                        return;
                    }

                    FillOptiFineVersions(optiFine.Value!);
                }

                ComponentStatus = LoaderVersions.Count == 0
                    ? _localizer.Get("instances.loader.noVersions")
                    : string.Empty;
                return;
            }

            var cleanroom = await _loaderCatalog.GetCleanroomVersionsAsync(version, token).ConfigureAwait(true);
            if (!IsCurrent(generation))
            {
                return;
            }

            if (!cleanroom.IsSuccess)
            {
                ComponentStatus = _localizer.Get("instances.components.failed", cleanroom.Error?.Message ?? string.Empty);
                return;
            }

            FillLoaderVersions(cleanroom.Value!);

            var cleanroomOptiFine = await _loaderCatalog.GetOptiFineVersionsAsync(version, token).ConfigureAwait(true);
            if (!IsCurrent(generation))
            {
                return;
            }

            if (!cleanroomOptiFine.IsSuccess)
            {
                ComponentStatus = _localizer.Get("instances.components.failed", cleanroomOptiFine.Error?.Message ?? string.Empty);
                return;
            }

            FillOptiFineVersions(cleanroomOptiFine.Value!);
            ComponentStatus = LoaderVersions.Count == 0
                ? _localizer.Get("instances.loader.noVersions")
                : string.Empty;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 新选择已经接替本次刷新，组件状态由新请求负责。
        }
        catch (Exception exception)
        {
            if (IsCurrent(generation))
            {
                ComponentStatus = _localizer.Get("instances.components.failed", exception.Message);
            }
        }
        finally
        {
            cancellation.Dispose();
            if (IsCurrent(generation))
            {
                if (ReferenceEquals(_componentCancellation, cancellation))
                {
                    _componentCancellation = null;
                }

                IsLoadingComponents = false;
            }
        }
    }

    private bool IsCurrent(int generation) => generation == _componentGeneration;

    private static bool SupportsCleanroom(string? gameVersion) =>
        string.Equals(gameVersion?.Trim(), "1.12.2", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按当前游戏版本重建加载器选项：Cleanroom 仅在 Minecraft 1.12.2 下提供，名称不再附带版本限制提示。
    /// 已选加载器不再可用时回到原版；仍可用时保留原有选择。
    /// </summary>
    private void RebuildLoaderChoices()
    {
        var cleanroom = LoaderChoices.FirstOrDefault(choice =>
            string.Equals(choice.Id, LoaderKinds.Cleanroom, StringComparison.Ordinal));
        if (SupportsCleanroom(SelectedGameVersion?.Value))
        {
            if (cleanroom is null)
            {
                LoaderChoices.Add(new LoaderKindOption(
                    LoaderKinds.Cleanroom,
                    _localizer.Get("instances.loader.cleanroomShort")));
            }
        }
        else if (cleanroom is not null)
        {
            LoaderChoices.Remove(cleanroom);
        }

        if (SelectedLoader is { } current && LoaderChoices.Contains(current))
        {
            return;
        }

        var keep = SelectedLoader?.Id;
        SelectedLoader = LoaderChoices.FirstOrDefault(choice =>
                               string.Equals(choice.Id, keep, StringComparison.Ordinal))
                           ?? LoaderChoices[0];
    }

    private void FillLoaderVersions(IReadOnlyList<LoaderVersionInfo> versions)
    {
        foreach (var item in versions)
        {
            LoaderVersions.Add(new VersionChoiceViewModel(
                item.Version,
                FormatVersionWithDate(item.Version, item.ReleasedAt)));
        }

        SelectedLoaderVersion = LoaderVersions.FirstOrDefault();
        OnPropertyChanged(nameof(HasLoaderVersions));
    }

    private void FillOptiFineVersions(IReadOnlyList<OptiFineVersionInfo> versions)
    {
        // 默认不安装（§7.2）：第一项是显式的不安装选项。
        OptiFineVersions.Add(new VersionChoiceViewModel(null, _localizer.Get("instances.optifine.none")));
        foreach (var item in versions)
        {
            OptiFineVersions.Add(new VersionChoiceViewModel(
                item.Key,
                FormatVersionWithDate(item.FileName, item.ReleasedAt)));
        }

        SelectedOptiFineVersion = OptiFineVersions[0];
    }

    private void ResetComponentChoices()
    {
        LoaderVersions.Clear();
        FabricApiVersions.Clear();
        OptiFineVersions.Clear();
        _fabricApiSizes = new Dictionary<string, long?>(StringComparer.Ordinal);
        _loaderDownloadSize = null;
        SelectedLoaderVersion = null;
        SelectedFabricApiVersion = null;
        SelectedOptiFineVersion = null;
        if (SelectedLoader is { } loader)
        {
            loader.VersionText = string.Empty;
        }

        OnPropertyChanged(nameof(HasLoaderVersions));
        ResetComponentItems();
    }

    private void ResetComponentItems()
    {
        LoaderItem.VersionText = string.Empty;
        LoaderItem.SizeText = FormatDownloadSize(null);
        FabricApiItem.VersionText = string.Empty;
        FabricApiItem.SizeText = _localizer.Get("downloads.deploy.sizeUnknown");
        OptiFineItem.VersionText = string.Empty;
        OptiFineItem.SizeText = _localizer.Get("downloads.deploy.sizeUnknown");
        RefreshItemSelection();
    }

    private void UpdateGameItem()
    {
        if (SelectedGameVersion?.Value is { Length: > 0 } version)
        {
            GameItem.IsIncluded = true;
            GameItem.VersionText = version;
            GameItem.SizeText = FormatDownloadSize(_gameDownloadSize);
        }
        else
        {
            GameItem.MarkNotSelected();
        }

        RefreshItemSelection();
    }

    private void UpdateFabricApiItem()
    {
        if (!ShowFabricApi || SelectedFabricApiVersion?.Value is not { Length: > 0 } version)
        {
            FabricApiItem.MarkNotSelected();
            RefreshItemSelection();
            return;
        }

        FabricApiItem.IsIncluded = true;
        FabricApiItem.VersionText = version;
        FabricApiItem.SizeText = _fabricApiSizes.TryGetValue(version, out var size) && size is > 0
            ? StorageSizeFormatter.FormatBytes(size.Value)
            : _localizer.Get("downloads.deploy.sizeUnknown");
        RefreshItemSelection();
    }

    private void UpdateLoaderItem()
    {
        var loader = SelectedLoader?.Id ?? LoaderKinds.Vanilla;
        if (loader == LoaderKinds.Vanilla)
        {
            LoaderItem.MarkNotSelected();
            RefreshItemSelection();
            return;
        }

        LoaderItem.IsIncluded = true;
        LoaderItem.VersionText = SelectedLoaderVersion?.Value is { Length: > 0 } version
            ? $"{SelectedLoader?.Title} {version}"
            : SelectedLoader?.Title ?? string.Empty;
        LoaderItem.SizeText = FormatDownloadSize(_loaderDownloadSize);
        RefreshItemSelection();
    }

    private void UpdateOptiFineItem()
    {
        if (!ShowOptiFine)
        {
            OptiFineItem.MarkNotSelected();
            RefreshItemSelection();
            return;
        }

        if (SelectedOptiFineVersion?.Value is not { Length: > 0 } version)
        {
            // 默认不安装：行仍在，但本次部署不包含它。
            OptiFineItem.MarkNotSelected();
            RefreshItemSelection();
            return;
        }

        OptiFineItem.IsIncluded = true;
        OptiFineItem.VersionText = version;
        OptiFineItem.SizeText = _localizer.Get("downloads.deploy.sizeUnknown");
        RefreshItemSelection();
    }

    private void RefreshItemSelection()
    {
        ApplyIdle(GameItem);
        ApplyIdle(LoaderItem);
        ApplyIdle(FabricApiItem);
        ApplyIdle(OptiFineItem);
        OnPropertyChanged(nameof(CanStartDownload));
    }

    private static void ApplyIdle(DeploymentItemViewModel item)
    {
        if (!item.IsIncluded)
        {
            item.MarkNotSelected();
            return;
        }

        if (item.Status == DeploymentItemStatus.NotSelected)
        {
            item.Status = DeploymentItemStatus.Idle;
        }
    }

    [RelayCommand]
    private void AddDirectory()
    {
        if (!_dialogEngine.IsAvailable)
        {
            StatusMessage = _localizer.Get("downloads.deploy.addDirectoryUnavailable");
            return;
        }

        _ = ShowDirectoryDialogAsync();
    }

    private async Task ShowDirectoryDialogAsync()
    {
        try
        {
            var dialog = new InstanceDirectoryDialogViewModel(
                _workspace,
                _sources,
                _dialogEngine,
                _dialogs,
                _localizer);
            await dialog.LoadAsync().ConfigureAwait(true);
            await _dialogEngine.ShowAsync(new DialogRequest
            {
                Title = dialog.Title,
                Content = dialog,
                MinWidth = 520,
                MaxWidth = 680,
                MaxHeight = 640,
                InitialFocus = DialogInitialFocus.FirstFocusable,
            }).ConfigureAwait(true);

            await RefreshInstallLocationsAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            StatusMessage = _localizer.Get("downloads.deploy.addDirectoryFailed", exception.Message);
        }
    }

    /// <summary>
    /// 进入整合包模式并准备清单（`download-instance-versions.md` §5、`instances.md` §5.4）：
    /// 在线来源先按选定版本下载归档，本地导入直接读取归档；随后只按清单装填锁定配置。
    /// 本方法不创建实例、不写任何实例目录。
    /// </summary>
    public async Task EnterModpackModeAsync(ModpackDeploymentSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (IsDeploying || IsModpackPreparing)
        {
            StatusMessage = _localizer.Get("downloads.deploy.modpack.busy");
            return;
        }

        if (DeploymentState == InstanceDeploymentState.Succeeded)
        {
            // §13.1：必须先重新布置才能开始配置并下载另一个实例。
            StatusMessage = _localizer.Get("downloads.deploy.modpack.resetRequired");
            return;
        }

        ResetModpackState();
        _modpackSource = source;
        IsModpackMode = true;
        ModpackState = ModpackModeState.Preparing;
        DeploymentState = InstanceDeploymentState.Configuring;
        ShowErrorInfo = false;
        ErrorText = string.Empty;
        StatusMessage = string.Empty;
        ProgressText = string.Empty;
        ProgressValue = 0;
        ProgressPercentText = string.Empty;
        ShowProgress = false;
        RaiseDeploymentStateChanged();
        NotifyModpackStateChanged();

        await PrepareModpackAsync().ConfigureAwait(true);
    }

    /// <summary>退出整合包模式（只允许在尚未开始部署时）；不写实例，也不改安装位置。</summary>
    [RelayCommand]
    private void ExitModpackMode()
    {
        if (!IsModpackMode || IsDeploying || IsModpackPreparing || DeploymentState == InstanceDeploymentState.Succeeded)
        {
            return;
        }

        // 自动填充的整合包名称随模式退出而清空；用户自己改过的名称不动。
        if (string.Equals(InstanceName.Trim(), _lastAutoModpackName, StringComparison.Ordinal))
        {
            InstanceName = string.Empty;
        }

        ResetModpackState();
        DeploymentState = InstanceDeploymentState.Configuring;
        StatusMessage = string.Empty;
        ProgressText = string.Empty;
        ProgressValue = 0;
        ProgressPercentText = string.Empty;
        ShowProgress = false;
        ErrorText = string.Empty;
        ShowErrorInfo = false;
        ApplyNormalItemSelection();
        PendingSizeRefresh = RefreshDownloadSizesAsync();
        RaiseDeploymentStateChanged();
        NotifyModpackStateChanged();
    }

    /// <summary>模组数量选项：不能修改清单；清单没有文件列表时显示「未知」。</summary>
    [RelayCommand]
    private async Task OpenModpackPreviewAsync()
    {
        if (!IsModpackMode)
        {
            return;
        }

        if (!_dialogEngine.IsAvailable)
        {
            StatusMessage = _localizer.Get("downloads.deploy.modpack.previewUnavailableDialog");
            return;
        }

        var files = _modpackPreparation?.Metadata.ModFiles;
        var rows = files is null
            ? Array.Empty<string>()
            : files.Select(DescribeModpackEntry).ToArray();
        var dialog = new ModpackModListDialogViewModel(
            ModpackName,
            ModpackModCountText,
            _localizer.Get("downloads.deploy.modpack.previewHint"),
            rows,
            _localizer);
        await _dialogEngine.ShowAsync(new DialogRequest
        {
            Title = _localizer.Get("downloads.deploy.modpack.previewTitle"),
            Content = dialog,
            MinWidth = 520,
            MaxWidth = 760,
            MaxHeight = 620,
            InitialFocus = DialogInitialFocus.FirstFocusable,
        }).ConfigureAwait(true);
    }

    private string DescribeModpackEntry(ModpackArchiveInspector.ModpackModEntry entry)
    {
        if (entry.RelativePath is { Length: > 0 } path)
        {
            return path;
        }

        return _localizer.Get(
            "downloads.deploy.modpack.previewEntry",
            entry.ProjectId?.ToString() ?? ModpackUnknownText,
            entry.FileId?.ToString() ?? ModpackUnknownText);
    }

    private async Task PrepareModpackAsync()
    {
        if (_modpackSource is null)
        {
            return;
        }

        IsModpackPreparing = true;
        ModpackState = ModpackModeState.Preparing;
        ModpackStatus = _localizer.Get("downloads.deploy.modpack.preparing");
        StatusMessage = ModpackStatus;
        ShowProgress = true;
        ProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressPercentText = string.Empty;
        ProgressText = ModpackStatus;
        ErrorText = string.Empty;
        ShowErrorInfo = false;
        _modpackPreparation = null;
        _modpackInstalledMods = null;
        _modpackInstanceId = null;
        ModpackItem.MarkIdle();
        ModpackItem.MarkQueued();
        UpdateModpackModCountText();
        RaiseDeploymentStateChanged();
        NotifyModpackStateChanged();

        try
        {
            ModpackPreparation prepared;
            if (_modpackSource.IsOnline)
            {
                var progress = new Progress<ContentProgress>(ApplyModpackPrepareProgress);
                var result = await _contentInstall
                    .PrepareModpackAsync(_modpackSource.Hit!, _modpackSource.Version!, progress)
                    .ConfigureAwait(true);
                if (!result.IsSuccess)
                {
                    FailModpackPreparation(
                        _localizer.Get(
                            "downloads.deploy.modpack.prepareFailed",
                            DescribeError(result.Error)));
                    return;
                }

                prepared = result.Value!;
            }
            else
            {
                var path = _modpackSource.LocalArchivePath!;
                var read = await Task.Run(() => ModpackArchiveInspector.Read(path)).ConfigureAwait(true);
                if (!read.IsSuccess)
                {
                    FailModpackPreparation(
                        _localizer.Get(
                            "downloads.deploy.modpack.prepareFailed",
                            DescribeError(read.Error)));
                    return;
                }

                var size = 0L;
                try
                {
                    size = new FileInfo(path).Length;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // 大小未知时保持 0，由展示层显示「大小未知」。
                }

                prepared = new ModpackPreparation(path, read.Value!, size);
            }

            ApplyPreparedModpack(prepared);
        }
        catch (Exception exception)
        {
            FailModpackPreparation(
                _localizer.Get("downloads.deploy.modpack.prepareFailed", exception.Message));
        }
        finally
        {
            IsModpackPreparing = false;
            ShowProgress = false;
            ProgressIndeterminate = false;
            RaiseDeploymentStateChanged();
            NotifyModpackStateChanged();
        }
    }

    private void ApplyModpackPrepareProgress(ContentProgress update)
    {
        var hasBytes = update.TotalBytes > 0;
        ProgressIndeterminate = !hasBytes && update.TotalFiles <= 0;
        ProgressValue = hasBytes
            ? Math.Clamp(update.CompletedBytes * 100d / update.TotalBytes, 0, 100)
            : update.TotalFiles > 0
                ? Math.Clamp(update.CompletedFiles * 100d / update.TotalFiles, 0, 100)
                : 0;
        ProgressPercentText = hasBytes
            ? $"{update.CompletedBytes * 100d / update.TotalBytes:0}%"
            : string.Empty;
        ProgressText = hasBytes
            ? $"{update.Message} · {update.CompletedBytes * 100d / update.TotalBytes:0}%"
            : update.TotalFiles > 0
                ? $"{update.Message} ({update.CompletedFiles}/{update.TotalFiles})"
                : update.Message;
        ModpackStatus = ProgressText;
        ModpackItem.MarkDownloading();
    }

    /// <summary>把清单解析结果装填到锁定区域；任何缺失都如实显示，不补默认配置。</summary>
    private void ApplyPreparedModpack(ModpackPreparation prepared)
    {
        _modpackPreparation = prepared;
        var metadata = prepared.Metadata;

        ModpackName = string.IsNullOrWhiteSpace(metadata.Name)
            ? _localizer.Get("downloads.deploy.modpack.nameFallback")
            : metadata.Name.Trim();
        ModpackVersion = string.IsNullOrWhiteSpace(metadata.PackVersion) ? ModpackUnknownText : metadata.PackVersion;
        ModpackGameVersion = string.IsNullOrWhiteSpace(metadata.GameVersion) ? ModpackUnknownText : metadata.GameVersion;
        ModpackGameType = ResolveModpackGameType(metadata.GameVersion);
        ModpackLoader = DescribeLoader(metadata.Loader);
        ModpackLoaderVersion = string.IsNullOrWhiteSpace(metadata.LoaderVersion)
            ? ModpackUnknownText
            : metadata.LoaderVersion;
        ModpackArchiveSize = prepared.ArchiveSize > 0
            ? StorageSizeFormatter.FormatBytes(prepared.ArchiveSize)
            : _localizer.Get("downloads.deploy.sizeUnknown");

        ModpackItem.VersionText = metadata.PackVersion ?? string.Empty;
        ModpackItem.SizeText = ModpackArchiveSize;
        ModpackItem.MarkCompleted();

        // 清单已知的游戏文件与加载器在开始部署前就以「未开始」列出；未参与项保持未选择。
        GameItem.MarkIdle();
        GameItem.VersionText = metadata.GameVersion ?? string.Empty;
        GameItem.SizeText = FormatDownloadSize(_gameDownloadSize);
        if (string.Equals(metadata.Loader, LoaderKinds.Vanilla, StringComparison.Ordinal))
        {
            LoaderItem.MarkNotSelected();
        }
        else
        {
            LoaderItem.MarkIdle();
            LoaderItem.VersionText = string.IsNullOrWhiteSpace(metadata.LoaderVersion)
                ? DescribeLoader(metadata.Loader)
                : $"{DescribeLoader(metadata.Loader)} {metadata.LoaderVersion}";
            LoaderItem.SizeText = FormatDownloadSize(_loaderDownloadSize);
        }

        // 名称自动填充为整合包名称，但用户改过的名称不覆盖（§5.2）。
        var current = InstanceName.Trim();
        if (current.Length == 0 || string.Equals(current, _lastAutoModpackName, StringComparison.Ordinal))
        {
            InstanceName = ModpackName;
        }

        _lastAutoModpackName = ModpackName;
        ValidateName();
        UpdateModpackModCountText();
        ApplyEmbeddedConfigPreview(metadata);

        var problem = ValidateModpackConfiguration(metadata);
        if (problem is not null)
        {
            FailModpackPreparation(problem, keepPrepared: true);
            return;
        }

        ModpackState = ModpackModeState.Ready;
        ModpackStatus = _localizer.Get("downloads.deploy.modpack.prepared");
        StatusMessage = ModpackStatus;
        ProgressIndeterminate = false;
        ProgressValue = 100;
        ProgressPercentText = string.Empty;
        ProgressText = string.Empty;
        RaiseDeploymentStateChanged();
        NotifyModpackStateChanged();
        ScheduleSizeRefresh();
    }

    private void ApplyEmbeddedConfigPreview(ModpackArchiveInspector.ModpackMetadata metadata)
    {
        var embedded = metadata.EmbeddedConfig;
        _userToggledCleanroomOverride = false;
        ModpackCleanroomVersions.Clear();
        SelectedModpackCleanroomVersion = null;
        ModpackCleanroomStatus = string.Empty;
        IsLoadingModpackCleanroomVersions = false;
        UseCleanroomForModpack = false;

        if (embedded is null)
        {
            HasEmbeddedConfig = false;
            HasSafeEmbeddedSettings = false;
            EmbeddedConfigSourceText = string.Empty;
            EmbeddedConfigSummary = string.Empty;
            ImportEmbeddedConfig = false;
            EmbeddedJvmJavaNotice = string.Empty;
            HasEmbeddedJavaAgents = false;
            EmbeddedJavaAgentsSummary = string.Empty;
            ApproveEmbeddedJavaAgents = false;
            EmbeddedRiskyHooksNotice = string.Empty;
            ShowCleanroomSuggestion = false;
            CleanroomSuggestionReason = string.Empty;
            OnPropertyChanged(nameof(HasModpackCleanroomVersions));
            OnPropertyChanged(nameof(ShowModpackCleanroomVersionPicker));
            return;
        }

        var safeParts = new List<string>();
        if (embedded.MaxMemoryMb is { } maxMem)
        {
            safeParts.Add($"最大内存 {maxMem} MB");
        }

        if (embedded.HasSafeJvmArguments)
        {
            var argCount = Ecl.Minecraft.Launch.CommandLineBuilder.SplitArguments(embedded.SafeJvmArguments).Count;
            safeParts.Add($"{argCount} 项调优 JVM 参数");
        }

        if (embedded.DisableLauncherJvmPresets)
        {
            safeParts.Add("关闭启动器内置 GC 预设以防冲突");
        }

        if (!string.IsNullOrWhiteSpace(embedded.MinecraftArguments))
        {
            safeParts.Add("附加游戏参数");
        }

        HasSafeEmbeddedSettings = safeParts.Count > 0;
        ImportEmbeddedConfig = HasSafeEmbeddedSettings;
        EmbeddedConfigSourceText = $"随包配置：{embedded.SourceFile}";
        EmbeddedConfigSummary = HasSafeEmbeddedSettings
            ? string.Join(" · ", safeParts)
            : string.Empty;

        EmbeddedJvmJavaNotice = embedded.JvmCompatibility.Reason is { Length: > 0 } jvmReason
            ? $"检测到 Java 版本敏感参数（{jvmReason}），启动时将按严格版本区间自动匹配兼容 Java。"
            : string.Empty;

        HasEmbeddedJavaAgents = embedded.HasJavaAgents;
        ApproveEmbeddedJavaAgents = false;
        if (HasEmbeddedJavaAgents)
        {
            var agentNames = string.Join("、", embedded.JavaAgents.Select(a =>
                a.ExistsInArchiveOverrides ? $"{a.AgentPath}（位于 overrides）" : a.AgentPath));
            EmbeddedJavaAgentsSummary =
                $"检测到 {embedded.JavaAgents.Count} 个内嵌 Java Agent（{agentNames}）。Java Agent 具有与游戏同等的执行权限，默认不自动启用，请确认可信后再勾选导入。";
        }
        else
        {
            EmbeddedJavaAgentsSummary = string.Empty;
        }

        EmbeddedRiskyHooksNotice = embedded.HasRiskyCommands
            ? "整合包配置包含启动前/退出后外部命令，出于安全策略不会自动导入。"
            : string.Empty;

        ShowCleanroomSuggestion = embedded.SuggestCleanroomSwitch;
        CleanroomSuggestionReason = embedded.CleanroomSuggestionReason ?? string.Empty;

        HasEmbeddedConfig = HasSafeEmbeddedSettings || HasEmbeddedJavaAgents || embedded.HasRiskyCommands || ShowCleanroomSuggestion;

        if (ShowCleanroomSuggestion && SupportsCleanroom(metadata.GameVersion))
        {
            PendingModpackCleanroomRefresh = LoadModpackCleanroomVersionsAsync(metadata.GameVersion!);
        }

        OnPropertyChanged(nameof(HasModpackCleanroomVersions));
        OnPropertyChanged(nameof(ShowModpackCleanroomVersionPicker));
    }

    private async Task LoadModpackCleanroomVersionsAsync(string gameVersion)
    {
        var generation = ++_modpackCleanroomGeneration;
        IsLoadingModpackCleanroomVersions = true;
        ModpackCleanroomStatus = "正在获取可用的 Cleanroom 版本…";
        try
        {
            var result = await _loaderCatalog.GetCleanroomVersionsAsync(gameVersion).ConfigureAwait(true);
            if (generation != _modpackCleanroomGeneration || !IsModpackMode)
            {
                return;
            }

            ModpackCleanroomVersions.Clear();
            if (!result.IsSuccess || result.Value is null || result.Value.Count == 0)
            {
                ModpackCleanroomStatus = "暂未获取到 Cleanroom 版本目录（离线或网络受限），将继续使用清单声明的 Forge，联网后可重新导入切换。";
                if (!_userToggledCleanroomOverride)
                {
                    UseCleanroomForModpack = false;
                }

                return;
            }

            foreach (var item in result.Value)
            {
                ModpackCleanroomVersions.Add(new VersionChoiceViewModel(
                    item.Version,
                    FormatVersionWithDate(item.Version, item.ReleasedAt)));
            }

            SelectedModpackCleanroomVersion = ModpackCleanroomVersions.FirstOrDefault();
            ModpackCleanroomStatus = string.Empty;
            if (!_userToggledCleanroomOverride && SelectedModpackCleanroomVersion is not null)
            {
                UseCleanroomForModpack = true;
            }

            UpdateEffectiveModpackLoaderDisplay();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (generation == _modpackCleanroomGeneration)
            {
                ModpackCleanroomStatus = $"获取 Cleanroom 版本失败：{exception.Message}（将继续使用清单原加载器 Forge）。";
                if (!_userToggledCleanroomOverride)
                {
                    UseCleanroomForModpack = false;
                }
            }
        }
        finally
        {
            if (generation == _modpackCleanroomGeneration)
            {
                IsLoadingModpackCleanroomVersions = false;
                OnPropertyChanged(nameof(HasModpackCleanroomVersions));
                OnPropertyChanged(nameof(ShowModpackCleanroomVersionPicker));
                OnPropertyChanged(nameof(CanStartDownload));
            }
        }
    }

    private (string Loader, string? LoaderVersion) ResolveEffectiveModpackLoader(
        ModpackArchiveInspector.ModpackMetadata metadata)
    {
        if (ShowCleanroomSuggestion &&
            UseCleanroomForModpack &&
            SelectedModpackCleanroomVersion?.Value is { Length: > 0 } cleanroomVersion)
        {
            return (LoaderKinds.Cleanroom, cleanroomVersion);
        }

        return (metadata.Loader, metadata.LoaderVersion);
    }

    private void UpdateEffectiveModpackLoaderDisplay()
    {
        if (_modpackPreparation is not { } prepared)
        {
            return;
        }

        var (effectiveLoader, effectiveLoaderVersion) = ResolveEffectiveModpackLoader(prepared.Metadata);
        ModpackLoader = DescribeLoader(effectiveLoader);
        ModpackLoaderVersion = string.IsNullOrWhiteSpace(effectiveLoaderVersion)
            ? ModpackUnknownText
            : effectiveLoaderVersion;

        if (string.Equals(effectiveLoader, LoaderKinds.Vanilla, StringComparison.Ordinal))
        {
            LoaderItem.MarkNotSelected();
        }
        else
        {
            if (LoaderItem.Status == DeploymentItemStatus.NotSelected)
            {
                LoaderItem.MarkIdle();
            }

            LoaderItem.VersionText = string.IsNullOrWhiteSpace(effectiveLoaderVersion)
                ? DescribeLoader(effectiveLoader)
                : $"{DescribeLoader(effectiveLoader)} {effectiveLoaderVersion}";
        }

        OnPropertyChanged(nameof(ShowModpackCleanroomVersionPicker));
        OnPropertyChanged(nameof(CanStartDownload));
    }

    partial void OnUseCleanroomForModpackChanged(bool value)
    {
        if (!IsLoadingModpackCleanroomVersions)
        {
            _userToggledCleanroomOverride = true;
        }

        UpdateEffectiveModpackLoaderDisplay();
    }

    partial void OnSelectedModpackCleanroomVersionChanged(VersionChoiceViewModel? value)
    {
        UpdateEffectiveModpackLoaderDisplay();
    }

    /// <summary>清单配置能否用于统一部署；不能时返回真实原因。</summary>
    private string? ValidateModpackConfiguration(ModpackArchiveInspector.ModpackMetadata metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata.GameVersion))
        {
            return _localizer.Get("downloads.deploy.modpack.noGameVersion");
        }

        var loader = metadata.Loader?.Trim().ToLowerInvariant();
        if (loader == LoaderKinds.Vanilla)
        {
            return null;
        }

        if (loader == "quilt")
        {
            return _localizer.Get("downloads.deploy.modpack.quiltUnsupported");
        }

        if (loader is not (LoaderKinds.Forge or LoaderKinds.NeoForge or LoaderKinds.Fabric or LoaderKinds.Cleanroom))
        {
            return _localizer.Get("downloads.deploy.modpack.loaderUnsupported", metadata.Loader ?? string.Empty);
        }

        if (string.IsNullOrWhiteSpace(metadata.LoaderVersion))
        {
            return _localizer.Get("downloads.deploy.modpack.noLoaderVersion");
        }

        if (loader == LoaderKinds.Cleanroom &&
            !string.Equals(metadata.GameVersion, "1.12.2", StringComparison.OrdinalIgnoreCase))
        {
            return _localizer.Get("instances.loader.cleanroomOnly");
        }

        if (loader == LoaderKinds.Cleanroom &&
            !LoaderCatalogParsers.IsSupportedCleanroomVersion(metadata.LoaderVersion!))
        {
            return _localizer.Get(
                "downloads.deploy.modpack.cleanroomUnsupported",
                metadata.LoaderVersion!);
        }

        return null;
    }

    private string DescribeLoader(string? loader) => loader?.Trim().ToLowerInvariant() switch
    {
        LoaderKinds.Forge => _localizer.Get("instances.loader.forge"),
        LoaderKinds.NeoForge => _localizer.Get("instances.loader.neoforge"),
        LoaderKinds.Fabric => _localizer.Get("instances.loader.fabric"),
        LoaderKinds.Cleanroom => _localizer.Get("instances.loader.cleanroom"),
        "quilt" => "Quilt",
        LoaderKinds.Vanilla => _localizer.Get("instances.loader.vanilla"),
        { Length: > 0 } other => other,
        _ => ModpackUnknownText,
    };

    /// <summary>类型来自版本清单的真实分类；清单缺失该版本时不猜测，显示未知。</summary>
    private string ResolveModpackGameType(string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return ModpackUnknownText;
        }

        var version = _allVersions.FirstOrDefault(item =>
            string.Equals(item.Id, gameVersion, StringComparison.OrdinalIgnoreCase));
        return version is null
            ? ModpackUnknownText
            : VersionTypes.FirstOrDefault(type => type.Kind == version.Kind)?.Title ?? ModpackUnknownText;
    }

    private void UpdateModpackModCountText()
    {
        if (!IsModpackMode)
        {
            ModpackModCountText = string.Empty;
            return;
        }

        var total = _modpackPreparation?.Metadata.ModCount;
        if (total is null)
        {
            ModpackModCountText = _localizer.Get("downloads.deploy.modpack.modCountUnknown");
            return;
        }

        if (_modpackInstalledMods is { } completed)
        {
            var text = DeploymentState == InstanceDeploymentState.Succeeded
                ? "downloads.deploy.modpack.modCountInstalled"
                : "downloads.deploy.modpack.modCountProgress";
            ModpackModCountText = _localizer.Get(text, Math.Min(completed, total.Value), total.Value);
            return;
        }

        ModpackModCountText = _localizer.Get("downloads.deploy.modpack.modCountValue", total.Value);
    }

    private void ApplyModpackImportProgress(ContentProgress update)
    {
        var hasBytes = update.TotalBytes > 0;
        ProgressIndeterminate = !hasBytes && update.TotalFiles <= 0;
        ProgressValue = hasBytes
            ? Math.Clamp(update.CompletedBytes * 100d / update.TotalBytes, 0, 100)
            : update.TotalFiles > 0
                ? Math.Clamp(update.CompletedFiles * 100d / update.TotalFiles, 0, 100)
                : 0;
        ProgressPercentText = hasBytes
            ? $"{update.CompletedBytes * 100d / update.TotalBytes:0}%"
            : string.Empty;
        ProgressText = update.TotalFiles > 0
            ? $"{update.Message} ({update.CompletedFiles}/{update.TotalFiles})"
            : update.Message;
        StatusMessage = ProgressText;

        if (string.Equals(update.Stage, "download", StringComparison.Ordinal) && update.TotalFiles > 0)
        {
            _modpackInstalledMods = update.CompletedFiles;
            UpdateModpackModCountText();
        }
    }

    private void PrepareModpackItemsForDeployment()
    {
        var metadata = _modpackPreparation!.Metadata;
        var (effectiveLoader, effectiveLoaderVersion) = ResolveEffectiveModpackLoader(metadata);

        GameItem.MarkIdle();
        GameItem.VersionText = metadata.GameVersion ?? string.Empty;
        GameItem.SizeText = FormatDownloadSize(_gameDownloadSize);
        GameItem.MarkQueued();

        if (string.Equals(effectiveLoader, LoaderKinds.Vanilla, StringComparison.Ordinal))
        {
            LoaderItem.MarkNotSelected();
        }
        else
        {
            LoaderItem.MarkIdle();
            LoaderItem.VersionText = string.IsNullOrWhiteSpace(effectiveLoaderVersion)
                ? DescribeLoader(effectiveLoader)
                : $"{DescribeLoader(effectiveLoader)} {effectiveLoaderVersion}";
            LoaderItem.SizeText = FormatDownloadSize(_loaderDownloadSize);
            LoaderItem.MarkQueued();
        }

        // 清单声明的附加组件由整合包文件部署，页面不补任何组件。
        FabricApiItem.MarkNotSelected();
        OptiFineItem.MarkNotSelected();
        ModpackItem.MarkCompleted();

        _modpackInstalledMods = 0;
        UpdateModpackModCountText();
    }

    /// <summary>
    /// 整合包模式的统一部署（`download-instance-versions.md` §5.3）：
    /// 创建新实例 → 导入清单文件（模组下载/解压/覆盖）→ 安装游戏文件与加载器。
    /// 导入失败由领域删除本次新建实例；安装失败保留实例并只重试安装（与普通部署一致）。
    /// </summary>
    private async Task DeployModpackAsync(bool retry)
    {
        if (IsDeploying)
        {
            return;
        }

        if (_modpackPreparation is not { } preparation)
        {
            StatusMessage = _localizer.Get("downloads.deploy.modpack.notPrepared");
            return;
        }

        var metadata = preparation.Metadata;
        var problem = ValidateModpackConfiguration(metadata);
        if (problem is not null)
        {
            StatusMessage = problem;
            return;
        }

        if (!retry && !CanStartDownload)
        {
            StatusMessage = DescribeConfigurationProblem();
            return;
        }

        var name = InstanceName.Trim();
        if (name.Length == 0)
        {
            name = ModpackName;
        }

        if (!retry && IsNameDuplicate)
        {
            StatusMessage = DuplicateNameMessage;
            return;
        }

        IsDeploying = true;
        ShowErrorInfo = false;
        ErrorText = string.Empty;
        DeploymentState = InstanceDeploymentState.Deploying;
        RaiseDeploymentStateChanged();
        PrepareModpackItemsForDeployment();

        try
        {
            if (_modpackInstanceId is null)
            {
                StatusMessage = _localizer.Get("downloads.deploy.modpack.importing", name);
                ShowProgress = true;
                ProgressIndeterminate = true;
                ProgressValue = 0;
                ProgressPercentText = string.Empty;
                ProgressText = StatusMessage;
                var (effectiveLoader, effectiveLoaderVersion) = ResolveEffectiveModpackLoader(metadata);
                var request = new ModpackDeploymentRequest(
                    name,
                    preparation.ArchivePath,
                    metadata.GameVersion!,
                    effectiveLoader,
                    effectiveLoaderVersion);
                var progress = new Progress<ContentProgress>(ApplyModpackImportProgress);
                var result = await _contentInstall
                    .DeployModpackAsync(request, progress)
                    .ConfigureAwait(true);
                if (!result.IsSuccess)
                {
                    _modpackInstanceId = null;
                    _createdInstanceId = null;
                    FailDeployment(
                        _localizer.Get("downloads.deploy.modpack.importFailed", DescribeError(result.Error)));
                    return;
                }

                _modpackInstanceId = result.Value!.InstanceId;
                _createdInstanceId = _modpackInstanceId;
                ApplyModpackEmbeddedConfig(
                    _modpackInstanceId,
                    name,
                    metadata,
                    effectiveLoader,
                    ImportEmbeddedConfig,
                    ApproveEmbeddedJavaAgents);

                _modpackInstalledMods = result.Value!.DownloadedFiles;
                UpdateModpackModCountText();
                await RefreshInstanceNamesAsync().ConfigureAwait(true);
                ModpackItem.MarkCompleted();
            }

            await RunModpackInstallAsync(_modpackInstanceId!).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            FailDeployment(_localizer.Get("downloads.deploy.modpack.importFailed", exception.Message));
        }
        finally
        {
            IsDeploying = false;
            ShowProgress = false;
            RaiseDeploymentStateChanged();
            OnPropertyChanged(nameof(CanStartDownload));
            NotifyModpackStateChanged();
        }
    }

    private void ApplyModpackEmbeddedConfig(
        string? instanceId,
        string instanceName,
        ModpackArchiveInspector.ModpackMetadata metadata,
        string effectiveLoader,
        bool importEmbedded,
        bool approveAgents)
    {
        if (_settings is null || string.IsNullOrWhiteSpace(instanceId) || metadata.EmbeddedConfig is null || (!importEmbedded && !approveAgents))
        {
            return;
        }

        int? maxCompatibleJavaMajor;
        if (string.Equals(effectiveLoader, LoaderKinds.Cleanroom, StringComparison.OrdinalIgnoreCase))
        {
            maxCompatibleJavaMajor = 25;
        }
        else
        {
            var probeInstance = new GameInstance
            {
                Id = instanceId,
                Name = instanceName,
                GameVersion = metadata.GameVersion ?? string.Empty,
                VersionId = metadata.GameVersion ?? string.Empty,
                Loader = effectiveLoader,
            };
            maxCompatibleJavaMajor = Ecl.Minecraft.Java.JavaRequirementAggregation
                .Resolve(probeInstance, version: null)
                .MaximumMajor;
        }

        ModpackEmbeddedConfigApplier.Apply(
            _settings,
            instanceId,
            metadata.EmbeddedConfig,
            importEmbedded,
            approveAgents,
            maxCompatibleJavaMajor);

        _logger?.LogInformation(
            "已为整合包实例 {Instance} 导入随附配置（来源：{Source}，加载器：{Loader}，Java 参数上限：{MaxJava}，授权 Agent：{ApprovedAgents}）。",
            instanceName,
            metadata.EmbeddedConfig.SourceFile,
            effectiveLoader,
            maxCompatibleJavaMajor?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "无限制",
            approveAgents);
    }

    private async Task RunModpackInstallAsync(string instanceId)
    {
        ShowProgress = true;
        ProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressPercentText = string.Empty;
        ProgressText = _localizer.Get("downloads.deploy.preparing");
        StatusMessage = ProgressText;

        var progress = new Progress<InstallProgress>(update =>
        {
            ProgressIndeterminate = update.IsIndeterminate && update.Stage != InstallStage.Completed;
            var percent = ProgressPercent(update);
            ProgressValue = percent;
            ProgressPercentText = (update.IsTotalBytesKnown && update.TotalBytes > 0) || update.TotalFiles > 0
                ? $"{percent:F0}%"
                : string.Empty;
            var progressMessage = string.IsNullOrWhiteSpace(update.CurrentFileCategory)
                ? update.Message
                : $"{update.Message} · {update.CurrentFileCategory}";
            ProgressText = update.TotalFiles > 0
                ? $"{progressMessage} ({update.CompletedFiles}/{update.TotalFiles})"
                : progressMessage;
            ApplyStage(update.Stage);
        });

        var result = await _install.InstallAsync(instanceId, progress).ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            MarkStageFailure();
            FailDeployment(_localizer.Get("downloads.deploy.failed", DescribeError(result.Error)));
            return;
        }

        foreach (var item in DownloadItems)
        {
            item.MarkCompleted();
        }

        ProgressIndeterminate = false;
        ProgressValue = 100;
        ProgressPercentText = "100%";
        ProgressText = _localizer.Get("downloads.deploy.succeeded");
        StatusMessage = _localizer.Get("downloads.deploy.modpack.succeededInstance", ResolveInstanceName());
        DeploymentState = InstanceDeploymentState.Succeeded;
        UpdateModpackModCountText();
        RaiseDeploymentStateChanged();
        await NotifyInstanceCreatedAsync(instanceId).ConfigureAwait(true);
    }

    private void FailModpackPreparation(string message, bool keepPrepared = false)
    {
        ModpackState = ModpackModeState.Failed;
        ModpackStatus = message;
        if (!keepPrepared)
        {
            _modpackPreparation = null;
        }
        // 即使保留已解析的清单用于展示原因，也绝不能把不兼容配置标成“完成”。
        ModpackItem.MarkFailed();

        DeploymentState = InstanceDeploymentState.Failed;
        StatusMessage = message;
        ErrorText = message;
        ShowErrorInfo = true;
        ProgressPercentText = string.Empty;
        ProgressText = message;
        RaiseDeploymentStateChanged();
        NotifyModpackStateChanged();
    }

    private void FailDeployment(string message)
    {
        MarkStageFailure();
        foreach (var item in DownloadItems)
        {
            if (item.Status == DeploymentItemStatus.Queued)
            {
                // 还没轮到的下载项不应在失败后继续显示「正在排队」。
                item.Reset();
            }
        }

        DeploymentState = InstanceDeploymentState.Failed;
        StatusMessage = message;
        ErrorText = message;
        ShowErrorInfo = true;
        ProgressPercentText = string.Empty;
        ProgressText = message;
        RaiseDeploymentStateChanged();
        NotifyModpackStateChanged();
    }

    private static string DescribeError(EclError? error)
    {
        if (error is null)
        {
            return string.Empty;
        }

        return string.IsNullOrWhiteSpace(error.Detail) ? error.Message : $"{error.Message} {error.Detail}";
    }

    private async Task NotifyInstanceCreatedAsync(string instanceId)
    {
        if (InstanceCreated is { } callback)
        {
            await callback(instanceId).ConfigureAwait(true);
        }
    }

    private void ResetModpackState()
    {
        _modpackSource = null;
        _modpackPreparation = null;
        _modpackInstalledMods = null;
        _modpackInstanceId = null;
        _lastAutoModpackName = string.Empty;
        IsModpackMode = false;
        ModpackState = ModpackModeState.None;
        ModpackName = string.Empty;
        ModpackVersion = string.Empty;
        ModpackGameVersion = string.Empty;
        ModpackGameType = string.Empty;
        ModpackLoader = string.Empty;
        ModpackLoaderVersion = string.Empty;
        ModpackArchiveSize = string.Empty;
        ModpackModCountText = string.Empty;
        ModpackStatus = string.Empty;
        _modpackCleanroomGeneration++;
        _userToggledCleanroomOverride = false;
        HasEmbeddedConfig = false;
        HasSafeEmbeddedSettings = false;
        EmbeddedConfigSourceText = string.Empty;
        EmbeddedConfigSummary = string.Empty;
        ImportEmbeddedConfig = true;
        EmbeddedJvmJavaNotice = string.Empty;
        HasEmbeddedJavaAgents = false;
        EmbeddedJavaAgentsSummary = string.Empty;
        ApproveEmbeddedJavaAgents = false;
        EmbeddedRiskyHooksNotice = string.Empty;
        ShowCleanroomSuggestion = false;
        CleanroomSuggestionReason = string.Empty;
        UseCleanroomForModpack = false;
        IsLoadingModpackCleanroomVersions = false;
        ModpackCleanroomStatus = string.Empty;
        ModpackCleanroomVersions.Clear();
        SelectedModpackCleanroomVersion = null;
        ModpackItem.MarkNotSelected();
        ModpackItem.VersionText = string.Empty;
        ModpackItem.SizeText = _localizer.Get("downloads.deploy.sizeUnknown");
        _gameDownloadSize = null;
        _loaderDownloadSize = null;
        GameItem.SizeText = FormatDownloadSize(null);
        LoaderItem.SizeText = FormatDownloadSize(null);
    }

    /// <summary>退出整合包模式后按普通配置的当前选择恢复下载项状态。</summary>
    private void ApplyNormalItemSelection()
    {
        UpdateGameItem();
        UpdateLoaderItem();
        UpdateFabricApiItem();
        UpdateOptiFineItem();
        RefreshItemSelection();
    }

    /// <summary>
    /// 按当前模式（普通/整合包）刷新两个下载项的真实产物大小。
    /// 大小只是辅助信息：读取失败保持「大小未知」，不阻塞部署、也不显示 0。
    /// </summary>
    private Task ScheduleSizeRefresh() => PendingSizeRefresh = RefreshDownloadSizesAsync();

    private async Task RefreshDownloadSizesAsync()
    {
        await RefreshGameSizeAsync().ConfigureAwait(true);
        await RefreshLoaderSizeAsync().ConfigureAwait(true);
    }

    private async Task RefreshGameSizeAsync()
    {
        var generation = ++_gameSizeGeneration;
        var versionId = IsModpackMode
            ? _modpackPreparation?.Metadata.GameVersion
            : SelectedGameVersion?.Value;
        var url = ResolveVersionUrl(versionId);
        _gameDownloadSize = null;
        GameItem.SizeText = FormatDownloadSize(null);

        if (string.IsNullOrWhiteSpace(versionId))
        {
            return;
        }

        try
        {
            var result = await _sizeEstimator
                .EstimateGameFilesAsync(versionId, url)
                .ConfigureAwait(true);
            if (generation != _gameSizeGeneration)
            {
                return;
            }

            _gameDownloadSize = result.IsSuccess ? result.Value!.TotalBytes : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (generation != _gameSizeGeneration)
            {
                return;
            }

            _gameDownloadSize = null;
        }

        GameItem.SizeText = FormatDownloadSize(_gameDownloadSize);
    }

    private async Task RefreshLoaderSizeAsync()
    {
        var generation = ++_loaderSizeGeneration;
        var loader = IsModpackMode ? _modpackPreparation?.Metadata.Loader : SelectedLoader?.Id;
        var loaderVersion = IsModpackMode
            ? _modpackPreparation?.Metadata.LoaderVersion
            : SelectedLoaderVersion?.Value;
        var gameVersion = IsModpackMode
            ? _modpackPreparation?.Metadata.GameVersion
            : SelectedGameVersion?.Value;
        _loaderDownloadSize = null;
        LoaderItem.SizeText = FormatDownloadSize(null);

        // 只有 Fabric 的 profile 提供真实文件大小；其它加载器目录没有声明大小，保持未知。
        if (!string.Equals(loader, LoaderKinds.Fabric, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(loaderVersion) ||
            string.IsNullOrWhiteSpace(gameVersion))
        {
            return;
        }

        long? size = null;
        try
        {
            size = await _sizeEstimator
                .EstimateFabricLoaderAsync(gameVersion, loaderVersion)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            size = null;
        }

        if (generation != _loaderSizeGeneration)
        {
            return;
        }

        _loaderDownloadSize = size;
        LoaderItem.SizeText = FormatDownloadSize(_loaderDownloadSize);
    }

    private string? ResolveVersionUrl(string? versionId) =>
        string.IsNullOrWhiteSpace(versionId)
            ? null
            : _allVersions.FirstOrDefault(item =>
                string.Equals(item.Id, versionId, StringComparison.OrdinalIgnoreCase))?.Url;

    private string FormatDownloadSize(long? bytes) => bytes is > 0
        ? StorageSizeFormatter.FormatBytes(bytes.Value)
        : _localizer.Get("downloads.deploy.sizeUnknown");

    /// <summary>
    /// 有可靠字节总量时按字节显示百分比（单个大客户端文件的下载中状态不会一直停在 0%）；
    /// 否则退回安装服务的文件计数百分比。
    /// </summary>
    private static double ProgressPercent(InstallProgress update) =>
        update.IsTotalBytesKnown && update.TotalBytes > 0
            ? Math.Clamp(update.CompletedBytes * 100d / update.TotalBytes, 0, 100)
            : update.Percent;

    private void NotifyModpackStateChanged()
    {
        OnPropertyChanged(nameof(ShowNormalConfiguration));
        OnPropertyChanged(nameof(ShowModpackConfiguration));
        OnPropertyChanged(nameof(IsModpackReady));
        OnPropertyChanged(nameof(CanPreviewModpackFiles));
        OnPropertyChanged(nameof(ShowModpackExit));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanStartDownload));
        OnPropertyChanged(nameof(DeploymentStateText));
    }

    [RelayCommand]
    private Task StartDownloadAsync()
    {
        if (_downloadTasks is not null)
        {
            return IsModpackMode ? StartConcurrentModpackDeployAsync() : StartConcurrentNormalDeployAsync();
        }

        return IsModpackMode ? DeployModpackAsync(retry: false) : DeployAsync(retry: false);
    }

    /// <summary>等待所有由全局下载任务中心托管的并发实例部署完成（供测试使用）。</summary>
    public async Task WhenConcurrentDeploymentsSettledAsync()
    {
        while (true)
        {
            var pending = _concurrentDeployTasks.Where(t => !t.IsCompleted).ToArray();
            if (pending.Length == 0)
            {
                return;
            }

            await Task.WhenAll(pending).ConfigureAwait(true);
        }
    }

    private Task StartConcurrentNormalDeployAsync()
    {
        if (!CanStartDownload)
        {
            StatusMessage = DescribeConfigurationProblem();
            return Task.CompletedTask;
        }

        var loader = SelectedLoader?.Id ?? LoaderKinds.Vanilla;
        var version = SelectedGameVersion?.Value;
        if (string.IsNullOrWhiteSpace(version))
        {
            StatusMessage = _localizer.Get("instances.version.select");
            return Task.CompletedTask;
        }

        if (loader == LoaderKinds.Cleanroom && !SupportsCleanroom(version))
        {
            StatusMessage = _localizer.Get("instances.loader.cleanroomOnly");
            return Task.CompletedTask;
        }

        string? loaderVersion = loader == LoaderKinds.Vanilla ? null : SelectedLoaderVersion?.Value;
        if (loader != LoaderKinds.Vanilla && string.IsNullOrWhiteSpace(loaderVersion))
        {
            StatusMessage = _localizer.Get("instances.loader.versionRequired");
            return Task.CompletedTask;
        }

        string? fabricApiVersion = loader == LoaderKinds.Fabric ? SelectedFabricApiVersion?.Value : null;
        if (loader == LoaderKinds.Fabric && string.IsNullOrWhiteSpace(fabricApiVersion))
        {
            StatusMessage = _localizer.Get("instances.fabricApi.none");
            return Task.CompletedTask;
        }

        string? optiFineVersion = loader is LoaderKinds.Forge or LoaderKinds.Cleanroom
            ? SelectedOptiFineVersion?.Value
            : null;

        var name = InstanceName.Trim();
        if (name.Length == 0)
        {
            name = version;
        }

        if (IsNameDuplicate || _downloadTasks!.IsInstanceNameDownloading(name))
        {
            IsNameDuplicate = true;
            StatusMessage = DuplicateNameMessage;
            return Task.CompletedTask;
        }

        var loaderDisplay = loader == LoaderKinds.Vanilla
            ? DescribeLoader(loader)
            : $"{DescribeLoader(loader)} {loaderVersion}";
        var gameSize = GameItem.SizeText;
        var loaderSize = LoaderItem.SizeText;
        var fabricApiSize = FabricApiItem.SizeText;
        var optiFineSize = OptiFineItem.SizeText;

        EnqueueBackgroundInstanceDownload(
            name,
            version,
            loader,
            loaderVersion,
            fabricApiVersion,
            optiFineVersion,
            loaderDisplay,
            gameSize,
            loaderSize,
            fabricApiSize,
            optiFineSize);
        return Task.CompletedTask;
    }

    private void EnqueueBackgroundInstanceDownload(
        string name,
        string version,
        string loader,
        string? loaderVersion,
        string? fabricApiVersion,
        string? optiFineVersion,
        string loaderDisplay,
        string gameSize,
        string loaderSize,
        string fabricApiSize,
        string optiFineSize)
    {
        if (_downloadTasks is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var taskItem = _downloadTasks.RegisterInstanceTask(
            name,
            version,
            loaderDisplay,
            isModpackMode: false,
            modpackName: null,
            modpackVersion: null,
            cts);
        taskItem.RetryAction = () => EnqueueBackgroundInstanceDownload(
            name, version, loader, loaderVersion, fabricApiVersion, optiFineVersion,
            loaderDisplay, gameSize, loaderSize, fabricApiSize, optiFineSize);
        taskItem.SwitchMirrorRetryAction = () =>
        {
            ToggleDownloadMirrorSource();
            EnqueueBackgroundInstanceDownload(
                name, version, loader, loaderVersion, fabricApiVersion, optiFineVersion,
                loaderDisplay, gameSize, loaderSize, fabricApiSize, optiFineSize);
        };

        var detail = taskItem.InstanceDetail!;
        detail.GameItem.IsIncluded = true;
        detail.GameItem.VersionText = version;
        detail.GameItem.SizeText = gameSize;
        detail.GameItem.MarkQueued();

        if (loader != LoaderKinds.Vanilla)
        {
            detail.LoaderItem.IsIncluded = true;
            detail.LoaderItem.VersionText = loaderDisplay;
            detail.LoaderItem.SizeText = loaderSize;
            detail.LoaderItem.MarkQueued();
        }

        if (!string.IsNullOrWhiteSpace(fabricApiVersion))
        {
            detail.FabricApiItem.IsIncluded = true;
            detail.FabricApiItem.VersionText = fabricApiVersion;
            detail.FabricApiItem.SizeText = fabricApiSize;
            detail.FabricApiItem.MarkQueued();
        }

        if (!string.IsNullOrWhiteSpace(optiFineVersion))
        {
            detail.OptiFineItem.IsIncluded = true;
            detail.OptiFineItem.VersionText = optiFineVersion;
            detail.OptiFineItem.SizeText = optiFineSize;
            detail.OptiFineItem.MarkQueued();
        }

        StatusMessage = _localizer.Get("downloads.tasks.instanceQueued", name);
        _concurrentDeployTasks.RemoveAll(t => t.IsCompleted);
        _concurrentDeployTasks.Add(RunConcurrentNormalDeployAsync(
            detail,
            name,
            version,
            loader,
            loaderVersion,
            fabricApiVersion,
            optiFineVersion,
            cts));
    }

    private async Task RunConcurrentNormalDeployAsync(
        InstanceDownloadDetailViewModel detail,
        string name,
        string version,
        string loader,
        string? loaderVersion,
        string? fabricApiVersion,
        string? optiFineVersion,
        CancellationTokenSource cts)
    {
        try
        {
            detail.StatusMessage = _localizer.Get("downloads.deploy.creating", name);
            detail.ProgressText = detail.StatusMessage;
            detail.OwnerTask.UpdateProgress(0, indeterminate: true, string.Empty, detail.StatusMessage);

            var created = await _instances
                .CreateAsync(name, version, loader, loaderVersion, fabricApiVersion, optiFineVersion, cts.Token)
                .ConfigureAwait(true);
            if (!created.IsSuccess)
            {
                detail.MarkFailed(created.Error?.Message ?? _localizer.Get("downloads.deploy.createFailed"));
                return;
            }

            var instanceId = created.Value!.Id;
            await RefreshInstanceNamesAsync().ConfigureAwait(true);

            var progress = new Progress<InstallProgress>(detail.ApplyInstallProgress);
            var result = await _install.InstallAsync(instanceId, progress, cts.Token).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                detail.MarkFailed(_localizer.Get("downloads.deploy.failed", DescribeError(result.Error)));
                return;
            }

            detail.MarkSucceeded(instanceId, _localizer.Get("downloads.deploy.succeededInstance", name));
            await NotifyInstanceCreatedAsync(instanceId).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            detail.MarkFailed(_localizer.Get("downloads.tasks.cancelled"), cancelled: true);
        }
        catch (Exception exception)
        {
            detail.MarkFailed(_localizer.Get("downloads.deploy.failed", exception.Message));
        }
        finally
        {
            cts.Dispose();
        }
    }

    private Task StartConcurrentModpackDeployAsync()
    {
        if (_modpackPreparation is not { } preparation)
        {
            StatusMessage = _localizer.Get("downloads.deploy.modpack.notPrepared");
            return Task.CompletedTask;
        }

        var metadata = preparation.Metadata;
        var problem = ValidateModpackConfiguration(metadata);
        if (problem is not null)
        {
            StatusMessage = problem;
            return Task.CompletedTask;
        }

        if (!CanStartDownload)
        {
            StatusMessage = DescribeConfigurationProblem();
            return Task.CompletedTask;
        }

        var name = InstanceName.Trim();
        if (name.Length == 0)
        {
            name = ModpackName;
        }

        if (IsNameDuplicate || _downloadTasks!.IsInstanceNameDownloading(name))
        {
            IsNameDuplicate = true;
            StatusMessage = DuplicateNameMessage;
            return Task.CompletedTask;
        }

        var (effectiveLoader, effectiveLoaderVersion) = ResolveEffectiveModpackLoader(metadata);
        var importEmbedded = ImportEmbeddedConfig;
        var approveAgents = ApproveEmbeddedJavaAgents;

        var loaderDisplay = string.Equals(effectiveLoader, LoaderKinds.Vanilla, StringComparison.OrdinalIgnoreCase)
            ? DescribeLoader(effectiveLoader)
            : string.IsNullOrWhiteSpace(effectiveLoaderVersion)
                ? DescribeLoader(effectiveLoader)
                : $"{DescribeLoader(effectiveLoader)} {effectiveLoaderVersion}";

        var modpackName = ModpackName;
        var modpackVersion = ModpackVersion;
        var modpackSize = ModpackArchiveSize;
        var gameSize = FormatDownloadSize(_gameDownloadSize);
        var loaderSize = FormatDownloadSize(_loaderDownloadSize);

        EnqueueBackgroundModpackDeployment(
            name,
            preparation,
            metadata,
            effectiveLoader,
            effectiveLoaderVersion,
            loaderDisplay,
            modpackName,
            modpackVersion,
            modpackSize,
            gameSize,
            loaderSize,
            importEmbedded,
            approveAgents);
        return Task.CompletedTask;
    }

    private void EnqueueBackgroundModpackDeployment(
        string name,
        ModpackPreparation preparation,
        ModpackArchiveInspector.ModpackMetadata metadata,
        string effectiveLoader,
        string? effectiveLoaderVersion,
        string loaderDisplay,
        string modpackName,
        string modpackVersion,
        string modpackSize,
        string gameSize,
        string loaderSize,
        bool importEmbedded,
        bool approveAgents)
    {
        if (_downloadTasks is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var taskItem = _downloadTasks.RegisterInstanceTask(
            name,
            metadata.GameVersion!,
            loaderDisplay,
            isModpackMode: true,
            modpackName: modpackName,
            modpackVersion: modpackVersion,
            cts);
        taskItem.RetryAction = () => EnqueueBackgroundModpackDeployment(
            name, preparation, metadata, effectiveLoader, effectiveLoaderVersion, loaderDisplay,
            modpackName, modpackVersion, modpackSize, gameSize, loaderSize, importEmbedded, approveAgents);
        taskItem.SwitchMirrorRetryAction = () =>
        {
            ToggleDownloadMirrorSource();
            EnqueueBackgroundModpackDeployment(
                name, preparation, metadata, effectiveLoader, effectiveLoaderVersion, loaderDisplay,
                modpackName, modpackVersion, modpackSize, gameSize, loaderSize, importEmbedded, approveAgents);
        };

        var detail = taskItem.InstanceDetail!;
        detail.ModpackItem.IsIncluded = true;
        detail.ModpackItem.VersionText = modpackVersion;
        detail.ModpackItem.SizeText = modpackSize;
        detail.ModpackItem.MarkQueued();

        detail.GameItem.IsIncluded = true;
        detail.GameItem.VersionText = metadata.GameVersion!;
        detail.GameItem.SizeText = gameSize;
        detail.GameItem.MarkQueued();

        if (!string.Equals(effectiveLoader, LoaderKinds.Vanilla, StringComparison.OrdinalIgnoreCase))
        {
            detail.LoaderItem.IsIncluded = true;
            detail.LoaderItem.VersionText = loaderDisplay;
            detail.LoaderItem.SizeText = loaderSize;
            detail.LoaderItem.MarkQueued();
        }

        StatusMessage = _localizer.Get("downloads.tasks.instanceQueued", name);
        _concurrentDeployTasks.RemoveAll(t => t.IsCompleted);
        _concurrentDeployTasks.Add(RunConcurrentModpackDeployAsync(
            detail,
            name,
            preparation,
            effectiveLoader,
            effectiveLoaderVersion,
            importEmbedded,
            approveAgents,
            cts));
    }

    private void ToggleDownloadMirrorSource()
    {
        if (_settings is null)
        {
            return;
        }

        var current = _settings.GetRawString("network.downloadSource")?.Trim();
        var next = string.Equals(current, "mirror-first", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(current, "mirror-only", StringComparison.OrdinalIgnoreCase)
            ? "official-first"
            : "mirror-first";
        if (_settings.TrySetRaw("network.downloadSource", next, null, out _))
        {
            _logger?.LogInformation("下载任务重试：已切换下载源策略为 {Source}。", next);
        }
    }

    private async Task RunConcurrentModpackDeployAsync(
        InstanceDownloadDetailViewModel detail,
        string name,
        ModpackPreparation preparation,
        string effectiveLoader,
        string? effectiveLoaderVersion,
        bool importEmbedded,
        bool approveAgents,
        CancellationTokenSource cts)
    {
        try
        {
            var metadata = preparation.Metadata;
            detail.StatusMessage = _localizer.Get("downloads.deploy.modpack.importing", name);
            detail.ProgressText = detail.StatusMessage;
            detail.OwnerTask.UpdateProgress(0, indeterminate: true, string.Empty, detail.StatusMessage);

            var request = new ModpackDeploymentRequest(
                name,
                preparation.ArchivePath,
                metadata.GameVersion!,
                effectiveLoader,
                effectiveLoaderVersion);
            var importProgress = new Progress<ContentProgress>(detail.ApplyModpackProgress);
            var imported = await _contentInstall
                .DeployModpackAsync(request, importProgress, cts.Token)
                .ConfigureAwait(true);
            if (!imported.IsSuccess)
            {
                detail.MarkFailed(_localizer.Get("downloads.deploy.modpack.importFailed", DescribeError(imported.Error)));
                return;
            }

            var instanceId = imported.Value!.InstanceId;
            if (string.IsNullOrWhiteSpace(instanceId))
            {
                detail.MarkFailed(_localizer.Get("downloads.deploy.modpack.importFailed", string.Empty));
                return;
            }

            ApplyModpackEmbeddedConfig(
                instanceId,
                name,
                metadata,
                effectiveLoader,
                importEmbedded,
                approveAgents);

            detail.ModpackItem.MarkCompleted();
            await RefreshInstanceNamesAsync().ConfigureAwait(true);

            var installProgress = new Progress<InstallProgress>(update =>
            {
                detail.ApplyInstallProgress(update);
                // 整合包导入占前半段，游戏与加载器安装映射至 50%–100%。
                var scaled = 50.0 + (detail.ProgressValue * 0.5);
                detail.OwnerTask.UpdateProgress(scaled, detail.ProgressIndeterminate, $"{scaled:F0}%", detail.ProgressText);
            });
            var installed = await _install.InstallAsync(instanceId, installProgress, cts.Token).ConfigureAwait(true);
            if (!installed.IsSuccess)
            {
                detail.MarkFailed(_localizer.Get("downloads.deploy.failed", DescribeError(installed.Error)));
                return;
            }

            detail.MarkSucceeded(instanceId, _localizer.Get("downloads.deploy.modpack.succeededInstance", name));
            await NotifyInstanceCreatedAsync(instanceId).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            detail.MarkFailed(_localizer.Get("downloads.tasks.cancelled"), cancelled: true);
        }
        catch (Exception exception)
        {
            detail.MarkFailed(_localizer.Get("downloads.deploy.modpack.importFailed", exception.Message));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [RelayCommand]
    private Task RetryAsync()
    {
        if (!IsModpackMode)
        {
            return DeployAsync(retry: true);
        }

        return ModpackState == ModpackModeState.Ready && _modpackPreparation is not null
            ? DeployModpackAsync(retry: true)
            : PrepareModpackAsync();
    }


    private async Task DeployAsync(bool retry)
    {
        if (IsDeploying)
        {
            return;
        }

        if (!retry && !CanStartDownload)
        {
            StatusMessage = DescribeConfigurationProblem();
            return;
        }

        var loader = SelectedLoader?.Id ?? LoaderKinds.Vanilla;
        var version = SelectedGameVersion?.Value;
        if (string.IsNullOrWhiteSpace(version))
        {
            StatusMessage = _localizer.Get("instances.version.select");
            return;
        }

        if (loader == LoaderKinds.Cleanroom && !SupportsCleanroom(version))
        {
            StatusMessage = _localizer.Get("instances.loader.cleanroomOnly");
            return;
        }

        string? loaderVersion = loader == LoaderKinds.Vanilla ? null : SelectedLoaderVersion?.Value;
        if (loader != LoaderKinds.Vanilla && string.IsNullOrWhiteSpace(loaderVersion))
        {
            StatusMessage = _localizer.Get("instances.loader.versionRequired");
            return;
        }

        string? fabricApiVersion = loader == LoaderKinds.Fabric ? SelectedFabricApiVersion?.Value : null;
        if (loader == LoaderKinds.Fabric && string.IsNullOrWhiteSpace(fabricApiVersion))
        {
            StatusMessage = _localizer.Get("instances.fabricApi.none");
            return;
        }

        string? optiFineVersion = loader is LoaderKinds.Forge or LoaderKinds.Cleanroom
            ? SelectedOptiFineVersion?.Value
            : null;

        if (!retry && IsNameDuplicate)
        {
            StatusMessage = DuplicateNameMessage;
            return;
        }

        IsDeploying = true;
        ShowErrorInfo = false;
        ErrorText = string.Empty;
        DeploymentState = InstanceDeploymentState.Deploying;
        RaiseDeploymentStateChanged();
        PrepareItemsForDeployment();

        try
        {
            if (!retry || _createdInstanceId is null)
            {
                var name = InstanceName.Trim();
                if (name.Length == 0)
                {
                    name = version;
                }

                StatusMessage = _localizer.Get("downloads.deploy.creating", name);
                var created = await _instances
                    .CreateAsync(name, version, loader, loaderVersion, fabricApiVersion, optiFineVersion)
                    .ConfigureAwait(true);
                if (!created.IsSuccess)
                {
                    FailBeforeInstall(created.Error?.Message ?? _localizer.Get("downloads.deploy.createFailed"));
                    return;
                }

                _createdInstanceId = created.Value!.Id;
                await RefreshInstanceNamesAsync().ConfigureAwait(true);
            }

            await RunInstallAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            FailBeforeInstall(_localizer.Get("downloads.failedDetail", exception.Message));
        }
        finally
        {
            IsDeploying = false;
            ShowProgress = false;
            RaiseDeploymentStateChanged();
            OnPropertyChanged(nameof(CanStartDownload));
        }
    }

    private void FailBeforeInstall(string message)
    {
        foreach (var item in DownloadItems)
        {
            if (item.IsIncluded)
            {
                item.Status = DeploymentItemStatus.Idle;
            }
        }

        DeploymentState = InstanceDeploymentState.Failed;
        StatusMessage = message;
        ErrorText = message;
        ShowErrorInfo = true;
        ProgressPercentText = string.Empty;
        ProgressText = message;
        RaiseDeploymentStateChanged();
    }

    private async Task RunInstallAsync()
    {
        if (_createdInstanceId is null)
        {
            return;
        }

        ShowProgress = true;
        ProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressPercentText = string.Empty;
        ProgressText = _localizer.Get("downloads.deploy.preparing");
        StatusMessage = ProgressText;

        var progress = new Progress<InstallProgress>(update =>
        {
            ProgressIndeterminate = update.IsIndeterminate && update.Stage != InstallStage.Completed;
            var percent = ProgressPercent(update);
            ProgressValue = percent;
            ProgressPercentText = update.TotalBytes > 0 || update.TotalFiles > 0
                ? $"{percent:F0}%"
                : string.Empty;
            ProgressText = update.TotalFiles > 0
                ? $"{update.Message} ({update.CompletedFiles}/{update.TotalFiles})"
                : update.Message;
            ApplyStage(update.Stage);
        });

        var result = await _install.InstallAsync(_createdInstanceId, progress).ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            MarkStageFailure();
            DeploymentState = InstanceDeploymentState.Failed;
            StatusMessage = _localizer.Get("downloads.deploy.failed", result.Error?.Message ?? string.Empty);
            ErrorText = StatusMessage;
            ShowErrorInfo = true;
            ProgressPercentText = string.Empty;
            ProgressText = StatusMessage;
            RaiseDeploymentStateChanged();
            return;
        }

        foreach (var item in DownloadItems)
        {
            item.MarkCompleted();
        }

        ProgressIndeterminate = false;
        ProgressValue = 100;
        ProgressPercentText = "100%";
        ProgressText = _localizer.Get("downloads.deploy.succeeded");
        StatusMessage = _localizer.Get("downloads.deploy.succeededInstance", ResolveInstanceName());
        DeploymentState = InstanceDeploymentState.Succeeded;
        RaiseDeploymentStateChanged();
        await NotifyInstanceCreatedAsync(_createdInstanceId).ConfigureAwait(true);
    }

    private void PrepareItemsForDeployment()
    {
        foreach (var item in DownloadItems)
        {
            if (item.IsIncluded)
            {
                item.MarkQueued();
            }
        }
    }

    /// <summary>把安装服务的真实阶段映射到下载项状态；不改造阶段顺序，也不虚构阶段。</summary>
    private void ApplyStage(InstallStage stage)
    {
        if (stage == InstallStage.Completed)
        {
            foreach (var item in DownloadItems)
            {
                item.MarkCompleted();
            }

            return;
        }

        var order = InstanceDeploymentPresentation.StageOrder(stage);
        foreach (var item in DownloadItems)
        {
            if (!item.IsIncluded)
            {
                continue;
            }

            var items = InstanceDeploymentPresentation.ItemsForStage(stage);
            if (items.Contains(item.Key, StringComparer.Ordinal))
            {
                item.MarkDownloading();
                continue;
            }

            if (order > InstanceDeploymentPresentation.LastStageOrder(item.Key))
            {
                item.MarkCompleted();
            }
        }
    }

    private void MarkStageFailure()
    {
        var failed = DownloadItems.FirstOrDefault(item =>
            item.IsIncluded && item.Status == DeploymentItemStatus.Downloading);
        failed?.MarkFailed();

        foreach (var item in DownloadItems)
        {
            if (!item.IsIncluded || item == failed)
            {
                continue;
            }

            if (item.Status == DeploymentItemStatus.Downloading)
            {
                item.Status = DeploymentItemStatus.Queued;
            }
        }
    }

    private string ResolveInstanceName()
    {
        var name = InstanceName.Trim();
        return name.Length == 0 ? SelectedGameVersion?.Value ?? string.Empty : name;
    }

    private string DescribeConfigurationProblem()
    {
        if (IsNameDuplicate)
        {
            return DuplicateNameMessage;
        }

        return SelectedGameVersion?.Value is { Length: > 0 }
            ? _localizer.Get("downloads.deploy.configIncomplete")
            : _localizer.Get("instances.version.select");
    }

    [RelayCommand]
    private void ResetDeployment()
    {
        if (DeploymentState != InstanceDeploymentState.Succeeded)
        {
            return;
        }

        // download-instance-versions.md §13.2：保留安装位置，其余选项全部清空。
        _createdInstanceId = null;
        if (IsModpackMode)
        {
            ResetModpackState();
            NotifyModpackStateChanged();
        }

        _suppressVersionReload = true;
        try
        {
            SelectedGameVersion = null;
            RebuildLoaderChoices();
            SelectedLoader = LoaderChoices[0];
        }
        finally
        {
            _suppressVersionReload = false;
        }

        InstanceName = string.Empty;
        ResetComponentChoices();
        ApplyNormalItemSelection();
        PendingSizeRefresh = RefreshDownloadSizesAsync();
        DeploymentState = InstanceDeploymentState.Configuring;
        ShowProgress = false;
        ProgressValue = 0;
        ProgressIndeterminate = false;
        ProgressText = string.Empty;
        ProgressPercentText = string.Empty;
        StatusMessage = string.Empty;
        ErrorText = string.Empty;
        ShowErrorInfo = false;
        ComponentStatus = string.Empty;
        RaiseDeploymentStateChanged();
    }

    [RelayCommand]
    private void OpenErrorInfo()
    {
        if (string.IsNullOrWhiteSpace(ErrorText))
        {
            return;
        }

        _dialogs.ShowError(_localizer.Get("downloads.deploy.errorTitle"), ErrorText);
    }

    partial void OnSelectedVersionTypeChanged(GameVersionTypeChoice? value)
    {
        if (!_initialized)
        {
            return;
        }

        ApplyVersionFilter(keepSelection: false);
    }

    partial void OnSelectedGameVersionChanged(VersionChoiceViewModel? value)
    {
        UpdateGameItem();
        if (!_initialized || _suppressVersionReload)
        {
            return;
        }

        _suppressVersionReload = true;
        try
        {
            RebuildLoaderChoices();
        }
        finally
        {
            _suppressVersionReload = false;
        }

        PendingComponentRefresh = ReloadComponentsAsync();
        PendingSizeRefresh = RefreshDownloadSizesAsync();
    }

    partial void OnSelectedLoaderChanged(LoaderKindOption? value)
    {
        OnPropertyChanged(nameof(ShowFabricApi));
        OnPropertyChanged(nameof(ShowOptiFine));
        OnPropertyChanged(nameof(ShowFabricApiRow));
        OnPropertyChanged(nameof(ShowOptiFineRow));
        if (_initialized && !_suppressVersionReload)
        {
            PendingComponentRefresh = ReloadComponentsAsync();
            PendingSizeRefresh = RefreshLoaderSizeAsync();
        }
    }

    partial void OnSelectedLoaderVersionChanged(VersionChoiceViewModel? value)
    {
        if (SelectedLoader is { } loader)
        {
            loader.VersionText = value?.Value is { Length: > 0 } version ? version : string.Empty;
        }

        UpdateLoaderItem();
        PendingSizeRefresh = RefreshLoaderSizeAsync();
    }

    partial void OnSelectedFabricApiVersionChanged(VersionChoiceViewModel? value) => UpdateFabricApiItem();

    partial void OnSelectedOptiFineVersionChanged(VersionChoiceViewModel? value) => UpdateOptiFineItem();

    partial void OnInstanceNameChanged(string value) => ValidateName();

    private void ValidateName()
    {
        var name = InstanceName.Trim();
        IsNameDuplicate = name.Length > 0
            && _existingNames.Any(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(CanStartDownload));
    }

    partial void OnIsNameDuplicateChanged(bool value) => OnPropertyChanged(nameof(CanStartDownload));

    partial void OnIsDeployingChanged(bool value) => RaiseDeploymentStateChanged();

    partial void OnIsModpackPreparingChanged(bool value) => RaiseDeploymentStateChanged();

    partial void OnDeploymentStateChanged(InstanceDeploymentState value) => RaiseDeploymentStateChanged();

    partial void OnIsLoadingVersionsChanged(bool value) => OnPropertyChanged(nameof(CanStartDownload));

    partial void OnIsLoadingComponentsChanged(bool value) => OnPropertyChanged(nameof(CanStartDownload));

    private void RaiseDeploymentStateChanged()
    {
        OnPropertyChanged(nameof(DeploymentStateText));
        OnPropertyChanged(nameof(ShowResetButton));
        OnPropertyChanged(nameof(ShowStartButton));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(IsConfigEnabled));
        OnPropertyChanged(nameof(CanStartDownload));
        OnPropertyChanged(nameof(ShowModpackExit));
        OnPropertyChanged(nameof(IsModpackReady));
        OnPropertyChanged(nameof(CanPreviewModpackFiles));
        OnPropertyChanged(nameof(ShowNormalConfiguration));
        OnPropertyChanged(nameof(ShowModpackConfiguration));
        OnPropertyChanged(nameof(ShowFabricApiRow));
        OnPropertyChanged(nameof(ShowOptiFineRow));
        OnPropertyChanged(nameof(ModpackModCountLabel));
    }

    private string FormatVersionWithDate(string version, DateTimeOffset? releasedAt)
    {
        return releasedAt is { } released
            ? _localizer.Get(
                "instances.versionWithDate",
                version,
                released.ToLocalTime().ToString("yyyy-MM-dd"))
            : version;
    }
}

/// <summary>加载器选项；<see cref="VersionText"/> 随所选加载器版本更新，用于在选择项上显示版本号。</summary>
public sealed partial class LoaderKindOption : ObservableObject
{
    public LoaderKindOption(string id, string title)
    {
        Id = id;
        Title = title;
    }

    public string Id { get; }

    public string Title { get; }

    [ObservableProperty]
    private string _versionText = string.Empty;

    public bool HasVersion => !string.IsNullOrWhiteSpace(VersionText);

    /// <summary>UIA/无障碍名称只使用本地化标题与版本号，不暴露记录类型的 ToString()。</summary>
    public override string ToString() => HasVersion ? $"{Title} {VersionText}" : Title;

    partial void OnVersionTextChanged(string value) => OnPropertyChanged(nameof(HasVersion));
}

/// <summary>安装位置展开区的一行：已登记工作区根目录。外部来源只读，不承载新建实例。</summary>
public sealed record WorkspaceLocationRow(
    string Name,
    string Path,
    bool IsPrimary,
    bool IsExternal,
    string PrimaryHint,
    string SourceHint);

/// <summary>
/// 整合包模式的来源（`download-instance-versions.md` §5.1）：在线下载与本地导入共用本页面与部署流程。
/// 在线来源只保存来源与版本 ID，归档由领域按版本重新解析；本地来源保存用户选定的归档路径。
/// </summary>
public sealed record ModpackDeploymentSource(
    ContentHit? Hit,
    ContentVersion? Version,
    string? LocalArchivePath)
{
    public bool IsOnline => Hit is not null && Version is not null;

    public static ModpackDeploymentSource FromOnline(ContentHit hit, ContentVersion version) =>
        new(hit, version, LocalArchivePath: null);

    public static ModpackDeploymentSource FromLocalArchive(string archivePath) =>
        new(Hit: null, Version: null, archivePath);
}

/// <summary>整合包模式自己的准备状态；普通新建模式不使用它。</summary>
public enum ModpackModeState
{
    None,
    Preparing,
    Ready,
    Failed,
}





