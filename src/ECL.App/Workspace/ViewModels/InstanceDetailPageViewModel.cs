// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Services;
using Ecl.App.ViewModels;
using Ecl.Core.Localization;
using Ecl.Deployment;
using Ecl.Minecraft.Mods;
using Ecl.Minecraft.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.App.Workspace.ViewModels;

/// <summary>实例工作区侧边栏的上下文扩展快捷入口，点击后自动带入当前实例 ID。</summary>
public sealed record InstanceExtensionShortcut(
    string ToolKey,
    string Title,
    string AdditionId,
    bool IsInstalled = false)
{
    public string DisplayLabel => IsInstalled ? Title : $"{Title}（未装）";
}

/// <summary>
/// 实例工作区页面的数据上下文：持有该工作区自有的身份快照、实例级操作状态、
/// 运行设置与二级导航，并引用既有的实例与内容 ViewModel 提供命令与查询，
/// 不复制领域业务逻辑。
///
/// B2 步骤 1：页面身份（名称、版本、路径、创建/游玩时间）只读 <see cref="State"/>，
/// 不再读全局 <c>SelectedInstance</c>；B2 步骤 1c 起可编辑字段、模组内容与
/// 启动/健康检查/诊断等操作结果也由本页面自有对象持有，两个实例工作区同时打开时互不覆盖。
///
/// B2 步骤 2：二级导航逐项对应 <c>instance-workspace.md</c> §10，默认「基本信息」；
/// 尚未实现的页面只保留不可用导航项，不建空页（迁移规划 §5.4 B2 步骤 2）。
/// B2 步骤 3b-4a：新增「修改」页，只生成只读变更计划与影响预览（受控执行属 3b-4b）。
/// 关闭标签时 <see cref="Dispose"/> 释放这些状态与导航。
/// </summary>
public sealed partial class InstanceDetailPageViewModel : ObservableObject, IDisposable, IWorkspaceDirtySource
{
    private readonly HashSet<object> _initializedPages = new(ReferenceEqualityComparer.Instance);
    private readonly Microsoft.Extensions.Logging.ILogger<InstanceDetailPageViewModel> _logger;
    private readonly Action<string, string>? _openToolForInstance;
    private bool _initialized;

    public InstanceDetailPageViewModel(
        InstanceWorkspaceState state,
        InstancesViewModel instances,
        ModsViewModel mods,
        InstanceRuntimeSettingsViewModel runtime,
        StorageAnalysisService storageAnalysis,
        Action<string>? manageStorage,
        Action<string, string>? openLogs,
        IMemoryPressureMonitor memory,
        InstanceModifyPageFactory modifyFactory,
        ContentPackPageFactory contentPackFactory,
        DataPackPageFactory dataPackFactory,
        ScreenshotPageFactory screenshotFactory,
        SchematicPageFactory schematicFactory,
        ExportPageFactory exportFactory,
        ILocalizer localizer,
        Microsoft.Extensions.Logging.ILogger<InstanceDetailPageViewModel>? logger = null,
        Action<string, string>? openToolForInstance = null,
        IAdditionsService? additions = null)
    {
        State = state;
        Instances = instances;
        Mods = mods;
        Runtime = runtime;
        _logger = logger ?? NullLogger<InstanceDetailPageViewModel>.Instance;
        _openToolForInstance = openToolForInstance;
        _additions = additions;
        Operations = new InstanceOperationsViewModel(instances, state);
        Storage = new InstanceStorageViewModel(
            state.Model,
            storageAnalysis.MeasureInstanceAsync,
            manageStorage,
            localizer);
        BasicInfo = new InstanceBasicInfoViewModel(
            state,
            instances,
            runtime,
            Operations,
            Storage,
            memory,
            localizer);
        Modify = modifyFactory.Create(state);
        Modify.WorkspaceRefresh = RefreshAfterModifyAsync;
        ResourcePacks = contentPackFactory.Create(state.InstanceId, ContentPackKind.ResourcePack);
        Shaders = contentPackFactory.Create(state.InstanceId, ContentPackKind.ShaderPack);
        Shaders.OpenShaderStudio = id => _openToolForInstance?.Invoke("shader-studio", id);
        DataPacks = dataPackFactory.Create(state.InstanceId);
        ResourcePacks.UnsavedChangesChanged += OnChildUnsavedChangesChanged;
        Shaders.UnsavedChangesChanged += OnChildUnsavedChangesChanged;
        DataPacks.UnsavedChangesChanged += OnChildUnsavedChangesChanged;
        _ownerContext = SynchronizationContext.Current;
        Ecl.Minecraft.Instances.InstanceChangeEvents.InstanceUpdated += OnExternalInstanceUpdated;
        Screenshots = screenshotFactory.Create(state.InstanceId);
        Schematics = schematicFactory.Create(state.InstanceId);
        Schematics.OpenSchematicPreview = (id, _) => _openToolForInstance?.Invoke("schematic-preview", id);
        Export = exportFactory.Create(state.InstanceId);

        Navigation = InstanceWorkspaceNavigationFactory.Create(
            localizer,
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [InstanceWorkspacePageKeys.BasicInfo] = BasicInfo,
                [InstanceWorkspacePageKeys.Mods] = mods,
                [InstanceWorkspacePageKeys.ResourcePacks] = ResourcePacks,
                [InstanceWorkspacePageKeys.Shaders] = Shaders,
                [InstanceWorkspacePageKeys.DataPacks] = DataPacks,
                [InstanceWorkspacePageKeys.Modify] = Modify,
                [InstanceWorkspacePageKeys.Screenshots] = Screenshots,
                [InstanceWorkspacePageKeys.Schematics] = Schematics,
                [InstanceWorkspacePageKeys.Export] = Export,
            });
        Navigation.OpenLogs = () => openLogs?.Invoke(State.InstanceId, State.Item.Name);
        Navigation.PropertyChanged += OnNavigationPropertyChanged;

        ExtensionShortcuts =
        [
            new("nbt-explorer-addition", localizer.Get("instance.extensions.nbt"), "ecl.nbt-explorer"),
            new("world-region-selector", localizer.Get("instance.extensions.worldRegion"), "ecl.world-region-selector"),
            new("world-generation-analysis", localizer.Get("instance.extensions.worldGen"), "ecl.world-generation-analysis"),
            new("performance-profiler-addition", localizer.Get("instance.extensions.perfProfiler"), "ecl.performance-profiler"),
            new("performance-monitor-addition", localizer.Get("instance.extensions.perfMonitor"), "ecl.performance-monitor"),
            new("recipe-explorer", localizer.Get("instance.extensions.recipeExplorer"), "ecl.recipe-explorer"),
            new("diagnostic-engine-addition", localizer.Get("instance.extensions.diagnostics"), "ecl.diagnostic-engine"),
            new("shader-studio", localizer.Get("instance.extensions.shaderStudio"), "ecl.shader-studio"),
        ];
        if (_additions is not null)
        {
            _additions.StateChanged += OnAdditionsStateChanged;
        }

        RefreshExtensionShortcuts();
    }

    private readonly IAdditionsService? _additions;

    /// <summary>实例上下文相关的全部扩展快捷定义。</summary>
    public IReadOnlyList<InstanceExtensionShortcut> ExtensionShortcuts { get; }

    /// <summary>实际展示的扩展快捷入口：优先只显示已安装且启用的扩展；一个都没装时展示 3 个推荐入口并标注“（未装）”。</summary>
    public ObservableCollection<InstanceExtensionShortcut> VisibleExtensionShortcuts { get; } = [];

    private void OnAdditionsStateChanged(object? sender, EventArgs e)
    {
        if (State.IsDisposed)
        {
            return;
        }

        if (_ownerContext is null || ReferenceEquals(SynchronizationContext.Current, _ownerContext))
        {
            RefreshExtensionShortcuts();
        }
        else
        {
            _ownerContext.Post(_ =>
            {
                if (!State.IsDisposed)
                {
                    RefreshExtensionShortcuts();
                }
            }, null);
        }
    }

    private void RefreshExtensionShortcuts()
    {
        var enabledIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_additions is not null)
        {
            try
            {
                var load = _additions.LoadState();
                if (!load.IsCorrupt)
                {
                    foreach (var add in load.Document.Additions)
                    {
                        if (add.Enabled)
                        {
                            enabledIds.Add(add.Id.Value);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        VisibleExtensionShortcuts.Clear();
        var installed = ExtensionShortcuts
            .Where(s => enabledIds.Contains(s.AdditionId))
            .Select(s => s with { IsInstalled = true })
            .ToArray();

        if (installed.Length > 0)
        {
            foreach (var item in installed)
            {
                VisibleExtensionShortcuts.Add(item);
            }
        }
        else if (_additions is null)
        {
            foreach (var item in ExtensionShortcuts)
            {
                VisibleExtensionShortcuts.Add(item with { IsInstalled = false });
            }
        }
        else
        {
            foreach (var item in ExtensionShortcuts.Take(3))
            {
                VisibleExtensionShortcuts.Add(item with { IsInstalled = false });
            }
        }
    }

    [RelayCommand]
    private void OpenExtensionShortcut(InstanceExtensionShortcut? shortcut)
    {
        if (shortcut is not null)
        {
            _openToolForInstance?.Invoke(shortcut.ToolKey, State.InstanceId);
        }
    }

    /// <summary>实例工作区任一可编辑二级页有未应用更改时，整个标签都必须受关闭保护。</summary>
    public bool HasUnsavedChanges =>
        ResourcePacks.HasUnsavedChanges || Shaders.HasUnsavedChanges || DataPacks.HasUnsavedChanges;

    public event EventHandler? UnsavedChangesChanged;

    public InstanceWorkspaceState State { get; }

    public InstancesViewModel Instances { get; }

    public ModsViewModel Mods { get; }

    /// <summary>本工作区自有的 Java/内存/JVM 编辑状态；不与其它实例或主页共享。</summary>
    public InstanceRuntimeSettingsViewModel Runtime { get; }

    /// <summary>本工作区自有的启动/健康检查/诊断/文件操作与结果状态。</summary>
    public InstanceOperationsViewModel Operations { get; }

    /// <summary>默认二级页「基本信息」。</summary>
    public InstanceBasicInfoViewModel BasicInfo { get; }

    /// <summary>「配置 · 修改」二级页（B2 步骤 3b-4a：只读变更计划与影响预览）。</summary>
    public InstanceModifyViewModel Modify { get; }

    /// <summary>「内容 · 资源包」二级页（B2b：双表、拖动启用/禁用、应用）。</summary>
    public ContentPackPageViewModel ResourcePacks { get; }

    /// <summary>「内容 · 光影包」二级页（B2b：同一模板 + 光影支持检测与首次提示）。</summary>
    public ContentPackPageViewModel Shaders { get; }

    /// <summary>「内容 · 数据包」二级页（B2 收尾：世界目标 + 双表 + level.dat 应用）。</summary>
    public InstanceDataPacksViewModel DataPacks { get; }

    /// <summary>「世界与文件 · 截图」二级页（B2c：三种展示形式、页面内预览与受控删除）。</summary>
    public ScreenshotPageViewModel Screenshots { get; }

    /// <summary>「世界与文件 · 投影」二级页（B2c：列表式文件管理与真实支持检测）。</summary>
    public SchematicPageViewModel Schematics { get; }

    /// <summary>「世界与文件 · 导出」二级页（B2c：完整/自定义/诊断包，固定输出到实例 exports）。</summary>
    public InstanceExportViewModel Export { get; }

    /// <summary>当前实例的存储占用卡状态（§5）；由基本信息页展示。</summary>
    public InstanceStorageViewModel Storage { get; }

    /// <summary>§10 二级导航；切换只在工作区内换页。</summary>
    public InstanceWorkspaceNavigationViewModel Navigation { get; }

    /// <summary>
    /// 窄窗口下的布局收缩状态（ADR 0050 §响应式）：导航收为内容区顶部的页面选择器，
    /// 保证 1080×720 且导航与 Inspector 同时展开时，页面内容不被裁切。
    /// 由视图按可用宽度设置，属于呈现状态，不参与业务判断。
    /// </summary>
    [ObservableProperty]
    private bool _isNavigationCollapsed;

    public string InstanceId => State.InstanceId;

    public string InstanceName => State.Item.Name;

    /// <summary>
    /// 基本信息页的日志快捷入口（logs.md §7.2）：打开全局 Logs Workspace 并传 InstanceId，
    /// 不创建实例私有日志列表。与二级导航“日志”快捷项使用同一个回调。
    /// </summary>
    [RelayCommand]
    private void OpenLogs() => Navigation.OpenLogs?.Invoke();

    [RelayCommand]
    private void BackToInstances() => Instances.NavigateBackFromDetails?.Invoke();

    public string InstanceMeta => State.Item.VersionText;

    /// <summary>
    /// 打开工作区时只加载默认页（基本信息）立即需要的数据：运行设置与存储占用。
    /// 模组/资源包/光影/数据包/截图/投影/导出等页面在首次切换进入时才加载，
    /// 避免一次打开同时扫描多个大目录（instance-workspace.md §5、性能交接 §5）。
    /// </summary>
    public async Task InitializeAsync()
    {
        if (_initialized || IsDisposed)
        {
            return;
        }

        _initialized = true;
        _initializedPages.Add(BasicInfo);
        _initializedPages.Add(Runtime);
        _initializedPages.Add(Storage);
        try
        {
            await Task.WhenAll(
                Runtime.InitializeAsync(),
                Storage.RefreshAsync()).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "实例工作区首屏初始化失败：{InstanceId}", InstanceId);
        }
    }

    private void OnNavigationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstanceWorkspaceNavigationViewModel.CurrentPage))
        {
            _ = EnsurePageInitializedAsync(Navigation.CurrentPage);
        }
    }

    private void OnChildUnsavedChangesChanged(object? sender, EventArgs e) =>
        UnsavedChangesChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 首次进入二级页时加载该页数据；重复进入复用已有结果，不重复扫描。
    /// </summary>
    private async Task EnsurePageInitializedAsync(object? page)
    {
        if (page is null || IsDisposed || !_initializedPages.Add(page))
        {
            return;
        }

        try
        {
            switch (page)
            {
                case ModsViewModel mods:
                    await mods.InitializeAsync().ConfigureAwait(true);
                    break;
                case ContentPackPageViewModel packs:
                    await packs.InitializeAsync().ConfigureAwait(true);
                    break;
                case InstanceDataPacksViewModel dataPacks:
                    await dataPacks.InitializeAsync().ConfigureAwait(true);
                    break;
                case ScreenshotPageViewModel screenshots:
                    await screenshots.InitializeAsync().ConfigureAwait(true);
                    break;
                case SchematicPageViewModel schematics:
                    await schematics.InitializeAsync().ConfigureAwait(true);
                    break;
                case InstanceExportViewModel export:
                    await export.InitializeAsync().ConfigureAwait(true);
                    break;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                exception,
                "实例工作区二级页初始化失败：{InstanceId} / {Page}",
                InstanceId,
                page.GetType().Name);
        }
    }

    public bool IsDisposed => State.IsDisposed;

    /// <summary>累计游玩时长与启动次数摘要。</summary>
    public string PlayTimeText
    {
        get
        {
            var seconds = State.Model.TotalPlayTimeSeconds;
            if (seconds <= 0)
            {
                return State.Model.LaunchCount > 0 ? $"已启动 {State.Model.LaunchCount} 次" : "尚未记录游玩时长";
            }

            var span = TimeSpan.FromSeconds(seconds);
            var durationText = span.TotalHours >= 1
                ? $"{span.TotalHours:0.0} 小时"
                : $"{Math.Max(1, (int)Math.Round(span.TotalMinutes))} 分钟";
            return State.Model.LaunchCount > 0
                ? $"累计游玩 {durationText} · {State.Model.LaunchCount} 次"
                : $"累计游玩 {durationText}";
        }
    }

    [ObservableProperty]
    private string _quickActionStatus = string.Empty;

    /// <summary>一键打开实例游戏目录或其常用子目录（mods / config / saves / logs / screenshots）。</summary>
    [RelayCommand]
    private void OpenSubFolder(string? relativeSubFolder)
    {
        try
        {
            var baseDir = State.Item.PathText;
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                return;
            }

            var target = string.IsNullOrWhiteSpace(relativeSubFolder)
                ? baseDir
                : Path.Combine(baseDir, relativeSubFolder);
            Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true,
            });
            QuickActionStatus = $"已打开目录：{Path.GetFileName(target)}";
        }
        catch (Exception exception)
        {
            QuickActionStatus = $"打开目录失败：{exception.Message}";
        }
    }

    /// <summary>在桌面创建双击直启当前实例的快捷方式（通过 --launch-instance 直达游戏）。</summary>
    [RelayCommand]
    private void CreateDesktopShortcut()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            QuickActionStatus = "无法定位 ECL 可执行文件，未创建快捷方式。";
            return;
        }

        var result = ShortcutService.CreateInstanceDesktopShortcut(
            State.Model.Name,
            State.Model.Id,
            exe,
            State.Model.IconPath);
        QuickActionStatus = result.IsSuccess
            ? $"已在桌面创建直启快捷方式：{Path.GetFileName(result.Value!)}"
            : result.Error?.Message ?? "创建快捷方式失败。";
    }

    /// <summary>
    /// 受控变更成功后重新读取实例并刷新工作区身份（B2 步骤 3b-4b）：
    /// 只替换实例列表中的目标项与页面身份快照，InstanceId 不变；基本信息的身份文本与
    /// Java 兼容性按新版本重新评估，存储占用重新统计。不重建工作区、不切换标签。
    /// </summary>
    internal async Task RefreshAfterModifyAsync()
    {
        if (State.IsDisposed)
        {
            return;
        }

        var item = await Instances.ReloadInstanceAsync(State.InstanceId).ConfigureAwait(true);
        if (item is null || State.IsDisposed)
        {
            // 实例记录已不存在：保留页面，但不再替换身份，避免伪造新配置。
            return;
        }

        State.ReplaceItem(item);
        BasicInfo.RefreshIdentity();
        Runtime.RebindInstance(item.Model);
        OnPropertyChanged(nameof(InstanceName));
        OnPropertyChanged(nameof(InstanceMeta));
        OnPropertyChanged(nameof(PlayTimeText));
        await Storage.RefreshAsync().ConfigureAwait(true);
    }

    private readonly SynchronizationContext? _ownerContext;

    private void OnExternalInstanceUpdated(object? sender, string instanceId)
    {
        if (State.IsDisposed || !string.Equals(instanceId, State.InstanceId, StringComparison.Ordinal))
        {
            return;
        }

        void Refresh()
        {
            if (!State.IsDisposed)
            {
                _ = RefreshIdentityAfterExternalChangeAsync();
            }
        }

        if (_ownerContext is null || ReferenceEquals(SynchronizationContext.Current, _ownerContext))
        {
            Refresh();
        }
        else
        {
            _ownerContext.Post(_ => Refresh(), null);
        }
    }

    private async Task RefreshIdentityAfterExternalChangeAsync()
    {
        var item = await Instances.ReloadInstanceAsync(State.InstanceId).ConfigureAwait(true);
        if (item is null || State.IsDisposed)
        {
            return;
        }

        State.ReplaceItem(item);
        BasicInfo.RefreshIdentity();
        Runtime.RebindInstance(item.Model);
        OnPropertyChanged(nameof(InstanceName));
        OnPropertyChanged(nameof(InstanceMeta));
        OnPropertyChanged(nameof(PlayTimeText));
    }

    public void Dispose()
    {
        if (_additions is not null)
        {
            _additions.StateChanged -= OnAdditionsStateChanged;
        }

        Ecl.Minecraft.Instances.InstanceChangeEvents.InstanceUpdated -= OnExternalInstanceUpdated;
        Navigation.PropertyChanged -= OnNavigationPropertyChanged;
        Navigation.Dispose();
        Modify.Dispose();
        ResourcePacks.UnsavedChangesChanged -= OnChildUnsavedChangesChanged;
        Shaders.UnsavedChangesChanged -= OnChildUnsavedChangesChanged;
        DataPacks.UnsavedChangesChanged -= OnChildUnsavedChangesChanged;
        ResourcePacks.Dispose();
        Shaders.Dispose();
        DataPacks.Dispose();
        Screenshots.Dispose();
        Schematics.Dispose();
        Export.Dispose();
        BasicInfo.Dispose();
        Storage.Dispose();
        Operations.Dispose();
        Mods.Dispose();
        Runtime.Dispose();
        State.Dispose();
    }
}
