// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.ViewModels;
using Ecl.Configuration.Settings;
using Microsoft.Extensions.Logging;

namespace Ecl.App.Shell;

/// <summary>Right Auxiliary Rail 的内容模式（ADR 0056 §1）。</summary>
public enum AuxiliaryRailMode
{
    Inspector,
    Tools,
}

/// <summary>
/// Right Auxiliary Rail（ADR 0056）：右侧唯一的辅助区域，折叠为图标栏，
/// 展开后在 Inspector 与 Tools 两种模式间切换。
///
/// Tools 模式与工具中心复用同一份登记结果，只负责发现和启动；点击条目由 Shell
/// 在中央 Workspace 打开或激活工具，不在 Rail 内承载工具主体。展开状态与模式属于
/// Shell 布局偏好，不是 Workspace Snapshot、Session 或业务状态（ADR 0056 §4）。
/// </summary>
public sealed partial class AuxiliaryRailViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly ToolsViewModel _tools;
    private readonly ILogger<AuxiliaryRailViewModel>? _logger;

    public AuxiliaryRailViewModel(
        ISettingsService settings,
        ToolsViewModel tools,
        ILogger<AuxiliaryRailViewModel>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(tools);

        _settings = settings;
        _tools = tools;
        _logger = logger;
        Tools = tools.Tools;
        _isExpanded = settings.Get<bool>(LauncherKeys.AuxiliaryRailExpanded);
        _mode = ParseMode(settings.Get<string>(LauncherKeys.AuxiliaryRailMode));
        tools.ToolsStateChanged += (_, _) => RefreshVisibleTools();
        RefreshVisibleTools();
    }

    /// <summary>由 Shell 注入：在中央 Workspace 打开或激活对应工具。</summary>
    public Func<ToolsCenterTool, Task>? OpenToolInWorkspace { get; set; }

    /// <summary>由 Shell 注入：进入完整工具中心。</summary>
    public Action? OpenToolsCenter { get; set; }

    /// <summary>与工具中心使用同一份工具登记结果（ADR 0056 §5），不维护第二份清单。</summary>
    public IReadOnlyList<ToolsCenterTool> Tools { get; }

    /// <summary>Rail 工具面板精简列表：隐藏底层依赖、支持搜索、优先展示收藏与已安装工具。</summary>
    public System.Collections.ObjectModel.ObservableCollection<ToolsCenterTool> VisibleTools { get; } = [];

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    partial void OnSearchQueryChanged(string value) => RefreshVisibleTools();

    public void RefreshVisibleTools()
    {
        var query = SearchQuery.Trim();
        VisibleTools.Clear();
        IEnumerable<ToolsCenterTool> source = Tools.Where(t =>
            !t.IsInternalDependency || (query.Length > 0 && MatchesQuery(t, query)));
        if (query.Length > 0)
        {
            source = source.Where(t => MatchesQuery(t, query));
        }
        else
        {
            // 无搜索时只展示内置 + 已收藏 + 已就绪工具；若用户尚未安装任何扩展则展示前 6 个推荐项。
            var focused = source.Where(t =>
                string.IsNullOrWhiteSpace(t.AdditionId) ||
                _tools.IsToolFavorite(t.Key) ||
                t.IsAdditionInstalled).ToArray();
            source = focused.Length > 0 ? focused : source.Take(6);
        }

        foreach (var tool in source
                     .OrderByDescending(t => _tools.IsToolFavorite(t.Key))
                     .ThenByDescending(t => string.IsNullOrWhiteSpace(t.AdditionId))
                     .ThenByDescending(t => t.IsAdditionInstalled && t.IsAdditionEnabled))
        {
            VisibleTools.Add(tool);
        }
    }

    private static bool MatchesQuery(ToolsCenterTool tool, string query) =>
        tool.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        tool.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        tool.Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (tool.AdditionId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private AuxiliaryRailMode _mode;

    /// <summary>窗口不足以同时容纳导航、Rail 和可用的中央工作区时为 true；只隐藏面板，不改写用户偏好。</summary>
    [ObservableProperty]
    private bool _isNarrowWindow;

    /// <summary>Rail 展开且当前模式为 Inspector；RadioButton 双向绑定，只接受“选中”。</summary>
    public bool IsInspectorSelected
    {
        get => IsExpanded && Mode == AuxiliaryRailMode.Inspector;
        set
        {
            if (value)
            {
                ShowMode(AuxiliaryRailMode.Inspector);
            }
        }
    }

    /// <summary>Rail 展开且当前模式为 Tools；RadioButton 双向绑定，只接受“选中”。</summary>
    public bool IsToolsSelected
    {
        get => IsExpanded && Mode == AuxiliaryRailMode.Tools;
        set
        {
            if (value)
            {
                ShowMode(AuxiliaryRailMode.Tools);
            }
        }
    }

    public bool IsPanelVisible => IsExpanded && !IsNarrowWindow;

    public bool IsInspectorPanelVisible => IsPanelVisible && Mode == AuxiliaryRailMode.Inspector;

    public bool IsToolsPanelVisible => IsPanelVisible && Mode == AuxiliaryRailMode.Tools;

    public void SetNarrowWindow(bool isNarrow) => IsNarrowWindow = isNarrow;

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void OpenFullToolsCenter() => OpenToolsCenter?.Invoke();

    [RelayCommand]
    private Task OpenToolAsync(ToolsCenterTool? tool) =>
        tool is null || OpenToolInWorkspace is null
            ? Task.CompletedTask
            : OpenToolInWorkspace(tool);

    partial void OnIsExpandedChanged(bool value)
    {
        NotifyRailState();
        PersistExpanded(value);
    }

    partial void OnModeChanged(AuxiliaryRailMode value)
    {
        NotifyRailState();
        PersistMode(value);
    }

    partial void OnIsNarrowWindowChanged(bool value) => NotifyRailState();

    private void ShowMode(AuxiliaryRailMode mode)
    {
        Mode = mode;
        IsExpanded = true;
    }

    private void NotifyRailState()
    {
        OnPropertyChanged(nameof(IsInspectorSelected));
        OnPropertyChanged(nameof(IsToolsSelected));
        OnPropertyChanged(nameof(IsPanelVisible));
        OnPropertyChanged(nameof(IsInspectorPanelVisible));
        OnPropertyChanged(nameof(IsToolsPanelVisible));
    }

    private void PersistExpanded(bool value)
    {
        if (!_settings.TrySetRaw(
                LauncherKeys.AuxiliaryRailExpanded,
                value ? "true" : "false",
                null,
                out var error))
        {
            _logger?.LogWarning("无法保存右侧辅助栏展开状态：{Error}", error);
        }
    }

    private void PersistMode(AuxiliaryRailMode value)
    {
        var raw = value == AuxiliaryRailMode.Tools
            ? LauncherKeys.AuxiliaryRailModes.Tools
            : LauncherKeys.AuxiliaryRailModes.Inspector;
        if (!_settings.TrySetRaw(LauncherKeys.AuxiliaryRailMode, raw, null, out var error))
        {
            _logger?.LogWarning("无法保存右侧辅助栏模式：{Error}", error);
        }
    }

    /// <summary>未知或缺失值回退到 Inspector，不猜测用户意图。</summary>
    private static AuxiliaryRailMode ParseMode(string? raw) =>
        string.Equals(raw, LauncherKeys.AuxiliaryRailModes.Tools, StringComparison.OrdinalIgnoreCase)
            ? AuxiliaryRailMode.Tools
            : AuxiliaryRailMode.Inspector;
}
