// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.RecipeExplorer;

/// <summary>
/// 隔离的 ECL Recipe Explorer 扩展模块（ADR 0077）：
/// 支持全代际版本适配（1.12.2 Cleanroom/Forge ↔ 1.13–1.20.6 ↔ 1.21+ / 26.1+）与 500+ 模组分批增量索引。
/// 融合 L1 离线静态扫描（原版/模组 JAR、数据包、1.12.2 OreDictionary &amp; .lang &amp; CoFH World 矿脉 JSON、战利品表）
/// 与 L3 运行时配方快照桥接（.ecl/recipe-snapshot.json，还原 KubeJS / CraftTweaker / GroovyScript / 动态模组），
/// 提供 JEI 分类与 3×3 有序格网、机器配方、村民交易、战利品表、EMI 递归合成树以及矿物分布 Y 层与维度（DIM）指引。
/// </summary>
public sealed class RecipeExplorerModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string ModuleVersion = "1.2.0";
    public const int SnapshotSchemaVersion = 1;
    public const string DefaultInstanceSnapshotPath = ".ecl/recipe-snapshot.json";
    private const int MaxArchivesToScan = 1200;
    private const int DefaultArchiveBatchSize = 48;
    private const int MaxArchiveBatchSize = 128;
    private const int MaxEntriesPerArchive = 2500;
    private const int MaxEntryBytes = 256 * 1024;
    private const int MaxTreeDepth = 8;

    private RecipeIndexState _index = new();

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteCommandAsync(command, payload, context, cancellationToken).ConfigureAwait(false);
            return new AdditionModuleCommandResult(true, result);
        }
        catch (InvalidOperationException exception)
        {
            var sep = exception.Message.IndexOf(": ", StringComparison.Ordinal);
            var code = sep > 0 ? exception.Message[..sep] : "recipe_explorer.error";
            return new AdditionModuleCommandResult(false, ErrorCode: code, ErrorMessage: exception.Message);
        }
    }

    public async ValueTask<string?> ExecuteCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        return command switch
        {
            "ping" => "pong",
            "status" => BuildStatusJson(context),
            "index.build" => await BuildIndexAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "snapshot.import" => await ImportRuntimeSnapshotAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "bridge.spec" => BuildBridgeSpecJson(),
            "recipe.categories" => ListCategories(),
            "recipe.search" => SearchRecipesAndItems(payload),
            "recipe.lookup" => LookupRecipesForItem(payload),
            "recipe.uses" => LookupUsesForItem(payload),
            "recipe.tree" => BuildCraftingTree(payload),
            "villager.trades" => QueryVillagerTrades(payload),
            "loot.search" => SearchLootTables(payload),
            "ore.guide" => QueryOreGuide(payload),
            "dimension.guide" => QueryDimensionGuide(payload),
            "machine.list" => ListMachineBlueprints(payload),
            "machine.preview" => PreviewMachineBlueprint(payload),
            "machine.export-nbt" => await ExportMachineBlueprintNbtAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiJson(),
            _ => throw new InvalidOperationException($"recipe_explorer.unknown_command: 未知的 Recipe Explorer 命令：{command}"),
        };
    }

    private string BuildStatusJson(AdditionHostContext context) => JsonSerializer.Serialize(new
    {
        additionId = context.Id.Value,
        moduleVersion = ModuleVersion,
        snapshotSchemaVersion = SnapshotSchemaVersion,
        indexMode = _index.Mode,
        instanceId = _index.InstanceId,
        minecraftVersion = _index.MinecraftVersion,
        loader = _index.Loader,
        versionEra = _index.VersionEra,
        recipeCount = _index.Recipes.Count,
        itemNameCount = _index.ItemNames.Count,
        tagCount = _index.Tags.Count,
        villagerTradeCount = _index.VillagerTrades.Count,
        lootTableCount = _index.LootTables.Count,
        oreEntryCount = _index.Ores.Count,
        dimensionCount = _index.Dimensions.Count,
        machineBlueprintCount = _index.Machines.Count,
        catalystIconCount = _index.CategoryIcons.Count,
        scannedArchives = _index.ScannedArchives.Count,
        totalDiscoveredArchives = _index.DiscoveredArchives.Count,
        hasKubeJsScripts = _index.HasKubeJsScripts,
        hasCraftTweakerScripts = _index.HasCraftTweakerScripts,
        hasGroovyScripts = _index.HasGroovyScripts,
        runtimeSnapshotApplied = _index.RuntimeSnapshotApplied,
        removedBySnapshotCount = _index.RemovedBySnapshotCount,
        recipeTypes = _index.Recipes.Values
            .GroupBy(r => r.RecipeType, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(24)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase),
    }, EclJson.Default);

    private async Task<string> BuildIndexAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var req = ParsePayload<BuildIndexRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.InstanceId))
        {
            throw new InvalidOperationException("recipe_explorer.instance_required: 必须提供目标实例 ID（instanceId）。");
        }

        var instanceId = req.InstanceId.Trim();
        var offset = Math.Max(0, req.ArchiveOffset);
        var batchSize = Math.Clamp(req.ArchiveBatchSize <= 0 ? DefaultArchiveBatchSize : req.ArchiveBatchSize, 1, MaxArchiveBatchSize);
        var isNewRun = offset == 0 || !string.Equals(_index.InstanceId, instanceId, StringComparison.Ordinal);

        RecipeIndexState state;
        if (isNewRun)
        {
            var (mcVersion, loader) = await ResolveInstanceVersionInfoAsync(instanceId, req.MinecraftVersion, req.Loader, context, cancellationToken).ConfigureAwait(false);
            var era = DetectVersionEra(mcVersion, loader);
            state = new RecipeIndexState
            {
                InstanceId = instanceId,
                MinecraftVersion = mcVersion,
                Loader = loader,
                VersionEra = era,
                Mode = "Static-L1-Offline",
                IndexedAtUtc = DateTimeOffset.UtcNow,
            };

            SeedBaselineDataForEra(state);
            await DiscoverInstanceSourcesAsync(instanceId, req, state, context, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            state = _index;
        }

        var batch = state.DiscoveredArchives.Skip(offset).Take(batchSize).ToList();
        foreach (var archive in batch)
        {
            await ScanArchiveIntoIndexAsync(instanceId, archive.RelativePath, archive.SourceKind, state, context, cancellationToken).ConfigureAwait(false);
        }

        var nextOffset = offset + batch.Count;
        var hasMore = nextOffset < state.DiscoveredArchives.Count;

        if (!hasMore)
        {
            // 全部归档扫描结束后：解析 1.7.10/1.12.2 真实整合包配置（CoFH World 矿脉、JER world-gen.json、JED dimensions.json、ModularMachinery 配方），并自动合并 L3 运行时快照
            if (state.VersionEra is "Legacy112" or "Legacy1710")
            {
                await ScanCofhWorldConfigsAsync(instanceId, state, context, cancellationToken).ConfigureAwait(false);
                await ScanJerWorldGenAsync(instanceId, state, context, cancellationToken).ConfigureAwait(false);
                await ScanJedDimensionsAsync(instanceId, state, context, cancellationToken).ConfigureAwait(false);
                await ScanModularMachineryRecipesAsync(instanceId, state, context, cancellationToken).ConfigureAwait(false);
                await ScanModularMachineryBlueprintsAsync(instanceId, state, context, cancellationToken).ConfigureAwait(false);
            }

            InferWellKnownModDimensionsFromArchiveNames(state);

            var snapshotPath = string.IsNullOrWhiteSpace(req.SnapshotRelativePath)
                ? DefaultInstanceSnapshotPath
                : req.SnapshotRelativePath.Trim();
            var snapRead = await context.ReadInstanceFileAsync(instanceId, snapshotPath, cancellationToken).ConfigureAwait(false);
            if (snapRead.Success && snapRead.Content is { Length: > 0 })
            {
                ApplyRuntimeSnapshotBytes(snapRead.Content, state, sourceLabel: snapshotPath);
            }

            ResolveAllTags(state);
            LinkOresWithDimensions(state);
            await PersistIndexMetaAsync(state, context, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ResolveAllTags(state);
        }

        _index = state;
        sw.Stop();

        var hasAnyTweaker = state.HasKubeJsScripts || state.HasCraftTweakerScripts || state.HasGroovyScripts;
        return JsonSerializer.Serialize(new
        {
            instanceId = state.InstanceId,
            minecraftVersion = state.MinecraftVersion,
            loader = state.Loader,
            versionEra = state.VersionEra,
            indexMode = state.Mode,
            hasMoreArchives = hasMore,
            archiveOffset = offset,
            nextArchiveOffset = nextOffset,
            totalArchiveCount = state.DiscoveredArchives.Count,
            scannedArchiveCount = state.ScannedArchives.Count,
            skippedArchiveCount = state.SkippedArchiveCount,
            scanElapsedMs = sw.ElapsedMilliseconds,
            recipeCount = state.Recipes.Count,
            itemNameCount = state.ItemNames.Count,
            tagCount = state.Tags.Count,
            villagerTradeCount = state.VillagerTrades.Count,
            lootTableCount = state.LootTables.Count,
            oreEntryCount = state.Ores.Count,
            dimensionCount = state.Dimensions.Count,
            machineBlueprintCount = state.Machines.Count,
            catalystIconCount = state.CategoryIcons.Count,
            hasKubeJsScripts = state.HasKubeJsScripts,
            hasCraftTweakerScripts = state.HasCraftTweakerScripts,
            hasGroovyScripts = state.HasGroovyScripts,
            runtimeSnapshotApplied = state.RuntimeSnapshotApplied,
            removedBySnapshotCount = state.RemovedBySnapshotCount,
            tweakerAdvisory = hasAnyTweaker && !state.RuntimeSnapshotApplied
                ? BuildTweakerAdvisory(state)
                : null,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private async Task<string> ImportRuntimeSnapshotAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ImportSnapshotRequest>(payload);
        byte[] snapshotBytes;
        string sourceLabel;

        if (!string.IsNullOrWhiteSpace(req.SnapshotJson))
        {
            snapshotBytes = Encoding.UTF8.GetBytes(req.SnapshotJson);
            sourceLabel = "inline-runtime-snapshot";
        }
        else if (!string.IsNullOrWhiteSpace(req.InstanceId))
        {
            var rel = string.IsNullOrWhiteSpace(req.RelativePath) ? DefaultInstanceSnapshotPath : req.RelativePath.Trim();
            var read = await context.ReadInstanceFileAsync(req.InstanceId.Trim(), rel, cancellationToken).ConfigureAwait(false);
            if (!read.Success || read.Content is not { Length: > 0 })
            {
                throw new InvalidOperationException($"{read.ErrorCode ?? "recipe_explorer.snapshot_unreadable"}: {read.ErrorMessage ?? "无法读取运行时配方快照。"}");
            }

            snapshotBytes = read.Content;
            sourceLabel = rel;
        }
        else
        {
            throw new InvalidOperationException("recipe_explorer.snapshot_missing: 请提供 snapshotJson 或 instanceId。");
        }

        if (!string.IsNullOrWhiteSpace(req.InstanceId) && string.IsNullOrWhiteSpace(_index.InstanceId))
        {
            _index.InstanceId = req.InstanceId.Trim();
        }

        var stats = ApplyRuntimeSnapshotBytes(snapshotBytes, _index, sourceLabel);
        ResolveAllTags(_index);
        LinkOresWithDimensions(_index);

        try
        {
            var seg = SanitizeFileSegment(string.IsNullOrWhiteSpace(_index.InstanceId) ? "default" : _index.InstanceId);
            await context.WriteSelfDataAsync($"snapshots/{seg}.json", snapshotBytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }

        return JsonSerializer.Serialize(new
        {
            indexMode = _index.Mode,
            runtimeSnapshotApplied = _index.RuntimeSnapshotApplied,
            sourceLabel,
            addedOrUpdatedRecipes = stats.AddedRecipes,
            removedRecipes = stats.RemovedRecipes,
            addedVillagerTrades = stats.AddedTrades,
            addedOres = stats.AddedOres,
            addedDimensions = stats.AddedDimensions,
            totalRecipes = _index.Recipes.Count,
            totalVillagerTrades = _index.VillagerTrades.Count,
            totalOres = _index.Ores.Count,
            totalDimensions = _index.Dimensions.Count,
            totalItemNames = _index.ItemNames.Count,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private static string BuildBridgeSpecJson() => JsonSerializer.Serialize(new
    {
        schemaVersion = SnapshotSchemaVersion,
        defaultInstancePath = DefaultInstanceSnapshotPath,
        supportedEras = new[]
        {
            "Legacy1710 (1.7.10 Forge / NEI / MineTweaker3)",
            "Legacy112 (1.12.2 Forge / Cleanroom / CraftTweaker / GroovyScript / JER / JED)",
            "Modern113To120 (1.13–1.20.6)",
            "Modern121Plus (1.21–26.1+)",
        },
        description = "L3 混合方案运行时快照协议：由游戏端在加载完 MineTweaker3 / CraftTweaker / GroovyScript / KubeJS / 动态模组后导出最终 RecipeManager、VillagerTrades、矿物分布与维度 DIM 表，ECL 离线读取并自动覆盖 L1 静态索引。",
        exporters = new
        {
            forge1710NeiMineTweaker = "scripts/*.zs + NEI dumps（dumps/item.csv、dumps/dimension.csv）合并导出至 .ecl/recipe-snapshot.json；CoFH 矿脉 JSON 由 L1 自动读取",
            cleanroom112GroovyScript = "groovy/postInit/ecl_recipe_snapshot_export.groovy（遍历 CraftingManager.REGISTRY / FurnaceRecipes / OreDictionary / DimensionManager 导出至 .ecl/recipe-snapshot.json；JER world-gen.json、JED dimensions.json、CoFH World 与 ModularMachinery 由 L1 自动直读）",
            forge112CraftTweaker = "scripts/ecl_export_hint.zs（配合 /ct recipes 导出魔改配方至 .ecl/recipe-snapshot.json）",
            modernKubeJs = "kubejs/server_scripts/ecl_recipe_snapshot_export.js（在 ServerEvents.recipes 后将最终配方、移除列表、交易与维度导出至 .ecl/recipe-snapshot.json）",
        },
        sampleSnapshot = new
        {
            schemaVersion = SnapshotSchemaVersion,
            minecraftVersion = "1.12.2",
            loader = "cleanroom",
            removedRecipeIds = new[] { "minecraft:crafting_table" },
            dimensions = new object[]
            {
                new { dimensionId = "twilightforest:twilight_forest", dimNumber = 7, displayName = "暮色森林", minY = 0, maxY = 256, saveFolder = "DIM7/" },
            },
            ores = new object[]
            {
                new { oreId = "thermalfoundation:ore@6", displayName = "铂矿石", dimensionId = "minecraft:overworld", dimNumber = 0, minY = 5, maxY = 30, bestY = 16, distributionShape = "trapezoid", veinSize = 4 },
            },
            villagerTrades = new object[]
            {
                new { profession = "librarian", professionName = "图书管理员", level = 1, buyPrimary = "minecraft:paper", buyPrimaryCount = 24, sellItem = "minecraft:emerald", sellCount = 1 },
            },
            recipes = new object[]
            {
                new
                {
                    recipeId = "crafttweaker:greedy_crafting_table",
                    recipeType = "minecraft:crafting_shaped",
                    pattern = new[] { "PP", "PP" },
                    inputs = new[] { new { itemOrTag = "#ore:plankWood", count = 4, slot = "P" } },
                    outputs = new[] { new { itemId = "minecraft:crafting_table", count = 1 } },
                },
            },
        },
    }, EclJson.Default);

    private string ListCategories()
    {
        var categories = _index.Recipes.Values
            .GroupBy(r => r.RecipeType, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var info = ResolveCategoryMetadata(g.Key);
                var machineId = ExtractModularMachineId(g.Key);
                return new
                {
                    categoryId = g.Key,
                    displayName = info.DisplayName,
                    layoutKind = info.LayoutKind,
                    catalystItemId = info.CatalystItemId,
                    iconDataUri = info.IconDataUri,
                    hasStructureBlueprint = machineId is not null && _index.Machines.ContainsKey(machineId),
                    machineId,
                    recipeCount = g.Count(),
                };
            })
            .OrderByDescending(c => c.recipeCount)
            .ThenBy(c => c.categoryId, StringComparer.Ordinal)
            .ToList();

        if (_index.VillagerTrades.Count > 0)
        {
            categories.Add(new
            {
                categoryId = "ecl:villager_trading",
                displayName = "村民交易",
                layoutKind = "villager",
                catalystItemId = "minecraft:emerald",
                iconDataUri = (string?)null,
                hasStructureBlueprint = false,
                machineId = (string?)null,
                recipeCount = _index.VillagerTrades.Count,
            });
        }

        if (_index.LootTables.Count > 0)
        {
            categories.Add(new
            {
                categoryId = "ecl:loot_table",
                displayName = "战利品 / 掉落表",
                layoutKind = "loot",
                catalystItemId = "minecraft:chest",
                iconDataUri = (string?)null,
                hasStructureBlueprint = false,
                machineId = (string?)null,
                recipeCount = _index.LootTables.Count,
            });
        }

        return JsonSerializer.Serialize(new
        {
            indexMode = _index.Mode,
            versionEra = _index.VersionEra,
            categoryCount = categories.Count,
            categories,
        }, EclJson.Default);
    }

    private string ListMachineBlueprints(string? payload)
    {
        var req = ParsePayload<SearchRequest>(payload);
        var query = req.Query?.Trim() ?? string.Empty;
        var limit = Math.Clamp(req.Limit <= 0 ? 100 : req.Limit, 1, 300);

        var items = _index.Machines.Values
            .Where(m => string.IsNullOrWhiteSpace(query) ||
                        m.MachineId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        m.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(m => new
            {
                m.MachineId,
                m.DisplayName,
                m.ColorHex,
                m.HasFactory,
                m.FactoryOnly,
                m.SizeX,
                m.SizeY,
                m.SizeZ,
                m.TotalBlockCount,
                materialKindCount = m.Materials.Count,
                linkedRecipeCount = _index.Recipes.Values.Count(r => string.Equals(r.RecipeType, $"modularmachinery:{m.MachineId}", StringComparison.OrdinalIgnoreCase)),
                m.SourcePath,
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            query,
            totalMachines = _index.Machines.Count,
            matchCount = items.Length,
            machines = items,
        }, EclJson.Default);
    }

    private string PreviewMachineBlueprint(string? payload)
    {
        var req = ParsePayload<MachineLookupRequest>(payload);
        var machineId = ResolveMachineKey(req.MachineId);
        if (string.IsNullOrWhiteSpace(machineId) || !_index.Machines.TryGetValue(machineId, out var bp))
        {
            throw new InvalidOperationException($"recipe_explorer.machine_not_found: 未找到模块化机器结构：{req.MachineId}。");
        }

        var nativeUi = ModularMachineBlueprintParser.BuildNativeUiVoxelDocument(bp);
        return JsonSerializer.Serialize(new
        {
            bp.MachineId,
            bp.DisplayName,
            bp.ColorHex,
            bp.HasFactory,
            bp.FactoryOnly,
            dimensions = new { x = bp.SizeX, y = bp.SizeY, z = bp.SizeZ },
            bp.TotalBlockCount,
            materials = bp.Materials,
            nativeUiDocument = nativeUi,
        }, EclJson.Default);
    }

    private async Task<string> ExportMachineBlueprintNbtAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<MachineLookupRequest>(payload);
        var machineId = ResolveMachineKey(req.MachineId);
        if (string.IsNullOrWhiteSpace(machineId) || !_index.Machines.TryGetValue(machineId, out var bp))
        {
            throw new InvalidOperationException($"recipe_explorer.machine_not_found: 未找到模块化机器结构：{req.MachineId}。");
        }

        var nbtBytes = ModularMachineBlueprintParser.ExportVanillaStructureNbtBytes(bp);
        var fileName = $"{SanitizeFileSegment(bp.MachineId)}.nbt";
        var selfRelPath = $"schematics/{fileName}";
        try
        {
            await context.WriteSelfDataAsync(selfRelPath, nbtBytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }

        return JsonSerializer.Serialize(new
        {
            bp.MachineId,
            bp.DisplayName,
            fileName,
            format = "vanilla-structure-nbt-gzip",
            sizeBytes = nbtBytes.Length,
            dimensions = new { x = bp.SizeX, y = bp.SizeY, z = bp.SizeZ },
            blockCount = bp.TotalBlockCount,
            paletteCount = bp.Materials.Count,
            savedRelativePath = selfRelPath,
            nbtBase64 = Convert.ToBase64String(nbtBytes),
            schematicPreviewCompatible = true,
        }, EclJson.Default);
    }

    private static string? ResolveMachineKey(string? raw)
    {
        var s = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }

        return s.StartsWith("modularmachinery:", StringComparison.Ordinal)
            ? s["modularmachinery:".Length..]
            : s;
    }

    private static string? ExtractModularMachineId(string recipeType) =>
        recipeType.StartsWith("modularmachinery:", StringComparison.OrdinalIgnoreCase)
            ? recipeType["modularmachinery:".Length..].ToLowerInvariant()
            : null;

    private string SearchRecipesAndItems(string? payload)
    {
        var req = ParsePayload<SearchRequest>(payload);
        var query = req.Query?.Trim() ?? string.Empty;
        var typeFilter = req.RecipeType?.Trim();
        var modFilter = req.ModNamespace?.Trim();
        var limit = Math.Clamp(req.Limit <= 0 ? 40 : req.Limit, 1, 200);

        var matchedRecipes = _index.Recipes.Values
            .Where(r =>
            {
                if (!string.IsNullOrWhiteSpace(typeFilter) &&
                    !string.Equals(typeFilter, "all", StringComparison.OrdinalIgnoreCase) &&
                    !r.RecipeType.Contains(typeFilter, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(modFilter) &&
                    !r.Namespace.Equals(modFilter, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(query))
                {
                    return true;
                }

                if (r.RecipeId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    r.RecipeType.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                return r.Outputs.Any(o => MatchesItemQuery(o.ItemId, query)) ||
                       r.Inputs.Any(i => MatchesItemQuery(i.ItemOrTag, query));
            })
            .OrderByDescending(r => r.SourceKind == "runtime-snapshot")
            .ThenBy(r => r.RecipeId, StringComparer.Ordinal)
            .Take(limit)
            .Select(FormatRecipeView)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            query,
            indexMode = _index.Mode,
            versionEra = _index.VersionEra,
            matchCount = matchedRecipes.Length,
            totalIndexedRecipes = _index.Recipes.Count,
            recipes = matchedRecipes,
            nativeUiDocument = BuildNativeUiObject($"检索「{(string.IsNullOrWhiteSpace(query) ? "*" : query)}」命中 {matchedRecipes.Length} 条配方（总计 {_index.Recipes.Count} 条）"),
        }, EclJson.Default);
    }

    private string LookupRecipesForItem(string? payload)
    {
        var req = ParsePayload<ItemLookupRequest>(payload);
        var targetItem = NormalizeItemId(req.ItemId);
        if (string.IsNullOrWhiteSpace(targetItem))
        {
            throw new InvalidOperationException("recipe_explorer.item_required: 必须提供要查询合成配方的物品 ID（itemId）。");
        }

        var recipes = _index.Recipes.Values
            .Where(r => r.Outputs.Any(o => MatchesTargetItemId(o.ItemId, targetItem)))
            .OrderByDescending(r => r.SourceKind == "runtime-snapshot")
            .ThenBy(r => r.RecipeId, StringComparer.Ordinal)
            .Take(100)
            .Select(FormatRecipeView)
            .ToArray();

        var matchingTrades = _index.VillagerTrades
            .Where(t => MatchesTargetItemId(t.SellItem, targetItem))
            .Take(20)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            action = "lookup-recipes",
            itemId = targetItem,
            displayName = GetItemDisplayName(targetItem),
            indexMode = _index.Mode,
            recipeCount = recipes.Length,
            recipes,
            villagerTradeCount = matchingTrades.Length,
            villagerTrades = matchingTrades,
            nativeUiDocument = BuildNativeUiObject($"物品 {GetItemDisplayName(targetItem)} ({targetItem}) 共有 {recipes.Length} 条合成配方、{matchingTrades.Length} 条村民交易"),
        }, EclJson.Default);
    }

    private string LookupUsesForItem(string? payload)
    {
        var req = ParsePayload<ItemLookupRequest>(payload);
        var targetItem = NormalizeItemId(req.ItemId);
        if (string.IsNullOrWhiteSpace(targetItem))
        {
            throw new InvalidOperationException("recipe_explorer.item_required: 必须提供要反查用途的物品 ID（itemId）。");
        }

        var containingTags = _index.ResolvedTags
            .Where(kv => kv.Value.Contains(targetItem) || kv.Value.Contains(StripMetadataSuffix(targetItem)))
            .Select(kv => "#" + kv.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var uses = _index.Recipes.Values
            .Where(r => r.Inputs.Any(i =>
                MatchesTargetItemId(i.ItemOrTag, targetItem) ||
                containingTags.Contains(i.ItemOrTag)))
            .OrderByDescending(r => r.SourceKind == "runtime-snapshot")
            .ThenBy(r => r.RecipeId, StringComparer.Ordinal)
            .Take(100)
            .Select(FormatRecipeView)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            action = "lookup-uses",
            itemId = targetItem,
            displayName = GetItemDisplayName(targetItem),
            matchedTags = containingTags.OrderBy(t => t, StringComparer.Ordinal).ToArray(),
            indexMode = _index.Mode,
            useCount = uses.Length,
            uses,
            nativeUiDocument = BuildNativeUiObject($"物品 {GetItemDisplayName(targetItem)} ({targetItem}) 可用于 {uses.Length} 条配方（匹配 {containingTags.Count} 个标签/矿辞）"),
        }, EclJson.Default);
    }

    private string BuildCraftingTree(string? payload)
    {
        var req = ParsePayload<CraftingTreeRequest>(payload);
        var targetItem = NormalizeItemId(req.ItemId);
        if (string.IsNullOrWhiteSpace(targetItem))
        {
            throw new InvalidOperationException("recipe_explorer.item_required: 必须提供合成树目标物品 ID（itemId）。");
        }

        var desiredCount = Math.Clamp(req.Count <= 0 ? 1 : req.Count, 1, 100_000);
        var rawMaterials = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var steps = new List<CraftingStepSummary>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rootNode = ExpandTreeNode(targetItem, desiredCount, depth: 0, visiting, rawMaterials, steps);

        var rawList = rawMaterials
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new
            {
                itemId = kv.Key,
                displayName = GetItemDisplayName(kv.Key),
                totalCount = kv.Value,
                stacks = kv.Value / 64,
                remainder = kv.Value % 64,
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            targetItemId = targetItem,
            targetDisplayName = GetItemDisplayName(targetItem),
            desiredCount,
            indexMode = _index.Mode,
            rawMaterialCount = rawList.Length,
            rawMaterials = rawList,
            craftingStepCount = steps.Count,
            craftingSteps = steps,
            tree = rootNode,
            nativeUiDocument = BuildNativeUiObject($"合成 {GetItemDisplayName(targetItem)} ×{desiredCount}：需 {rawList.Length} 种基础原料，共 {steps.Count} 步合成"),
        }, EclJson.Default);
    }

    private string QueryVillagerTrades(string? payload)
    {
        EnsureBaselineSeeded();
        var req = ParsePayload<VillagerTradeQueryRequest>(payload);
        var prof = req.Profession?.Trim();
        var query = req.Query?.Trim();

        var trades = _index.VillagerTrades
            .Where(t =>
            {
                if (!string.IsNullOrWhiteSpace(prof) && !string.Equals(prof, "all", StringComparison.OrdinalIgnoreCase) &&
                    !t.Profession.Contains(prof, StringComparison.OrdinalIgnoreCase) &&
                    !t.ProfessionName.Contains(prof, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(query))
                {
                    return true;
                }

                return t.ProfessionName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                       MatchesItemQuery(t.BuyPrimary, query) ||
                       (!string.IsNullOrWhiteSpace(t.BuySecondary) && MatchesItemQuery(t.BuySecondary, query)) ||
                       MatchesItemQuery(t.SellItem, query);
            })
            .OrderBy(t => t.Profession, StringComparer.Ordinal)
            .ThenBy(t => t.Level)
            .Take(120)
            .Select(t => new
            {
                t.Profession,
                t.ProfessionName,
                t.Level,
                levelName = FormatVillagerLevel(t.Level),
                t.BuyPrimary,
                buyPrimaryName = GetItemDisplayName(t.BuyPrimary),
                t.BuyPrimaryCount,
                t.BuySecondary,
                buySecondaryName = string.IsNullOrWhiteSpace(t.BuySecondary) ? null : GetItemDisplayName(t.BuySecondary),
                t.BuySecondaryCount,
                t.SellItem,
                sellItemName = GetItemDisplayName(t.SellItem),
                t.SellCount,
                t.SourceKind,
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            versionEra = _index.VersionEra,
            tradeCount = trades.Length,
            professions = _index.VillagerTrades
                .GroupBy(t => t.Profession, StringComparer.OrdinalIgnoreCase)
                .Select(g => new { profession = g.Key, professionName = g.First().ProfessionName, count = g.Count() })
                .OrderBy(p => p.profession, StringComparer.Ordinal)
                .ToArray(),
            trades,
        }, EclJson.Default);
    }

    private string SearchLootTables(string? payload)
    {
        var req = ParsePayload<SearchRequest>(payload);
        var query = req.Query?.Trim() ?? string.Empty;
        var limit = Math.Clamp(req.Limit <= 0 ? 40 : req.Limit, 1, 200);

        var matched = _index.LootTables.Values
            .Where(lt => string.IsNullOrWhiteSpace(query) ||
                         lt.TableId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                         lt.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                         lt.Drops.Any(d => MatchesItemQuery(d.ItemId, query)))
            .OrderBy(lt => lt.TableId, StringComparer.Ordinal)
            .Take(limit)
            .Select(lt => new
            {
                lt.TableId,
                lt.Category,
                lt.SourceKind,
                drops = lt.Drops.Select(d => new
                {
                    d.ItemId,
                    displayName = GetItemDisplayName(d.ItemId),
                    d.Weight,
                    d.MinCount,
                    d.MaxCount,
                }).ToArray(),
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            query,
            matchCount = matched.Length,
            totalLootTables = _index.LootTables.Count,
            lootTables = matched,
        }, EclJson.Default);
    }

    private string QueryOreGuide(string? payload)
    {
        EnsureBaselineSeeded();
        var req = ParsePayload<OreGuideRequest>(payload);
        var query = req.Query?.Trim();
        var dimFilter = req.DimensionId?.Trim();

        var ores = _index.Ores.Values
            .Where(o =>
            {
                if (req.DimNumber.HasValue && o.DimNumber != req.DimNumber.Value)
                {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(dimFilter) &&
                    !string.Equals(dimFilter, "all", StringComparison.OrdinalIgnoreCase) &&
                    !o.DimensionId.Contains(dimFilter, StringComparison.OrdinalIgnoreCase) &&
                    !o.DimensionName.Contains(dimFilter, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(query))
                {
                    return true;
                }

                return o.OreId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                       o.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                       o.DimensionName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                       (o.DimNumber.HasValue && $"DIM {o.DimNumber.Value}".Contains(query, StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(o => o.DimNumber ?? 9999)
            .ThenBy(o => o.BestY)
            .ThenBy(o => o.DisplayName, StringComparer.Ordinal)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            minecraftVersion = _index.MinecraftVersion,
            versionEra = _index.VersionEra,
            oreCount = ores.Length,
            ores,
            dimensions = _index.Dimensions.Values.OrderBy(d => d.DimNumber ?? 9999).ThenBy(d => d.DimensionId, StringComparer.Ordinal).ToArray(),
        }, EclJson.Default);
    }

    private string QueryDimensionGuide(string? payload)
    {
        EnsureBaselineSeeded();
        var req = ParsePayload<DimensionGuideRequest>(payload);
        var query = req.Query?.Trim();

        var dims = _index.Dimensions.Values
            .Where(d => string.IsNullOrWhiteSpace(query) ||
                        d.DimensionId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        d.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        (d.DimNumber.HasValue && $"DIM {d.DimNumber.Value}".Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(d => d.DimNumber ?? 9999)
            .ThenBy(d => d.DimensionId, StringComparer.Ordinal)
            .Select(d => new
            {
                d.DimensionId,
                d.DimNumber,
                dimLabel = d.DimNumber.HasValue ? $"DIM {d.DimNumber.Value}" : "Custom DIM",
                d.DisplayName,
                d.MinY,
                d.MaxY,
                d.SaveFolder,
                d.SourceKind,
                oreCount = _index.Ores.Values.Count(o => string.Equals(o.DimensionId, d.DimensionId, StringComparison.OrdinalIgnoreCase)),
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            minecraftVersion = _index.MinecraftVersion,
            versionEra = _index.VersionEra,
            dimensionCount = dims.Length,
            dimensions = dims,
        }, EclJson.Default);
    }

    private void EnsureBaselineSeeded()
    {
        if (_index.Dimensions.Count == 0 || _index.Ores.Count == 0 || _index.VillagerTrades.Count == 0)
        {
            SeedBaselineDataForEra(_index);
            LinkOresWithDimensions(_index);
        }
    }

    private static async Task<(string McVersion, string Loader)> ResolveInstanceVersionInfoAsync(
        string instanceId,
        string? explicitVersion,
        string? explicitLoader,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var version = explicitVersion?.Trim();
        var loader = explicitLoader?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(loader))
        {
            var list = await context.ListManagedInstancesAsync(cancellationToken).ConfigureAwait(false);
            if (list.Success)
            {
                var found = list.Instances.FirstOrDefault(i => string.Equals(i.Id, instanceId, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                {
                    version ??= found.GameVersion;
                    loader ??= found.Loader?.ToLowerInvariant();
                }
            }
        }

        return (string.IsNullOrWhiteSpace(version) ? "1.21.4" : version, string.IsNullOrWhiteSpace(loader) ? "vanilla" : loader);
    }

    public static string DetectVersionEra(string? minecraftVersion, string? loader)
    {
        var v = minecraftVersion?.Trim() ?? string.Empty;
        var l = loader?.Trim().ToLowerInvariant() ?? string.Empty;
        if (v.StartsWith("1.7", StringComparison.Ordinal) || v.StartsWith("1.6", StringComparison.Ordinal))
        {
            return "Legacy1710";
        }

        if (l.Contains("cleanroom", StringComparison.Ordinal) || v.StartsWith("1.12", StringComparison.Ordinal) ||
            v.StartsWith("1.11", StringComparison.Ordinal) || v.StartsWith("1.10", StringComparison.Ordinal) ||
            v.StartsWith("1.9", StringComparison.Ordinal) || v.StartsWith("1.8", StringComparison.Ordinal))
        {
            return "Legacy112";
        }

        if (v.StartsWith("1.21", StringComparison.Ordinal) || v.StartsWith("26.", StringComparison.Ordinal))
        {
            return "Modern121Plus";
        }

        if (v.StartsWith("1.13", StringComparison.Ordinal) || v.StartsWith("1.14", StringComparison.Ordinal) ||
            v.StartsWith("1.15", StringComparison.Ordinal) || v.StartsWith("1.16", StringComparison.Ordinal) ||
            v.StartsWith("1.17", StringComparison.Ordinal) || v.StartsWith("1.18", StringComparison.Ordinal) ||
            v.StartsWith("1.19", StringComparison.Ordinal) || v.StartsWith("1.20", StringComparison.Ordinal))
        {
            return "Modern113To120";
        }

        return "Modern121Plus";
    }

    private static bool IsPre118OreHeightModel(string? minecraftVersion, string versionEra)
    {
        if (versionEra is "Legacy112" or "Legacy1710")
        {
            return true;
        }

        var v = minecraftVersion?.Trim() ?? string.Empty;
        return v.StartsWith("1.13", StringComparison.Ordinal) || v.StartsWith("1.14", StringComparison.Ordinal) ||
               v.StartsWith("1.15", StringComparison.Ordinal) || v.StartsWith("1.16", StringComparison.Ordinal) ||
               v.StartsWith("1.17", StringComparison.Ordinal);
    }

    private static void SeedBaselineDataForEra(RecipeIndexState state)
    {
        var legacyHeight = IsPre118OreHeightModel(state.MinecraftVersion, state.VersionEra);

        // 1. 原版核心维度 + DIM 映射
        state.Dimensions["minecraft:overworld"] = new DimensionEntry("minecraft:overworld", 0, "主世界 (Overworld)", legacyHeight ? 0 : -64, legacyHeight ? 256 : 320, "region/", "vanilla-baseline");
        state.Dimensions["minecraft:the_nether"] = new DimensionEntry("minecraft:the_nether", -1, "下界 (The Nether)", 0, 128, "DIM-1/", "vanilla-baseline");
        state.Dimensions["minecraft:the_end"] = new DimensionEntry("minecraft:the_end", 1, "末地 (The End)", 0, 256, "DIM1/", "vanilla-baseline");

        // 2. 1.7.10 / 1.12.2 常用 OreDictionary 基准映射（不覆盖真实扫描到的标签）
        if (state.VersionEra is "Legacy112" or "Legacy1710")
        {
            AddDefaultTag(state, "ore:plankwood", ["minecraft:planks", "minecraft:oak_planks"]);
            AddDefaultTag(state, "ore:logwood", ["minecraft:log", "minecraft:oak_log"]);
            AddDefaultTag(state, "ore:stickwood", ["minecraft:stick"]);
            AddDefaultTag(state, "ore:ingotiron", ["minecraft:iron_ingot"]);
            AddDefaultTag(state, "ore:ingotgold", ["minecraft:gold_ingot"]);
            AddDefaultTag(state, "ore:gemdiamond", ["minecraft:diamond"]);
            AddDefaultTag(state, "ore:dustredstone", ["minecraft:redstone"]);
            AddDefaultTag(state, "ore:cobblestone", ["minecraft:cobblestone"]);
            AddDefaultTag(state, "ore:stone", ["minecraft:stone"]);
        }

        // 3. 版本化原版矿物分布基线（1.12.2–1.17.1 vs 1.18–26.1+）
        if (legacyHeight)
        {
            AddOre(state, new OreDistributionEntry("minecraft:diamond_ore", "钻石矿石", "minecraft:overworld", 0, "主世界 (Overworld)", 1, 15, 11, "uniform", 8, "主世界基岩上方 1–15 层，推荐 Y=11（避开 Y=10 岩浆湖）", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:iron_ore", "铁矿石", "minecraft:overworld", 0, "主世界 (Overworld)", 1, 63, 32, "uniform", 9, "主世界 1–63 层均匀分布", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:gold_ore", "金矿石", "minecraft:overworld", 0, "主世界 (Overworld)", 1, 31, 16, "uniform", 9, "常规群系 1–31 层；恶地（Mesa）扩展至 Y=79", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:redstone_ore", "红石矿石", "minecraft:overworld", 0, "主世界 (Overworld)", 1, 15, 11, "uniform", 8, "主世界 1–15 层均匀分布", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:lapis_ore", "青金石矿石", "minecraft:overworld", 0, "主世界 (Overworld)", 0, 31, 15, "trapezoid", 7, "三角分布，Y=15 密度最高", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:coal_ore", "煤矿石", "minecraft:overworld", 0, "主世界 (Overworld)", 1, 127, 48, "uniform", 17, "主世界 1–127 层大矿脉分布", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:emerald_ore", "绿宝石矿石", "minecraft:overworld", 0, "主世界 (Overworld)", 4, 31, 16, "uniform", 1, "仅限山地（Extreme Hills）单格生成", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:quartz_ore", "下界石英矿石", "minecraft:the_nether", -1, "下界 (The Nether)", 10, 117, 60, "uniform", 14, "下界 10–117 层广泛分布", "vanilla-baseline"));
        }
        else
        {
            AddOre(state, new OreDistributionEntry("minecraft:diamond_ore", "钻石矿石 / 深层钻石矿", "minecraft:overworld", 0, "主世界 (Overworld)", -64, 16, -59, "trapezoid", 8, "1.18+ 三角分布越深越密，推荐 Y=-59 鱼骨挖矿（暴露空气剔除率高）", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:iron_ore#low", "铁矿石（地下中层）", "minecraft:overworld", 0, "主世界 (Overworld)", -24, 56, 16, "trapezoid", 9, "常规地下三角分布，Y=16 峰值最高", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:iron_ore#mountain", "铁矿石（高山富矿层）", "minecraft:overworld", 0, "主世界 (Overworld)", 80, 320, 232, "trapezoid", 9, "高山露天富集层，Y=232 峰值最高", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:copper_ore", "铜矿石", "minecraft:overworld", 0, "主世界 (Overworld)", -16, 112, 48, "trapezoid", 10, "Y=48 峰值最高；溶洞群系矿脉显著增大", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:gold_ore", "金矿石 / 深层金矿", "minecraft:overworld", 0, "主世界 (Overworld)", -64, 32, -16, "trapezoid", 9, "Y=-16 峰值最高；恶地群系 Y=32..256 额外大量生成", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:redstone_ore", "红石矿石 / 深层红石矿", "minecraft:overworld", 0, "主世界 (Overworld)", -64, 15, -59, "trapezoid", 8, "深板岩层 Y=-59 附近密度最高", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:lapis_ore", "青金石矿石 / 深层青金石", "minecraft:overworld", 0, "主世界 (Overworld)", -64, 64, 0, "trapezoid", 7, "Y=0 峰值最高（封闭矿脉暴露空气不生成）", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:coal_ore", "煤矿石", "minecraft:overworld", 0, "主世界 (Overworld)", 0, 320, 96, "trapezoid", 17, "Y=96 与山地高层最丰富（Y<0 不生成）", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:emerald_ore", "绿宝石矿石", "minecraft:overworld", 0, "主世界 (Overworld)", -16, 320, 236, "trapezoid", 3, "仅限山地/风袭丘陵，海拔越高越密（峰值 Y=236）", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:ancient_debris", "远古残骸", "minecraft:the_nether", -1, "下界 (The Nether)", 8, 119, 15, "trapezoid", 3, "下界 Y=15 峰值最高，不暴露在空气中", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:nether_gold_ore", "下界金矿石", "minecraft:the_nether", -1, "下界 (The Nether)", 10, 117, 64, "uniform", 10, "下界 10–117 层均匀分布", "vanilla-baseline"));
            AddOre(state, new OreDistributionEntry("minecraft:nether_quartz_ore", "下界石英矿石", "minecraft:the_nether", -1, "下界 (The Nether)", 10, 117, 64, "uniform", 14, "下界 10–117 层均匀分布", "vanilla-baseline"));
        }

        // 4. 村民交易基线（区分 1.12.2 传统职业 vs 1.14+ 村庄与掠夺体系）
        if (state.VillagerTrades.Count == 0)
        {
            SeedBaselineVillagerTrades(state);
        }
    }

    private static void SeedBaselineVillagerTrades(RecipeIndexState state)
    {
        state.VillagerTrades.AddRange(
        [
            new VillagerTradeEntry("farmer", "农民", 1, "minecraft:wheat", 20, null, 0, "minecraft:emerald", 1, "vanilla-baseline"),
            new VillagerTradeEntry("farmer", "农民", 2, "minecraft:pumpkin", 6, null, 0, "minecraft:emerald", 1, "vanilla-baseline"),
            new VillagerTradeEntry("farmer", "农民", 4, "minecraft:emerald", 3, null, 0, "minecraft:golden_carrot", 3, "vanilla-baseline"),
            new VillagerTradeEntry("librarian", "图书管理员", 1, "minecraft:paper", 24, null, 0, "minecraft:emerald", 1, "vanilla-baseline"),
            new VillagerTradeEntry("librarian", "图书管理员", 1, "minecraft:emerald", 16, "minecraft:book", 1, "minecraft:enchanted_book", 1, "vanilla-baseline"),
            new VillagerTradeEntry("librarian", "图书管理员", 5, "minecraft:emerald", 20, null, 0, "minecraft:name_tag", 1, "vanilla-baseline"),
            new VillagerTradeEntry("armorer", "盔甲匠", 1, "minecraft:coal", 15, null, 0, "minecraft:emerald", 1, "vanilla-baseline"),
            new VillagerTradeEntry("armorer", "盔甲匠", 5, "minecraft:emerald", 24, null, 0, "minecraft:diamond_chestplate", 1, "vanilla-baseline"),
            new VillagerTradeEntry("toolsmith", "工具匠", 2, "minecraft:iron_ingot", 4, null, 0, "minecraft:emerald", 1, "vanilla-baseline"),
            new VillagerTradeEntry("toolsmith", "工具匠", 5, "minecraft:emerald", 18, null, 0, "minecraft:diamond_pickaxe", 1, "vanilla-baseline"),
            new VillagerTradeEntry("weaponsmith", "武器匠", 5, "minecraft:emerald", 17, null, 0, "minecraft:diamond_sword", 1, "vanilla-baseline"),
            new VillagerTradeEntry("cleric", "牧师", 1, "minecraft:rotten_flesh", 32, null, 0, "minecraft:emerald", 1, "vanilla-baseline"),
            new VillagerTradeEntry("cleric", "牧师", 4, "minecraft:emerald", 5, null, 0, "minecraft:ender_pearl", 1, "vanilla-baseline"),
            new VillagerTradeEntry("fletcher", "制箭师", 1, "minecraft:stick", 32, null, 0, "minecraft:emerald", 1, "vanilla-baseline"),
            new VillagerTradeEntry("mason", "石匠", 1, "minecraft:clay_ball", 10, null, 0, "minecraft:emerald", 1, "vanilla-baseline"),
        ]);

        if (state.VersionEra is not ("Legacy112" or "Legacy1710"))
        {
            state.VillagerTrades.Add(new VillagerTradeEntry("wandering_trader", "流浪商人", 1, "minecraft:emerald", 5, null, 0, "minecraft:nautilus_shell", 1, "vanilla-baseline"));
        }
    }

    private static async Task DiscoverInstanceSourcesAsync(
        string instanceId,
        BuildIndexRequest req,
        RecipeIndexState state,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(req.VanillaJarRelativePath))
        {
            state.DiscoveredArchives.Add(new ArchiveTarget(req.VanillaJarRelativePath.Trim(), "vanilla-jar"));
        }

        // 1. 扫描 mods/*.jar（兼容 500+ 模组大型整合包如 GreedyCraft 2）
        var modsListing = await context.ListInstanceDirectoryAsync(instanceId, "mods", MaxArchivesToScan, cancellationToken).ConfigureAwait(false);
        if (modsListing.Success)
        {
            foreach (var entry in modsListing.Entries
                .Where(e => !e.IsDirectory && e.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                state.DiscoveredArchives.Add(new ArchiveTarget(entry.RelativePath, "mod-jar"));
            }
        }

        // 2. 扫描存档数据包 saves/<world>/datapacks/*.zip
        if (!string.IsNullOrWhiteSpace(req.WorldName))
        {
            var dpDir = $"saves/{req.WorldName.Trim()}/datapacks";
            var dpListing = await context.ListInstanceDirectoryAsync(instanceId, dpDir, 128, cancellationToken).ConfigureAwait(false);
            if (dpListing.Success)
            {
                foreach (var entry in dpListing.Entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                {
                    state.DiscoveredArchives.Add(new ArchiveTarget(entry.RelativePath, "datapack"));
                }
            }
        }

        // 3. 检测三大魔改脚本体系（KubeJS / CraftTweaker 含嵌套子目录 / Cleanroom GroovyScript）
        var kubeListing = await context.ListInstanceDirectoryAsync(instanceId, "kubejs/server_scripts", 64, cancellationToken).ConfigureAwait(false);
        state.HasKubeJsScripts = kubeListing.Success && kubeListing.Entries.Count > 0;

        var ctListing = await context.ListInstanceDirectoryAsync(instanceId, "scripts", 128, cancellationToken).ConfigureAwait(false);
        state.HasCraftTweakerScripts = ctListing.Success &&
            ctListing.Entries.Any(e => e.IsDirectory || e.Name.EndsWith(".zs", StringComparison.OrdinalIgnoreCase));

        var groovyListing = await context.ListInstanceDirectoryAsync(instanceId, "groovy/postInit", 64, cancellationToken).ConfigureAwait(false);
        state.HasGroovyScripts = groovyListing.Success && groovyListing.Entries.Count > 0;
    }

    private async Task ScanArchiveIntoIndexAsync(
        string instanceId,
        string archiveRelPath,
        string sourceKind,
        RecipeIndexState index,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var listing = await context.ExecuteArchiveOperationAsync(
            new AdditionArchiveRequest("list", "instance", instanceId, archiveRelPath),
            cancellationToken).ConfigureAwait(false);
        if (!listing.Success || string.IsNullOrWhiteSpace(listing.PayloadJson))
        {
            index.SkippedArchiveCount++;
            return;
        }

        var relevantEntries = new List<string>();
        var constantsPaths = new List<string>();
        var catalystTextures = new List<(string EntryPath, IReadOnlyList<string> Categories)>();
        using (var doc = JsonDocument.Parse(listing.PayloadJson))
        {
            foreach (var item in doc.RootElement.GetProperty("entries").EnumerateArray())
            {
                if (item.GetProperty("isDirectory").GetBoolean())
                {
                    continue;
                }

                var rel = (item.GetProperty("relativePath").GetString() ?? string.Empty).Replace('\\', '/');
                if (rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    var matchedCats = CategoryCatalystCatalog.MatchCategoriesForTexturePath(rel);
                    if (matchedCats.Count > 0)
                    {
                        catalystTextures.Add((rel, matchedCats));
                    }

                    continue;
                }

                if (rel.EndsWith("/recipes/_constants.json", StringComparison.OrdinalIgnoreCase))
                {
                    constantsPaths.Add(rel);
                }
                else if (IsRecipeJsonPath(rel) || IsItemTagJsonPath(rel) || IsLangPath(rel) ||
                         IsLootTableJsonPath(rel) || IsWorldgenOreOrDimensionPath(rel))
                {
                    relevantEntries.Add(rel);
                    if (relevantEntries.Count >= MaxEntriesPerArchive)
                    {
                        break;
                    }
                }
            }
        }

        index.ScannedArchives.Add(archiveRelPath);

        // 提取匹配的 JEI 分类催化器 PNG 图标（<=32KB，Base64 Data URI 缓存）
        foreach (var (texPath, cats) in catalystTextures)
        {
            if (cats.All(c => index.CategoryIcons.ContainsKey(c)))
            {
                continue;
            }

            var texRead = await context.ExecuteArchiveOperationAsync(
                new AdditionArchiveRequest("read", "instance", instanceId, archiveRelPath, texPath, 0, 32768),
                cancellationToken).ConfigureAwait(false);
            if (texRead.Success && texRead.Content is { Length: > 8 and <= 32768 } &&
                texRead.Content[0] == 0x89 && texRead.Content[1] == 0x50)
            {
                var uri = "data:image/png;base64," + Convert.ToBase64String(texRead.Content);
                foreach (var c in cats)
                {
                    index.CategoryIcons.TryAdd(c, uri);
                }
            }
        }

        // 先加载 1.12.2 Forge _constants.json（用于解析 #CONSTANT 引用）
        var forgeConstants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var constPath in constantsPaths)
        {
            var read = await context.ExecuteArchiveOperationAsync(
                new AdditionArchiveRequest("read", "instance", instanceId, archiveRelPath, constPath, 0, MaxEntryBytes),
                cancellationToken).ConfigureAwait(false);
            if (read.Success && read.Content is { Length: > 0 })
            {
                ParseForge112Constants(read.Content, forgeConstants);
            }
        }

        // 记录本归档内 worldgen configured_feature（供 placed_feature 关联矿脉块与大小）
        var localConfiguredOres = new Dictionary<string, ConfiguredOreSpec>(StringComparer.OrdinalIgnoreCase);
        var pendingPlacedOres = new List<(string EntryPath, byte[] Content)>();

        foreach (var entryPath in relevantEntries)
        {
            var read = await context.ExecuteArchiveOperationAsync(
                new AdditionArchiveRequest("read", "instance", instanceId, archiveRelPath, entryPath, 0, MaxEntryBytes),
                cancellationToken).ConfigureAwait(false);
            if (!read.Success || read.Content is not { Length: > 0 })
            {
                continue;
            }

            if (IsLangPath(entryPath))
            {
                if (entryPath.EndsWith(".lang", StringComparison.OrdinalIgnoreCase))
                {
                    ParseLegacyLangFile(entryPath, read.Content, index);
                }
                else
                {
                    ParseLangJson(entryPath, read.Content, index);
                }
            }
            else if (IsItemTagJsonPath(entryPath))
            {
                ParseTagJson(entryPath, read.Content, index);
            }
            else if (IsRecipeJsonPath(entryPath))
            {
                ParseRecipeJson(entryPath, read.Content, sourceKind, archiveRelPath, forgeConstants, index);
            }
            else if (IsLootTableJsonPath(entryPath))
            {
                ParseLootTableJson(entryPath, read.Content, sourceKind, index);
            }
            else if (entryPath.Contains("/worldgen/configured_feature/", StringComparison.OrdinalIgnoreCase))
            {
                ParseConfiguredOreFeature(entryPath, read.Content, localConfiguredOres);
            }
            else if (entryPath.Contains("/worldgen/placed_feature/", StringComparison.OrdinalIgnoreCase))
            {
                pendingPlacedOres.Add((entryPath, read.Content));
            }
            else if (entryPath.Contains("/dimension_type/", StringComparison.OrdinalIgnoreCase) ||
                     entryPath.Contains("/dimension/", StringComparison.OrdinalIgnoreCase))
            {
                ParseModernDimensionJson(entryPath, read.Content, index);
            }
        }

        foreach (var (placedPath, bytes) in pendingPlacedOres)
        {
            ParsePlacedOreFeature(placedPath, bytes, localConfiguredOres, sourceKind, index);
        }
    }

    private static async Task ScanCofhWorldConfigsAsync(
        string instanceId,
        RecipeIndexState state,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var listing = await context.ListInstanceDirectoryAsync(instanceId, "config/cofh/world", 64, cancellationToken).ConfigureAwait(false);
        if (!listing.Success)
        {
            return;
        }

        foreach (var entry in listing.Entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            var read = await context.ReadInstanceFileAsync(instanceId, entry.RelativePath, cancellationToken).ConfigureAwait(false);
            if (!read.Success || read.Content is not { Length: > 0 })
            {
                continue;
            }

            ParseCofhWorldOreJson(read.Content, entry.RelativePath, state);
        }
    }

    private static void ParseCofhWorldOreJson(byte[] bytes, string sourcePath, RecipeIndexState state)
    {
        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("populate", out var pop) || pop.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var prop in pop.EnumerateObject())
            {
                var node = prop.Value;
                if (node.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var minH = node.TryGetProperty("min-height", out var minEl) && minEl.TryGetInt32(out var minV) ? minV : 0;
                var maxH = node.TryGetProperty("max-height", out var maxEl) && maxEl.TryGetInt32(out var maxV) ? maxV : 64;
                var dist = node.TryGetProperty("distribution", out var distEl) && distEl.ValueKind == JsonValueKind.String
                    ? distEl.GetString() ?? "uniform"
                    : "uniform";
                var veinSize = 8;
                var oreBlockId = $"cofh:{prop.Name.ToLowerInvariant()}";
                if (node.TryGetProperty("generator", out var gen) && gen.ValueKind == JsonValueKind.Object)
                {
                    if (gen.TryGetProperty("type", out var gt) && gt.ValueKind == JsonValueKind.String &&
                        string.Equals(gt.GetString(), "structure", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (gen.TryGetProperty("cluster-size", out var cs) && cs.TryGetInt32(out var csVal))
                    {
                        veinSize = csVal;
                    }

                    if (gen.TryGetProperty("block", out var blk))
                    {
                        if (blk.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(blk.GetString()))
                        {
                            oreBlockId = NormalizeItemId(blk.GetString());
                        }
                        else if (blk.ValueKind == JsonValueKind.Object && blk.TryGetProperty("name", out var bn) && bn.ValueKind == JsonValueKind.String)
                        {
                            var meta = blk.TryGetProperty("metadata", out var bm) && bm.TryGetInt32(out var m) && m > 0 ? $"@{m}" : string.Empty;
                            oreBlockId = NormalizeItemId(bn.GetString()) + meta;
                        }
                        else if (blk.ValueKind == JsonValueKind.Array && blk.GetArrayLength() > 0)
                        {
                            var firstBlk = blk[0];
                            if (firstBlk.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(firstBlk.GetString()))
                            {
                                oreBlockId = NormalizeItemId(firstBlk.GetString());
                            }
                            else if (firstBlk.ValueKind == JsonValueKind.Object && firstBlk.TryGetProperty("name", out var abn) && abn.ValueKind == JsonValueKind.String)
                            {
                                var meta = firstBlk.TryGetProperty("metadata", out var abm) && abm.TryGetInt32(out var m) && m > 0 ? $"@{m}" : string.Empty;
                                oreBlockId = NormalizeItemId(abn.GetString()) + meta;
                            }
                        }
                    }
                }

                var dimNum = 0;
                var dimId = "minecraft:overworld";
                if (node.TryGetProperty("dimension", out var dimObj) && dimObj.ValueKind == JsonValueKind.Object &&
                    dimObj.TryGetProperty("value", out var vals) && vals.ValueKind == JsonValueKind.Array && vals.GetArrayLength() > 0)
                {
                    var restriction = dimObj.TryGetProperty("restriction", out var rEl) && rEl.ValueKind == JsonValueKind.String
                        ? rEl.GetString() ?? "whitelist"
                        : "whitelist";
                    if (string.Equals(restriction, "whitelist", StringComparison.OrdinalIgnoreCase) && vals[0].TryGetInt32(out var firstDim))
                    {
                        dimNum = firstDim;
                        dimId = firstDim switch { 0 => "minecraft:overworld", -1 => "minecraft:the_nether", 1 => "minecraft:the_end", _ => $"custom:dim_{firstDim}" };
                    }
                    else if (string.Equals(restriction, "blacklist", StringComparison.OrdinalIgnoreCase))
                    {
                        var blocked = vals.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetInt32()).ToHashSet();
                        if (!blocked.Contains(0))
                        {
                            dimNum = 0;
                            dimId = "minecraft:overworld";
                        }
                        else if (!blocked.Contains(-1))
                        {
                            dimNum = -1;
                            dimId = "minecraft:the_nether";
                        }
                        else if (!blocked.Contains(1))
                        {
                            dimNum = 1;
                            dimId = "minecraft:the_end";
                        }
                    }
                }

                var shape = dist.Contains("gaussian", StringComparison.OrdinalIgnoreCase) || dist.Contains("trapezoid", StringComparison.OrdinalIgnoreCase)
                    ? "trapezoid"
                    : "uniform";
                var bestY = (minH + maxH) / 2;
                AddOre(state, new OreDistributionEntry(
                    $"{oreBlockId}#{prop.Name}",
                    state.ItemNames.TryGetValue(StripMetadataSuffix(oreBlockId), out var n) && !string.IsNullOrWhiteSpace(n.ZhCn) ? n.ZhCn : prop.Name,
                    dimId,
                    dimNum,
                    ResolveDimensionDisplayName(state, dimId, dimNum),
                    minH,
                    maxH,
                    bestY,
                    shape,
                    veinSize,
                    $"CoFH World 配置（{Path.GetFileName(sourcePath)}）：Y={minH}..{maxH}",
                    "cofh-world-config"));
            }
        }
        catch
        {
        }
    }

    private static async Task ScanJerWorldGenAsync(
        string instanceId,
        RecipeIndexState state,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadInstanceFileBoundedStreamAsync(instanceId, "config/jeresources/world-gen.json", 4 * 1024 * 1024, context, cancellationToken).ConfigureAwait(false);
        if (bytes is not { Length: > 0 })
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var added = 0;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (added >= 300 || item.ValueKind != JsonValueKind.Object)
                {
                    break;
                }

                var block = item.TryGetProperty("block", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() ?? string.Empty : string.Empty;
                var distrib = item.TryGetProperty("distrib", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() ?? string.Empty : string.Empty;
                var rawDim = item.TryGetProperty("dim", out var dimEl) && dimEl.ValueKind == JsonValueKind.String ? dimEl.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(block) || string.IsNullOrWhiteSpace(distrib))
                {
                    continue;
                }

                // 过滤普通植物/灌木杂项，优先保留矿石、宝石、金属与有明确掉落表的地下资源
                var looksLikeOre = block.Contains("ore", StringComparison.OrdinalIgnoreCase) ||
                                   block.Contains("crystal", StringComparison.OrdinalIgnoreCase) ||
                                   block.Contains("gem", StringComparison.OrdinalIgnoreCase) ||
                                   block.Contains("amber", StringComparison.OrdinalIgnoreCase) ||
                                   block.Contains("quartz", StringComparison.OrdinalIgnoreCase) ||
                                   block.Contains("debris", StringComparison.OrdinalIgnoreCase);
                if (!looksLikeOre)
                {
                    continue;
                }

                if (!TryParseJerDistribution(distrib, out var minY, out var maxY, out var bestY, out var peakDensity))
                {
                    continue;
                }

                var cleanDim = StripMinecraftFormattingCodes(rawDim).Trim();
                var (dimId, dimNum, dimDisplay) = MapJerDimensionLabel(cleanDim);
                if (!state.Dimensions.ContainsKey(dimId))
                {
                    state.Dimensions[dimId] = new DimensionEntry(
                        dimId,
                        dimNum,
                        dimDisplay,
                        0,
                        256,
                        dimNum.HasValue ? $"DIM{dimNum.Value}/" : $"dimensions/{SanitizeFileSegment(cleanDim)}/",
                        "jer-world-gen");
                }

                var normalizedBlock = NormalizeJerBlockId(block);
                var displayName = state.ItemNames.TryGetValue(StripMetadataSuffix(normalizedBlock), out var names) && !string.IsNullOrWhiteSpace(names.ZhCn)
                    ? names.ZhCn
                    : normalizedBlock;
                AddOre(state, new OreDistributionEntry(
                    normalizedBlock,
                    displayName,
                    dimId,
                    dimNum,
                    dimDisplay,
                    minY,
                    maxY,
                    bestY,
                    "trapezoid",
                    6,
                    $"JER 实测分布（{dimDisplay}）：Y={minY}..{maxY}，峰值层 Y={bestY}（密度 {peakDensity:E2}）",
                    "jer-world-gen"));
                added++;
            }
        }
        catch
        {
        }
    }

    private static async Task ScanJedDimensionsAsync(
        string instanceId,
        RecipeIndexState state,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var read = await context.ReadInstanceFileAsync(instanceId, "config/justenoughdimensions/dimensions.json", cancellationToken).ConfigureAwait(false);
        if (!read.Success || read.Content is not { Length: > 0 })
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(read.Content), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("dimensions", out var dims) || dims.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var d in dims.EnumerateArray())
            {
                if (d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("dim", out var dimNumEl) || !dimNumEl.TryGetInt32(out var dimNum))
                {
                    continue;
                }

                string? name = null;
                if (d.TryGetProperty("dimensiontype", out var dt) && dt.ValueKind == JsonValueKind.Object &&
                    dt.TryGetProperty("name", out var dn) && dn.ValueKind == JsonValueKind.String)
                {
                    name = dn.GetString();
                }
                else if (d.TryGetProperty("worldinfo", out var wi) && wi.ValueKind == JsonValueKind.Object &&
                         wi.TryGetProperty("DimensionName", out var wdn) && wdn.ValueKind == JsonValueKind.String)
                {
                    name = wdn.GetString();
                }

                var dimId = dimNum switch { 0 => "minecraft:overworld", -1 => "minecraft:the_nether", 1 => "minecraft:the_end", _ => $"jed:dim_{dimNum}" };
                if (!state.Dimensions.ContainsKey(dimId))
                {
                    state.Dimensions[dimId] = new DimensionEntry(
                        dimId,
                        dimNum,
                        string.IsNullOrWhiteSpace(name) ? $"自定义维度 (DIM {dimNum})" : $"{name.Trim()} (DIM {dimNum})",
                        0,
                        256,
                        $"DIM{dimNum}/",
                        "jed-config");
                }
            }
        }
        catch
        {
        }
    }

    private static async Task ScanModularMachineryRecipesAsync(
        string instanceId,
        RecipeIndexState state,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var listing = await context.ListInstanceDirectoryAsync(instanceId, "config/modularmachinery/recipes", 128, cancellationToken).ConfigureAwait(false);
        if (!listing.Success)
        {
            return;
        }

        foreach (var entry in listing.Entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Take(128))
        {
            var read = await context.ReadInstanceFileAsync(instanceId, entry.RelativePath, cancellationToken).ConfigureAwait(false);
            if (!read.Success || read.Content is not { Length: > 0 })
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(StripUtf8Bom(read.Content), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var root = doc.RootElement;
                var machine = root.TryGetProperty("machine", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString()?.Trim().ToLowerInvariant() : "machine";
                var regName = root.TryGetProperty("registryName", out var rnEl) && rnEl.ValueKind == JsonValueKind.String ? rnEl.GetString()?.Trim().ToLowerInvariant() : Path.GetFileNameWithoutExtension(entry.Name).ToLowerInvariant();
                int? ticks = root.TryGetProperty("recipeTime", out var rtEl) && rtEl.TryGetInt32(out var rt) ? rt : null;

                var inputs = new List<RecipeIngredient>();
                var outputs = new List<RecipeOutput>();
                var resourceCosts = new List<ResourceCostEntry>();
                if (root.TryGetProperty("requirements", out var reqs) && reqs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in reqs.EnumerateArray())
                    {
                        if (r.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var reqType = r.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? string.Empty : string.Empty;
                        var io = r.TryGetProperty("io-type", out var ioEl) && ioEl.ValueKind == JsonValueKind.String ? ioEl.GetString() : "input";

                        if (string.Equals(reqType, "energy", StringComparison.OrdinalIgnoreCase) &&
                            r.TryGetProperty("energyPerTick", out var eptEl) && eptEl.TryGetDouble(out var ept))
                        {
                            var totalRf = ticks.HasValue ? ept * ticks.Value : ept;
                            resourceCosts.Add(new ResourceCostEntry(
                                "energy",
                                "forge:energy",
                                io == "output" ? "发电输出" : "能量消耗",
                                totalRf,
                                "RF",
                                $"{ept:0.#} RF/t × {ticks ?? 1}t"));
                            continue;
                        }

                        if (string.Equals(reqType, "fluid", StringComparison.OrdinalIgnoreCase) &&
                            r.TryGetProperty("fluid", out var flEl) && flEl.ValueKind == JsonValueKind.String)
                        {
                            var fluidName = flEl.GetString()!.Trim().ToLowerInvariant();
                            var amount = r.TryGetProperty("amount", out var faEl) && faEl.TryGetDouble(out var fa) ? fa : 1000;
                            resourceCosts.Add(new ResourceCostEntry(
                                "fluid",
                                $"fluid:{fluidName}",
                                $"{(io == "output" ? "产出流体" : "流体")} {fluidName}",
                                amount,
                                "mB"));
                            continue;
                        }

                        if (string.Equals(reqType, "gas", StringComparison.OrdinalIgnoreCase) &&
                            r.TryGetProperty("gas", out var gEl) && gEl.ValueKind == JsonValueKind.String)
                        {
                            var gasName = gEl.GetString()!.Trim().ToLowerInvariant();
                            var amount = r.TryGetProperty("amount", out var gaEl) && gaEl.TryGetDouble(out var ga) ? ga : 1000;
                            resourceCosts.Add(new ResourceCostEntry("gas", $"gas:{gasName}", $"气体 {gasName}", amount, "mB"));
                            continue;
                        }

                        var id = r.TryGetProperty("item", out var iEl) && iEl.ValueKind == JsonValueKind.String
                            ? NormalizeItemId(iEl.GetString())
                            : null;
                        if (string.IsNullOrWhiteSpace(id))
                        {
                            continue;
                        }

                        var count = r.TryGetProperty("amount", out var aEl) && aEl.TryGetInt32(out var a) ? Math.Max(1, a) : 1;
                        double? chance = r.TryGetProperty("chance", out var chEl) && chEl.TryGetDouble(out var ch) ? ch : null;
                        if (string.Equals(io, "output", StringComparison.OrdinalIgnoreCase))
                        {
                            outputs.Add(new RecipeOutput(id, count, chance));
                        }
                        else
                        {
                            inputs.Add(new RecipeIngredient(id, count, null));
                        }
                    }
                }

                if (inputs.Count > 0 || outputs.Count > 0)
                {
                    var recipeId = $"modularmachinery:{regName}";
                    state.Recipes[recipeId] = new IndexedRecipe(
                        recipeId,
                        "modularmachinery",
                        $"modularmachinery:{machine}",
                        inputs,
                        outputs,
                        null,
                        null,
                        ticks,
                        "modularmachinery-config",
                        entry.RelativePath,
                        ResourceCosts: resourceCosts.Count > 0 ? resourceCosts : null);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task ScanModularMachineryBlueprintsAsync(
        string instanceId,
        RecipeIndexState state,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var listing = await context.ListInstanceDirectoryAsync(instanceId, "config/modularmachinery/machinery", 256, cancellationToken).ConfigureAwait(false);
        if (!listing.Success)
        {
            return;
        }

        foreach (var entry in listing.Entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Take(256))
        {
            var bytes = await ReadInstanceFileBoundedStreamAsync(instanceId, entry.RelativePath, 1024 * 1024, context, cancellationToken).ConfigureAwait(false);
            if (bytes is not { Length: > 0 })
            {
                continue;
            }

            var bp = ModularMachineBlueprintParser.TryParse(
                bytes,
                entry.RelativePath,
                blockId =>
                {
                    var clean = StripMetadataSuffix(blockId);
                    return state.ItemNames.TryGetValue(clean, out var n) && !string.IsNullOrWhiteSpace(n.ZhCn)
                        ? n.ZhCn
                        : blockId;
                });
            if (bp is not null)
            {
                state.Machines[bp.MachineId] = bp;
            }
        }
    }

    private static async Task<byte[]?> ReadInstanceFileBoundedStreamAsync(
        string instanceId,
        string relativePath,
        int maxTotalBytes,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        long offset = 0;
        const int chunkSize = 256 * 1024;
        while (offset < maxTotalBytes)
        {
            var slice = await context.ReadInstanceFileSliceAsync(instanceId, relativePath, offset, chunkSize, cancellationToken).ConfigureAwait(false);
            if (!slice.Success || slice.Content is not { Length: > 0 })
            {
                return offset == 0 ? null : ms.ToArray();
            }

            ms.Write(slice.Content, 0, slice.Content.Length);
            offset += slice.Content.Length;
            if (!slice.HasMore)
            {
                break;
            }
        }

        return ms.ToArray();
    }

    private static bool TryParseJerDistribution(string distrib, out int minY, out int maxY, out int bestY, out double peakDensity)
    {
        minY = int.MaxValue;
        maxY = int.MinValue;
        bestY = 0;
        peakDensity = 0;

        foreach (var part in distrib.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var comma = part.IndexOf(',');
            if (comma <= 0 || comma >= part.Length - 1)
            {
                continue;
            }

            if (int.TryParse(part.AsSpan(0, comma), NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) &&
                double.TryParse(part.AsSpan(comma + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var density) &&
                density > 0)
            {
                if (y < minY)
                {
                    minY = y;
                }

                if (y > maxY)
                {
                    maxY = y;
                }

                if (density > peakDensity)
                {
                    peakDensity = density;
                    bestY = y;
                }
            }
        }

        return minY <= maxY && peakDensity > 0;
    }

    private static string StripMinecraftFormattingCodes(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('§'))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '§' && i + 1 < text.Length)
            {
                i++;
                continue;
            }

            sb.Append(text[i]);
        }

        return sb.ToString();
    }

    private static (string DimId, int? DimNum, string DisplayName) MapJerDimensionLabel(string cleanDim)
    {
        if (string.IsNullOrWhiteSpace(cleanDim) ||
            cleanDim.Contains("主世界", StringComparison.OrdinalIgnoreCase) ||
            cleanDim.Contains("Overworld", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleanDim, "DIM0", StringComparison.OrdinalIgnoreCase))
        {
            return ("minecraft:overworld", 0, "主世界 (Overworld)");
        }

        if (cleanDim.Contains("下界", StringComparison.OrdinalIgnoreCase) ||
            cleanDim.Contains("地狱", StringComparison.OrdinalIgnoreCase) ||
            cleanDim.Contains("Nether", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleanDim, "DIM-1", StringComparison.OrdinalIgnoreCase))
        {
            return ("minecraft:the_nether", -1, "下界 (The Nether)");
        }

        if (cleanDim.Contains("末地", StringComparison.OrdinalIgnoreCase) ||
            cleanDim.Contains("End", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleanDim, "DIM1", StringComparison.OrdinalIgnoreCase))
        {
            return ("minecraft:the_end", 1, "末地 (The End)");
        }

        if (cleanDim.StartsWith("DIM", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(cleanDim[3..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDim))
        {
            return ($"jer:dim_{parsedDim}", parsedDim, $"DIM {parsedDim}");
        }

        return ($"jer:{SanitizeFileSegment(cleanDim).ToLowerInvariant()}", null, cleanDim);
    }

    private static string NormalizeJerBlockId(string block)
    {
        var parts = block.Trim().Split(':');
        if (parts.Length == 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var meta))
        {
            var baseId = $"{parts[0]}:{parts[1]}".ToLowerInvariant();
            return meta > 0 ? $"{baseId}@{meta}" : baseId;
        }

        return NormalizeItemId(block);
    }

    private static void InferWellKnownModDimensionsFromArchiveNames(RecipeIndexState state)
    {
        var allNames = string.Join('|', state.DiscoveredArchives.Select(a => Path.GetFileName(a.RelativePath)));
        (string Token, string DimId, int? DimNum, string DisplayName, int MinY, int MaxY, string Folder)[] known =
        [
            ("twilightforest", "twilightforest:twilight_forest", 7, "暮色森林 (Twilight Forest)", state.VersionEra == "Legacy112" ? 0 : -32, 256, "DIM7/"),
            ("aether", "aether:the_aether", 4, "天境 (The Aether)", 0, 256, "DIM4/"),
            ("betweenlands", "thebetweenlands:betweenlands", 20, "交错次元 (The Betweenlands)", 0, 256, "DIM20/"),
            ("atum", "atum:atum", 17, "阿图姆沙漠 (Atum 2)", 0, 256, "DIM17/"),
            ("erebus", "erebus:erebus", 66, "幽冥虫界 (The Erebus)", 0, 128, "DIM66/"),
            ("aroma1997sdimensionalworld", "aroma1997sdimensionalworld:mining", -6, "挖矿世界 (Mining Dimension)", 0, 256, "DIM-6/"),
            ("deepdark", "extrautils2:deep_dark", -100, "深暗之园 (Deep Dark)", 0, 256, "DIM-100/"),
            ("undergarden", "undergarden:undergarden", null, "深暗之园 (Undergarden)", 0, 128, "dimensions/undergarden/undergarden/"),
            ("ad_astra", "ad_astra:moon", null, "月球 (Ad Astra Moon)", -64, 320, "dimensions/ad_astra/moon/"),
        ];

        foreach (var item in known)
        {
            if (allNames.Contains(item.Token, StringComparison.OrdinalIgnoreCase) && !state.Dimensions.ContainsKey(item.DimId))
            {
                state.Dimensions[item.DimId] = new DimensionEntry(item.DimId, item.DimNum, item.DisplayName, item.MinY, item.MaxY, item.Folder, "mod-detected");
            }
        }
    }

    private static SnapshotApplyStats ApplyRuntimeSnapshotBytes(
        byte[] snapshotBytes,
        RecipeIndexState index,
        string sourceLabel)
    {
        RuntimeRecipeSnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<RuntimeRecipeSnapshot>(StripUtf8Bom(snapshotBytes).Span, EclJson.Default);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"recipe_explorer.snapshot_invalid: 运行时快照 JSON 解析失败：{ex.Message}");
        }

        if (snapshot is null)
        {
            throw new InvalidOperationException("recipe_explorer.snapshot_invalid: 运行时快照为空。");
        }

        if (snapshot.SchemaVersion != SnapshotSchemaVersion)
        {
            throw new InvalidOperationException($"recipe_explorer.snapshot_version_unsupported: 不支持的快照 Schema 版本 {snapshot.SchemaVersion}（仅支持 v{SnapshotSchemaVersion}）。");
        }

        if (!string.IsNullOrWhiteSpace(snapshot.MinecraftVersion))
        {
            index.MinecraftVersion = snapshot.MinecraftVersion.Trim();
            index.VersionEra = DetectVersionEra(index.MinecraftVersion, snapshot.Loader ?? index.Loader);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.Loader))
        {
            index.Loader = snapshot.Loader.Trim().ToLowerInvariant();
        }

        var removed = 0;
        if (snapshot.RemovedRecipeIds is { Count: > 0 })
        {
            foreach (var rawId in snapshot.RemovedRecipeIds)
            {
                var id = NormalizeItemId(rawId);
                if (!string.IsNullOrWhiteSpace(id) && index.Recipes.Remove(id))
                {
                    removed++;
                }
            }
        }

        if (snapshot.ItemNames is { Count: > 0 })
        {
            foreach (var (rawId, names) in snapshot.ItemNames)
            {
                var id = NormalizeItemId(rawId);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    index.ItemNames[id] = MergeItemNames(index.ItemNames.GetValueOrDefault(id), names.ZhCn, names.EnUs);
                }
            }
        }

        if (snapshot.Tags is { Count: > 0 })
        {
            foreach (var (rawTag, values) in snapshot.Tags)
            {
                var tagKey = NormalizeItemId(rawTag.TrimStart('#'));
                if (!string.IsNullOrWhiteSpace(tagKey) && values is not null)
                {
                    index.Tags[tagKey] = new HashSet<string>(values.Select(NormalizeItemOrTag).Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        if (snapshot.Categories is { Count: > 0 })
        {
            foreach (var cat in snapshot.Categories)
            {
                if (string.IsNullOrWhiteSpace(cat.CategoryId))
                {
                    continue;
                }

                var cid = cat.CategoryId.Trim().ToLowerInvariant();
                index.CategoryOverrides[cid] = new CategoryOverrideMetadata(
                    cid,
                    string.IsNullOrWhiteSpace(cat.CatalystItemId) ? cid : NormalizeItemId(cat.CatalystItemId),
                    string.IsNullOrWhiteSpace(cat.DisplayName) ? cid : cat.DisplayName.Trim(),
                    string.IsNullOrWhiteSpace(cat.LayoutKind) ? "machine" : cat.LayoutKind.Trim().ToLowerInvariant(),
                    cat.IconDataUri);
                if (!string.IsNullOrWhiteSpace(cat.IconDataUri))
                {
                    index.CategoryIcons[cid] = cat.IconDataUri;
                }
            }
        }

        var addedRecipes = 0;
        if (snapshot.Recipes is { Count: > 0 })
        {
            foreach (var sr in snapshot.Recipes)
            {
                var recipeId = NormalizeItemId(sr.RecipeId);
                if (string.IsNullOrWhiteSpace(recipeId))
                {
                    continue;
                }

                var ns = ExtractNamespace(recipeId);
                var inputs = (sr.Inputs ?? []).Select(i => new RecipeIngredient(NormalizeItemOrTag(i.ItemOrTag), Math.Max(1, i.Count), i.Slot)).ToList();
                var outputs = (sr.Outputs ?? []).Select(o => new RecipeOutput(NormalizeItemId(o.ItemId), Math.Max(1, o.Count), o.Chance)).ToList();
                var costs = sr.ResourceCosts is { Count: > 0 }
                    ? sr.ResourceCosts.Select(c => new ResourceCostEntry(
                        c.Kind ?? "custom",
                        c.Id ?? string.Empty,
                        string.IsNullOrWhiteSpace(c.Label) ? (c.Id ?? c.Kind ?? "资源") : c.Label,
                        c.Amount,
                        c.Unit ?? string.Empty,
                        c.Detail)).ToList()
                    : null;
                InWorldCondition? inWorld = sr.InWorld is not null
                    ? new InWorldCondition(
                        sr.InWorld.ActionType ?? "fluid_drop",
                        sr.InWorld.MediumId ?? "minecraft:water",
                        string.IsNullOrWhiteSpace(sr.InWorld.MediumName) ? (sr.InWorld.MediumId ?? "水") : sr.InWorld.MediumName,
                        sr.InWorld.ConsumesMedium,
                        string.IsNullOrWhiteSpace(sr.InWorld.Summary)
                            ? $"投入 {sr.InWorld.MediumName ?? sr.InWorld.MediumId ?? "流体"}{(sr.InWorld.ConsumesMedium ? "（消耗媒介）" : "（不消耗媒介）")}"
                            : sr.InWorld.Summary)
                    : null;

                index.Recipes[recipeId] = new IndexedRecipe(
                    recipeId,
                    ns,
                    NormalizeItemId(string.IsNullOrWhiteSpace(sr.RecipeType) ? "minecraft:custom" : sr.RecipeType),
                    inputs,
                    outputs,
                    sr.Pattern,
                    sr.Experience,
                    sr.CookingTime,
                    "runtime-snapshot",
                    sourceLabel,
                    ResourceCosts: costs,
                    InWorld: inWorld);
                addedRecipes++;
            }
        }

        var addedTrades = 0;
        if (snapshot.VillagerTrades is { Count: > 0 })
        {
            foreach (var tr in snapshot.VillagerTrades)
            {
                if (string.IsNullOrWhiteSpace(tr.BuyPrimary) || string.IsNullOrWhiteSpace(tr.SellItem))
                {
                    continue;
                }

                index.VillagerTrades.Add(new VillagerTradeEntry(
                    string.IsNullOrWhiteSpace(tr.Profession) ? "custom" : tr.Profession.Trim().ToLowerInvariant(),
                    string.IsNullOrWhiteSpace(tr.ProfessionName) ? (tr.Profession ?? "自定义商人") : tr.ProfessionName.Trim(),
                    Math.Clamp(tr.Level <= 0 ? 1 : tr.Level, 1, 5),
                    NormalizeItemId(tr.BuyPrimary),
                    Math.Max(1, tr.BuyPrimaryCount),
                    string.IsNullOrWhiteSpace(tr.BuySecondary) ? null : NormalizeItemId(tr.BuySecondary),
                    Math.Max(0, tr.BuySecondaryCount),
                    NormalizeItemId(tr.SellItem),
                    Math.Max(1, tr.SellCount),
                    "runtime-snapshot"));
                addedTrades++;
            }
        }

        var addedDims = 0;
        if (snapshot.Dimensions is { Count: > 0 })
        {
            foreach (var d in snapshot.Dimensions)
            {
                var dimId = NormalizeItemId(d.DimensionId);
                if (string.IsNullOrWhiteSpace(dimId))
                {
                    continue;
                }

                index.Dimensions[dimId] = new DimensionEntry(
                    dimId,
                    d.DimNumber,
                    string.IsNullOrWhiteSpace(d.DisplayName) ? dimId : d.DisplayName.Trim(),
                    d.MinY,
                    d.MaxY == 0 ? 256 : d.MaxY,
                    string.IsNullOrWhiteSpace(d.SaveFolder) ? (d.DimNumber.HasValue ? $"DIM{d.DimNumber.Value}/" : $"dimensions/{dimId.Replace(':', '/')}/") : d.SaveFolder.Trim(),
                    "runtime-snapshot");
                addedDims++;
            }
        }

        var addedOres = 0;
        if (snapshot.Ores is { Count: > 0 })
        {
            foreach (var o in snapshot.Ores)
            {
                if (string.IsNullOrWhiteSpace(o.OreId))
                {
                    continue;
                }

                var dimId = NormalizeItemId(string.IsNullOrWhiteSpace(o.DimensionId) ? "minecraft:overworld" : o.DimensionId);
                var oreId = NormalizeItemId(o.OreId);
                AddOre(index, new OreDistributionEntry(
                    oreId,
                    string.IsNullOrWhiteSpace(o.DisplayName) ? oreId : o.DisplayName.Trim(),
                    dimId,
                    o.DimNumber,
                    ResolveDimensionDisplayName(index, dimId, o.DimNumber),
                    o.MinY,
                    o.MaxY,
                    o.BestY ?? (o.MinY + o.MaxY) / 2,
                    string.IsNullOrWhiteSpace(o.DistributionShape) ? "uniform" : o.DistributionShape.Trim().ToLowerInvariant(),
                    Math.Max(1, o.VeinSize),
                    o.Note ?? $"运行时快照：Y={o.MinY}..{o.MaxY}",
                    "runtime-snapshot"));
                addedOres++;
            }
        }

        index.RuntimeSnapshotApplied = true;
        index.RemovedBySnapshotCount += removed;
        index.Mode = "Hybrid-L3-RuntimeVerified";
        return new SnapshotApplyStats(addedRecipes, removed, addedTrades, addedOres, addedDims);
    }

    private static void ParseForge112Constants(byte[] bytes, Dictionary<string, string> constants)
    {
        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("ingredient", out var ingEl))
                {
                    continue;
                }

                var resolved = ExtractIngredientIdentifier(ingEl, null);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    constants[nameEl.GetString()!] = resolved;
                }
            }
        }
        catch
        {
        }
    }

    private static void ParseLegacyLangFile(string entryPath, byte[] bytes, RecipeIndexState index)
    {
        var isZh = entryPath.EndsWith("zh_cn.lang", StringComparison.OrdinalIgnoreCase);
        var parts = entryPath.Split('/');
        var modNs = parts.Length >= 2 ? parts[1].ToLowerInvariant() : "minecraft";
        var text = Encoding.UTF8.GetString(StripUtf8Bom(bytes).Span);

        using var reader = new StringReader(text);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0 || eq >= line.Length - 1)
            {
                continue;
            }

            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(val))
            {
                continue;
            }

            if ((key.StartsWith("item.", StringComparison.Ordinal) || key.StartsWith("tile.", StringComparison.Ordinal)) &&
                key.EndsWith(".name", StringComparison.Ordinal))
            {
                var core = key[(key.IndexOf('.') + 1)..^5];
                var itemId = core.Contains(':') ? core.ToLowerInvariant() : $"{modNs}:{core.Replace('.', '_').ToLowerInvariant()}";
                index.ItemNames[itemId] = isZh
                    ? MergeItemNames(index.ItemNames.GetValueOrDefault(itemId), zhCn: val, enUs: null)
                    : MergeItemNames(index.ItemNames.GetValueOrDefault(itemId), zhCn: null, enUs: val);
            }
        }
    }

    private static void ParseLangJson(string entryPath, byte[] bytes, RecipeIndexState index)
    {
        var isZh = entryPath.EndsWith("/lang/zh_cn.json", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var key = prop.Name;
                if (!key.StartsWith("item.", StringComparison.Ordinal) &&
                    !key.StartsWith("block.", StringComparison.Ordinal))
                {
                    continue;
                }

                var parts = key.Split('.', 3);
                if (parts.Length != 3)
                {
                    continue;
                }

                var itemId = $"{parts[1]}:{parts[2]}".ToLowerInvariant();
                var val = prop.Value.GetString();
                if (string.IsNullOrWhiteSpace(val))
                {
                    continue;
                }

                index.ItemNames[itemId] = isZh
                    ? MergeItemNames(index.ItemNames.GetValueOrDefault(itemId), zhCn: val, enUs: null)
                    : MergeItemNames(index.ItemNames.GetValueOrDefault(itemId), zhCn: null, enUs: val);
            }
        }
        catch
        {
        }
    }

    private static void ParseTagJson(string entryPath, byte[] bytes, RecipeIndexState index)
    {
        var segments = entryPath.Split('/');
        if (segments.Length < 5)
        {
            return;
        }

        var ns = segments[1].ToLowerInvariant();
        var tagPath = string.Join('/', segments[4..]);
        if (tagPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            tagPath = tagPath[..^5];
        }

        var tagId = $"{ns}:{tagPath}".ToLowerInvariant();
        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes));
            var root = doc.RootElement;
            if (!root.TryGetProperty("values", out var valuesEl) || valuesEl.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var replace = root.TryGetProperty("replace", out var repEl) && repEl.ValueKind == JsonValueKind.True;
            if (replace || !index.Tags.TryGetValue(tagId, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                index.Tags[tagId] = set;
            }

            foreach (var item in valuesEl.EnumerateArray())
            {
                string? raw = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Object when item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String => idEl.GetString(),
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    set.Add(NormalizeItemOrTag(raw));
                }
            }
        }
        catch
        {
        }
    }

    private static void ParseRecipeJson(
        string entryPath,
        byte[] bytes,
        string sourceKind,
        string archivePath,
        Dictionary<string, string> forgeConstants,
        RecipeIndexState index)
    {
        var segments = entryPath.Split('/');
        if (segments.Length < 4)
        {
            return;
        }

        var ns = segments[1].ToLowerInvariant();
        var recipePath = string.Join('/', segments[3..]);
        if (recipePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            recipePath = recipePath[..^5];
        }

        var recipeId = $"{ns}:{recipePath}".ToLowerInvariant();
        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var rawType = root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString()
                : "minecraft:unknown";
            var recipeType = NormalizeRecipeType(rawType);

            var inputs = new List<RecipeIngredient>();
            var outputs = new List<RecipeOutput>();
            string[]? pattern = null;
            double? xp = root.TryGetProperty("experience", out var xpEl) && xpEl.TryGetDouble(out var xpVal) ? xpVal : null;
            int? cookTime = root.TryGetProperty("cookingtime", out var ctEl) && ctEl.TryGetInt32(out var ctVal) ? ctVal : null;

            if (recipeType is "minecraft:crafting_shaped" or "forge:ore_shaped")
            {
                ParseShapedIngredients(root, inputs, forgeConstants, out pattern);
            }
            else if (recipeType is "minecraft:smithing_transform" or "minecraft:smithing_trim")
            {
                TryAddSingleIngredient(root, "template", inputs, "template", forgeConstants);
                TryAddSingleIngredient(root, "base", inputs, "base", forgeConstants);
                TryAddSingleIngredient(root, "addition", inputs, "addition", forgeConstants);
            }
            else
            {
                TryAddIngredientList(root, "ingredients", inputs, forgeConstants);
                TryAddIngredientList(root, "inputs", inputs, forgeConstants);
                TryAddSingleIngredient(root, "ingredient", inputs, null, forgeConstants);
                TryAddSingleIngredient(root, "input", inputs, null, forgeConstants);
            }

            ExtractOutputs(root, outputs);
            if (outputs.Count == 0 && inputs.Count == 0)
            {
                return;
            }

            index.Recipes[recipeId] = new IndexedRecipe(
                recipeId,
                ns,
                recipeType,
                inputs,
                outputs,
                pattern,
                xp,
                cookTime,
                sourceKind,
                archivePath);
        }
        catch
        {
        }
    }

    private static void ParseLootTableJson(string entryPath, byte[] bytes, string sourceKind, RecipeIndexState index)
    {
        var segments = entryPath.Split('/');
        if (segments.Length < 4)
        {
            return;
        }

        var ns = segments[1].ToLowerInvariant();
        var rel = string.Join('/', segments[3..]);
        if (rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            rel = rel[..^5];
        }

        var tableId = $"{ns}:{rel}".ToLowerInvariant();
        var category = rel.Split('/')[0].ToLowerInvariant();
        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes));
            if (!doc.RootElement.TryGetProperty("pools", out var pools) || pools.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var drops = new List<LootDropEntry>();
            foreach (var pool in pools.EnumerateArray())
            {
                if (!pool.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var name = entry.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    var weight = entry.TryGetProperty("weight", out var wEl) && wEl.TryGetInt32(out var w) ? Math.Max(1, w) : 1;
                    drops.Add(new LootDropEntry(NormalizeItemId(name), weight, 1, 1));
                }
            }

            if (drops.Count > 0)
            {
                index.LootTables[tableId] = new IndexedLootTable(tableId, category, sourceKind, drops);
            }
        }
        catch
        {
        }
    }

    private static void ParseConfiguredOreFeature(string entryPath, byte[] bytes, Dictionary<string, ConfiguredOreSpec> localOres)
    {
        var segments = entryPath.Split('/');
        if (segments.Length < 5)
        {
            return;
        }

        var ns = segments[1].ToLowerInvariant();
        var idPath = string.Join('/', segments[4..]);
        if (idPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            idPath = idPath[..^5];
        }

        var featureId = $"{ns}:{idPath}".ToLowerInvariant();
        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes));
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? string.Empty : string.Empty;
            if (!type.Contains("ore", StringComparison.OrdinalIgnoreCase) ||
                !root.TryGetProperty("config", out var cfg) || cfg.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var size = cfg.TryGetProperty("size", out var sEl) && sEl.TryGetInt32(out var s) ? s : 8;
            var discard = cfg.TryGetProperty("discard_chance_on_air_exposure", out var dEl) && dEl.TryGetDouble(out var d) ? d : 0.0;
            string? oreBlock = null;
            if (cfg.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Array && targets.GetArrayLength() > 0)
            {
                if (targets[0].TryGetProperty("state", out var stateEl) && stateEl.TryGetProperty("Name", out var nameEl))
                {
                    oreBlock = nameEl.GetString();
                }
            }

            if (!string.IsNullOrWhiteSpace(oreBlock))
            {
                localOres[featureId] = new ConfiguredOreSpec(NormalizeItemId(oreBlock), size, discard);
            }
        }
        catch
        {
        }
    }

    private static void ParsePlacedOreFeature(
        string entryPath,
        byte[] bytes,
        Dictionary<string, ConfiguredOreSpec> localOres,
        string sourceKind,
        RecipeIndexState index)
    {
        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes));
            var root = doc.RootElement;
            if (!root.TryGetProperty("feature", out var featEl) || featEl.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var featureId = NormalizeItemId(featEl.GetString());
            if (!localOres.TryGetValue(featureId, out var oreSpec))
            {
                return;
            }

            if (!root.TryGetProperty("placement", out var placement) || placement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var mod in placement.EnumerateArray())
            {
                var pType = mod.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.String ? pt.GetString() ?? string.Empty : string.Empty;
                if (!pType.EndsWith("height_range", StringComparison.OrdinalIgnoreCase) ||
                    !mod.TryGetProperty("height", out var height) || height.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var hType = height.TryGetProperty("type", out var ht) && ht.ValueKind == JsonValueKind.String ? ht.GetString() ?? "uniform" : "uniform";
                var shape = hType.Contains("trapezoid", StringComparison.OrdinalIgnoreCase) ? "trapezoid" : "uniform";
                var minY = ReadHeightAnchor(height, "min_inclusive", -64);
                var maxY = ReadHeightAnchor(height, "max_inclusive", 64);
                var bestY = shape == "trapezoid" ? Math.Clamp((minY + maxY) / 2, -64, 320) : (minY + maxY) / 2;

                var dimId = oreSpec.OreBlockId.Contains("nether", StringComparison.OrdinalIgnoreCase) || oreSpec.OreBlockId.Contains("debris", StringComparison.OrdinalIgnoreCase)
                    ? "minecraft:the_nether"
                    : oreSpec.OreBlockId.Contains("end", StringComparison.OrdinalIgnoreCase)
                        ? "minecraft:the_end"
                        : "minecraft:overworld";
                int? dimNum = dimId switch { "minecraft:overworld" => 0, "minecraft:the_nether" => -1, "minecraft:the_end" => 1, _ => null };

                var displayName = index.ItemNames.TryGetValue(oreSpec.OreBlockId, out var names) && !string.IsNullOrWhiteSpace(names.ZhCn)
                    ? names.ZhCn
                    : oreSpec.OreBlockId;

                AddOre(index, new OreDistributionEntry(
                    $"{oreSpec.OreBlockId}@{ExtractNamespace(featureId)}",
                    displayName,
                    dimId,
                    dimNum,
                    ResolveDimensionDisplayName(index, dimId, dimNum),
                    minY,
                    maxY,
                    bestY,
                    shape,
                    oreSpec.VeinSize,
                    oreSpec.DiscardChanceOnAir > 0
                        ? $"世界生成解析（{shape}）：Y={minY}..{maxY}，暴露空气剔除率 {oreSpec.DiscardChanceOnAir:P0}"
                        : $"世界生成解析（{shape}）：Y={minY}..{maxY}",
                    sourceKind));
            }
        }
        catch
        {
        }
    }

    private static int ReadHeightAnchor(JsonElement height, string propName, int fallback)
    {
        if (!height.TryGetProperty(propName, out var anchor) || anchor.ValueKind != JsonValueKind.Object)
        {
            return fallback;
        }

        if (anchor.TryGetProperty("absolute", out var abs) && abs.TryGetInt32(out var absVal))
        {
            return absVal;
        }

        if (anchor.TryGetProperty("above_bottom", out var ab) && ab.TryGetInt32(out var abVal))
        {
            return -64 + abVal;
        }

        if (anchor.TryGetProperty("below_top", out var bt) && bt.TryGetInt32(out var btVal))
        {
            return 320 - btVal;
        }

        return fallback;
    }

    private static void ParseModernDimensionJson(string entryPath, byte[] bytes, RecipeIndexState index)
    {
        var segments = entryPath.Split('/');
        if (segments.Length < 4)
        {
            return;
        }

        var ns = segments[1].ToLowerInvariant();
        var rel = string.Join('/', segments[3..]);
        if (rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            rel = rel[..^5];
        }

        var dimId = $"{ns}:{rel}".ToLowerInvariant();
        try
        {
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes));
            var root = doc.RootElement;
            var minY = root.TryGetProperty("min_y", out var minEl) && minEl.TryGetInt32(out var mv) ? mv : -64;
            var height = root.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv) ? hv : 384;
            if (!index.Dimensions.ContainsKey(dimId))
            {
                index.Dimensions[dimId] = new DimensionEntry(
                    dimId,
                    null,
                    dimId,
                    minY,
                    minY + height,
                    $"dimensions/{ns}/{rel}/",
                    "worldgen-json");
            }
        }
        catch
        {
        }
    }

    private static void ParseShapedIngredients(
        JsonElement root,
        List<RecipeIngredient> inputs,
        Dictionary<string, string> forgeConstants,
        out string[]? pattern)
    {
        pattern = null;
        if (!root.TryGetProperty("pattern", out var patEl) || patEl.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("key", out var keyEl) || keyEl.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var rows = new List<string>();
        var charCounts = new Dictionary<char, int>();
        foreach (var rowEl in patEl.EnumerateArray())
        {
            var row = rowEl.GetString() ?? string.Empty;
            rows.Add(row);
            foreach (var ch in row)
            {
                if (ch != ' ')
                {
                    charCounts[ch] = charCounts.TryGetValue(ch, out var c) ? c + 1 : 1;
                }
            }
        }

        pattern = rows.ToArray();
        foreach (var (symbol, count) in charCounts)
        {
            if (keyEl.TryGetProperty(symbol.ToString(), out var ingEl))
            {
                var itemOrTag = ExtractIngredientIdentifier(ingEl, forgeConstants);
                if (!string.IsNullOrWhiteSpace(itemOrTag))
                {
                    inputs.Add(new RecipeIngredient(itemOrTag, count, symbol.ToString()));
                }
            }
        }
    }

    private static void TryAddIngredientList(JsonElement root, string propName, List<RecipeIngredient> inputs, Dictionary<string, string> forgeConstants)
    {
        if (!root.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in arr.EnumerateArray())
        {
            var id = ExtractIngredientIdentifier(item, forgeConstants);
            if (!string.IsNullOrWhiteSpace(id))
            {
                var count = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("count", out var cEl) && cEl.TryGetInt32(out var c) ? Math.Max(1, c) : 1;
                inputs.Add(new RecipeIngredient(id, count, null));
            }
        }
    }

    private static void TryAddSingleIngredient(JsonElement root, string propName, List<RecipeIngredient> inputs, string? slot, Dictionary<string, string> forgeConstants)
    {
        if (!root.TryGetProperty(propName, out var el))
        {
            return;
        }

        var id = ExtractIngredientIdentifier(el, forgeConstants);
        if (!string.IsNullOrWhiteSpace(id))
        {
            var count = el.ValueKind == JsonValueKind.Object && el.TryGetProperty("count", out var cEl) && cEl.TryGetInt32(out var c) ? Math.Max(1, c) : 1;
            inputs.Add(new RecipeIngredient(id, count, slot));
        }
    }

    private static string? ExtractIngredientIdentifier(JsonElement el, Dictionary<string, string>? forgeConstants)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString();
            if (!string.IsNullOrWhiteSpace(raw) && raw.StartsWith('#') && forgeConstants is not null &&
                forgeConstants.TryGetValue(raw[1..], out var resolvedConst))
            {
                return resolvedConst;
            }

            return NormalizeItemOrTag(raw);
        }

        if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0)
        {
            return ExtractIngredientIdentifier(el[0], forgeConstants);
        }

        if (el.ValueKind == JsonValueKind.Object)
        {
            // Forge 1.12.2 OreDictionary ingredient: {"type":"forge:ore_dict","ore":"plankWood"}
            if (el.TryGetProperty("ore", out var oreEl) && oreEl.ValueKind == JsonValueKind.String)
            {
                var ore = oreEl.GetString()?.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(ore))
                {
                    return $"#ore:{ore}";
                }
            }

            // Forge 1.12.2 constant reference: {"item":"#PLANK"}
            if (el.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.String)
            {
                var rawItem = itemEl.GetString()!;
                if (rawItem.StartsWith('#') && forgeConstants is not null && forgeConstants.TryGetValue(rawItem[1..], out var resolvedConst))
                {
                    return resolvedConst;
                }

                var metaSuffix = ExtractLegacyMetadataSuffix(el);
                return NormalizeItemId(rawItem) + metaSuffix;
            }

            if (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                return NormalizeItemId(idEl.GetString()) + ExtractLegacyMetadataSuffix(el);
            }

            if (el.TryGetProperty("tag", out var tagEl) && tagEl.ValueKind == JsonValueKind.String)
            {
                return "#" + NormalizeItemId(tagEl.GetString());
            }

            if (el.TryGetProperty("fluid", out var fluidEl) && fluidEl.ValueKind == JsonValueKind.String)
            {
                return NormalizeItemId(fluidEl.GetString());
            }
        }

        return null;
    }

    private static string ExtractLegacyMetadataSuffix(JsonElement el)
    {
        if (el.TryGetProperty("data", out var dataEl) && dataEl.TryGetInt32(out var dataVal) && dataVal > 0 && dataVal < 32767)
        {
            return $"@{dataVal}";
        }

        return string.Empty;
    }

    private static void ExtractOutputs(JsonElement root, List<RecipeOutput> outputs)
    {
        var defaultCount = root.TryGetProperty("count", out var topCount) && topCount.TryGetInt32(out var tc) ? Math.Max(1, tc) : 1;

        foreach (var prop in new[] { "result", "output" })
        {
            if (root.TryGetProperty(prop, out var el))
            {
                TryParseSingleOutput(el, defaultCount, outputs);
            }
        }

        foreach (var prop in new[] { "results", "outputs" })
        {
            if (root.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    TryParseSingleOutput(el, 1, outputs);
                }
            }
        }
    }

    private static void TryParseSingleOutput(JsonElement el, int fallbackCount, List<RecipeOutput> outputs)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            var id = NormalizeItemId(el.GetString());
            if (!string.IsNullOrWhiteSpace(id))
            {
                outputs.Add(new RecipeOutput(id, fallbackCount, null));
            }

            return;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string? itemId = null;
        if (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
        {
            itemId = idEl.GetString();
        }
        else if (el.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.String)
        {
            itemId = itemEl.GetString();
        }
        else if (el.TryGetProperty("fluid", out var fluidEl) && fluidEl.ValueKind == JsonValueKind.String)
        {
            itemId = fluidEl.GetString();
        }

        var normalized = NormalizeItemId(itemId);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        normalized += ExtractLegacyMetadataSuffix(el);
        var count = el.TryGetProperty("count", out var cEl) && cEl.TryGetInt32(out var c) ? Math.Max(1, c) : fallbackCount;
        double? chance = el.TryGetProperty("chance", out var chEl) && chEl.TryGetDouble(out var ch) ? ch : null;
        outputs.Add(new RecipeOutput(normalized, count, chance));
    }

    private static void AddDefaultTag(RecipeIndexState state, string tagKey, string[] values)
    {
        if (!state.Tags.TryGetValue(tagKey, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            state.Tags[tagKey] = set;
        }

        foreach (var v in values)
        {
            set.Add(v);
        }
    }

    private static void AddOre(RecipeIndexState state, OreDistributionEntry ore) =>
        state.Ores[$"{ore.DimensionId}|{ore.OreId}"] = ore;

    private static void LinkOresWithDimensions(RecipeIndexState state)
    {
        foreach (var ore in state.Ores.Values)
        {
            if (!state.Dimensions.ContainsKey(ore.DimensionId))
            {
                state.Dimensions[ore.DimensionId] = new DimensionEntry(
                    ore.DimensionId,
                    ore.DimNumber,
                    ore.DimensionName,
                    Math.Min(0, ore.MinY),
                    Math.Max(128, ore.MaxY),
                    ore.DimNumber.HasValue ? $"DIM{ore.DimNumber.Value}/" : $"dimensions/{ore.DimensionId.Replace(':', '/')}/",
                    "inferred-from-ore");
            }
        }
    }

    private static string ResolveDimensionDisplayName(RecipeIndexState state, string dimId, int? dimNum)
    {
        if (state.Dimensions.TryGetValue(dimId, out var existing))
        {
            return existing.DisplayName;
        }

        return dimNum switch
        {
            0 => "主世界 (Overworld)",
            -1 => "下界 (The Nether)",
            1 => "末地 (The End)",
            int n => $"{dimId} (DIM {n})",
            _ => dimId,
        };
    }

    private static void ResolveAllTags(RecipeIndexState index)
    {
        index.ResolvedTags.Clear();
        foreach (var tagKey in index.Tags.Keys)
        {
            var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ExpandTagRecursive(tagKey, index.Tags, expanded, visited, 0);
            index.ResolvedTags[tagKey] = expanded;
        }
    }

    private static void ExpandTagRecursive(
        string tagKey,
        Dictionary<string, HashSet<string>> rawTags,
        HashSet<string> output,
        HashSet<string> visited,
        int depth)
    {
        if (depth > 8 || !visited.Add(tagKey) || !rawTags.TryGetValue(tagKey, out var entries))
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (entry.StartsWith('#'))
            {
                ExpandTagRecursive(entry[1..], rawTags, output, visited, depth + 1);
            }
            else
            {
                output.Add(entry);
            }
        }
    }

    private CraftingTreeNode ExpandTreeNode(
        string itemOrTag,
        long requiredCount,
        int depth,
        HashSet<string> visiting,
        Dictionary<string, long> rawMaterials,
        List<CraftingStepSummary> steps)
    {
        var resolvedItem = ResolvePrimaryItemFromTag(itemOrTag);
        if (depth >= MaxTreeDepth || visiting.Contains(resolvedItem))
        {
            AddRawMaterial(rawMaterials, resolvedItem, requiredCount);
            return new CraftingTreeNode(resolvedItem, GetItemDisplayName(resolvedItem), requiredCount, null, null, IsBaseMaterial: true, Children: []);
        }

        var recipe = SelectPreferredRecipeForItem(resolvedItem);
        if (recipe is null || recipe.Inputs.Count == 0)
        {
            AddRawMaterial(rawMaterials, resolvedItem, requiredCount);
            return new CraftingTreeNode(resolvedItem, GetItemDisplayName(resolvedItem), requiredCount, null, null, IsBaseMaterial: true, Children: []);
        }

        var outEntry = recipe.Outputs.First(o => MatchesTargetItemId(o.ItemId, resolvedItem));
        var yieldPerCraft = Math.Max(1, outEntry.Count);
        var craftsNeeded = (requiredCount + yieldPerCraft - 1) / yieldPerCraft;

        visiting.Add(resolvedItem);
        var children = new List<CraftingTreeNode>();
        foreach (var group in recipe.Inputs.GroupBy(i => i.ItemOrTag, StringComparer.OrdinalIgnoreCase))
        {
            var inputNeed = craftsNeeded * group.Sum(g => Math.Max(1L, g.Count));
            children.Add(ExpandTreeNode(group.Key, inputNeed, depth + 1, visiting, rawMaterials, steps));
        }

        visiting.Remove(resolvedItem);
        steps.Add(new CraftingStepSummary(recipe.RecipeId, recipe.RecipeType, resolvedItem, GetItemDisplayName(resolvedItem), craftsNeeded, craftsNeeded * yieldPerCraft));
        return new CraftingTreeNode(resolvedItem, GetItemDisplayName(resolvedItem), requiredCount, recipe.RecipeId, recipe.RecipeType, IsBaseMaterial: false, Children: children);
    }

    private IndexedRecipe? SelectPreferredRecipeForItem(string itemId) =>
        _index.Recipes.Values
            .Where(r => r.Outputs.Any(o => MatchesTargetItemId(o.ItemId, itemId)))
            .OrderByDescending(r => r.SourceKind == "runtime-snapshot")
            .ThenByDescending(r => r.RecipeType is "minecraft:crafting_shaped" or "minecraft:crafting_shapeless" or "forge:ore_shaped" or "forge:ore_shapeless")
            .ThenBy(r => r.Inputs.Count)
            .ThenBy(r => r.RecipeId, StringComparer.Ordinal)
            .FirstOrDefault();

    private string ResolvePrimaryItemFromTag(string itemOrTag)
    {
        if (!itemOrTag.StartsWith('#'))
        {
            return itemOrTag;
        }

        var tagKey = NormalizeItemId(itemOrTag[1..]);
        if (_index.ResolvedTags.TryGetValue(tagKey, out var members) && members.Count > 0)
        {
            return members.OrderBy(m => m, StringComparer.Ordinal).First();
        }

        return itemOrTag;
    }

    private static void AddRawMaterial(Dictionary<string, long> raw, string itemId, long count) =>
        raw[itemId] = raw.TryGetValue(itemId, out var prev) ? prev + count : count;

    private object FormatRecipeView(IndexedRecipe recipe)
    {
        var meta = ResolveCategoryMetadata(recipe.RecipeType);
        var layoutKind = recipe.InWorld is not null ? "in_world" : meta.LayoutKind;
        var machineId = ExtractModularMachineId(recipe.RecipeType);
        var hasBlueprint = machineId is not null && _index.Machines.ContainsKey(machineId);
        var machineDisplay = hasBlueprint ? _index.Machines[machineId!].DisplayName : null;

        object?[]? gridSlots = null;
        if (layoutKind == "grid3x3" && recipe.Pattern is { Length: > 0 })
        {
            var slotByKey = recipe.Inputs
                .Where(i => !string.IsNullOrWhiteSpace(i.Slot))
                .GroupBy(i => i.Slot![0])
                .ToDictionary(g => g.Key, g => g.First());
            gridSlots = new object?[9];
            for (var r = 0; r < Math.Min(3, recipe.Pattern.Length); r++)
            {
                var row = recipe.Pattern[r];
                for (var c = 0; c < Math.Min(3, row.Length); c++)
                {
                    var ch = row[c];
                    if (ch != ' ' && slotByKey.TryGetValue(ch, out var ing))
                    {
                        gridSlots[r * 3 + c] = new
                        {
                            itemOrTag = ing.ItemOrTag,
                            displayName = ing.ItemOrTag.StartsWith('#') ? $"#{ing.ItemOrTag[1..]}" : GetItemDisplayName(ing.ItemOrTag),
                            count = 1,
                        };
                    }
                }
            }
        }

        return new
        {
            recipe.RecipeId,
            recipe.Namespace,
            recipe.RecipeType,
            categoryDisplayName = machineDisplay is not null ? $"模块化机械 · {machineDisplay}" : meta.DisplayName,
            catalystItemId = meta.CatalystItemId,
            iconDataUri = meta.IconDataUri,
            layoutKind,
            recipe.Pattern,
            gridSlots,
            inWorld = recipe.InWorld,
            resourceCosts = recipe.ResourceCosts,
            hasMachineBlueprint = hasBlueprint,
            machineId,
            recipe.Experience,
            recipe.CookingTime,
            recipe.SourceKind,
            recipe.SourceOrigin,
            inputs = recipe.Inputs.Select(i => new
            {
                i.ItemOrTag,
                displayName = i.ItemOrTag.StartsWith('#') ? $"标签 {i.ItemOrTag}" : GetItemDisplayName(i.ItemOrTag),
                i.Count,
                i.Slot,
                expandedTagSamples = i.ItemOrTag.StartsWith('#') && _index.ResolvedTags.TryGetValue(i.ItemOrTag[1..], out var members)
                    ? members.OrderBy(m => m, StringComparer.Ordinal).Take(8).ToArray()
                    : null,
            }).ToArray(),
            outputs = recipe.Outputs.Select(o => new
            {
                o.ItemId,
                displayName = GetItemDisplayName(o.ItemId),
                o.Count,
                o.Chance,
            }).ToArray(),
        };
    }

    private (string CatalystItemId, string DisplayName, string LayoutKind, string? IconDataUri) ResolveCategoryMetadata(string recipeType)
    {
        var key = recipeType.Trim().ToLowerInvariant();
        if (_index.CategoryOverrides.TryGetValue(key, out var ov))
        {
            var ovIcon = ov.IconDataUri ?? (_index.CategoryIcons.TryGetValue(key, out var ci) ? ci : null);
            return (ov.CatalystItemId, ov.DisplayName, ov.LayoutKind, ovIcon);
        }

        var spec = CategoryCatalystCatalog.Resolve(key);
        var displayName = spec.CategoryPattern.EndsWith(':') && key.StartsWith("modularmachinery:", StringComparison.Ordinal)
            ? (_index.Machines.TryGetValue(key["modularmachinery:".Length..], out var bp) ? $"模块化机械 · {bp.DisplayName}" : $"模块化机械 · {key["modularmachinery:".Length..]}")
            : spec.DisplayName;
        var icon = _index.CategoryIcons.TryGetValue(key, out var exactIcon)
            ? exactIcon
            : _index.CategoryIcons.TryGetValue(spec.CategoryPattern, out var patIcon)
                ? patIcon
                : null;
        return (spec.CatalystItemId, displayName, spec.LayoutKind, icon);
    }

    private static string FormatVillagerLevel(int level) => level switch
    {
        1 => "新手 (Lv.1)",
        2 => "学徒 (Lv.2)",
        3 => "老手 (Lv.3)",
        4 => "专家 (Lv.4)",
        _ => "大师 (Lv.5)",
    };

    private static string BuildTweakerAdvisory(RecipeIndexState state)
    {
        var tools = new List<string>();
        if (state.HasCraftTweakerScripts)
        {
            tools.Add("CraftTweaker (.zs)");
        }

        if (state.HasGroovyScripts)
        {
            tools.Add("GroovyScript");
        }

        if (state.HasKubeJsScripts)
        {
            tools.Add("KubeJS");
        }

        return $"检测到 {string.Join(" / ", tools)} 魔改脚本（代际：{state.VersionEra}）；当前已加载 L1 离线配方，导入游戏运行时快照（.ecl/recipe-snapshot.json）可 100% 还原魔改后的最终配方与交易。";
    }

    private bool MatchesItemQuery(string itemOrTag, string query)
    {
        if (itemOrTag.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var clean = StripMetadataSuffix(itemOrTag.TrimStart('#'));
        if (_index.ItemNames.TryGetValue(clean, out var names))
        {
            if ((!string.IsNullOrWhiteSpace(names.ZhCn) && names.ZhCn.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(names.EnUs) && names.EnUs.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private string GetItemDisplayName(string itemId)
    {
        var clean = StripMetadataSuffix(itemId);
        if (_index.ItemNames.TryGetValue(itemId, out var exact) || _index.ItemNames.TryGetValue(clean, out exact))
        {
            if (!string.IsNullOrWhiteSpace(exact.ZhCn))
            {
                return exact.ZhCn;
            }

            if (!string.IsNullOrWhiteSpace(exact.EnUs))
            {
                return exact.EnUs;
            }
        }

        return itemId;
    }

    private static bool MatchesTargetItemId(string candidate, string target) =>
        string.Equals(candidate, target, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(StripMetadataSuffix(candidate), StripMetadataSuffix(target), StringComparison.OrdinalIgnoreCase);

    private static string StripMetadataSuffix(string id)
    {
        var at = id.IndexOf('@');
        return at > 0 ? id[..at] : id;
    }

    private static LocalizedItemName MergeItemNames(LocalizedItemName? existing, string? zhCn, string? enUs) =>
        new(
            !string.IsNullOrWhiteSpace(zhCn) ? zhCn : existing?.ZhCn,
            !string.IsNullOrWhiteSpace(enUs) ? enUs : existing?.EnUs);

    private static bool IsRecipeJsonPath(string path) =>
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        !path.EndsWith("/_constants.json", StringComparison.OrdinalIgnoreCase) &&
        !path.EndsWith("/_factories.json", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains("/advancement", StringComparison.OrdinalIgnoreCase) &&
        ((path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) &&
          (path.Contains("/recipe/", StringComparison.OrdinalIgnoreCase) || path.Contains("/recipes/", StringComparison.OrdinalIgnoreCase))) ||
         (path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) && path.Contains("/recipes/", StringComparison.OrdinalIgnoreCase)));

    private static bool IsItemTagJsonPath(string path) =>
        path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) &&
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        (path.Contains("/tags/item/", StringComparison.OrdinalIgnoreCase) || path.Contains("/tags/items/", StringComparison.OrdinalIgnoreCase));

    private static bool IsLangPath(string path) =>
        path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) &&
        (path.EndsWith("/lang/zh_cn.json", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith("/lang/en_us.json", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith("/lang/zh_cn.lang", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith("/lang/en_us.lang", StringComparison.OrdinalIgnoreCase));

    private static bool IsLootTableJsonPath(string path) =>
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        ((path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) &&
          (path.Contains("/loot_table/", StringComparison.OrdinalIgnoreCase) || path.Contains("/loot_tables/", StringComparison.OrdinalIgnoreCase))) ||
         (path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) && path.Contains("/loot_tables/", StringComparison.OrdinalIgnoreCase)));

    private static bool IsWorldgenOreOrDimensionPath(string path) =>
        path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) &&
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        (path.Contains("/worldgen/configured_feature/", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("/worldgen/placed_feature/", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("/dimension/", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("/dimension_type/", StringComparison.OrdinalIgnoreCase));

    private static string NormalizeRecipeType(string? raw)
    {
        var s = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        return s switch
        {
            "crafting_shaped" => "minecraft:crafting_shaped",
            "crafting_shapeless" => "minecraft:crafting_shapeless",
            _ => NormalizeItemId(s),
        };
    }

    private static string NormalizeItemId(string? raw)
    {
        var s = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(s))
        {
            return string.Empty;
        }

        return s.Contains(':') ? s : "minecraft:" + s;
    }

    private static string NormalizeItemOrTag(string? raw)
    {
        var s = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(s))
        {
            return string.Empty;
        }

        return s.StartsWith('#')
            ? "#" + NormalizeItemId(s[1..])
            : NormalizeItemId(s);
    }

    private static ReadOnlyMemory<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsMemory(3)
            : bytes;

    private static string ExtractNamespace(string id)
    {
        var idx = id.IndexOf(':');
        return idx > 0 ? id[..idx] : "minecraft";
    }

    private static string SanitizeFileSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        return sb.Length > 0 ? sb.ToString() : "default";
    }

    private static async Task PersistIndexMetaAsync(RecipeIndexState state, AdditionHostContext context, CancellationToken cancellationToken)
    {
        try
        {
            var meta = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                instanceId = state.InstanceId,
                minecraftVersion = state.MinecraftVersion,
                loader = state.Loader,
                versionEra = state.VersionEra,
                mode = state.Mode,
                recipeCount = state.Recipes.Count,
                tagCount = state.Tags.Count,
                oreCount = state.Ores.Count,
                dimensionCount = state.Dimensions.Count,
                runtimeSnapshotApplied = state.RuntimeSnapshotApplied,
                indexedAtUtc = state.IndexedAtUtc,
            }, EclJson.Default));
            await context.WriteSelfDataAsync($"index-meta-{SanitizeFileSegment(state.InstanceId ?? "default")}.json", meta, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private string BuildNativeUiJson() => JsonSerializer.Serialize(BuildNativeUiObject(), EclJson.Default);

    private object BuildNativeUiObject(string? customSummary = null)
    {
        var summary = customSummary ??
                      $"模式：{_index.Mode} · 代际：{_index.VersionEra} ({_index.MinecraftVersion}) · 配方 {_index.Recipes.Count} 条 · 交易 {_index.VillagerTrades.Count} 条 · 矿物 {_index.Ores.Count} 种 · 维度 {_index.Dimensions.Count} 个";
        return new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "ECL Recipe Explorer",
            children = new object[]
            {
                new { type = "text", text = summary },
            },
        };
    }

    private static T ParsePayload<T>(string? payload) where T : new()
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new T();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, EclJson.Default) ?? new T();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"recipe_explorer.payload_invalid: 请求参数 JSON 无效：{ex.Message}");
        }
    }

    private sealed record ArchiveTarget(string RelativePath, string SourceKind);
    private sealed record LocalizedItemName(string? ZhCn, string? EnUs);
    private sealed record RecipeIngredient(string ItemOrTag, int Count, string? Slot);
    private sealed record RecipeOutput(string ItemId, int Count, double? Chance);
    private sealed record ConfiguredOreSpec(string OreBlockId, int VeinSize, double DiscardChanceOnAir);
    private sealed record LootDropEntry(string ItemId, int Weight, int MinCount, int MaxCount);
    private sealed record IndexedLootTable(string TableId, string Category, string SourceKind, List<LootDropEntry> Drops);
    private sealed record SnapshotApplyStats(int AddedRecipes, int RemovedRecipes, int AddedTrades, int AddedOres, int AddedDimensions);

    private sealed record VillagerTradeEntry(
        string Profession,
        string ProfessionName,
        int Level,
        string BuyPrimary,
        int BuyPrimaryCount,
        string? BuySecondary,
        int BuySecondaryCount,
        string SellItem,
        int SellCount,
        string SourceKind);

    private sealed record DimensionEntry(
        string DimensionId,
        int? DimNumber,
        string DisplayName,
        int MinY,
        int MaxY,
        string SaveFolder,
        string SourceKind);

    private sealed record OreDistributionEntry(
        string OreId,
        string DisplayName,
        string DimensionId,
        int? DimNumber,
        string DimensionName,
        int MinY,
        int MaxY,
        int BestY,
        string DistributionShape,
        int VeinSize,
        string Note,
        string SourceKind);

    private sealed record CategoryOverrideMetadata(string CategoryId, string CatalystItemId, string DisplayName, string LayoutKind, string? IconDataUri);

    private sealed record IndexedRecipe(
        string RecipeId,
        string Namespace,
        string RecipeType,
        List<RecipeIngredient> Inputs,
        List<RecipeOutput> Outputs,
        string[]? Pattern,
        double? Experience,
        int? CookingTime,
        string SourceKind,
        string SourceOrigin,
        List<ResourceCostEntry>? ResourceCosts = null,
        InWorldCondition? InWorld = null);

    private sealed record CraftingStepSummary(string RecipeId, string RecipeType, string OutputItemId, string OutputDisplayName, long CraftsNeeded, long ProducedCount);

    private sealed record CraftingTreeNode(
        string ItemId,
        string DisplayName,
        long RequiredCount,
        string? RecipeId,
        string? RecipeType,
        bool IsBaseMaterial,
        IReadOnlyList<CraftingTreeNode> Children);

    private sealed class RecipeIndexState
    {
        public string? InstanceId { get; set; }
        public string MinecraftVersion { get; set; } = "1.21.4";
        public string Loader { get; set; } = "vanilla";
        public string VersionEra { get; set; } = "Modern121Plus";
        public string Mode { get; set; } = "Empty";
        public DateTimeOffset IndexedAtUtc { get; set; }
        public bool HasKubeJsScripts { get; set; }
        public bool HasCraftTweakerScripts { get; set; }
        public bool HasGroovyScripts { get; set; }
        public bool RuntimeSnapshotApplied { get; set; }
        public int RemovedBySnapshotCount { get; set; }
        public int SkippedArchiveCount { get; set; }
        public List<ArchiveTarget> DiscoveredArchives { get; } = [];
        public List<string> ScannedArchives { get; } = [];
        public Dictionary<string, IndexedRecipe> Recipes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, LocalizedItemName> ItemNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> ResolvedTags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<VillagerTradeEntry> VillagerTrades { get; } = [];
        public Dictionary<string, IndexedLootTable> LootTables { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DimensionEntry> Dimensions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, OreDistributionEntry> Ores { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ModularMachineBlueprint> Machines { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> CategoryIcons { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CategoryOverrideMetadata> CategoryOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class RuntimeRecipeSnapshot
    {
        public int SchemaVersion { get; set; }
        public string? MinecraftVersion { get; set; }
        public string? Loader { get; set; }
        public List<string>? RemovedRecipeIds { get; set; }
        public Dictionary<string, LocalizedItemName>? ItemNames { get; set; }
        public Dictionary<string, List<string>>? Tags { get; set; }
        public List<SnapshotCategoryEntry>? Categories { get; set; }
        public List<SnapshotRecipeEntry>? Recipes { get; set; }
        public List<SnapshotVillagerTradeEntry>? VillagerTrades { get; set; }
        public List<SnapshotDimensionEntry>? Dimensions { get; set; }
        public List<SnapshotOreEntry>? Ores { get; set; }
    }

    private sealed class SnapshotCategoryEntry
    {
        public string? CategoryId { get; set; }
        public string? CatalystItemId { get; set; }
        public string? DisplayName { get; set; }
        public string? LayoutKind { get; set; }
        public string? IconDataUri { get; set; }
    }

    private sealed class SnapshotRecipeEntry
    {
        public string? RecipeId { get; set; }
        public string? RecipeType { get; set; }
        public List<SnapshotIngredientEntry>? Inputs { get; set; }
        public List<SnapshotOutputEntry>? Outputs { get; set; }
        public List<SnapshotResourceCostEntry>? ResourceCosts { get; set; }
        public SnapshotInWorldCondition? InWorld { get; set; }
        public string[]? Pattern { get; set; }
        public double? Experience { get; set; }
        public int? CookingTime { get; set; }
    }

    private sealed class SnapshotResourceCostEntry
    {
        public string? Kind { get; set; }
        public string? Id { get; set; }
        public string? Label { get; set; }
        public double Amount { get; set; }
        public string? Unit { get; set; }
        public string? Detail { get; set; }
    }

    private sealed class SnapshotInWorldCondition
    {
        public string? ActionType { get; set; }
        public string? MediumId { get; set; }
        public string? MediumName { get; set; }
        public bool ConsumesMedium { get; set; }
        public string? Summary { get; set; }
    }

    private sealed class SnapshotIngredientEntry
    {
        public string? ItemOrTag { get; set; }
        public int Count { get; set; } = 1;
        public string? Slot { get; set; }
    }

    private sealed class SnapshotOutputEntry
    {
        public string? ItemId { get; set; }
        public int Count { get; set; } = 1;
        public double? Chance { get; set; }
    }

    private sealed class SnapshotVillagerTradeEntry
    {
        public string? Profession { get; set; }
        public string? ProfessionName { get; set; }
        public int Level { get; set; } = 1;
        public string? BuyPrimary { get; set; }
        public int BuyPrimaryCount { get; set; } = 1;
        public string? BuySecondary { get; set; }
        public int BuySecondaryCount { get; set; }
        public string? SellItem { get; set; }
        public int SellCount { get; set; } = 1;
    }

    private sealed class SnapshotDimensionEntry
    {
        public string? DimensionId { get; set; }
        public int? DimNumber { get; set; }
        public string? DisplayName { get; set; }
        public int MinY { get; set; }
        public int MaxY { get; set; } = 256;
        public string? SaveFolder { get; set; }
    }

    private sealed class SnapshotOreEntry
    {
        public string? OreId { get; set; }
        public string? DisplayName { get; set; }
        public string? DimensionId { get; set; }
        public int? DimNumber { get; set; }
        public int MinY { get; set; }
        public int MaxY { get; set; } = 64;
        public int? BestY { get; set; }
        public string? DistributionShape { get; set; }
        public int VeinSize { get; set; } = 8;
        public string? Note { get; set; }
    }

    private sealed class BuildIndexRequest
    {
        public string? InstanceId { get; set; }
        public string? MinecraftVersion { get; set; }
        public string? Loader { get; set; }
        public string? VanillaJarRelativePath { get; set; }
        public string? WorldName { get; set; }
        public string? SnapshotRelativePath { get; set; }
        public int ArchiveOffset { get; set; }
        public int ArchiveBatchSize { get; set; } = DefaultArchiveBatchSize;
    }

    private sealed class ImportSnapshotRequest
    {
        public string? InstanceId { get; set; }
        public string? RelativePath { get; set; }
        public string? SnapshotJson { get; set; }
    }

    private sealed class SearchRequest
    {
        public string? Query { get; set; }
        public string? RecipeType { get; set; }
        public string? ModNamespace { get; set; }
        public int Limit { get; set; } = 40;
    }

    private sealed class ItemLookupRequest
    {
        public string? ItemId { get; set; }
    }

    private sealed class CraftingTreeRequest
    {
        public string? ItemId { get; set; }
        public int Count { get; set; } = 1;
    }

    private sealed class VillagerTradeQueryRequest
    {
        public string? Profession { get; set; }
        public string? Query { get; set; }
    }

    private sealed class OreGuideRequest
    {
        public string? Query { get; set; }
        public string? DimensionId { get; set; }
        public int? DimNumber { get; set; }
    }

    private sealed class DimensionGuideRequest
    {
        public string? Query { get; set; }
    }

    private sealed class MachineLookupRequest
    {
        public string? MachineId { get; set; }
    }
}
