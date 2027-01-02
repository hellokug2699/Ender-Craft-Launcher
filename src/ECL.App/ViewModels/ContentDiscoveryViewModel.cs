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
using Ecl.Minecraft.Content;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Mods;
using Ecl.Minecraft.Versions;
using Ecl.Minecraft.World;

namespace Ecl.App.ViewModels;

/// <summary>
/// 下载中心内容发现页（`download-mods.md` / `download-modpacks.md` / `download-resource-template.md`）。
/// 模组、整合包、资源包、光影包与数据包共用同一套页面对象与视图，只替换分类名称、
/// 目标语义与适用性字段。
/// <para>
/// 边界：
/// - 搜索只接受英文；中文输入立即标红且不提交。
/// - 目标实例、版本与加载器筛选来自真实数据；已有实例模式下版本与加载器锁定。
/// - 版本行由来源 API 重新解析后安装；页内只有条级进度，全局任务状态归 Output/Task。
/// - 整合包版本只负责发现：选定后进入实例版本页的整合包模式（B4b），不在本页建立第二套安装表单；
/// - 数据包必须先选择实例与具体世界，安装到该世界的 <c>datapacks</c>；世界清单与目标校验由
///   <see cref="IDatapackService"/> 提供，页面不拼接世界路径。
/// </para>
/// </summary>
public sealed partial class ContentDiscoveryViewModel : ObservableObject
{
    private readonly IContentSearchService _search;
    private readonly IContentVersionCatalog _catalog;
    private readonly IContentInstallService _install;
    private readonly IInstanceService _instances;
    private readonly IVersionCatalog _versionCatalog;
    private readonly IDialogEngine _dialogEngine;
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _localizer;
    private readonly ISettingsService _settings;
    private readonly IShaderSupportService _shaderSupport;
    private readonly IDatapackService _datapacks;
    private readonly IDownloadTaskManager? _globalTasks;
    private readonly SemaphoreSlim _downloadGate;
    private readonly Dictionary<string, ContentVersionRowViewModel> _versionRows = new(StringComparer.Ordinal);
    private readonly List<Task> _downloadTasks = [];
    private Task? _initializeTask;
    private bool _suppressFilterReset;
    private bool _hasSearched;
    private int _worldLoadGeneration;
    private ContentSearchContext? _context;
    private IReadOnlyList<MinecraftGameVersion> _allVersions = [];

    public ContentDiscoveryViewModel(
        ContentKind kind,
        IContentSearchService search,
        IContentVersionCatalog catalog,
        IContentInstallService install,
        IInstanceService instances,
        IVersionCatalog versionCatalog,
        ISettingsService settings,
        IDialogEngine dialogEngine,
        IDialogService dialogs,
        ILocalizer localizer,
        IShaderSupportService shaderSupport,
        IDatapackService datapacks,
        IDownloadTaskManager? downloadTasks = null)
    {
        Kind = kind;
        _search = search;
        _catalog = catalog;
        _install = install;
        _instances = instances;
        _versionCatalog = versionCatalog;
        _dialogEngine = dialogEngine;
        _dialogs = dialogs;
        _localizer = localizer;
        _settings = settings;
        _shaderSupport = shaderSupport;
        _datapacks = datapacks;
        _globalTasks = downloadTasks;

        var concurrency = Math.Clamp(settings.Get<int>("network.maxConcurrentDownloads"), 1, 64);
        _downloadGate = new SemaphoreSlim(concurrency, concurrency);

        Sources.Add(new ContentSourceChoice(ContentSourceFilter.All, localizer.Get("downloads.discovery.source.all")));
        Sources.Add(new ContentSourceChoice(ContentSourceFilter.CurseForge, localizer.Get("downloads.discovery.source.curseforge")));
        Sources.Add(new ContentSourceChoice(ContentSourceFilter.Modrinth, localizer.Get("downloads.discovery.source.modrinth")));
        _selectedSource = Sources[0];

        LoaderChoices.Add(new LoaderFilterChoice(null, localizer.Get("downloads.discovery.target.any")));
        LoaderChoices.Add(new LoaderFilterChoice("forge", localizer.Get("downloads.discovery.loader.forge")));
        LoaderChoices.Add(new LoaderFilterChoice("fabric", localizer.Get("downloads.discovery.loader.fabric")));
        LoaderChoices.Add(new LoaderFilterChoice("neoforge", localizer.Get("downloads.discovery.loader.neoforge")));
        _selectedLoader = LoaderChoices[0];

        // 内容下载只需要正式版/快照版；愚人节版本（craftmine 等）不对应可安装的内容生态，
        // 因此不进入本页的版本选择表（与实例下载页的类型区分保持同一语义）。
        VersionTypes.Add(new GameVersionTypeChoice(
            MinecraftVersionKind.Release,
            localizer.Get("instances.versionType.release")));
        VersionTypes.Add(new GameVersionTypeChoice(
            MinecraftVersionKind.Snapshot,
            localizer.Get("instances.versionType.snapshot")));
        _selectedVersionType = VersionTypes[0];
    }

    public ContentKind Kind { get; }

    public string Key => Kind switch
    {
        ContentKind.Mod => "mod",
        ContentKind.ModPack => "modpack",
        ContentKind.ResourcePack => "resourcepack",
        ContentKind.ShaderPack => "shaderpack",
        ContentKind.DataPack => "datapack",
        _ => "mod",
    };

    public string Title => _localizer.Get($"downloads.discovery.title.{Key}");

    public string Subtitle => _localizer.Get($"downloads.discovery.subtitle.{Key}");

    public string KindLabel => _localizer.Get(ContentKinds.DisplayKey(Kind));

    public string SearchPlaceholder => _localizer.Get("downloads.searchPlaceholder");

    public string SearchText => _localizer.Get("downloads.search");

    public string EnglishOnlyHint => _localizer.Get("downloads.discovery.englishOnly");

    public string SourceLabel => _localizer.Get("downloads.discovery.source.label");

    public string TargetInstanceLabel => _localizer.Get("downloads.discovery.target.instance");

    public string GameVersionLabel => _localizer.Get("instances.version");

    public string VersionTypeLabel => _localizer.Get("downloads.deploy.type");

    public string LoaderLabel => _localizer.Get("instances.loader.title");

    public string ExistingInstanceModeText => _localizer.Get("downloads.discovery.target.existingMode");

    public string PickFolderTitle => _localizer.Get("downloads.discovery.pickFolderTitle");

    /// <summary>模组页提供“为已有实例下载模组”复选框；资源包/光影包/数据包固定要求已登记实例。</summary>
    public bool ShowsTargetModeCheckBox => Kind == ContentKind.Mod;

    /// <summary>整合包只能创建新实例，不提供已有实例目标模式（`download-modpacks.md` §5）。</summary>
    public bool ShowsCustomFilters =>
        Kind == ContentKind.ModPack || (Kind == ContentKind.Mod && !UseExistingInstance);

    public bool ShowsInstanceSelector =>
        Kind is ContentKind.ResourcePack or ContentKind.ShaderPack or ContentKind.DataPack ||
        (Kind == ContentKind.Mod && UseExistingInstance);

    public bool IsTargetLocked =>
        Kind is ContentKind.ResourcePack or ContentKind.ShaderPack or ContentKind.DataPack ||
        (Kind == ContentKind.Mod && UseExistingInstance);

    /// <summary>数据包必须选择具体世界（`download-resource-template.md` §5.3）。</summary>
    public bool ShowsWorldSelector => Kind == ContentKind.DataPack;

    public bool ShowsShaderSupport => Kind == ContentKind.ShaderPack;

    /// <summary>
    /// 资源包/光影包/数据包与整合包都有真实入口：数据包通过世界目标安装（本页），
    /// 整合包进入实例版本页的整合包模式（`download-modpacks.md` §8）。
    /// </summary>
    public bool CanRequestDownloads => true;

    /// <summary>
    /// 整合包版本动作的导航出口，由 <see cref="DownloadViewModel"/> 接到实例版本页的整合包模式。
    /// 为空时明确报告入口不可用，不伪造部署或直接写入实例。
    /// </summary>
    public Func<ContentHit, ContentVersion, Task>? OpenModpackDeployment { get; set; }

    public ObservableCollection<ContentSourceChoice> Sources { get; } = [];

    public ObservableCollection<LoaderFilterChoice> LoaderChoices { get; } = [];

    public ObservableCollection<VersionChoiceViewModel> GameVersions { get; } = [];

    /// <summary>内容页的 Minecraft 版本类型：只含正式版与快照版，愚人节版本被排除。</summary>
    public ObservableCollection<GameVersionTypeChoice> VersionTypes { get; } = [];

    public ObservableCollection<ContentInstanceChoice> TargetInstances { get; } = [];

    /// <summary>数据包页的目标世界；只来自该实例的 <see cref="IDatapackService"/> 世界发现结果。</summary>
    public ObservableCollection<DatapackWorldChoice> Worlds { get; } = [];

    public ObservableCollection<ContentResultRowViewModel> Results { get; } = [];

    [ObservableProperty]
    private ContentSourceChoice? _selectedSource;

    [ObservableProperty]
    private LoaderFilterChoice? _selectedLoader;

    [ObservableProperty]
    private VersionChoiceViewModel? _selectedGameVersion;

    [ObservableProperty]
    private GameVersionTypeChoice? _selectedVersionType;

    [ObservableProperty]
    private ContentInstanceChoice? _selectedInstance;

    [ObservableProperty]
    private DatapackWorldChoice? _selectedWorld;

    [ObservableProperty]
    private bool _isLoadingWorlds;

    /// <summary>世界扫描警告（例如某些世界的 level.dat 无法读取而被排除）；只显示真实原因。</summary>
    [ObservableProperty]
    private string _worldWarnings = string.Empty;

    [ObservableProperty]
    private bool _useExistingInstance;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _resultSummary = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _searchWarnings = string.Empty;

    [ObservableProperty]
    private string _shaderSupportNote = string.Empty;

    [ObservableProperty]
    private bool _isInitialized;

    public bool IsSearchInputInvalid => ContentDiscoveryPresentation.HasNonAsciiInput(Query);

    public bool CanSearch => !IsSearching;

    public bool HasResults => Results.Count > 0;

    public bool HasSearched => _hasSearched;

    public bool IsEmptyResult => _hasSearched && Results.Count == 0;

    public bool HasInstances => TargetInstances.Count > 0;

    public bool ShowNoInstances => IsTargetLocked && !HasInstances;

    public bool HasTargetInstance => SelectedInstance?.Id is not null;

    /// <summary>数据包页：是否已选择可验证的世界目标。</summary>
    public bool HasWorldTarget => SelectedWorld is not null;

    public bool HasWorlds => Worlds.Count > 0;

    public bool ShowNoWorlds =>
        ShowsWorldSelector && HasTargetInstance && !IsLoadingWorlds && !HasWorlds;

    public string WorldLabel => _localizer.Get("downloads.discovery.target.world");

    public string WorldHint => !IsTargetLocked
        ? string.Empty
        : !HasTargetInstance
            ? _localizer.Get("downloads.discovery.target.none")
            : HasWorldTarget
                ? _localizer.Get("downloads.discovery.target.worldLocked")
                : _localizer.Get("downloads.discovery.target.worldNone");

    public string NoWorldsText => _localizer.Get("downloads.discovery.target.noWorlds");

    public string InstanceHint => IsTargetLocked
        ? HasTargetInstance
            ? _localizer.Get(Kind is ContentKind.ResourcePack or ContentKind.ShaderPack or ContentKind.DataPack
                ? "downloads.discovery.target.lockedContent"
                : "downloads.discovery.target.locked")
            : _localizer.Get("downloads.discovery.target.none")
        : Kind == ContentKind.ModPack
            ? _localizer.Get("downloads.discovery.target.modpack")
            : _localizer.Get("downloads.discovery.target.custom");

    public string EmptyResultText => _localizer.Get("downloads.discovery.empty");

    public string ListHint => _localizer.Get("downloads.discovery.listHint");

    public string NoInstancesText => _localizer.Get("downloads.discovery.noInstances");

    /// <summary>等待初始化（实例列表 + 版本清单）完成；重复调用复用同一任务。</summary>
    public Task EnsureLoadedAsync() => _initializeTask ??= InitializeAsync();

    /// <summary>进入页面（首次激活）时刷新实例并保留已配置的筛选。</summary>
    public async Task ActivateAsync()
    {
        await EnsureLoadedAsync().ConfigureAwait(true);
        await RefreshInstancesAsync().ConfigureAwait(true);
        await RefreshWorldsAsync().ConfigureAwait(true);
        await RefreshShaderSupportAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// 按结构化上下文进入页面（`download-mods.md` §4、`download-resource-template.md` §5）：
    /// 已有实例模式使用稳定 InstanceId，版本与加载器来自上下文（调用方读取的实例事实）并锁定；
    /// 目标实例已失效时明确要求重新选择，不静默退化为自定义筛选或任意目录。
    /// 无实例模式只应用筛选与搜索词，不改变任何实例。
    /// </summary>
    public async Task ActivateAsync(ContentSearchContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        await EnsureLoadedAsync().ConfigureAwait(true);
        await RefreshInstancesAsync().ConfigureAwait(true);

        if (!context.ExistingInstance || context.InstanceId is null)
        {
            _context = context;
            _suppressFilterReset = true;
            try
            {
                UseExistingInstance = false;
                if (context.GameVersion is { Length: > 0 } gameVersion)
                {
                    SelectedGameVersion = GameVersions.FirstOrDefault(item =>
                                            string.Equals(item.Value, gameVersion, StringComparison.OrdinalIgnoreCase))
                                        ?? SelectedGameVersion;
                }

                if (context.Loader is { Length: > 0 } loader)
                {
                    SelectedLoader = LoaderChoices.FirstOrDefault(item =>
                                         string.Equals(item.Id, loader, StringComparison.OrdinalIgnoreCase))
                                     ?? SelectedLoader;
                }
            }
            finally
            {
                _suppressFilterReset = false;
            }

            Query = context.Query ?? string.Empty;
            await RefreshShaderSupportAsync().ConfigureAwait(true);
            await SearchAsync().ConfigureAwait(true);
            return;
        }

        var target = TargetInstances.FirstOrDefault(item =>
            string.Equals(item.Id, context.InstanceId, StringComparison.Ordinal));
        if (target is null)
        {
            _context = null;
            _suppressFilterReset = true;
            try
            {
                SelectedInstance = TargetInstances.FirstOrDefault();
            }
            finally
            {
                _suppressFilterReset = false;
            }

            ClearResults();
            StatusMessage = _localizer.Get("downloads.instanceMissing");
            return;
        }

        _context = context;
        _suppressFilterReset = true;
        try
        {
            UseExistingInstance = Kind == ContentKind.Mod;
            SelectedInstance = target;
        }
        finally
        {
            _suppressFilterReset = false;
        }

        Query = context.Query ?? string.Empty;
        await RefreshWorldsAsync().ConfigureAwait(true);
        await RefreshShaderSupportAsync().ConfigureAwait(true);
        await SearchAsync().ConfigureAwait(true);
    }

    private async Task InitializeAsync()
    {
        await RefreshInstancesAsync().ConfigureAwait(true);
        await RefreshShaderSupportAsync().ConfigureAwait(true);
        await LoadVersionChoicesAsync().ConfigureAwait(true);
        IsInitialized = true;
        OnPropertyChanged(nameof(IsSearchInputInvalid));
    }

    private async Task LoadVersionChoicesAsync()
    {
        var result = await _versionCatalog.GetVersionsAsync().ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            StatusMessage = _localizer.Get(
                "downloads.discovery.versionsLoadFailed",
                UserFacingErrorText.Format(_localizer, result.Error));
            return;
        }

        // 内容下载排除愚人节版本：这些版本没有常规的模组/资源包生态，
        // 不应出现在玩家的版本选择表中（实例下载页仍保留其独立分类）。
        _allVersions = result.Value!
            .Where(item => item.Kind is MinecraftVersionKind.Release or MinecraftVersionKind.Snapshot)
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderByDescending(item => item.ReleasedAt ?? DateTimeOffset.MinValue)
            .ToArray();

        ApplyVersionTypeFilter(keepSelection: false);
    }

    /// <summary>
    /// 按当前类型（正式版/快照版）重建版本选择表。默认选中最新的正式版；
    /// 切换类型保留同类型中此前选中的版本（如果存在）。
    /// </summary>
    private void ApplyVersionTypeFilter(bool keepSelection)
    {
        var kind = SelectedVersionType?.Kind ?? MinecraftVersionKind.Release;
        var previous = keepSelection ? SelectedGameVersion?.Value : null;

        _suppressFilterReset = true;
        try
        {
            GameVersions.Clear();
            foreach (var version in _allVersions.Where(version => version.Kind == kind))
            {
                GameVersions.Add(new VersionChoiceViewModel(version.Id, version.Id));
            }

            SelectedGameVersion = previous is null
                ? GameVersions.FirstOrDefault()
                : GameVersions.FirstOrDefault(choice =>
                      string.Equals(choice.Value, previous, StringComparison.Ordinal))
                  ?? GameVersions.FirstOrDefault();
        }
        finally
        {
            _suppressFilterReset = false;
        }
    }

    private async Task RefreshInstancesAsync()
    {
        var selectedId = SelectedInstance?.Id;
        var instances = await _instances.GetInstancesAsync().ConfigureAwait(true);

        _suppressFilterReset = true;
        try
        {
            TargetInstances.Clear();
            foreach (var instance in instances)
            {
                TargetInstances.Add(new ContentInstanceChoice(
                    instance.Id,
                    instance.Name,
                    instance.GameVersion,
                    instance.Loader));
            }

            SelectedInstance = TargetInstances.FirstOrDefault(item => item.Id == selectedId)
                               ?? (IsTargetLocked ? TargetInstances.FirstOrDefault() : null);
        }
        finally
        {
            _suppressFilterReset = false;
        }

        OnPropertyChanged(nameof(HasInstances));
        OnPropertyChanged(nameof(ShowNoInstances));
        OnPropertyChanged(nameof(HasTargetInstance));
        OnPropertyChanged(nameof(InstanceHint));
    }

    /// <summary>
    /// 读取目标实例的世界清单（`download-resource-template.md` §5.3）：只列出
    /// <see cref="IDatapackService"/> 发现的可访问世界；切换实例后旧世界选择不再有效。
    /// </summary>
    private async Task RefreshWorldsAsync()
    {
        if (!ShowsWorldSelector)
        {
            return;
        }

        // 并发刷新（实例切换 + 页面激活）只允许最后一次结果回写。
        var generation = ++_worldLoadGeneration;
        var requestedFolder = SelectedWorld?.FolderName ?? _context?.WorldFolder;
        Worlds.Clear();
        SelectedWorld = null;
        WorldWarnings = string.Empty;
        NotifyWorldState();

        if (SelectedInstance?.Id is not { } instanceId)
        {
            return;
        }

        IsLoadingWorlds = true;
        try
        {
            var result = await _datapacks.ListWorldsAsync(instanceId).ConfigureAwait(true);
            if (generation != _worldLoadGeneration)
            {
                return;
            }

            if (!result.IsSuccess)
            {
                StatusMessage = _localizer.Get(
                    "downloads.discovery.target.worldsFailed",
                    result.Error?.Message ?? string.Empty);
                return;
            }

            var scan = result.Value!;
            WorldWarnings = string.Join(Environment.NewLine, scan.Warnings);
            foreach (var world in scan.Worlds)
            {
                Worlds.Add(new DatapackWorldChoice(
                    world.Name,
                    world.FolderName,
                    _localizer.Get("downloads.discovery.target.worldDetail", world.FolderName),
                    new DatapackTarget(instanceId, world.FolderName)));
            }

            if (requestedFolder is { Length: > 0 })
            {
                SelectedWorld = Worlds.FirstOrDefault(item =>
                    string.Equals(item.FolderName, requestedFolder, StringComparison.OrdinalIgnoreCase));
            }

            if (!scan.IsAccessible)
            {
                StatusMessage = _localizer.Get(
                    "downloads.discovery.target.worldsFailed",
                    scan.Warnings.FirstOrDefault() ?? string.Empty);
            }
        }
        catch (Exception exception)
        {
            if (generation == _worldLoadGeneration)
            {
                StatusMessage = _localizer.Get("downloads.discovery.target.worldsFailed", exception.Message);
            }
        }
        finally
        {
            if (generation == _worldLoadGeneration)
            {
                IsLoadingWorlds = false;
                NotifyWorldState();
            }
        }
    }

    private void NotifyWorldState()
    {
        OnPropertyChanged(nameof(HasWorlds));
        OnPropertyChanged(nameof(HasWorldTarget));
        OnPropertyChanged(nameof(ShowNoWorlds));
        OnPropertyChanged(nameof(WorldHint));
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (IsSearching)
        {
            return;
        }

        if (IsSearchInputInvalid)
        {
            StatusMessage = EnglishOnlyHint;
            return;
        }

        if (IsTargetLocked && !HasTargetInstance)
        {
            ClearResults();
            StatusMessage = _localizer.Get("downloads.discovery.target.none");
            return;
        }

        if (ShowsWorldSelector && !HasWorldTarget)
        {
            ClearResults();
            StatusMessage = _localizer.Get("downloads.discovery.target.worldNone");
            return;
        }

        var gameVersion = FilterGameVersion;
        var loader = FilterLoader;
        IsSearching = true;
        StatusMessage = _localizer.Get("downloads.searching");
        SearchWarnings = string.Empty;
        try
        {
            var result = await _search
                .SearchAsync(new ContentSearchQuery
                {
                    Query = string.IsNullOrWhiteSpace(Query) ? null : Query.Trim(),
                    Kind = Kind,
                    Source = SelectedSource?.Filter ?? ContentSourceFilter.All,
                    GameVersion = string.IsNullOrWhiteSpace(gameVersion) ? null : gameVersion,
                    Loader = ContentKinds.UsesLoader(Kind) ? loader : null,
                    PageSize = 40,
                })
                .ConfigureAwait(true);

            if (!result.IsSuccess)
            {
                ClearResults();
                _hasSearched = false;
                StatusMessage = _localizer.Get(
                    "downloads.searchFailed",
                    UserFacingErrorText.Format(_localizer, result.Error));
                return;
            }

            Results.Clear();
            foreach (var hit in result.Value!.Hits)
            {
                Results.Add(new ContentResultRowViewModel(hit, Kind, _localizer));
            }

            _hasSearched = true;
            OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(HasSearched));
            OnPropertyChanged(nameof(IsEmptyResult));

            ResultSummary = string.IsNullOrWhiteSpace(Query)
                ? _localizer.Get("downloads.popular")
                : _localizer.Get("downloads.resultFor", Query.Trim());
            StatusMessage = result.Value.Hits.Count == 0
                ? EmptyResultText
                : _localizer.Get(
                    "downloads.searchDone",
                    result.Value.Hits.Count,
                    result.Value.SourceTotals.GetValueOrDefault(ContentSource.CurseForge),
                    result.Value.SourceTotals.GetValueOrDefault(ContentSource.Modrinth));
            SearchWarnings = result.Value.SourceErrors.Count > 0
                ? string.Join(
                    " ",
                    result.Value.SourceErrors.Select(error => UserFacingErrorText.Format(_localizer, error)))
                : string.Join(" ", result.Value.Warnings);
        }
        catch (Exception exception)
        {
            ClearResults();
            _hasSearched = false;
            StatusMessage = _localizer.Get("downloads.searchFailed", exception.Message);
        }
        finally
        {
            IsSearching = false;
        }
    }

    [RelayCommand]
    private async Task OpenDetailAsync(ContentResultRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (!_dialogEngine.IsAvailable)
        {
            StatusMessage = _localizer.Get("downloads.discovery.dialogUnavailable");
            return;
        }

        var gameVersion = FilterGameVersion;
        var loader = FilterLoader;
        var hasFilter = !string.IsNullOrWhiteSpace(gameVersion);
        Func<ContentVersion, bool>? matcher = null;
        if (hasFilter)
        {
            matcher = string.IsNullOrWhiteSpace(loader)
                ? version => version.MatchesGameVersion(gameVersion)
                : version => version.MatchesGameVersion(gameVersion) && version.MatchesLoader(loader);
        }

        var dialog = new ContentDetailDialogViewModel(
            row.Hit,
            Kind,
            KindLabel,
            hasFilter ? ContentDiscoveryPresentation.FormatFilterTitle(gameVersion!, loader, _localizer) : string.Empty,
            hasFilter,
            matcher,
            _localizer,
            async cancellationToken => await _catalog.GetVersionsAsync(row.Hit, cancellationToken)
                .ConfigureAwait(true),
            version => GetOrCreateVersionRow(row.Hit, version),
            StartDownloadFlowAsync,
            url => _dialogs.OpenUrl(url));

        await _dialogEngine.ShowAsync(
                new DialogRequest
                {
                    Title = _localizer.Get("downloads.discovery.detailTitle"),
                    Content = dialog,
                    MinWidth = 640,
                    MaxWidth = 880,
                    MaxHeight = 700,
                    InitialFocus = DialogInitialFocus.FirstFocusable,
                })
            .ConfigureAwait(true);
    }

    /// <summary>
    /// 已有实例模式下的版本筛选值：上下文（调用方读取的实例事实）优先，
    /// 其次是本次页面刷新后的实例记录；两者都不猜测。
    /// </summary>
    private string? FilterGameVersion => IsTargetLocked
        ? FirstNonEmpty(_context?.GameVersion, SelectedInstance?.GameVersion)
        : SelectedGameVersion?.Value;

    private string? FilterLoader
    {
        get
        {
            if (Kind is not (ContentKind.Mod or ContentKind.ModPack))
            {
                return null;
            }

            if (!IsTargetLocked)
            {
                return SelectedLoader?.Id;
            }

            var loader = FirstNonEmpty(_context?.Loader, SelectedInstance?.Loader);
            return loader?.Trim().ToLowerInvariant() switch
            {
                "fabric" => "fabric",
                "forge" or "cleanroom" => "forge",
                "neoforge" => "neoforge",
                "quilt" => "quilt",
                _ => null,
            };
        }
    }

    private static string? FirstNonEmpty(string? primary, string? fallback) =>
        !string.IsNullOrWhiteSpace(primary) ? primary : fallback;

    private ContentInstanceChoice? Target => IsTargetLocked ? SelectedInstance : null;

    private ContentVersionRowViewModel GetOrCreateVersionRow(ContentHit hit, ContentVersion version)
    {
        var key = $"{hit.Key}|{version.VersionId}";
        if (_versionRows.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var row = new ContentVersionRowViewModel(
            hit,
            version,
            CanRequestDownloads,
            Kind == ContentKind.ModPack ? _localizer.Get("downloads.discovery.modpackOpen") : null,
            _localizer);
        _versionRows[key] = row;
        return row;
    }

    /// <summary>
    /// 整合包版本 → 实例版本页整合包模式（`download-modpacks.md` §8）：本页不下载归档、
    /// 不创建实例，也不显示假的进度；清单解析与部署由统一模式负责。
    /// </summary>
    private async Task OpenModpackDeploymentAsync(ContentVersionRowViewModel row)
    {
        if (OpenModpackDeployment is null)
        {
            StatusMessage = _localizer.Get("downloads.discovery.modpackEntryUnavailable");
            return;
        }

        StatusMessage = _localizer.Get("downloads.discovery.modpackRedirect", row.VersionText);
        await OpenModpackDeployment(row.Hit, row.Version).ConfigureAwait(true);
    }

    /// <summary>
    /// 点击版本行下载按钮后的目标流程：整合包 → 实例版本页整合包模式（不在本页安装）；
    /// 已有实例 → 确认弹窗；自定义筛选 → 先选目录再确认。
    /// 「安装到其他位置」总是重新选择合法目标，不静默改变本次安装目标（§7）。
    /// </summary>
    private async Task StartDownloadFlowAsync(ContentVersionRowViewModel row)
    {
        if (row.IsActive)
        {
            return;
        }

        if (!row.CanRequestDownload)
        {
            StatusMessage = row.DownloadHint;
            return;
        }

        if (Kind == ContentKind.ModPack)
        {
            await OpenModpackDeploymentAsync(row).ConfigureAwait(true);
            return;
        }

        if (!_dialogEngine.IsAvailable)
        {
            StatusMessage = _localizer.Get("downloads.discovery.dialogUnavailable");
            return;
        }

        if (Target is { Id: { } instanceId } instance)
        {
            if (ShowsWorldSelector)
            {
                if (!HasWorldTarget)
                {
                    StatusMessage = _localizer.Get("downloads.discovery.target.worldNone");
                    return;
                }

                var world = SelectedWorld!;
                var worldConfirm = await ShowConfirmAsync(
                        _localizer.Get("downloads.discovery.confirmWorld", instance.Name, world.Name))
                    .ConfigureAwait(true);
                if (worldConfirm.IsPrimary)
                {
                    StartWorldInstall(row, instanceId, instance.Name, world.Target, world.Name);
                }
                else if (worldConfirm.Outcome == DialogOutcome.Secondary)
                {
                    await ChooseOtherTargetAsync(row).ConfigureAwait(true);
                }

                return;
            }

            var confirm = await ShowConfirmAsync(
                    _localizer.Get("downloads.discovery.confirmInstance", instance.Name))
                .ConfigureAwait(true);
            if (confirm.IsPrimary)
            {
                StartInstall(row, instanceId, instance.Name);
            }
            else if (confirm.Outcome == DialogOutcome.Secondary)
            {
                await ChooseOtherTargetAsync(row).ConfigureAwait(true);
            }

            return;
        }

        if (IsTargetLocked)
        {
            StatusMessage = _localizer.Get("downloads.discovery.target.none");
            return;
        }

        await PickDirectoryAndStartAsync(row).ConfigureAwait(true);
    }

    private async Task PickDirectoryAndStartAsync(ContentVersionRowViewModel row)
    {
        var directory = _dialogs.PickFolder(PickFolderTitle);
        while (!string.IsNullOrWhiteSpace(directory))
        {
            var confirm = await ShowConfirmAsync(
                    _localizer.Get("downloads.discovery.confirmLocation", directory))
                .ConfigureAwait(true);
            if (confirm.IsPrimary)
            {
                StartDirectoryDownload(row, directory);
                return;
            }

            if (confirm.Outcome != DialogOutcome.Secondary)
            {
                return;
            }

            directory = _dialogs.PickFolder(PickFolderTitle);
        }
    }

    private async Task ChooseOtherTargetAsync(ContentVersionRowViewModel row)
    {
        if (ShowsWorldSelector)
        {
            await ChooseOtherWorldAsync(row).ConfigureAwait(true);
            return;
        }

        var dialog = new ContentTargetDialogViewModel(
            TargetInstances
                .Where(item => item.Id is not null)
                .Select(item => new ContentTargetInstanceRow(
                    item.Id!,
                    item.Name,
                    ContentDiscoveryPresentation.FormatInstanceMeta(item.GameVersion, item.Loader, _localizer)))
                .ToArray(),
            Kind == ContentKind.Mod,
            _dialogs,
            _localizer,
            PickFolderTitle);

        var result = await _dialogEngine.ShowAsync(
                new DialogRequest
                {
                    Title = _localizer.Get("downloads.discovery.otherTitle"),
                    Content = dialog,
                    MinWidth = 440,
                    MaxWidth = 600,
                    MaxHeight = 540,
                })
            .ConfigureAwait(true);

        if (result.Outcome != DialogOutcome.Primary || result.Value is not ContentTargetChoice choice)
        {
            return;
        }

        if (choice.InstanceId is { } instanceId)
        {
            StartInstall(row, instanceId, choice.InstanceName ?? instanceId);
        }
        else if (choice.Directory is { Length: > 0 } directory)
        {
            StartDirectoryDownload(row, directory);
        }
    }

    /// <summary>
    /// 数据包「安装到其他位置」：先重新确认实例，再从该实例的世界清单重新选择具体世界；
    /// 不退化为任意目录选择（`download-resource-template.md` §8.3）。
    /// </summary>
    private async Task ChooseOtherWorldAsync(ContentVersionRowViewModel row)
    {
        var dialog = new DatapackTargetDialogViewModel(
            TargetInstances
                .Where(item => item.Id is not null)
                .Select(item => new ContentTargetInstanceRow(
                    item.Id!,
                    item.Name,
                    ContentDiscoveryPresentation.FormatInstanceMeta(item.GameVersion, item.Loader, _localizer)))
                .ToArray(),
            _datapacks,
            _localizer);

        var result = await _dialogEngine.ShowAsync(
                new DialogRequest
                {
                    Title = _localizer.Get("downloads.discovery.otherTitle"),
                    Content = dialog,
                    MinWidth = 480,
                    MaxWidth = 640,
                    MaxHeight = 560,
                })
            .ConfigureAwait(true);

        if (result.Outcome != DialogOutcome.Primary || result.Value is not DatapackTargetChoice choice)
        {
            return;
        }

        StartWorldInstall(row, choice.InstanceId, choice.InstanceName, choice.Target, choice.WorldName);
    }

    private Task<DialogResult> ShowConfirmAsync(string message) =>
        _dialogEngine.ShowAsync(new DialogRequest
        {
            Title = _localizer.Get("downloads.discovery.confirmTitle"),
            Content = new MessageDialogViewModel(
                message,
                _localizer.Get("downloads.discovery.install"),
                _localizer.Get("downloads.discovery.installOther"),
                _localizer.Get("dialog.cancel")),
            InitialFocus = DialogInitialFocus.Primary,
            MinWidth = 380,
            MaxWidth = 500,
        });

    private void StartInstall(ContentVersionRowViewModel row, string instanceId, string instanceName)
    {
        var successText = _localizer.Get("downloads.discovery.completedToInstance", instanceName);
        QueueRowAction(
            row,
            instanceName,
            (progress, ct) => _install.InstallVersionAsync(instanceId, row.Hit, row.Version, progress, ct),
            successText);
    }

    /// <summary>数据包按世界目标安装；成功文案同时写出实例名与世界名。</summary>
    private void StartWorldInstall(
        ContentVersionRowViewModel row,
        string instanceId,
        string instanceName,
        DatapackTarget target,
        string worldName)
    {
        var successText = _localizer.Get("downloads.discovery.completedToWorld", instanceName, worldName);
        QueueRowAction(
            row,
            $"{instanceName} / {worldName}",
            (progress, ct) => _install.InstallVersionToWorldAsync(instanceId, target, row.Hit, row.Version, progress, ct),
            successText);
    }

    private void StartDirectoryDownload(ContentVersionRowViewModel row, string directory)
    {
        var successText = _localizer.Get("downloads.discovery.completedToDirectory", directory);
        QueueRowAction(
            row,
            directory,
            (progress, ct) => _install.DownloadVersionAsync(row.Hit, row.Version, directory, progress, ct),
            successText);
    }

    private void QueueRowAction<T>(
        ContentVersionRowViewModel row,
        string targetSummary,
        Func<IProgress<ContentProgress>?, CancellationToken, Task<Result<T>>> action,
        string successText)
    {
        row.MarkQueued();
        StatusMessage = _localizer.Get("downloads.discovery.queued", row.Version.VersionName);
        var cts = new CancellationTokenSource();
        var globalTask = _globalTasks?.RegisterContentTask(row.Hit.Name, row.VersionText, targetSummary, cts);
        if (globalTask is not null)
        {
            globalTask.RetryAction = () => QueueRowAction(row, targetSummary, action, successText);
            globalTask.SwitchMirrorRetryAction = () =>
            {
                ToggleDownloadMirror();
                QueueRowAction(row, targetSummary, action, successText);
            };
        }

        _downloadTasks.RemoveAll(task => task.IsCompleted);
        _downloadTasks.Add(RunRowActionAsync(row, targetSummary, action, successText, globalTask, cts));
    }

    private void ToggleDownloadMirror()
    {
        var current = _settings.GetRawString("network.downloadSource")?.Trim();
        var next = string.Equals(current, "mirror-first", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(current, "mirror-only", StringComparison.OrdinalIgnoreCase)
            ? "official-first"
            : "mirror-first";
        _settings.TrySetRaw("network.downloadSource", next, null, out _);
    }

    private async Task RunRowActionAsync<T>(
        ContentVersionRowViewModel row,
        string targetSummary,
        Func<IProgress<ContentProgress>?, CancellationToken, Task<Result<T>>> action,
        string successText,
        DownloadTaskItem? globalTask,
        CancellationTokenSource cts)
    {
        var acquired = false;
        var dependencyTasks = new Dictionary<string, DownloadTaskItem>(StringComparer.OrdinalIgnoreCase);
        DownloadTaskItem? activeDependencyTask = null;
        string? activeDependencyFile = null;
        try
        {
            await _downloadGate.WaitAsync(cts.Token).ConfigureAwait(true);
            acquired = true;
            row.MarkDownloading();
            globalTask?.UpdateProgress(0, indeterminate: true, string.Empty, _localizer.Get("downloads.deploy.status.downloading"));
            var progress = new Progress<ContentProgress>(update =>
            {
                row.ApplyProgress(update);
                globalTask?.ApplyContentProgress(update);

                // 当下载进度切换到主 Mod 文件之外的必需前置依赖时，为其登记独立全局下载任务条目，
                // 让用户在全局「下载任务」状态栏直观看到每个自动拉取的前置模组与进度。
                if (_globalTasks is not null && !string.IsNullOrWhiteSpace(update.CurrentFile))
                {
                    var currentFileName = Path.GetFileName(update.CurrentFile);
                    var isDependencyFile = update.IsDependency ||
                                           (!string.IsNullOrWhiteSpace(row.Version.FileName) &&
                                            !string.Equals(currentFileName, row.Version.FileName, StringComparison.OrdinalIgnoreCase));
                    if (isDependencyFile && !string.IsNullOrWhiteSpace(currentFileName))
                    {
                        if (!string.Equals(activeDependencyFile, currentFileName, StringComparison.OrdinalIgnoreCase))
                        {
                            activeDependencyTask?.MarkSucceeded("前置依赖已下载");
                            activeDependencyFile = currentFileName;
                            if (!dependencyTasks.TryGetValue(currentFileName, out activeDependencyTask))
                            {
                                activeDependencyTask = _globalTasks.RegisterContentTask(
                                    $"前置依赖 · {currentFileName}",
                                    $"属于 {row.Hit.Name}",
                                    targetSummary,
                                    cts);
                                dependencyTasks[currentFileName] = activeDependencyTask;
                            }
                        }

                        activeDependencyTask?.ApplyContentProgress(update);
                    }
                    else if (activeDependencyTask is not null)
                    {
                        activeDependencyTask.MarkSucceeded("前置依赖已下载");
                        activeDependencyTask = null;
                        activeDependencyFile = null;
                    }
                }
            });
            var result = await action(progress, cts.Token).ConfigureAwait(true);
            if (result.IsSuccess)
            {
                var dependencyCount = 0;
                if (result.Value is ContentInstallReport report && report.Files.Count > 1)
                {
                    foreach (var file in report.Files)
                    {
                        var fileName = Path.GetFileName(file);
                        if (string.IsNullOrWhiteSpace(fileName) ||
                            string.Equals(fileName, report.PrimaryFile, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        dependencyCount++;
                        if (dependencyTasks.TryGetValue(fileName, out var depTask))
                        {
                            depTask.MarkSucceeded($"已随 {row.Hit.Name} 安装到 {targetSummary}");
                        }
                        else if (_globalTasks is not null)
                        {
                            var createdDep = _globalTasks.RegisterContentTask(
                                $"前置依赖 · {fileName}",
                                $"属于 {row.Hit.Name}",
                                targetSummary,
                                cts);
                            createdDep.MarkSucceeded($"已随 {row.Hit.Name} 安装到 {targetSummary}");
                            dependencyTasks[fileName] = createdDep;
                        }
                    }
                }

                foreach (var remainingDep in dependencyTasks.Values.Where(t => t.IsRunning))
                {
                    remainingDep.MarkSucceeded($"已随 {row.Hit.Name} 安装");
                }

                var finalSuccess = dependencyCount > 0
                    ? $"{successText}（含 {dependencyCount} 个自动安装的前置模组）"
                    : successText;
                row.MarkCompleted(finalSuccess);
                globalTask?.MarkSucceeded(finalSuccess);
                StatusMessage = finalSuccess;
                return;
            }

            var message = UserFacingErrorText.Format(_localizer, result.Error, _localizer.Get("downloads.failed"));
            row.MarkFailed(message);
            globalTask?.MarkFailed(message);
            foreach (var depTask in dependencyTasks.Values.Where(t => t.IsRunning))
            {
                depTask.MarkFailed(message);
            }

            StatusMessage = _localizer.Get("downloads.discovery.failed", message);
        }
        catch (OperationCanceledException)
        {
            var cancelled = _localizer.Get("downloads.discovery.cancelled");
            row.MarkFailed(cancelled);
            globalTask?.MarkCancelled(cancelled);
            foreach (var depTask in dependencyTasks.Values.Where(t => t.IsRunning))
            {
                depTask.MarkCancelled(cancelled);
            }
        }
        catch (Exception exception)
        {
            row.MarkFailed(exception.Message);
            globalTask?.MarkFailed(exception.Message);
            foreach (var depTask in dependencyTasks.Values.Where(t => t.IsRunning))
            {
                depTask.MarkFailed(exception.Message);
            }

            StatusMessage = _localizer.Get("downloads.discovery.failed", exception.Message);
        }
        finally
        {
            if (acquired)
            {
                _downloadGate.Release();
            }

            cts.Dispose();
        }
    }

    /// <summary>测试与页面切换可以等待条级任务结束；行状态本身仍由领域进度驱动。</summary>
    public async Task WhenDownloadsSettledAsync()
    {
        while (true)
        {
            var pending = _downloadTasks.Where(task => !task.IsCompleted).ToArray();
            if (pending.Length == 0)
            {
                return;
            }

            await Task.WhenAll(pending).ConfigureAwait(true);
        }
    }

    private void ClearResults()
    {
        Results.Clear();
        _hasSearched = false;
        ResultSummary = string.Empty;
        SearchWarnings = string.Empty;
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(HasSearched));
        OnPropertyChanged(nameof(IsEmptyResult));
    }

    private async Task RefreshShaderSupportAsync()
    {
        if (Kind != ContentKind.ShaderPack)
        {
            return;
        }

        if (SelectedInstance?.Id is not { } instanceId)
        {
            ShaderSupportNote = string.Empty;
            return;
        }

        var result = await _shaderSupport.DetectAsync(instanceId).ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            ShaderSupportNote = _localizer.Get("downloads.discovery.shaderSupportFailed");
            return;
        }

        var state = ContentDiscoveryPresentation.FormatShaderSupportState(result.Value!.State, _localizer);
        ShaderSupportNote = _localizer.Get("downloads.discovery.shaderSupport", state) +
                            " " +
                            _localizer.Get("downloads.discovery.shaderUnverified");
    }

    partial void OnQueryChanged(string value)
    {
        OnPropertyChanged(nameof(IsSearchInputInvalid));
        if (!IsSearchInputInvalid)
        {
            return;
        }

        StatusMessage = EnglishOnlyHint;
    }

    partial void OnUseExistingInstanceChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowsCustomFilters));
        OnPropertyChanged(nameof(ShowsInstanceSelector));
        OnPropertyChanged(nameof(IsTargetLocked));
        OnPropertyChanged(nameof(ShowNoInstances));
        OnPropertyChanged(nameof(InstanceHint));
        if (!_suppressFilterReset && !value)
        {
            // 用户取消已有实例模式：上下文里的版本/加载器不再代表当前目标。
            _context = null;
        }

        ClearResults();
        StatusMessage = string.Empty;

        if (!value || Kind != ContentKind.Mod)
        {
            return;
        }

        _suppressFilterReset = true;
        try
        {
            SelectedInstance = SelectedInstance ?? TargetInstances.FirstOrDefault();
        }
        finally
        {
            _suppressFilterReset = false;
        }

        OnPropertyChanged(nameof(HasTargetInstance));
        _ = RefreshShaderSupportAsync();
    }

    partial void OnSelectedInstanceChanged(ContentInstanceChoice? value)
    {
        OnPropertyChanged(nameof(HasTargetInstance));
        OnPropertyChanged(nameof(InstanceHint));
        NotifyWorldState();

        if (_suppressFilterReset)
        {
            _ = RefreshWorldsAsync();
            return;
        }

        // 手动切换目标实例后，旧上下文中的版本/加载器与世界选择不再适用。
        _context = null;
        ClearResults();
        StatusMessage = string.Empty;
        _ = RefreshWorldsAsync();
        _ = RefreshShaderSupportAsync();
    }

    partial void OnSelectedWorldChanged(DatapackWorldChoice? value)
    {
        NotifyWorldState();
        if (_suppressFilterReset)
        {
            return;
        }

        // 切换世界只影响安装目标，不改变搜索结果；旧版本行状态仍按项目保留。
        StatusMessage = string.Empty;
    }

    partial void OnIsLoadingWorldsChanged(bool value) => NotifyWorldState();

    partial void OnSelectedGameVersionChanged(VersionChoiceViewModel? value)
    {
        if (_suppressFilterReset)
        {
            return;
        }

        ClearResults();
        StatusMessage = string.Empty;
    }

    partial void OnSelectedVersionTypeChanged(GameVersionTypeChoice? value)
    {
        if (_suppressFilterReset)
        {
            return;
        }

        // 类型切换会重建版本选择表；旧结果属于旧筛选，不能继续显示。
        ApplyVersionTypeFilter(keepSelection: false);
        ClearResults();
        StatusMessage = string.Empty;
    }

    partial void OnSelectedLoaderChanged(LoaderFilterChoice? value)
    {
        if (_suppressFilterReset)
        {
            return;
        }

        ClearResults();
        StatusMessage = string.Empty;
    }

    partial void OnSelectedSourceChanged(ContentSourceChoice? value)
    {
        if (!IsInitialized)
        {
            return;
        }

        if (IsTargetLocked && !HasTargetInstance)
        {
            return;
        }

        _ = SearchAsync();
    }

    partial void OnIsSearchingChanged(bool value) => OnPropertyChanged(nameof(CanSearch));
}

/// <summary>列表一行：图标、名称、简介、版本范围、加载器/适用信息、来源与下载文件大小。</summary>
public sealed class ContentResultRowViewModel
{
    public ContentResultRowViewModel(ContentHit hit, ContentKind kind, ILocalizer localizer)
    {
        Hit = hit;
        Name = hit.Name;
        Summary = string.IsNullOrWhiteSpace(hit.Summary)
            ? localizer.Get("downloads.discovery.noSummary")
            : hit.Summary;
        VersionRangeText = ContentDiscoveryPresentation.FormatVersionRange(hit.GameVersions, localizer);
        LoaderText = kind switch
        {
            ContentKind.Mod or ContentKind.ModPack => ContentDiscoveryPresentation.FormatLoaders(hit, localizer),
            ContentKind.ShaderPack => ContentDiscoveryPresentation.FormatShaderApplicability(hit, localizer),
            _ => string.Empty,
        };
        SourceLabel = hit.SourceLabel;
        SizeText = ContentDiscoveryPresentation.FormatSize(hit.FileSize, localizer);
        IconUrl = string.IsNullOrWhiteSpace(hit.IconUrl) ? null : hit.IconUrl;
        CoverFallback = string.IsNullOrWhiteSpace(Name)
            ? "?"
            : System.Globalization.StringInfo.GetNextTextElement(Name.Trim()).ToUpperInvariant();
        UpdatedText = ContentDiscoveryPresentation.FormatDate(hit.UpdatedAt, localizer);
    }

    public ContentHit Hit { get; }

    public string Name { get; }

    public string Summary { get; }

    public string VersionRangeText { get; }

    public string LoaderText { get; }

    public bool ShowLoader => LoaderText.Length > 0;

    public string SourceLabel { get; }

    public bool IsModrinth => Hit.Source == ContentSource.Modrinth;

    public string SizeText { get; }

    public string? IconUrl { get; }

    /// <summary>封面不可用时的单字回退；只从真实标题取得，不制造远程占位图。</summary>
    public string CoverFallback { get; }

    public string UpdatedText { get; }
}

/// <summary>来源筛选选项：全部 / CurseForge / Modrinth（不跨来源合并条目）。</summary>
public sealed record ContentSourceChoice(ContentSourceFilter Filter, string Title)
{
    /// <summary>UIA/无障碍名称只使用本地化标题，不暴露记录类型的 ToString()。</summary>
    public override string ToString() => Title;
}

/// <summary>目标实例；<see cref="Id"/> 为空表示“不选择实例（仅下载）”。</summary>
public sealed record ContentInstanceChoice(string? Id, string Name, string GameVersion, string Loader)
{
    public override string ToString() => Name;
}

/// <summary>加载器筛选；<see cref="Id"/> 为空表示“无”（不按加载器限制）。</summary>
public sealed record LoaderFilterChoice(string? Id, string Title)
{
    public override string ToString() => Title;
}

/// <summary>
/// 数据包页的目标世界：显示名称只用于呈现，安装与校验使用
/// <see cref="Target"/>（由世界发现结果构造的不透明目标）与存档目录名。
/// </summary>
public sealed record DatapackWorldChoice(
    string Name,
    string FolderName,
    string Detail,
    DatapackTarget Target)
{
    /// <summary>同名世界用存档目录名区分，UIA/读屏也只看到这两项真实信息。</summary>
    public override string ToString() => DisplayName;

    /// <summary>世界名 + 存档目录名；作为下拉条目的无障碍名称，避免同名世界无法区分。</summary>
    public string DisplayName => $"{Name} ({FolderName})";
}
