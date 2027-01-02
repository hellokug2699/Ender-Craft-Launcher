// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core.Localization;
using Microsoft.Extensions.Logging;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心（迁移规划 §4.2 / §6.2 #12）：<c>tools</c> 目的地不再是一个大型多 Tab 容器，
/// 而是工具入口清单——名称、用途、真实可用性与打开入口。
///
/// 本批按维护者 2026-11-15 指示只完成页面模板与布局：
/// 原生工具条目来自 <see cref="IToolsCenterCatalog"/>，扩展条目来自本机真实安装记录；
/// 未发布的扩展、尚未补齐的 G-02/G-03/G-10 工具以及 Appearance Enhance 都不制造占位入口。
/// 新增 Extension 发布并安装后会出现在扩展区域，不需要改动本页面。
/// </summary>
public sealed partial class ToolsViewModel : ObservableObject
{
    private readonly IAdditionsService _additions;
    private readonly ILocalizer _localizer;
    private readonly ILogger<ToolsViewModel> _logger;
    private readonly string? _favoritesFilePath;

    public ToolsViewModel(
        IAdditionsService additions,
        IToolsCenterCatalog catalog,
        ILocalizer localizer,
        ILogger<ToolsViewModel>? logger = null,
        Ecl.Core.IAppPaths? paths = null)
    {
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(localizer);

        _additions = additions;
        _localizer = localizer;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ToolsViewModel>.Instance;
        _favoritesFilePath = paths is null
            ? null
            : Path.Combine(paths.ConfigDirectory, "tool-favorites.json");
        Tools = catalog.GetTools();
        LoadFavorites();
        var additionStatus = _localizer.Get("tools.entry.status.addition");
        NativeTools = Tools.Where(t => !string.Equals(t.StatusText, additionStatus, StringComparison.Ordinal)).ToArray();
        ExtensionTools = Tools.Where(t => string.Equals(t.StatusText, additionStatus, StringComparison.Ordinal)).ToArray();
        AdditionsStatus = _localizer.Get("tools.additions.status.loading");
        _additions.StateChanged += OnAdditionsStateChanged;
        ApplyToolFilter();
    }

    private void OnAdditionsStateChanged(object? sender, EventArgs e)
    {
        LoadInstalledAdditions();
        if (SelectedTool is { } active)
        {
            _ = active.ActivateAsync();
        }
    }

    /// <summary>打开设置中心「扩展管理」的入口；由 Shell 注入，页面不自行导航。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    /// <summary>打开设置中心「扩展管理」并自动定位到指定扩展 ID。</summary>
    public Action<string>? OpenAdditionInManagement { get; set; }

    /// <summary>将工具作为独立的中央 Workspace 标签打开（支持多标签/分屏/分离窗口）。</summary>
    public Func<ToolsCenterTool, Task>? OpenToolInWorkspace { get; set; }

    /// <summary>工具安装状态同步完成后触发，便于右侧 Rail 与首页即时更新。</summary>
    public event EventHandler? ToolsStateChanged;

    /// <summary>工具中心全部已登记条目（含内置与扩展工具）。</summary>
    public IReadOnlyList<ToolsCenterTool> Tools { get; }

    /// <summary>随 ECL 内置提供的工具。</summary>
    public IReadOnlyList<ToolsCenterTool> NativeTools { get; }

    /// <summary>由可选官方扩展提供的工具入口。</summary>
    public IReadOnlyList<ToolsCenterTool> ExtensionTools { get; }

    public ObservableCollection<ToolsCenterTool> FilteredNativeTools { get; } = [];

    public ObservableCollection<ToolsCenterTool> FilteredExtensionTools { get; } = [];

    private readonly HashSet<string> _favoriteToolKeys = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> ToolCategories { get; } =
    [
        "全部",
        "收藏",
        "实例与调试",
        "世界与建筑",
        "视听与外观",
        "资料与系统",
    ];

    [ObservableProperty]
    private string _toolSearchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedToolCategory = "全部";

    public bool HasFilteredNativeTools => FilteredNativeTools.Count > 0;

    public bool HasFilteredExtensionTools => FilteredExtensionTools.Count > 0;

    public bool HasExtensionTools => ExtensionTools.Count > 0;

    /// <summary>本机真实安装的扩展记录；没有安装、状态损坏或读取失败都如实呈现。</summary>
    public ObservableCollection<AdditionToolRow> InstalledAdditions { get; } = [];

    [ObservableProperty]
    private ToolsCenterTool? _selectedTool;

    [ObservableProperty]
    private string _additionsStatus;

    [ObservableProperty]
    private bool _hasAdditionsError;

    [ObservableProperty]
    private string _additionsErrorText = string.Empty;

    public bool HasSelectedTool => SelectedTool is not null;

    public object? SelectedToolContent => SelectedTool?.Content;

    public bool HasInstalledAdditions => InstalledAdditions.Count > 0;

    /// <summary>既没有安装记录、也没有读取错误时才显示空态，不把错误伪装成“没有扩展”。</summary>
    public bool ShowAdditionsEmpty => !HasAdditionsError && !HasInstalledAdditions;

    /// <summary>
    /// 进入工具中心时的有限读取：只读本机安装记录，不请求官方目录、不发起网络。
    /// 重复进入会重新读取一次，并刷新当前已打开的扩展工具页，安装/移除扩展后无需重启即可看到真实状态。
    /// </summary>
    public async Task ActivateAsync()
    {
        LoadInstalledAdditions();
        if (SelectedTool is { } active)
        {
            try
            {
                await active.ActivateAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "工具状态刷新失败：{Tool}", active.Key);
            }
        }
    }

    /// <summary>按工具 Key 打开指定工具；可选传入实例 ID 预选目标实例（供实例工作区与主页复用）。</summary>
    public async Task OpenToolByKeyAsync(string toolKey, string? instanceId = null)
    {
        var tool = Tools.FirstOrDefault(item => string.Equals(item.Key, toolKey, StringComparison.Ordinal));
        if (tool is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(instanceId) && tool.Content is IInstanceScopedToolPage scoped)
        {
            scoped.FocusInstance(instanceId);
        }

        await OpenToolAsync(tool).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task OpenToolAsync(ToolsCenterTool? tool)
    {
        if (tool is null)
        {
            return;
        }

        if (tool.Content is Stage2AdditionPageViewModel stage2)
        {
            stage2.OpenAdditionsManagement = () =>
            {
                if (OpenAdditionInManagement is not null)
                {
                    OpenAdditionInManagement(stage2.AdditionId.Value);
                }
                else
                {
                    OpenAdditionsManagement?.Invoke();
                }
            };
        }

        // 未安装或已禁用的扩展点击主按钮时直接带入 ID 跳转到扩展管理，减少来回翻找。
        if (tool.NeedsInstallOrEnable && tool.AdditionId is { } addId && OpenAdditionInManagement is not null)
        {
            OpenAdditionInManagement(addId);
            return;
        }

        // Shell 注入工作区打开器时，优先在独立 Workspace 标签打开，支持多标签/分屏/分离对照。
        if (OpenToolInWorkspace is not null)
        {
            await OpenToolInWorkspace(tool).ConfigureAwait(true);
            return;
        }

        SelectedTool = tool;
        try
        {
            await tool.ActivateAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            // 工具自身的加载失败不应把用户困在空白页：保留工具入口并记录原因，
            // 工具内容仍负责显示自己的真实状态。
            _logger.LogWarning(exception, "工具激活失败：{Tool}", tool.Key);
        }
    }

    [RelayCommand]
    private void InstallOrManageTool(ToolsCenterTool? tool)
    {
        if (tool?.AdditionId is { } id && OpenAdditionInManagement is not null)
        {
            OpenAdditionInManagement(id);
            return;
        }

        OpenAdditionsManagement?.Invoke();
    }

    [RelayCommand]
    private void BackToTools() => SelectedTool = null;

    [RelayCommand]
    private void ManageAdditions() => OpenAdditionsManagement?.Invoke();

    [RelayCommand]
    private void RefreshAdditions() => LoadInstalledAdditions();

    [RelayCommand]
    private void ToggleFavoriteTool(ToolsCenterTool? tool)
    {
        if (tool is null)
        {
            return;
        }

        if (!_favoriteToolKeys.Add(tool.Key))
        {
            _favoriteToolKeys.Remove(tool.Key);
        }

        tool.IsFavorite = _favoriteToolKeys.Contains(tool.Key);
        SaveFavorites();
        ApplyToolFilter();
        ToolsStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LoadFavorites()
    {
        _favoriteToolKeys.Clear();
        if (!string.IsNullOrWhiteSpace(_favoritesFilePath) && File.Exists(_favoritesFilePath))
        {
            try
            {
                var saved = System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(_favoritesFilePath));
                if (saved is not null)
                {
                    foreach (var key in saved)
                    {
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            _favoriteToolKeys.Add(key.Trim());
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "读取工具收藏列表失败：{Path}", _favoritesFilePath);
            }
        }

        foreach (var tool in Tools)
        {
            tool.IsFavorite = _favoriteToolKeys.Contains(tool.Key);
        }
    }

    private void SaveFavorites()
    {
        if (string.IsNullOrWhiteSpace(_favoritesFilePath))
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_favoritesFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(
                _favoritesFilePath,
                System.Text.Json.JsonSerializer.Serialize(_favoriteToolKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray()));
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "保存工具收藏列表失败：{Path}", _favoritesFilePath);
        }
    }

    public bool IsToolFavorite(string key) => _favoriteToolKeys.Contains(key);

    partial void OnToolSearchQueryChanged(string value) => ApplyToolFilter();

    partial void OnSelectedToolCategoryChanged(string value) => ApplyToolFilter();

    private void ApplyToolFilter()
    {
        var query = ToolSearchQuery.Trim();
        var category = SelectedToolCategory;

        bool Matches(ToolsCenterTool tool)
        {
            // 底层依赖包仅在用户显式搜索时出现，避免挤占面向玩家的货架。
            if (tool.IsInternalDependency && query.Length == 0 && category != "收藏")
            {
                return false;
            }

            if (category == "收藏" && !_favoriteToolKeys.Contains(tool.Key))
            {
                return false;
            }

            if (category != "全部" && category != "收藏" &&
                !string.Equals(ClassifyToolCategory(tool), category, StringComparison.Ordinal))
            {
                return false;
            }

            if (query.Length > 0 &&
                !tool.Title.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !tool.Description.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !tool.Key.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !(tool.AdditionId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return false;
            }

            return true;
        }

        FilteredNativeTools.Clear();
        foreach (var tool in NativeTools.Where(Matches)
                     .OrderByDescending(t => _favoriteToolKeys.Contains(t.Key)))
        {
            FilteredNativeTools.Add(tool);
        }

        FilteredExtensionTools.Clear();
        foreach (var tool in ExtensionTools.Where(Matches)
                     .OrderByDescending(t => _favoriteToolKeys.Contains(t.Key))
                     .ThenByDescending(t => t.IsAdditionInstalled && t.IsAdditionEnabled)
                     .ThenByDescending(t => t.IsAdditionInstalled))
        {
            FilteredExtensionTools.Add(tool);
        }

        OnPropertyChanged(nameof(HasFilteredNativeTools));
        OnPropertyChanged(nameof(HasFilteredExtensionTools));
    }

    private static string ClassifyToolCategory(ToolsCenterTool tool)
    {
        var key = tool.Key.ToLowerInvariant();
        if (key.Contains("nbt") || key.Contains("diagnostic") || key.Contains("performance") ||
            key.Contains("profiler") || key.Contains("network") || key.Contains("engine"))
        {
            return "实例与调试";
        }

        if (key.Contains("world") || key.Contains("region") || key.Contains("schematic") ||
            key.Contains("map-art") || key.Contains("mapart"))
        {
            return "世界与建筑";
        }

        if (key.Contains("music") || key.Contains("media") || key.Contains("shader") ||
            key.Contains("resource-pack") || key.Contains("appearance"))
        {
            return "视听与外观";
        }

        return "资料与系统";
    }

    partial void OnSelectedToolChanged(ToolsCenterTool? value)
    {
        OnPropertyChanged(nameof(HasSelectedTool));
        OnPropertyChanged(nameof(SelectedToolContent));
    }

    private void LoadInstalledAdditions()
    {
        InstalledAdditions.Clear();
        HasAdditionsError = false;
        AdditionsErrorText = string.Empty;

        AdditionStateLoad load;
        try
        {
            load = _additions.LoadState();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(exception, "读取扩展安装记录失败。");
            ApplyAdditionsError(_localizer.Get("tools.additions.error.read", exception.Message));
            return;
        }

        if (load.IsCorrupt)
        {
            // 状态文件损坏时如实报告，不猜测已安装列表（ADR 0032 §7）。
            var detail = string.IsNullOrWhiteSpace(load.Error)
                ? string.Empty
                : load.Error;
            AdditionsStatus = _localizer.Get("tools.additions.status.corrupt");
            ApplyAdditionsError(_localizer.Get("tools.additions.error.corrupt", detail));
            return;
        }

        foreach (var addition in load.Document.Additions.OrderBy(
                     addition => addition.Id.Value,
                     StringComparer.Ordinal))
        {
            InstalledAdditions.Add(CreateRow(addition));
        }

        var installedMap = load.Document.Additions.ToDictionary(
            a => a.Id.Value,
            a => a,
            StringComparer.OrdinalIgnoreCase);
        foreach (var tool in Tools)
        {
            if (string.IsNullOrWhiteSpace(tool.AdditionId))
            {
                tool.RuntimeStatusBadge = "内置";
                continue;
            }

            if (installedMap.TryGetValue(tool.AdditionId, out var rec))
            {
                tool.IsAdditionInstalled = true;
                tool.IsAdditionEnabled = rec.Enabled;
                tool.RuntimeStatusBadge = rec.Enabled ? "已就绪" : "已禁用";
            }
            else
            {
                tool.IsAdditionInstalled = false;
                tool.IsAdditionEnabled = false;
                tool.RuntimeStatusBadge = "未安装";
            }
        }

        ApplyToolFilter();
        ToolsStateChanged?.Invoke(this, EventArgs.Empty);

        AdditionsStatus = InstalledAdditions.Count == 0
            ? _localizer.Get("tools.additions.status.none")
            : _localizer.Get("tools.additions.status.count", InstalledAdditions.Count);
        OnPropertyChanged(nameof(HasInstalledAdditions));
        OnPropertyChanged(nameof(ShowAdditionsEmpty));
    }

    private void ApplyAdditionsError(string message)
    {
        HasAdditionsError = true;
        AdditionsErrorText = message;
        if (string.IsNullOrEmpty(AdditionsStatus))
        {
            AdditionsStatus = _localizer.Get("tools.additions.status.corrupt");
        }

        OnPropertyChanged(nameof(HasInstalledAdditions));
        OnPropertyChanged(nameof(ShowAdditionsEmpty));
    }

    private AdditionToolRow CreateRow(InstalledAddition addition)
    {
        var typeText = addition.Type == AdditionType.Data
            ? _localizer.Get("tools.additions.type.data")
            : _localizer.Get("tools.additions.type.feature");
        var statusText = addition.Enabled
            ? _localizer.Get("tools.additions.state.enabled")
            : _localizer.Get("tools.additions.state.disabled");
        var hasWorkspace = Tools.Any(t => string.Equals(t.AdditionId, addition.Id.Value, StringComparison.OrdinalIgnoreCase));
        var note = hasWorkspace
            ? (addition.Enabled ? "已在工具中心提供工作区入口。" : "启用后可在工具中心打开工作区。")
            : _localizer.Get("tools.additions.runtimeUnavailable");
        return new AdditionToolRow(
            addition.Id.Value,
            addition.Version.ToString(),
            typeText,
            statusText,
            note);
    }
}

/// <summary>扩展区域的一行：只陈述安装记录里的真实字段，不补造名称、用途或能力。</summary>
public sealed record AdditionToolRow(
    string Id,
    string VersionText,
    string TypeText,
    string StatusText,
    string Note);
