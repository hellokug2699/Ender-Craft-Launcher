// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using Ecl.Core.Localization;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心的一项工具入口（ADR 0050 §3、迁移规划 §6.2 #12：工具入口与工具内容分离）。
/// 条目只描述工具身份、用途、真实可用状态与打开动作；工具界面由 <see cref="Content"/> 指向的
/// 页面自有对象承载，工具中心不复制领域逻辑，也不为未接入的工具制造空入口。
/// </summary>
/// <remarks>
/// G-04（工具中心清单）与 G-10（实例引擎独立工具工作区）页面规格尚未补齐，因此本批只建立
/// 入口清单元数据与布局：工具内容仍在工具中心内以“打开 / 返回”方式呈现，不新造工作区身份。
/// 规格完成后把内容迁移到独立工具工作区时，条目契约保持不变。
/// </remarks>
public sealed partial class ToolsCenterTool : ObservableObject
{
    private readonly Func<Task>? _activateAsync;

    public ToolsCenterTool(
        string key,
        string title,
        string description,
        string statusText,
        string? note,
        object content,
        Func<Task>? activateAsync = null,
        string? additionId = null,
        bool isInternalDependency = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(content);

        Key = key;
        Title = title;
        Description = description;
        StatusText = statusText;
        _runtimeStatusBadge = string.IsNullOrWhiteSpace(additionId) ? "内置" : statusText;
        Note = note;
        Content = content;
        _activateAsync = activateAsync;
        AdditionId = string.IsNullOrWhiteSpace(additionId) ? null : additionId;
        IsInternalDependency = isInternalDependency;
    }

    public string Key { get; }

    public string Title { get; }

    public string Description { get; }

    /// <summary>工具卡片与侧边栏使用的轻量图标字形。</summary>
    public string IconGlyph => Key switch
    {
        "engine-tools" => "⚙",
        "diagnostics" or "diagnostic-engine-addition" => "🩺",
        "diagnostic-knowledge-base" => "📚",
        "vanilla-toolkit" or "vanilla-toolkit-data" => "⛏",
        "performance-monitor-addition" => "📈",
        "performance-profiler-addition" => "🔥",
        "network-diagnostics-addition" => "🌐",
        "nbt-explorer-addition" => "🧩",
        "github-project-center" => "🐙",
        "world-region-selector" => "🗺",
        "schematic-preview" => "📐",
        "resource-pack-studio" => "🎨",
        "appearance-enhance" => "👤",
        "map-art-studio" => "🖼",
        "music-player" => "♫",
        "media-engine" => "🎬",
        "player-workspace" => "📋",
        "world-generation-analysis" => "🧭",
        "ai-agent-runtime" => "🤖",
        "ecl-ai" => "✦",
        "ecl-multiplayer" => "🔗",
        "shader-studio" => "✨",
        "publisher-trust-database" => "🛡",
        "ecl-browser" => "🧭",
        "recipe-explorer" => "⚒",
        _ => "◆",
    };

    /// <summary>当前真实可用状态；只陈述已核实的能力，不表示“已实现”之外的承诺。</summary>
    public string StatusText { get; }

    /// <summary>若由可选扩展提供，记录其规范扩展 ID；内置工具为 <c>null</c>。</summary>
    public string? AdditionId { get; }

    /// <summary>是否为仅服务于其他扩展的底层依赖包（默认不在工具中心与 Rail 货架突出展示）。</summary>
    public bool IsInternalDependency { get; }

    [ObservableProperty]
    private string _runtimeStatusBadge;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryActionLabel))]
    [NotifyPropertyChangedFor(nameof(NeedsInstallOrEnable))]
    private bool _isAdditionInstalled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryActionLabel))]
    [NotifyPropertyChangedFor(nameof(NeedsInstallOrEnable))]
    private bool _isAdditionEnabled;

    public bool NeedsInstallOrEnable =>
        !string.IsNullOrWhiteSpace(AdditionId) && (!IsAdditionInstalled || !IsAdditionEnabled);

    public string PrimaryActionLabel =>
        string.IsNullOrWhiteSpace(AdditionId)
            ? "打开"
            : IsAdditionInstalled
                ? (IsAdditionEnabled ? "打开" : "去启用")
                : "安装";

    /// <summary>限制、承载位置或后续迁移说明；没有时保持 null，页面不显示空行。</summary>
    public string? Note { get; }

    /// <summary>工具界面的数据上下文；由工具 Entry 自己持有生命周期与订阅。</summary>
    public object Content { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FavoriteButtonText))]
    private bool _isFavorite;

    public string FavoriteButtonText => IsFavorite ? "★ 已收藏" : "☆ 收藏";

    public Task ActivateAsync() => _activateAsync?.Invoke() ?? Task.CompletedTask;
}

/// <summary>工具中心入口来源。新增工具（含未来由 Addition 提供的工具）只在实现处登记一次。</summary>
public interface IToolsCenterCatalog
{
    IReadOnlyList<ToolsCenterTool> GetTools();
}

/// <summary>
/// ECL 原生工具入口。本批只登记已实现且此前由旧「工具箱」承载的能力：
/// 实例引擎工具（Inventory / 快照）与本地诊断；安全扫描的唯一入口是安全中心（B11）。
/// </summary>
/// <remarks>
/// 旧工具箱的「知识浏览」「世界工具」占位卡片按迁移规划 §6.2 #12 下线；
/// 扩展、原版工具与 Appearance Enhance 不在此登记——它们由 Extension 状态与官方目录呈现，
/// 未发布时显示 Planned/不可用，不伪装为可用工具。
/// </remarks>
public sealed class NativeToolsCenterCatalog(
    EngineToolsViewModel engine,
    DiagnosticsViewModel diagnostics,
    VanillaToolkitPageViewModel toolkit,
    DiagnosticEnginePageViewModel diagnosticEngine,
    KnowledgeBasePageViewModel knowledgeBase,
    PerformanceMonitorPageViewModel performanceMonitor,
    PerformanceProfilerPageViewModel performanceProfiler,
    NetworkDiagnosticsPageViewModel networkDiagnostics,
    NbtExplorerPageViewModel nbtExplorer,
    GitHubProjectCenterPageViewModel githubProjectCenter,
    WorldRegionSelectorPageViewModel worldRegionSelector,
    SchematicPreviewPageViewModel schematicPreview,
    ResourcePackStudioPageViewModel resourcePackStudio,
    AppearanceEnhancePageViewModel appearanceEnhance,
    MapArtStudioPageViewModel mapArtStudio,
    MusicPlayerPageViewModel musicPlayer,
    MediaEnginePageViewModel mediaEngine,
    PlayerWorkspacePageViewModel playerWorkspace,
    WorldGenerationAnalysisPageViewModel worldGenerationAnalysis,
    AiAgentRuntimePageViewModel aiAgentRuntime,
    AiPageViewModel ai,
    MultiplayerPageViewModel multiplayer,
    ShaderStudioPageViewModel shaderStudio,
    PublisherTrustDatabasePageViewModel publisherTrustDatabase,
    BrowserPageViewModel browser,
    RecipeExplorerPageViewModel recipeExplorer,
    ILocalizer localizer) : IToolsCenterCatalog
{
    public IReadOnlyList<ToolsCenterTool> GetTools() =>
    [
        new ToolsCenterTool(
            "engine-tools",
            localizer.Get("tools.entry.engine.title"),
            localizer.Get("tools.entry.engine.description"),
            localizer.Get("tools.entry.status.available"),
            localizer.Get("tools.entry.engine.note"),
            engine,
            engine.ActivateAsync),
        new ToolsCenterTool(
            "diagnostics",
            localizer.Get("tools.entry.diagnostics.title"),
            localizer.Get("tools.entry.diagnostics.description"),
            localizer.Get("tools.entry.status.available"),
            localizer.Get("tools.entry.diagnostics.note"),
            diagnostics,
            diagnostics.ActivateAsync),
        new ToolsCenterTool(
            "vanilla-toolkit-data",
            localizer.Get("tools.entry.toolkit.title"),
            localizer.Get("tools.entry.toolkit.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.toolkit.note"),
            toolkit,
            toolkit.ActivateAsync,
            additionId: "ecl.vanilla-toolkit-data"),
        new ToolsCenterTool(
            "vanilla-toolkit",
            "原版规则计算器",
            "提供坐标/区块换算、经验等级计算、铁砧惩罚与版本化指令语法辅助。",
            localizer.Get("tools.entry.status.addition"),
            null,
            toolkit,
            toolkit.ActivateAsync,
            additionId: "ecl.vanilla-toolkit"),
        new ToolsCenterTool(
            "diagnostic-engine-addition",
            localizer.Get("tools.entry.diagnostic-engine.title"),
            localizer.Get("tools.entry.diagnostic-engine.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.diagnostic-engine.note"),
            diagnosticEngine,
            diagnosticEngine.ActivateAsync,
            additionId: "ecl.diagnostic-engine"),
        new ToolsCenterTool(
            "diagnostic-knowledge-base",
            localizer.Get("tools.entry.knowledge-base.title"),
            localizer.Get("tools.entry.knowledge-base.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.knowledge-base.note"),
            knowledgeBase,
            knowledgeBase.ActivateAsync,
            additionId: "ecl.diagnostic-knowledge-base",
            isInternalDependency: true),
        new ToolsCenterTool(
            "performance-monitor-addition",
            localizer.Get("tools.entry.performance-monitor.title"),
            localizer.Get("tools.entry.performance-monitor.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.performance-monitor.note"),
            performanceMonitor,
            performanceMonitor.ActivateAsync,
            additionId: "ecl.performance-monitor"),
        new ToolsCenterTool(
            "performance-profiler-addition",
            localizer.Get("tools.entry.performance-profiler.title"),
            localizer.Get("tools.entry.performance-profiler.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.performance-profiler.note"),
            performanceProfiler,
            performanceProfiler.ActivateAsync,
            additionId: "ecl.performance-profiler"),
        new ToolsCenterTool(
            "network-diagnostics-addition",
            localizer.Get("tools.entry.network-diagnostics.title"),
            localizer.Get("tools.entry.network-diagnostics.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.network-diagnostics.note"),
            networkDiagnostics,
            networkDiagnostics.ActivateAsync,
            additionId: "ecl.network-diagnostics"),
        new ToolsCenterTool(
            "nbt-explorer-addition",
            localizer.Get("tools.entry.nbt-explorer.title"),
            localizer.Get("tools.entry.nbt-explorer.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.nbt-explorer.note"),
            nbtExplorer,
            nbtExplorer.ActivateAsync,
            additionId: "ecl.nbt-explorer"),
        new ToolsCenterTool(
            "github-project-center",
            localizer.Get("tools.entry.github-project-center.title"),
            localizer.Get("tools.entry.github-project-center.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.github-project-center.note"),
            githubProjectCenter,
            githubProjectCenter.ActivateAsync,
            additionId: "ecl.github-project-center"),
        new ToolsCenterTool(
            "world-region-selector",
            localizer.Get("tools.entry.world-region-selector.title"),
            localizer.Get("tools.entry.world-region-selector.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.world-region-selector.note"),
            worldRegionSelector,
            worldRegionSelector.ActivateAsync,
            additionId: "ecl.world-region-selector"),
        new ToolsCenterTool(
            "schematic-preview",
            localizer.Get("tools.entry.schematic-preview.title"),
            localizer.Get("tools.entry.schematic-preview.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.schematic-preview.note"),
            schematicPreview,
            schematicPreview.ActivateAsync,
            additionId: "ecl.schematic-preview"),
        new ToolsCenterTool(
            "resource-pack-studio",
            localizer.Get("tools.entry.resource-pack-studio.title"),
            localizer.Get("tools.entry.resource-pack-studio.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.resource-pack-studio.note"),
            resourcePackStudio,
            resourcePackStudio.ActivateAsync,
            additionId: "ecl.resource-pack-studio"),
        new ToolsCenterTool(
            "appearance-enhance",
            localizer.Get("tools.entry.appearance-enhance.title"),
            localizer.Get("tools.entry.appearance-enhance.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.appearance-enhance.note"),
            appearanceEnhance,
            appearanceEnhance.ActivateAsync,
            additionId: "ecl.appearance-enhance"),
        new ToolsCenterTool(
            "map-art-studio",
            localizer.Get("tools.entry.map-art-studio.title"),
            localizer.Get("tools.entry.map-art-studio.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.map-art-studio.note"),
            mapArtStudio,
            mapArtStudio.ActivateAsync,
            additionId: "ecl.map-art-studio"),
        new ToolsCenterTool(
            "music-player",
            localizer.Get("tools.entry.music-player.title"),
            localizer.Get("tools.entry.music-player.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.music-player.note"),
            musicPlayer,
            musicPlayer.ActivateAsync,
            additionId: "ecl.music-player"),
        new ToolsCenterTool(
            "media-engine",
            localizer.Get("tools.entry.media-engine.title"),
            localizer.Get("tools.entry.media-engine.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.media-engine.note"),
            mediaEngine,
            mediaEngine.ActivateAsync,
            additionId: "ecl.media-engine"),
        new ToolsCenterTool(
            "player-workspace",
            localizer.Get("tools.entry.player-workspace.title"),
            localizer.Get("tools.entry.player-workspace.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.player-workspace.note"),
            playerWorkspace,
            playerWorkspace.ActivateAsync,
            additionId: "ecl.player-workspace"),
        new ToolsCenterTool(
            "world-generation-analysis",
            localizer.Get("tools.entry.world-generation-analysis.title"),
            localizer.Get("tools.entry.world-generation-analysis.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.world-generation-analysis.note"),
            worldGenerationAnalysis,
            worldGenerationAnalysis.ActivateAsync,
            additionId: "ecl.world-generation-analysis"),
        new ToolsCenterTool(
            "ai-agent-runtime",
            localizer.Get("tools.entry.ai-agent-runtime.title"),
            localizer.Get("tools.entry.ai-agent-runtime.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.ai-agent-runtime.note"),
            aiAgentRuntime,
            aiAgentRuntime.ActivateAsync,
            additionId: "ecl.ai-agent-runtime",
            isInternalDependency: true),
        new ToolsCenterTool(
            "ecl-ai",
            localizer.Get("tools.entry.ai.title"),
            localizer.Get("tools.entry.ai.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.ai.note"),
            ai,
            ai.ActivateAsync,
            additionId: "ecl.ai"),
        new ToolsCenterTool(
            "ecl-multiplayer",
            localizer.Get("tools.entry.multiplayer.title"),
            localizer.Get("tools.entry.multiplayer.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.multiplayer.note"),
            multiplayer,
            multiplayer.ActivateAsync,
            additionId: "ecl.multiplayer"),
        new ToolsCenterTool(
            "shader-studio",
            localizer.Get("tools.entry.shader-studio.title"),
            localizer.Get("tools.entry.shader-studio.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.shader-studio.note"),
            shaderStudio,
            shaderStudio.ActivateAsync,
            additionId: "ecl.shader-studio"),
        new ToolsCenterTool(
            "publisher-trust-database",
            localizer.Get("tools.entry.publisher-trust-database.title"),
            localizer.Get("tools.entry.publisher-trust-database.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.publisher-trust-database.note"),
            publisherTrustDatabase,
            publisherTrustDatabase.ActivateAsync,
            additionId: "ecl.publisher-trust-database",
            isInternalDependency: true),
        new ToolsCenterTool(
            "ecl-browser",
            localizer.Get("tools.entry.browser.title"),
            localizer.Get("tools.entry.browser.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.browser.note"),
            browser,
            browser.ActivateAsync,
            additionId: "ecl.browser"),
        new ToolsCenterTool(
            "recipe-explorer",
            localizer.Get("tools.entry.recipe-explorer.title"),
            localizer.Get("tools.entry.recipe-explorer.description"),
            localizer.Get("tools.entry.status.addition"),
            localizer.Get("tools.entry.recipe-explorer.note"),
            recipeExplorer,
            recipeExplorer.ActivateAsync,
            additionId: "ecl.recipe-explorer"),
    ];
}
