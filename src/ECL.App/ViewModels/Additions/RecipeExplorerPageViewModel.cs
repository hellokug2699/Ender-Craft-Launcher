// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Controls.NativeUi;
using Ecl.App.Services;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;
using Microsoft.Extensions.Logging;

namespace Ecl.App.ViewModels;

public sealed record RecipeCategoryItem(
    string CategoryId,
    string DisplayName,
    string LayoutKind,
    int RecipeCount,
    string? CatalystItemId = null,
    ImageSource? IconImage = null)
{
    public string BadgeText => $"{DisplayName} ({RecipeCount})";
    public bool HasIcon => IconImage is not null;
    public string ToolTipText => string.IsNullOrWhiteSpace(CatalystItemId)
        ? $"{DisplayName}（{RecipeCount} 条）"
        : $"{DisplayName}\n催化器：{CatalystItemId}";
}

public sealed record ResourceCostBadgeItem(string Kind, string Label, string AmountText, string? Detail)
{
    public string DisplayText => string.IsNullOrWhiteSpace(Detail)
        ? $"{Label}: {AmountText}"
        : $"{Label}: {AmountText} ({Detail})";
}

public sealed record MachineBlueprintListItem(
    string MachineId,
    string DisplayName,
    int SizeX,
    int SizeY,
    int SizeZ,
    int TotalBlockCount,
    int MaterialKindCount,
    int LinkedRecipeCount,
    bool HasFactory)
{
    public string DimensionText => $"{SizeX}×{SizeY}×{SizeZ} · {TotalBlockCount} 方块";
    public string MetaText => $"{MaterialKindCount} 种方块 · 关联 {LinkedRecipeCount} 条配方{(HasFactory ? " · 支持工厂并行" : string.Empty)}";
}

public sealed record MachineMaterialRow(string BlockId, string DisplayName, int Count, int Stacks, int Remainder)
{
    public string CountText => Stacks > 0
        ? (Remainder > 0 ? $"{Count}（{Stacks} 组 + {Remainder}）" : $"{Count}（{Stacks} 组）")
        : Count.ToString();
}

public sealed record RecipeSlotItem(
    string ItemOrTag,
    string DisplayName,
    int Count,
    string? ChanceText = null,
    ImageSource? IconImage = null)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(ItemOrTag);
    public bool HasIcon => IconImage is not null;

    /// <summary>将物品名称与 ID 合并为干净的单一展示标签：优先本地化名，缺失时美化短名，完整 ID 放入悬停提示。</summary>
    public string CleanDisplayName
    {
        get
        {
            if (IsEmpty)
            {
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(DisplayName) &&
                !string.Equals(DisplayName, ItemOrTag, StringComparison.OrdinalIgnoreCase))
            {
                return DisplayName;
            }

            var raw = ItemOrTag.TrimStart('#');
            var colon = raw.IndexOf(':');
            var shortPart = colon >= 0 && colon < raw.Length - 1 ? raw[(colon + 1)..] : raw;
            return shortPart.Replace('_', ' ');
        }
    }

    public string ShortLabel
    {
        get
        {
            var label = CleanDisplayName;
            if (string.IsNullOrEmpty(label))
            {
                return string.Empty;
            }

            var maxLen = HasIcon ? 6 : 9;
            return label.Length > maxLen ? label[..maxLen] + "…" : label;
        }
    }

    public string CountBadge => Count > 1 ? $"×{Count}" : string.Empty;

    public string ToolTipText => IsEmpty
        ? "空槽位"
        : string.IsNullOrWhiteSpace(ChanceText)
            ? $"{CleanDisplayName}\nID：{ItemOrTag}\n点击查询合成（R）"
            : $"{CleanDisplayName}\nID：{ItemOrTag}\n概率：{ChanceText}\n点击查询合成（R）";
}

public sealed record RecipeCardItem(
    string RecipeId,
    string RecipeType,
    string CategoryDisplayName,
    string LayoutKind,
    bool IsGrid3x3,
    bool IsInWorld,
    string InWorldSummary,
    string SourceBadge,
    string MetaBadge,
    ImageSource? IconImage,
    bool HasMachineBlueprint,
    string? MachineId,
    IReadOnlyList<ResourceCostBadgeItem> ResourceCosts,
    IReadOnlyList<RecipeSlotItem> GridSlots,
    IReadOnlyList<RecipeSlotItem> Inputs,
    IReadOnlyList<RecipeSlotItem> Outputs)
{
    public bool HasIcon => IconImage is not null;
    public bool HasResourceCosts => ResourceCosts.Count > 0;
}

public sealed record VillagerTradeRow(
    string ProfessionName,
    string LevelName,
    string BuyPrimaryName,
    string BuyPrimaryId,
    int BuyPrimaryCount,
    string? BuySecondaryName,
    string? BuySecondaryId,
    int BuySecondaryCount,
    string SellItemName,
    string SellItemId,
    int SellCount,
    string SourceBadge)
{
    public bool HasSecondaryBuy => !string.IsNullOrWhiteSpace(BuySecondaryName) && BuySecondaryCount > 0;
}

public sealed record LootTableRow(string TableId, string Category, string DropsSummary, string SourceKind);

public sealed record RawMaterialRow(string ItemId, string DisplayName, long TotalCount, long Stacks, long Remainder)
{
    public string StackText => Stacks > 0
        ? (Remainder > 0 ? $"{TotalCount}（{Stacks} 组 + {Remainder}）" : $"{TotalCount}（{Stacks} 组）")
        : TotalCount.ToString();
}

public sealed record CraftingStepRow(int StepIndex, string RecipeType, string OutputDisplayName, long CraftsNeeded, long ProducedCount);

public sealed record DimensionCardItem(
    string DimensionId,
    int? DimNumber,
    string DimLabel,
    string DisplayName,
    int MinY,
    int MaxY,
    string SaveFolder,
    int OreCount)
{
    public string YRangeText => $"Y {MinY} .. {MaxY}";
    public string OreCountText => $"{OreCount} 种矿";
}

public sealed record OreGuideItem(
    string OreId,
    string DisplayName,
    string DimensionId,
    string DimBadge,
    string DimensionName,
    int MinY,
    int MaxY,
    int BestY,
    string ShapeLabel,
    int VeinSize,
    string Note,
    string SourceKind,
    double BarLeftWidth,
    double BarFillWidth,
    double BarRightWidth)
{
    public string HeightSummary => $"Y {MinY}..{MaxY} · 最佳 Y={BestY}";
    public string MetaSummary => $"{DimBadge} · {ShapeLabel} · 矿脉≈{VeinSize}";
}

/// <summary>Rank 25: ECL Recipe Explorer（ADR 0077）图形化 JEI/EMI + 矿物分布/维度 DIM 指引页面。</summary>
public sealed partial class RecipeExplorerPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.recipe-explorer");
    private static readonly TimeSpan LargePackBatchTimeout = TimeSpan.FromSeconds(AdditionRuntimeProtocol.LongCommandTimeoutSeconds);
    private readonly IAdditionFeatureService _featureService;
    private readonly IInstanceService _instanceService;
    private readonly ILogger<RecipeExplorerPageViewModel>? _logger;
    private CancellationTokenSource? _indexCts;

    public RecipeExplorerPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer,
        ILogger<RecipeExplorerPageViewModel>? logger = null)
        : base(
            Id,
            localizer.Get("tools.entry.recipe-explorer.title"),
            localizer.Get("tools.entry.recipe-explorer.description"),
            localizer.Get("tools.entry.recipe-explorer.boundary"),
            additions,
            localizer,
            instances,
            logger)
    {
        _featureService = additions;
        _instanceService = instances;
        _logger = logger;
        // 默认保持搜索框为空，避免点击具体机器分类（如模块化机械）时被残留关键词过滤为 0 条。
        PrimaryInput = string.Empty;
        SecondaryInput = "4";

        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.buildIndex"), BuildIndexCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.search"), SearchRecipesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.lookup"), LookupRecipesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.uses"), LookupUsesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.tree"), BuildCraftingTreeCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.oreGuide"), LoadOreAndDimensionGuideCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.villagerTrades"), LoadVillagerTradesCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "物品 ID 或中英文关键词（例如 minecraft:crafting_table / 工作台 / 钻石）";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "合成树目标数量（默认 4）";

    public ObservableCollection<RecipeCategoryItem> Categories { get; } = [];
    public ObservableCollection<RecipeCardItem> RecipeCards { get; } = [];
    public ObservableCollection<VillagerTradeRow> VillagerTrades { get; } = [];
    public ObservableCollection<LootTableRow> LootTables { get; } = [];
    public ObservableCollection<RawMaterialRow> RawMaterials { get; } = [];
    public ObservableCollection<CraftingStepRow> CraftingSteps { get; } = [];
    public ObservableCollection<DimensionCardItem> Dimensions { get; } = [];
    public ObservableCollection<OreGuideItem> OreGuides { get; } = [];
    public ObservableCollection<MachineBlueprintListItem> MachineBlueprints { get; } = [];
    public ObservableCollection<MachineMaterialRow> SelectedMachineMaterials { get; } = [];

    [ObservableProperty]
    private string _machineSearchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedMachineTitle = string.Empty;

    [ObservableProperty]
    private string _selectedMachineId = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastExportedSchematic))]
    private string _lastExportedSchematicPath = string.Empty;

    public bool HasLastExportedSchematic => !string.IsNullOrWhiteSpace(LastExportedSchematicPath);

    /// <summary>由 Shell 注入：一键跳转至投影预览扩展并加载刚刚导出的模块化机械 .nbt 文件。</summary>
    public Action<string, string>? OpenInSchematicPreview { get; set; }

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private string _selectedCategoryId = "all";

    [ObservableProperty]
    private string _selectedDimensionFilter = "all";

    [ObservableProperty]
    private string _versionEraBadge = "等待索引";

    [ObservableProperty]
    private string _indexModeBadge = "未索引";

    [ObservableProperty]
    private string _indexProgressText = string.Empty;

    [ObservableProperty]
    private double _indexProgressPercent;

    [ObservableProperty]
    private bool _isIndexing;

    [ObservableProperty]
    private string _tweakerAdvisory = string.Empty;

    [ObservableProperty]
    private string _oreSearchQuery = string.Empty;

    [ObservableProperty]
    private string _tradeSearchQuery = string.Empty;

    [RelayCommand]
    private void SelectTab(string tabIndexText)
    {
        if (int.TryParse(tabIndexText, out var idx) && idx is >= 0 and <= 4)
        {
            SelectedTabIndex = idx;
            if (idx == 1 && VillagerTrades.Count == 0 && IsReady)
            {
                _ = LoadVillagerTradesAsync();
            }
            else if (idx == 3 && OreGuides.Count == 0 && IsReady)
            {
                _ = LoadOreAndDimensionGuideAsync();
            }
            else if (idx == 4 && MachineBlueprints.Count == 0 && IsReady)
            {
                _ = LoadMachineBlueprintsAsync();
            }
        }
    }

    [RelayCommand]
    private void CancelIndex()
    {
        _indexCts?.Cancel();
    }

    [RelayCommand]
    private async Task BuildIndexAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        if (SelectedInstance is null)
        {
            Status = "请先选择受管理实例以建立配方与矿物索引。";
            return;
        }

        if (IsIndexing)
        {
            return;
        }

        var (mcVer, loader) = await ResolveSelectedInstanceMetadataAsync(SelectedInstance.Id).ConfigureAwait(true);

        _indexCts?.Dispose();
        _indexCts = new CancellationTokenSource();
        var ct = _indexCts.Token;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        IsBusy = true;
        IsIndexing = true;
        IndexProgressPercent = 0;
        IndexProgressText = "正在扫描实例模组列表与整合包配置…";
        TweakerAdvisory = string.Empty;
        _logger?.LogInformation("配方图鉴开始为实例 {Instance}（{McVersion} / {Loader}）构建配方与矿物索引。", SelectedInstance.Name, mcVer, loader);

        try
        {
            var offset = 0;
            // 大型整合包（500+ 模组如 GreedyCraft 2）拆成更细的 12 模组批次，进度更平滑，且每批享受 5 分钟长任务上限。
            const int batchSize = 12;
            var hasMore = true;
            string? lastJson = null;

            while (hasMore)
            {
                ct.ThrowIfCancellationRequested();
                var payload = JsonSerializer.Serialize(new
                {
                    instanceId = SelectedInstance.Id,
                    minecraftVersion = mcVer,
                    loader,
                    vanillaJarRelativePath = ".ecl-vanilla-client.jar",
                    archiveOffset = offset,
                    archiveBatchSize = batchSize,
                });

                var res = await _featureService
                    .ExecuteCommandAsync(Id, "index.build", payload, LargePackBatchTimeout, ct)
                    .ConfigureAwait(true);
                if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
                {
                    Status = $"{res.Error?.Code ?? "recipe_explorer.error"}: {res.Error?.Message ?? "索引失败"}";
                    _logger?.LogWarning("配方图鉴索引失败（实例 {Instance}，偏移 {Offset}）：{Error}", SelectedInstance.Name, offset, Status);
                    return;
                }

                lastJson = res.Value;
                using var doc = JsonDocument.Parse(res.Value);
                var root = doc.RootElement;
                hasMore = root.TryGetProperty("hasMoreArchives", out var hm) && hm.GetBoolean();
                offset = root.TryGetProperty("nextArchiveOffset", out var no) ? no.GetInt32() : offset + batchSize;
                var total = root.TryGetProperty("totalArchiveCount", out var ta) ? Math.Max(1, ta.GetInt32()) : 1;
                var scanned = root.TryGetProperty("scannedArchiveCount", out var sa) ? sa.GetInt32() : 0;
                var recipes = root.TryGetProperty("recipeCount", out var rc) ? rc.GetInt32() : 0;
                var ores = root.TryGetProperty("oreEntryCount", out var oc) ? oc.GetInt32() : 0;
                var era = root.TryGetProperty("versionEra", out var ve) ? ve.GetString() ?? string.Empty : string.Empty;
                var ver = root.TryGetProperty("minecraftVersion", out var mv) ? mv.GetString() ?? mcVer : mcVer;
                var mode = root.TryGetProperty("indexMode", out var im) ? im.GetString() ?? string.Empty : string.Empty;
                var elapsedSec = Math.Max(1, (int)stopwatch.Elapsed.TotalSeconds);

                VersionEraBadge = $"{ver} · {era}";
                IndexModeBadge = mode;
                IndexProgressPercent = Math.Clamp(offset * 100.0 / total, 5, 100);
                IndexProgressText = hasMore
                    ? $"正在分批扫描模组 {Math.Min(offset, total)} / {total} · 已收录 {recipes} 条配方、{ores} 条矿物分布（已用时 {elapsedSec}s）…"
                    : $"索引完成：已扫描 {scanned}/{total} 个归档 · {recipes} 条配方 · {ores} 条矿物分布（模式：{mode}，共耗时 {elapsedSec}s）";

                if (root.TryGetProperty("tweakerAdvisory", out var adv) && adv.ValueKind == JsonValueKind.String)
                {
                    TweakerAdvisory = adv.GetString() ?? string.Empty;
                }
            }

            if (!string.IsNullOrWhiteSpace(lastJson))
            {
                ResultSummary = lastJson;
                Status = IndexProgressText;
                _logger?.LogInformation("配方图鉴索引完成：{Summary}", IndexProgressText);
            }

            await RefreshCategoriesAsync().ConfigureAwait(true);
            await SearchRecipesCoreAsync(string.Empty, "all").ConfigureAwait(true);
            await LoadOreAndDimensionGuideCoreAsync().ConfigureAwait(true);
            await LoadVillagerTradesCoreAsync().ConfigureAwait(true);
            await LoadMachineBlueprintsCoreAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            IndexProgressText = "已取消配方索引扫描。";
            Status = IndexProgressText;
            _logger?.LogInformation("用户取消了配方图鉴索引扫描。");
        }
        finally
        {
            IsIndexing = false;
            IsBusy = false;
            _indexCts?.Dispose();
            _indexCts = null;
        }
    }

    [RelayCommand]
    private async Task ImportRuntimeSnapshotAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        if (SelectedInstance is null)
        {
            Status = "请先选择目标实例，再导入 .ecl/recipe-snapshot.json 运行时快照。";
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _featureService.ExecuteCommandAsync(
                Id,
                "snapshot.import",
                JsonSerializer.Serialize(new { instanceId = SelectedInstance.Id }),
                LargePackBatchTimeout).ConfigureAwait(true);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
            {
                Status = $"未导入 L3 快照（请确认实例目录已生成 .ecl/recipe-snapshot.json）：{res.Error?.Message}";
                _logger?.LogWarning("配方图鉴 L3 快照导入失败（实例 {Instance}）：{Error}", SelectedInstance.Name, res.Error?.Message);
                return;
            }

            ResultSummary = res.Value;
            using var doc = JsonDocument.Parse(res.Value);
            var root = doc.RootElement;
            IndexModeBadge = root.TryGetProperty("indexMode", out var im) ? im.GetString() ?? "Hybrid-L3-RuntimeVerified" : "Hybrid-L3-RuntimeVerified";
            var total = root.TryGetProperty("totalRecipes", out var tr) ? tr.GetInt32() : 0;
            TweakerAdvisory = string.Empty;
            Status = $"已成功应用 L3 运行时配方快照（{IndexModeBadge}），当前共 {total} 条配方。";
            _logger?.LogInformation("配方图鉴已切换到 {Mode}，总计 {Total} 条配方。", IndexModeBadge, total);

            await RefreshCategoriesAsync().ConfigureAwait(true);
            await SearchRecipesCoreAsync(string.Empty, SelectedCategoryId).ConfigureAwait(true);
            await LoadOreAndDimensionGuideCoreAsync().ConfigureAwait(true);
            await LoadVillagerTradesCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SelectCategoryAsync(string categoryId)
    {
        SelectedCategoryId = string.IsNullOrWhiteSpace(categoryId) ? "all" : categoryId;
        if (SelectedCategoryId == "ecl:villager_trading")
        {
            SelectedTabIndex = 1;
            await LoadVillagerTradesAsync().ConfigureAwait(true);
            return;
        }

        if (SelectedCategoryId == "ecl:loot_table")
        {
            SelectedTabIndex = 1;
            await SearchLootTablesAsync().ConfigureAwait(true);
            return;
        }

        SelectedTabIndex = 0;
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        // 点击具体分类标签时直接展示该分类下的全部配方，不被搜索框历史关键词误杀（需按词筛选时再点「搜索」）。
        IsBusy = true;
        try
        {
            await SearchRecipesCoreAsync(string.Empty, SelectedCategoryId).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SearchRecipesAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        IsBusy = true;
        try
        {
            await SearchRecipesCoreAsync(PrimaryInput.Trim(), SelectedCategoryId).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LookupRecipesAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        SelectedTabIndex = 0;
        IsBusy = true;
        try
        {
            var res = await _featureService.ExecuteCommandAsync(
                Id,
                "recipe.lookup",
                JsonSerializer.Serialize(new { itemId = PrimaryInput.Trim() })).ConfigureAwait(true);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
            {
                Status = $"{res.Error?.Code}: {res.Error?.Message}";
                return;
            }

            ResultSummary = res.Value;
            PopulateRecipesFromJson(res.Value, "recipes");
            Status = $"合成查询（R）：找到 {RecipeCards.Count} 条配方。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LookupUsesAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        SelectedTabIndex = 0;
        IsBusy = true;
        try
        {
            var res = await _featureService.ExecuteCommandAsync(
                Id,
                "recipe.uses",
                JsonSerializer.Serialize(new { itemId = PrimaryInput.Trim() })).ConfigureAwait(true);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
            {
                Status = $"{res.Error?.Code}: {res.Error?.Message}";
                return;
            }

            ResultSummary = res.Value;
            PopulateRecipesFromJson(res.Value, "uses");
            Status = $"用途反查（U）：找到 {RecipeCards.Count} 条消耗该物品的配方。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task InspectSlotRecipeAsync(string? itemOrTag)
    {
        if (string.IsNullOrWhiteSpace(itemOrTag))
        {
            return;
        }

        PrimaryInput = itemOrTag.TrimStart('#');
        await LookupRecipesAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task InspectSlotUsesAsync(string? itemOrTag)
    {
        if (string.IsNullOrWhiteSpace(itemOrTag))
        {
            return;
        }

        PrimaryInput = itemOrTag.TrimStart('#');
        await LookupUsesAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task BuildCraftingTreeAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        SelectedTabIndex = 2;
        IsBusy = true;
        try
        {
            var count = int.TryParse(SecondaryInput.Trim(), out var parsed) && parsed > 0 ? parsed : 1;
            var res = await _featureService.ExecuteCommandAsync(
                Id,
                "recipe.tree",
                JsonSerializer.Serialize(new { itemId = PrimaryInput.Trim(), count })).ConfigureAwait(true);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
            {
                Status = $"{res.Error?.Code}: {res.Error?.Message}";
                return;
            }

            ResultSummary = res.Value;
            RawMaterials.Clear();
            CraftingSteps.Clear();
            using var doc = JsonDocument.Parse(res.Value);
            var root = doc.RootElement;
            if (root.TryGetProperty("rawMaterials", out var raws) && raws.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in raws.EnumerateArray())
                {
                    RawMaterials.Add(new RawMaterialRow(
                        r.GetProperty("itemId").GetString() ?? string.Empty,
                        r.GetProperty("displayName").GetString() ?? string.Empty,
                        r.GetProperty("totalCount").GetInt64(),
                        r.GetProperty("stacks").GetInt64(),
                        r.GetProperty("remainder").GetInt64()));
                }
            }

            if (root.TryGetProperty("craftingSteps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            {
                var stepIdx = 1;
                foreach (var s in steps.EnumerateArray())
                {
                    CraftingSteps.Add(new CraftingStepRow(
                        stepIdx++,
                        s.GetProperty("recipeType").GetString() ?? string.Empty,
                        s.GetProperty("outputDisplayName").GetString() ?? string.Empty,
                        s.GetProperty("craftsNeeded").GetInt64(),
                        s.GetProperty("producedCount").GetInt64()));
                }
            }

            Status = $"合成树计算完成：需 {RawMaterials.Count} 种基础原料，共 {CraftingSteps.Count} 步合成。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadVillagerTradesAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        SelectedTabIndex = 1;
        IsBusy = true;
        try
        {
            await LoadVillagerTradesCoreAsync().ConfigureAwait(true);
            await SearchLootTablesCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SearchLootTablesAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        SelectedTabIndex = 1;
        IsBusy = true;
        try
        {
            await SearchLootTablesCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadOreAndDimensionGuideAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        SelectedTabIndex = 3;
        IsBusy = true;
        try
        {
            await LoadOreAndDimensionGuideCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task FilterDimensionAsync(string? dimensionId)
    {
        SelectedDimensionFilter = string.IsNullOrWhiteSpace(dimensionId) ? "all" : dimensionId;
        await LoadOreAndDimensionGuideAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task LoadMachineBlueprintsAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        SelectedTabIndex = 4;
        IsBusy = true;
        try
        {
            await LoadMachineBlueprintsCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task PreviewMachineStructureAsync(string? machineId)
    {
        if (!IsReady || string.IsNullOrWhiteSpace(machineId))
        {
            return;
        }

        SelectedTabIndex = 4;
        IsBusy = true;
        try
        {
            var res = await _featureService.ExecuteCommandAsync(
                Id,
                "machine.preview",
                JsonSerializer.Serialize(new { machineId = machineId.Trim() })).ConfigureAwait(true);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
            {
                Status = $"{res.Error?.Code}: {res.Error?.Message}";
                return;
            }

            ResultSummary = res.Value;
            SelectedMachineMaterials.Clear();
            using var doc = JsonDocument.Parse(res.Value);
            var root = doc.RootElement;
            SelectedMachineId = root.GetProperty("machineId").GetString() ?? machineId;
            SelectedMachineTitle = root.GetProperty("displayName").GetString() ?? machineId;

            if (root.TryGetProperty("materials", out var mats) && mats.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mats.EnumerateArray())
                {
                    SelectedMachineMaterials.Add(new MachineMaterialRow(
                        m.GetProperty("blockId").GetString() ?? string.Empty,
                        m.GetProperty("displayName").GetString() ?? string.Empty,
                        m.GetProperty("count").GetInt32(),
                        m.GetProperty("stacks").GetInt32(),
                        m.GetProperty("remainder").GetInt32()));
                }
            }

            if (root.TryGetProperty("nativeUiDocument", out var uiDoc))
            {
                var parsed = NativeUiValidator.Validate(uiDoc.GetRawText());
                if (parsed.IsSuccess && parsed.Value is not null)
                {
                    NativeUi.ApplyDocument(Id, parsed.Value);
                    HasNativeUiPreview = true;
                }
                else
                {
                    HasNativeUiPreview = false;
                }
            }

            Status = $"已加载多方块结构 3D 预览：{SelectedMachineTitle}（共 {SelectedMachineMaterials.Count} 种建造方块）。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportMachineNbtAsync(string? machineId)
    {
        var target = string.IsNullOrWhiteSpace(machineId) ? SelectedMachineId : machineId;
        if (!IsReady || string.IsNullOrWhiteSpace(target))
        {
            Status = "请先选择一个模块化机器结构再导出 .nbt。";
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _featureService.ExecuteCommandAsync(
                Id,
                "machine.export-nbt",
                JsonSerializer.Serialize(new { machineId = target.Trim() })).ConfigureAwait(true);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
            {
                Status = $"{res.Error?.Code}: {res.Error?.Message}";
                return;
            }

            using var doc = JsonDocument.Parse(res.Value);
            var fileName = doc.RootElement.GetProperty("fileName").GetString();
            var sizeBytes = doc.RootElement.GetProperty("sizeBytes").GetInt32();
            var savedPath = doc.RootElement.GetProperty("savedRelativePath").GetString();
            LastExportedSchematicPath = savedPath ?? string.Empty;
            Status = $"已导出标准投影结构 {fileName}（{sizeBytes} 字节，位于 {savedPath}），可直接点击「在投影预览中打开」查看分层切片。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenExportedInSchematicPreview()
    {
        if (SelectedInstance is null || string.IsNullOrWhiteSpace(LastExportedSchematicPath))
        {
            return;
        }

        OpenInSchematicPreview?.Invoke(SelectedInstance.Id, LastExportedSchematicPath);
    }

    [RelayCommand]
    private Task ShowBridgeSpecAsync() => ExecuteAdditionCommandAsync("bridge.spec", new { }, nativeUiPropertyName: null);

    private async Task<(string McVersion, string Loader)> ResolveSelectedInstanceMetadataAsync(string instanceId)
    {
        try
        {
            var found = await _instanceService.GetAsync(instanceId).ConfigureAwait(true);
            if (found is not null)
            {
                return (
                    string.IsNullOrWhiteSpace(found.GameVersion) ? "1.21.4" : found.GameVersion,
                    string.IsNullOrWhiteSpace(found.Loader) ? "vanilla" : found.Loader);
            }
        }
        catch
        {
        }

        return ("1.21.4", "vanilla");
    }

    private async Task RefreshCategoriesAsync()
    {
        var res = await _featureService.ExecuteCommandAsync(Id, "recipe.categories", "{}").ConfigureAwait(true);
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
        {
            return;
        }

        Categories.Clear();
        using var doc = JsonDocument.Parse(res.Value);
        if (doc.RootElement.TryGetProperty("categories", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var total = 0;
            var items = new List<RecipeCategoryItem>();
            foreach (var c in arr.EnumerateArray())
            {
                var count = c.GetProperty("recipeCount").GetInt32();
                total += count;
                var catalyst = c.TryGetProperty("catalystItemId", out var catEl) && catEl.ValueKind == JsonValueKind.String ? catEl.GetString() : null;
                ImageSource? icon = null;
                if (c.TryGetProperty("iconDataUri", out var iconEl) && iconEl.ValueKind == JsonValueKind.String &&
                    NativeUiMediaParser.TryDecodeDataImage(iconEl.GetString(), out var decodedCategoryIcon))
                {
                    icon = decodedCategoryIcon;
                }

                items.Add(new RecipeCategoryItem(
                    c.GetProperty("categoryId").GetString() ?? string.Empty,
                    c.GetProperty("displayName").GetString() ?? string.Empty,
                    c.GetProperty("layoutKind").GetString() ?? "machine",
                    count,
                    catalyst,
                    icon));
            }

            Categories.Add(new RecipeCategoryItem("all", "全部配方", "all", total));
            foreach (var item in items)
            {
                Categories.Add(item);
            }
        }
    }

    private async Task SearchRecipesCoreAsync(string query, string categoryId)
    {
        var res = await _featureService.ExecuteCommandAsync(
            Id,
            "recipe.search",
            JsonSerializer.Serialize(new { query, recipeType = categoryId, limit = 50 })).ConfigureAwait(true);
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
        {
            Status = $"{res.Error?.Code}: {res.Error?.Message}";
            return;
        }

        ResultSummary = res.Value;
        PopulateRecipesFromJson(res.Value, "recipes");
        Status = $"已加载 {RecipeCards.Count} 条匹配配方。";
    }

    private void PopulateRecipesFromJson(string json, string arrayPropertyName)
    {
        RecipeCards.Clear();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty(arrayPropertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var r in arr.EnumerateArray())
        {
            var recipeId = r.GetProperty("recipeId").GetString() ?? string.Empty;
            var recipeType = r.GetProperty("recipeType").GetString() ?? string.Empty;
            var catName = r.TryGetProperty("categoryDisplayName", out var cn) ? cn.GetString() ?? recipeType : recipeType;
            var layoutKind = r.TryGetProperty("layoutKind", out var lk) ? lk.GetString() ?? "machine" : "machine";
            var sourceKind = r.TryGetProperty("sourceKind", out var sk) ? sk.GetString() ?? string.Empty : string.Empty;

            var gridSlots = new List<RecipeSlotItem>(9);
            if (r.TryGetProperty("gridSlots", out var gs) && gs.ValueKind == JsonValueKind.Array)
            {
                foreach (var cell in gs.EnumerateArray())
                {
                    if (cell.ValueKind == JsonValueKind.Object)
                    {
                        gridSlots.Add(new RecipeSlotItem(
                            cell.GetProperty("itemOrTag").GetString() ?? string.Empty,
                            cell.GetProperty("displayName").GetString() ?? string.Empty,
                            cell.TryGetProperty("count", out var cnt) ? cnt.GetInt32() : 1,
                            ChanceText: null,
                            IconImage: TryDecodeIcon(cell)));
                    }
                    else
                    {
                        gridSlots.Add(new RecipeSlotItem(string.Empty, string.Empty, 0));
                    }
                }
            }

            var inputs = new List<RecipeSlotItem>();
            if (r.TryGetProperty("inputs", out var inArr) && inArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var i in inArr.EnumerateArray())
                {
                    inputs.Add(new RecipeSlotItem(
                        i.GetProperty("itemOrTag").GetString() ?? string.Empty,
                        i.GetProperty("displayName").GetString() ?? string.Empty,
                        i.TryGetProperty("count", out var cnt) ? cnt.GetInt32() : 1,
                        ChanceText: null,
                        IconImage: TryDecodeIcon(i)));
                }
            }

            var outputs = new List<RecipeSlotItem>();
            if (r.TryGetProperty("outputs", out var outArr) && outArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var o in outArr.EnumerateArray())
                {
                    string? chanceText = o.TryGetProperty("chance", out var ch) && ch.ValueKind == JsonValueKind.Number
                        ? $"{ch.GetDouble():P0}"
                        : null;
                    outputs.Add(new RecipeSlotItem(
                        o.GetProperty("itemId").GetString() ?? string.Empty,
                        o.GetProperty("displayName").GetString() ?? string.Empty,
                        o.TryGetProperty("count", out var cnt) ? cnt.GetInt32() : 1,
                        chanceText,
                        TryDecodeIcon(o)));
                }
            }

            var metaParts = new List<string>();
            if (r.TryGetProperty("cookingTime", out var ct) && ct.ValueKind == JsonValueKind.Number)
            {
                metaParts.Add($"{ct.GetInt32()} ticks");
            }

            if (r.TryGetProperty("experience", out var xp) && xp.ValueKind == JsonValueKind.Number)
            {
                metaParts.Add($"{xp.GetDouble():0.##} XP");
            }

            var sourceBadge = sourceKind switch
            {
                "runtime-snapshot" => "L3 快照",
                "modularmachinery-config" => "ModularMachinery",
                "datapack" => "数据包",
                "vanilla-jar" => "原版",
                _ => "模组 JAR",
            };

            ImageSource? iconImage = null;
            if (r.TryGetProperty("iconDataUri", out var iconEl) && iconEl.ValueKind == JsonValueKind.String &&
                NativeUiMediaParser.TryDecodeDataImage(iconEl.GetString(), out var decodedRecipeIcon))
            {
                iconImage = decodedRecipeIcon;
            }

            var inWorldSummary = string.Empty;
            if (r.TryGetProperty("inWorld", out var iw) && iw.ValueKind == JsonValueKind.Object)
            {
                inWorldSummary = iw.TryGetProperty("summary", out var sEl) && sEl.ValueKind == JsonValueKind.String
                    ? sEl.GetString() ?? string.Empty
                    : string.Empty;
            }

            var costs = new List<ResourceCostBadgeItem>();
            if (r.TryGetProperty("resourceCosts", out var rcArr) && rcArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in rcArr.EnumerateArray())
                {
                    var amount = c.TryGetProperty("amount", out var amEl) ? amEl.GetDouble() : 0;
                    var unit = c.TryGetProperty("unit", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() ?? string.Empty : string.Empty;
                    var detail = c.TryGetProperty("detail", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
                    costs.Add(new ResourceCostBadgeItem(
                        c.TryGetProperty("kind", out var kEl) ? kEl.GetString() ?? string.Empty : string.Empty,
                        c.TryGetProperty("label", out var lEl) ? lEl.GetString() ?? string.Empty : string.Empty,
                        string.IsNullOrWhiteSpace(unit) ? $"{amount:N0}" : $"{amount:N0} {unit}",
                        detail));
                }
            }

            var hasMachineBp = r.TryGetProperty("hasMachineBlueprint", out var hmb) && hmb.ValueKind == JsonValueKind.True;
            var machineId = r.TryGetProperty("machineId", out var midEl) && midEl.ValueKind == JsonValueKind.String ? midEl.GetString() : null;

            RecipeCards.Add(new RecipeCardItem(
                recipeId,
                recipeType,
                catName,
                layoutKind,
                IsGrid3x3: layoutKind == "grid3x3" && gridSlots.Count == 9,
                IsInWorld: layoutKind == "in_world" || !string.IsNullOrWhiteSpace(inWorldSummary),
                InWorldSummary: string.IsNullOrWhiteSpace(inWorldSummary) ? catName : inWorldSummary,
                sourceBadge,
                string.Join(" · ", metaParts),
                iconImage,
                hasMachineBp,
                machineId,
                costs,
                gridSlots,
                inputs,
                outputs));
        }
    }

    private static ImageSource? TryDecodeIcon(JsonElement element)
    {
        if (element.TryGetProperty("iconDataUri", out var iconEl) &&
            iconEl.ValueKind == JsonValueKind.String &&
            NativeUiMediaParser.TryDecodeDataImage(iconEl.GetString(), out var decoded))
        {
            return decoded;
        }

        return null;
    }

    private async Task LoadMachineBlueprintsCoreAsync()
    {
        var res = await _featureService.ExecuteCommandAsync(
            Id,
            "machine.list",
            JsonSerializer.Serialize(new { query = MachineSearchQuery.Trim(), limit = 200 })).ConfigureAwait(true);
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
        {
            return;
        }

        MachineBlueprints.Clear();
        using var doc = JsonDocument.Parse(res.Value);
        if (doc.RootElement.TryGetProperty("machines", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr.EnumerateArray())
            {
                MachineBlueprints.Add(new MachineBlueprintListItem(
                    m.GetProperty("machineId").GetString() ?? string.Empty,
                    m.GetProperty("displayName").GetString() ?? string.Empty,
                    m.GetProperty("sizeX").GetInt32(),
                    m.GetProperty("sizeY").GetInt32(),
                    m.GetProperty("sizeZ").GetInt32(),
                    m.GetProperty("totalBlockCount").GetInt32(),
                    m.GetProperty("materialKindCount").GetInt32(),
                    m.GetProperty("linkedRecipeCount").GetInt32(),
                    m.GetProperty("hasFactory").GetBoolean()));
            }
        }
    }

    private async Task LoadVillagerTradesCoreAsync()
    {
        var res = await _featureService.ExecuteCommandAsync(
            Id,
            "villager.trades",
            JsonSerializer.Serialize(new { query = TradeSearchQuery.Trim() })).ConfigureAwait(true);
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
        {
            return;
        }

        VillagerTrades.Clear();
        using var doc = JsonDocument.Parse(res.Value);
        if (doc.RootElement.TryGetProperty("trades", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in arr.EnumerateArray())
            {
                VillagerTrades.Add(new VillagerTradeRow(
                    t.GetProperty("professionName").GetString() ?? string.Empty,
                    t.GetProperty("levelName").GetString() ?? string.Empty,
                    t.GetProperty("buyPrimaryName").GetString() ?? string.Empty,
                    t.GetProperty("buyPrimary").GetString() ?? string.Empty,
                    t.GetProperty("buyPrimaryCount").GetInt32(),
                    t.TryGetProperty("buySecondaryName", out var bs) && bs.ValueKind == JsonValueKind.String ? bs.GetString() : null,
                    t.TryGetProperty("buySecondary", out var bsi) && bsi.ValueKind == JsonValueKind.String ? bsi.GetString() : null,
                    t.TryGetProperty("buySecondaryCount", out var bsc) ? bsc.GetInt32() : 0,
                    t.GetProperty("sellItemName").GetString() ?? string.Empty,
                    t.GetProperty("sellItem").GetString() ?? string.Empty,
                    t.GetProperty("sellCount").GetInt32(),
                    t.GetProperty("sourceKind").GetString() == "runtime-snapshot" ? "L3 快照" : "原版基线"));
            }
        }
    }

    private async Task SearchLootTablesCoreAsync()
    {
        var res = await _featureService.ExecuteCommandAsync(
            Id,
            "loot.search",
            JsonSerializer.Serialize(new { query = TradeSearchQuery.Trim(), limit = 40 })).ConfigureAwait(true);
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
        {
            return;
        }

        LootTables.Clear();
        using var doc = JsonDocument.Parse(res.Value);
        if (doc.RootElement.TryGetProperty("lootTables", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var lt in arr.EnumerateArray())
            {
                var drops = new List<string>();
                if (lt.TryGetProperty("drops", out var dArr) && dArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in dArr.EnumerateArray().Take(6))
                    {
                        drops.Add(d.GetProperty("displayName").GetString() ?? string.Empty);
                    }
                }

                LootTables.Add(new LootTableRow(
                    lt.GetProperty("tableId").GetString() ?? string.Empty,
                    lt.GetProperty("category").GetString() ?? string.Empty,
                    string.Join("、", drops),
                    lt.GetProperty("sourceKind").GetString() ?? string.Empty));
            }
        }
    }

    private async Task LoadOreAndDimensionGuideCoreAsync()
    {
        var dimRes = await _featureService.ExecuteCommandAsync(Id, "dimension.guide", "{}").ConfigureAwait(true);
        if (dimRes.IsSuccess && !string.IsNullOrWhiteSpace(dimRes.Value))
        {
            Dimensions.Clear();
            using var dDoc = JsonDocument.Parse(dimRes.Value);
            if (dDoc.RootElement.TryGetProperty("dimensions", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in arr.EnumerateArray())
                {
                    int? dimNum = d.TryGetProperty("dimNumber", out var dn) && dn.ValueKind == JsonValueKind.Number ? dn.GetInt32() : null;
                    Dimensions.Add(new DimensionCardItem(
                        d.GetProperty("dimensionId").GetString() ?? string.Empty,
                        dimNum,
                        d.GetProperty("dimLabel").GetString() ?? "DIM",
                        d.GetProperty("displayName").GetString() ?? string.Empty,
                        d.GetProperty("minY").GetInt32(),
                        d.GetProperty("maxY").GetInt32(),
                        d.GetProperty("saveFolder").GetString() ?? string.Empty,
                        d.GetProperty("oreCount").GetInt32()));
                }
            }
        }

        var oreRes = await _featureService.ExecuteCommandAsync(
            Id,
            "ore.guide",
            JsonSerializer.Serialize(new
            {
                dimensionId = SelectedDimensionFilter,
                query = OreSearchQuery.Trim(),
            })).ConfigureAwait(true);
        if (!oreRes.IsSuccess || string.IsNullOrWhiteSpace(oreRes.Value))
        {
            return;
        }

        OreGuides.Clear();
        using var oDoc = JsonDocument.Parse(oreRes.Value);
        if (oDoc.RootElement.TryGetProperty("ores", out var oArr) && oArr.ValueKind == JsonValueKind.Array)
        {
            const double chartMinY = -64.0;
            const double chartSpanY = 384.0; // -64 .. 320
            const double barTotalPx = 220.0;

            foreach (var o in oArr.EnumerateArray())
            {
                var minY = o.GetProperty("minY").GetInt32();
                var maxY = o.GetProperty("maxY").GetInt32();
                var bestY = o.GetProperty("bestY").GetInt32();
                var leftFrac = Math.Clamp((minY - chartMinY) / chartSpanY, 0, 1);
                var rightFrac = Math.Clamp((maxY - chartMinY) / chartSpanY, leftFrac + 0.03, 1);
                var leftPx = leftFrac * barTotalPx;
                var fillPx = Math.Max(8, (rightFrac - leftFrac) * barTotalPx);
                var rightPx = Math.Max(0, barTotalPx - leftPx - fillPx);

                int? dimNum = o.TryGetProperty("dimNumber", out var dn) && dn.ValueKind == JsonValueKind.Number ? dn.GetInt32() : null;
                var shape = o.GetProperty("distributionShape").GetString() ?? "uniform";
                OreGuides.Add(new OreGuideItem(
                    o.GetProperty("oreId").GetString() ?? string.Empty,
                    o.GetProperty("displayName").GetString() ?? string.Empty,
                    o.GetProperty("dimensionId").GetString() ?? string.Empty,
                    dimNum.HasValue ? $"DIM {dimNum.Value}" : "Custom DIM",
                    o.GetProperty("dimensionName").GetString() ?? string.Empty,
                    minY,
                    maxY,
                    bestY,
                    shape == "trapezoid" ? "三角峰值分布" : "均匀分布",
                    o.GetProperty("veinSize").GetInt32(),
                    o.GetProperty("note").GetString() ?? string.Empty,
                    o.GetProperty("sourceKind").GetString() ?? string.Empty,
                    leftPx,
                    fillPx,
                    rightPx));
            }
        }

        Status = $"已加载 {Dimensions.Count} 个维度指引与 {OreGuides.Count} 条矿物分布记录。";
    }
}
