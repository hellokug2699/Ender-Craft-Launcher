// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.RecipeExplorer;

/// <summary>
/// 隔离的 ECL Recipe Explorer 扩展模块（ADR 0077）：
/// 实现 L3 混合架构的 JEI/EMI 风格全面配方图鉴——
/// L1 离线静态扫描实例 client.jar / mods/*.jar / datapacks/*.zip 中的配方、物品标签与中英文译名；
/// L3 自动加载或导入游戏运行时导出的 <c>.ecl/recipe-snapshot.json</c>（100% 还原 KubeJS / CraftTweaker / 动态模组配方）；
/// 提供物品检索、合成查询（R）、用途反查（U）与 EMI 风格递归合成树及原材料汇总计算。
/// </summary>
public sealed class RecipeExplorerModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string ModuleVersion = "1.0.0";
    public const int SnapshotSchemaVersion = 1;
    public const string DefaultInstanceSnapshotPath = ".ecl/recipe-snapshot.json";
    private const int MaxArchivesToScan = 160;
    private const int MaxEntriesPerArchive = 1500;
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
            "recipe.search" => SearchRecipesAndItems(payload),
            "recipe.lookup" => LookupRecipesForItem(payload),
            "recipe.uses" => LookupUsesForItem(payload),
            "recipe.tree" => BuildCraftingTree(payload),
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
        recipeCount = _index.Recipes.Count,
        itemNameCount = _index.ItemNames.Count,
        tagCount = _index.Tags.Count,
        scannedArchives = _index.ScannedArchives.Count,
        hasKubeJsScripts = _index.HasKubeJsScripts,
        hasCraftTweakerScripts = _index.HasCraftTweakerScripts,
        runtimeSnapshotApplied = _index.RuntimeSnapshotApplied,
        removedBySnapshotCount = _index.RemovedBySnapshotCount,
        recipeTypes = _index.Recipes.Values
            .GroupBy(r => r.RecipeType, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(20)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase),
    }, EclJson.Default);

    private async Task<string> BuildIndexAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<BuildIndexRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.InstanceId))
        {
            throw new InvalidOperationException("recipe_explorer.instance_required: 必须提供目标实例 ID（instanceId）。");
        }

        var instanceId = req.InstanceId.Trim();
        var next = new RecipeIndexState
        {
            InstanceId = instanceId,
            Mode = "Static-L1-Offline",
            IndexedAtUtc = DateTimeOffset.UtcNow,
        };

        var archivePaths = new List<(string RelativePath, string SourceKind)>();

        // 1. 扫描原版客户端 JAR（若提供或存在于 versions/）
        if (!string.IsNullOrWhiteSpace(req.VanillaJarRelativePath))
        {
            archivePaths.Add((req.VanillaJarRelativePath.Trim(), "vanilla-jar"));
        }

        // 2. 扫描 mods/*.jar
        var modsListing = await context.ListInstanceDirectoryAsync(instanceId, "mods", MaxArchivesToScan, cancellationToken).ConfigureAwait(false);
        if (modsListing.Success)
        {
            foreach (var entry in modsListing.Entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)))
            {
                archivePaths.Add((entry.RelativePath, "mod-jar"));
            }
        }

        // 3. 扫描指定存档数据包 saves/<world>/datapacks/*.zip
        if (!string.IsNullOrWhiteSpace(req.WorldName))
        {
            var dpDir = $"saves/{req.WorldName.Trim()}/datapacks";
            var dpListing = await context.ListInstanceDirectoryAsync(instanceId, dpDir, 64, cancellationToken).ConfigureAwait(false);
            if (dpListing.Success)
            {
                foreach (var entry in dpListing.Entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                {
                    archivePaths.Add((entry.RelativePath, "datapack"));
                }
            }
        }

        // 4. 检测 KubeJS / CraftTweaker 魔改脚本
        var kubeListing = await context.ListInstanceDirectoryAsync(instanceId, "kubejs/server_scripts", 32, cancellationToken).ConfigureAwait(false);
        next.HasKubeJsScripts = kubeListing.Success && kubeListing.Entries.Count > 0;
        var ctListing = await context.ListInstanceDirectoryAsync(instanceId, "scripts", 32, cancellationToken).ConfigureAwait(false);
        next.HasCraftTweakerScripts = ctListing.Success && ctListing.Entries.Any(e => e.Name.EndsWith(".zs", StringComparison.OrdinalIgnoreCase));

        // 5. 逐归档静态提取配方 JSON、物品 Tag 与中英文译名
        foreach (var (archivePath, sourceKind) in archivePaths.Take(MaxArchivesToScan))
        {
            await ScanArchiveIntoIndexAsync(instanceId, archivePath, sourceKind, next, context, cancellationToken).ConfigureAwait(false);
        }

        // 6. L3 混合层：自动读取实例内的 .ecl/recipe-snapshot.json（如存在）覆盖/合并 L1 静态索引
        var snapshotPath = string.IsNullOrWhiteSpace(req.SnapshotRelativePath)
            ? DefaultInstanceSnapshotPath
            : req.SnapshotRelativePath.Trim();
        var snapRead = await context.ReadInstanceFileAsync(instanceId, snapshotPath, cancellationToken).ConfigureAwait(false);
        if (snapRead.Success && snapRead.Content is { Length: > 0 })
        {
            ApplyRuntimeSnapshotBytes(snapRead.Content, next, sourceLabel: snapshotPath);
        }

        ResolveAllTags(next);
        _index = next;

        try
        {
            var meta = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                instanceId = next.InstanceId,
                mode = next.Mode,
                recipeCount = next.Recipes.Count,
                tagCount = next.Tags.Count,
                runtimeSnapshotApplied = next.RuntimeSnapshotApplied,
                indexedAtUtc = next.IndexedAtUtc,
            }, EclJson.Default));
            await context.WriteSelfDataAsync($"index-meta-{SanitizeFileSegment(instanceId)}.json", meta, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }

        return JsonSerializer.Serialize(new
        {
            instanceId = next.InstanceId,
            indexMode = next.Mode,
            scannedArchiveCount = next.ScannedArchives.Count,
            scannedArchives = next.ScannedArchives,
            recipeCount = next.Recipes.Count,
            itemNameCount = next.ItemNames.Count,
            tagCount = next.Tags.Count,
            hasKubeJsScripts = next.HasKubeJsScripts,
            hasCraftTweakerScripts = next.HasCraftTweakerScripts,
            runtimeSnapshotApplied = next.RuntimeSnapshotApplied,
            removedBySnapshotCount = next.RemovedBySnapshotCount,
            tweakerAdvisory = (next.HasKubeJsScripts || next.HasCraftTweakerScripts) && !next.RuntimeSnapshotApplied
                ? "检测到 KubeJS 或 CraftTweaker 脚本；当前显示 L1 离线静态配方，导入运行时快照（.ecl/recipe-snapshot.json）可 100% 同步魔改后的最终配方。"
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

        var (addedOrUpdated, removed) = ApplyRuntimeSnapshotBytes(snapshotBytes, _index, sourceLabel);
        ResolveAllTags(_index);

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
            addedOrUpdatedRecipes = addedOrUpdated,
            removedRecipes = removed,
            totalRecipes = _index.Recipes.Count,
            totalItemNames = _index.ItemNames.Count,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private static string BuildBridgeSpecJson() => JsonSerializer.Serialize(new
    {
        schemaVersion = SnapshotSchemaVersion,
        defaultInstancePath = DefaultInstanceSnapshotPath,
        description = "L3 混合方案运行时配方快照协议：由游戏端在加载完 KubeJS/CraftTweaker/模组后导出最终 RecipeManager 状态，ECL 离线读取并自动覆盖 L1 静态索引。",
        kubeJsExporterScriptPath = "kubejs/server_scripts/ecl_recipe_snapshot_export.js",
        kubeJsExporterSnippet = """
// 在整合包世界加载后导出最终配方快照至 .ecl/recipe-snapshot.json，供 ECL Recipe Explorer L3 离线读取
ServerEvents.recipes(event => {
  // 可选：记录被移除的配方 ID 与新增配方并写入 .ecl/recipe-snapshot.json
});
""",
        sampleSnapshot = new
        {
            schemaVersion = SnapshotSchemaVersion,
            minecraftVersion = "1.21.4",
            loader = "neoforge",
            exportedAtUtc = "2026-12-30T00:00:00Z",
            removedRecipeIds = new[] { "minecraft:crafting_table" },
            itemNames = new Dictionary<string, LocalizedItemName>
            {
                ["minecraft:crafting_table"] = new("工作台", "Crafting Table"),
            },
            tags = new Dictionary<string, string[]>
            {
                ["minecraft:planks"] = ["minecraft:oak_planks", "minecraft:spruce_planks"],
            },
            recipes = new object[]
            {
                new
                {
                    recipeId = "kubejs:custom_crafting_table",
                    recipeType = "minecraft:crafting_shaped",
                    outputs = new[] { new { itemId = "minecraft:crafting_table", count = 1 } },
                    inputs = new[] { new { itemOrTag = "#minecraft:planks", count = 4 } },
                },
            },
        },
    }, EclJson.Default);

    private string SearchRecipesAndItems(string? payload)
    {
        var req = ParsePayload<SearchRequest>(payload);
        var query = req.Query?.Trim() ?? string.Empty;
        var typeFilter = req.RecipeType?.Trim();
        var modFilter = req.ModNamespace?.Trim();
        var limit = Math.Clamp(req.Limit <= 0 ? 30 : req.Limit, 1, 200);

        var matchedRecipes = _index.Recipes.Values
            .Where(r =>
            {
                if (!string.IsNullOrWhiteSpace(typeFilter) &&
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
            .Where(r => r.Outputs.Any(o => string.Equals(o.ItemId, targetItem, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(r => r.SourceKind == "runtime-snapshot")
            .ThenBy(r => r.RecipeId, StringComparer.Ordinal)
            .Select(FormatRecipeView)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            action = "lookup-recipes",
            itemId = targetItem,
            displayName = GetItemDisplayName(targetItem),
            indexMode = _index.Mode,
            recipeCount = recipes.Length,
            recipes,
            nativeUiDocument = BuildNativeUiObject($"物品 {GetItemDisplayName(targetItem)} ({targetItem}) 共有 {recipes.Length} 条合成配方"),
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
            .Where(kv => kv.Value.Contains(targetItem))
            .Select(kv => "#" + kv.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var uses = _index.Recipes.Values
            .Where(r => r.Inputs.Any(i =>
                string.Equals(i.ItemOrTag, targetItem, StringComparison.OrdinalIgnoreCase) ||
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
            nativeUiDocument = BuildNativeUiObject($"物品 {GetItemDisplayName(targetItem)} ({targetItem}) 可用于 {uses.Length} 条配方（匹配 {containingTags.Count} 个物品标签）"),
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

        var outEntry = recipe.Outputs.First(o => string.Equals(o.ItemId, resolvedItem, StringComparison.OrdinalIgnoreCase));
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
            .Where(r => r.Outputs.Any(o => string.Equals(o.ItemId, itemId, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(r => r.SourceKind == "runtime-snapshot")
            .ThenByDescending(r => r.RecipeType is "minecraft:crafting_shaped" or "minecraft:crafting_shapeless")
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
            return;
        }

        var relevantEntries = new List<string>();
        using (var doc = JsonDocument.Parse(listing.PayloadJson))
        {
            foreach (var item in doc.RootElement.GetProperty("entries").EnumerateArray())
            {
                if (item.GetProperty("isDirectory").GetBoolean())
                {
                    continue;
                }

                var rel = (item.GetProperty("relativePath").GetString() ?? string.Empty).Replace('\\', '/');
                if (IsRecipeJsonPath(rel) || IsItemTagJsonPath(rel) || IsLangJsonPath(rel))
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
        foreach (var entryPath in relevantEntries)
        {
            var read = await context.ExecuteArchiveOperationAsync(
                new AdditionArchiveRequest("read", "instance", instanceId, archiveRelPath, entryPath, 0, MaxEntryBytes),
                cancellationToken).ConfigureAwait(false);
            if (!read.Success || read.Content is not { Length: > 0 })
            {
                continue;
            }

            if (IsLangJsonPath(entryPath))
            {
                ParseLangJson(entryPath, read.Content, index);
            }
            else if (IsItemTagJsonPath(entryPath))
            {
                ParseTagJson(entryPath, read.Content, index);
            }
            else if (IsRecipeJsonPath(entryPath))
            {
                ParseRecipeJson(entryPath, read.Content, sourceKind, archiveRelPath, index);
            }
        }
    }

    private static (int AddedOrUpdated, int Removed) ApplyRuntimeSnapshotBytes(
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
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                index.ItemNames[id] = MergeItemNames(index.ItemNames.GetValueOrDefault(id), names.ZhCn, names.EnUs);
            }
        }

        if (snapshot.Tags is { Count: > 0 })
        {
            foreach (var (rawTag, values) in snapshot.Tags)
            {
                var tagKey = NormalizeItemId(rawTag.TrimStart('#'));
                if (string.IsNullOrWhiteSpace(tagKey) || values is null)
                {
                    continue;
                }

                index.Tags[tagKey] = new HashSet<string>(values.Select(NormalizeItemOrTag).Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
            }
        }

        var added = 0;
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
                    sourceLabel);
                added++;
            }
        }

        index.RuntimeSnapshotApplied = true;
        index.RemovedBySnapshotCount += removed;
        index.Mode = "Hybrid-L3-RuntimeVerified";
        return (added, removed);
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
        // data/<ns>/tags/item/<path>.json 或 data/<ns>/tags/items/<path>.json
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

    private static void ParseRecipeJson(string entryPath, byte[] bytes, string sourceKind, string archivePath, RecipeIndexState index)
    {
        // data/<ns>/recipe/<path>.json 或 data/<ns>/recipes/<path>.json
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
            using var doc = JsonDocument.Parse(StripUtf8Bom(bytes));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var recipeType = root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? NormalizeItemId(typeEl.GetString())
                : "minecraft:unknown";

            var inputs = new List<RecipeIngredient>();
            var outputs = new List<RecipeOutput>();
            string[]? pattern = null;
            double? xp = root.TryGetProperty("experience", out var xpEl) && xpEl.TryGetDouble(out var xpVal) ? xpVal : null;
            int? cookTime = root.TryGetProperty("cookingtime", out var ctEl) && ctEl.TryGetInt32(out var ctVal) ? ctVal : null;

            if (recipeType == "minecraft:crafting_shaped")
            {
                ParseShapedIngredients(root, inputs, out pattern);
            }
            else if (recipeType is "minecraft:smithing_transform" or "minecraft:smithing_trim")
            {
                TryAddSingleIngredient(root, "template", inputs, "template");
                TryAddSingleIngredient(root, "base", inputs, "base");
                TryAddSingleIngredient(root, "addition", inputs, "addition");
            }
            else
            {
                // 兼容原版无序/烧炼/切石以及 Create / Mekanism / Thermal / AE2 等通用 JSON 模组配方
                TryAddIngredientList(root, "ingredients", inputs);
                TryAddIngredientList(root, "inputs", inputs);
                TryAddSingleIngredient(root, "ingredient", inputs, null);
                TryAddSingleIngredient(root, "input", inputs, null);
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

    private static void ParseShapedIngredients(JsonElement root, List<RecipeIngredient> inputs, out string[]? pattern)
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
                var itemOrTag = ExtractIngredientIdentifier(ingEl);
                if (!string.IsNullOrWhiteSpace(itemOrTag))
                {
                    inputs.Add(new RecipeIngredient(itemOrTag, count, symbol.ToString()));
                }
            }
        }
    }

    private static void TryAddIngredientList(JsonElement root, string propName, List<RecipeIngredient> inputs)
    {
        if (!root.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in arr.EnumerateArray())
        {
            var id = ExtractIngredientIdentifier(item);
            if (!string.IsNullOrWhiteSpace(id))
            {
                var count = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("count", out var cEl) && cEl.TryGetInt32(out var c) ? Math.Max(1, c) : 1;
                inputs.Add(new RecipeIngredient(id, count, null));
            }
        }
    }

    private static void TryAddSingleIngredient(JsonElement root, string propName, List<RecipeIngredient> inputs, string? slot)
    {
        if (!root.TryGetProperty(propName, out var el))
        {
            return;
        }

        var id = ExtractIngredientIdentifier(el);
        if (!string.IsNullOrWhiteSpace(id))
        {
            var count = el.ValueKind == JsonValueKind.Object && el.TryGetProperty("count", out var cEl) && cEl.TryGetInt32(out var c) ? Math.Max(1, c) : 1;
            inputs.Add(new RecipeIngredient(id, count, slot));
        }
    }

    private static string? ExtractIngredientIdentifier(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            return NormalizeItemOrTag(el.GetString());
        }

        if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0)
        {
            return ExtractIngredientIdentifier(el[0]);
        }

        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.String)
            {
                return NormalizeItemId(itemEl.GetString());
            }

            if (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                return NormalizeItemId(idEl.GetString());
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

        var count = el.TryGetProperty("count", out var cEl) && cEl.TryGetInt32(out var c) ? Math.Max(1, c) : fallbackCount;
        double? chance = el.TryGetProperty("chance", out var chEl) && chEl.TryGetDouble(out var ch) ? ch : null;
        outputs.Add(new RecipeOutput(normalized, count, chance));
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

    private object FormatRecipeView(IndexedRecipe recipe) => new
    {
        recipe.RecipeId,
        recipe.Namespace,
        recipe.RecipeType,
        recipe.Pattern,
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

    private bool MatchesItemQuery(string itemOrTag, string query)
    {
        if (itemOrTag.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var clean = itemOrTag.TrimStart('#');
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
        if (_index.ItemNames.TryGetValue(itemId, out var names))
        {
            if (!string.IsNullOrWhiteSpace(names.ZhCn))
            {
                return names.ZhCn;
            }

            if (!string.IsNullOrWhiteSpace(names.EnUs))
            {
                return names.EnUs;
            }
        }

        return itemId;
    }

    private static LocalizedItemName MergeItemNames(LocalizedItemName? existing, string? zhCn, string? enUs) =>
        new(
            !string.IsNullOrWhiteSpace(zhCn) ? zhCn : existing?.ZhCn,
            !string.IsNullOrWhiteSpace(enUs) ? enUs : existing?.EnUs);

    private static bool IsRecipeJsonPath(string path) =>
        path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) &&
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        (path.Contains("/recipe/", StringComparison.OrdinalIgnoreCase) || path.Contains("/recipes/", StringComparison.OrdinalIgnoreCase)) &&
        !path.Contains("/advancement", StringComparison.OrdinalIgnoreCase);

    private static bool IsItemTagJsonPath(string path) =>
        path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) &&
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        (path.Contains("/tags/item/", StringComparison.OrdinalIgnoreCase) || path.Contains("/tags/items/", StringComparison.OrdinalIgnoreCase));

    private static bool IsLangJsonPath(string path) =>
        path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) &&
        (path.EndsWith("/lang/zh_cn.json", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/lang/en_us.json", StringComparison.OrdinalIgnoreCase));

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

    private string BuildNativeUiJson() => JsonSerializer.Serialize(BuildNativeUiObject(), EclJson.Default);

    private object BuildNativeUiObject(string? customSummary = null)
    {
        var summary = customSummary ??
                      $"模式：{_index.Mode} · 实例：{_index.InstanceId ?? "未索引"} · 配方 {_index.Recipes.Count} 条 · 物品译名 {_index.ItemNames.Count} 条 · 标签 {_index.Tags.Count} 个";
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

    private sealed record LocalizedItemName(string? ZhCn, string? EnUs);
    private sealed record RecipeIngredient(string ItemOrTag, int Count, string? Slot);
    private sealed record RecipeOutput(string ItemId, int Count, double? Chance);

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
        string SourceOrigin);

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
        public string Mode { get; set; } = "Empty";
        public DateTimeOffset IndexedAtUtc { get; set; }
        public bool HasKubeJsScripts { get; set; }
        public bool HasCraftTweakerScripts { get; set; }
        public bool RuntimeSnapshotApplied { get; set; }
        public int RemovedBySnapshotCount { get; set; }
        public List<string> ScannedArchives { get; } = [];
        public Dictionary<string, IndexedRecipe> Recipes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, LocalizedItemName> ItemNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> ResolvedTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class RuntimeRecipeSnapshot
    {
        public int SchemaVersion { get; set; }
        public string? MinecraftVersion { get; set; }
        public string? Loader { get; set; }
        public List<string>? RemovedRecipeIds { get; set; }
        public Dictionary<string, LocalizedItemName>? ItemNames { get; set; }
        public Dictionary<string, List<string>>? Tags { get; set; }
        public List<SnapshotRecipeEntry>? Recipes { get; set; }
    }

    private sealed class SnapshotRecipeEntry
    {
        public string? RecipeId { get; set; }
        public string? RecipeType { get; set; }
        public List<SnapshotIngredientEntry>? Inputs { get; set; }
        public List<SnapshotOutputEntry>? Outputs { get; set; }
        public string[]? Pattern { get; set; }
        public double? Experience { get; set; }
        public int? CookingTime { get; set; }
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

    private sealed class BuildIndexRequest
    {
        public string? InstanceId { get; set; }
        public string? VanillaJarRelativePath { get; set; }
        public string? WorldName { get; set; }
        public string? SnapshotRelativePath { get; set; }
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
        public int Limit { get; set; } = 30;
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
}
