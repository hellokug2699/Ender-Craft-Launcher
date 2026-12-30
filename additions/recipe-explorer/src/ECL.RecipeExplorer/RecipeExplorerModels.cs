// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ecl.World.Nbt;

namespace Ecl.RecipeExplorer;

internal sealed record CategoryCatalystSpec(
    string CategoryPattern,
    string CatalystItemId,
    string DisplayName,
    string LayoutKind,
    string[] TextureCandidates);

internal sealed record ResourceCostEntry(
    string Kind,
    string Id,
    string Label,
    double Amount,
    string Unit,
    string? Detail = null);

internal sealed record InWorldCondition(
    string ActionType,
    string MediumId,
    string MediumName,
    bool ConsumesMedium,
    string Summary);

internal sealed record MachineBlueprintBlock(
    int X,
    int Y,
    int Z,
    string PrimaryBlockId,
    IReadOnlyList<string> Elements,
    string? SelectorTag);

internal sealed record MachineBlockMaterial(
    string BlockId,
    string DisplayName,
    int Count,
    int Stacks,
    int Remainder);

internal sealed record ModularMachineBlueprint(
    string MachineId,
    string DisplayName,
    string ColorHex,
    bool HasFactory,
    bool FactoryOnly,
    string SourcePath,
    int SizeX,
    int SizeY,
    int SizeZ,
    int TotalBlockCount,
    IReadOnlyList<MachineBlueprintBlock> Blocks,
    IReadOnlyList<MachineBlockMaterial> Materials);

internal static class CategoryCatalystCatalog
{
    private static readonly CategoryCatalystSpec[] BuiltInSpecs =
    [
        new("minecraft:crafting_shaped", "minecraft:crafting_table", "工作台（有序合成）", "grid3x3", ["assets/minecraft/textures/block/crafting_table_front.png", "assets/minecraft/textures/blocks/crafting_table_front.png"]),
        new("forge:ore_shaped", "minecraft:crafting_table", "工作台（矿辞有序）", "grid3x3", ["assets/minecraft/textures/block/crafting_table_front.png", "assets/minecraft/textures/blocks/crafting_table_front.png"]),
        new("minecraft:crafting_shapeless", "minecraft:crafting_table", "工作台（无序合成）", "shapeless", ["assets/minecraft/textures/block/crafting_table_top.png", "assets/minecraft/textures/blocks/crafting_table_top.png"]),
        new("forge:ore_shapeless", "minecraft:crafting_table", "工作台（矿辞无序）", "shapeless", ["assets/minecraft/textures/block/crafting_table_top.png", "assets/minecraft/textures/blocks/crafting_table_top.png"]),
        new("minecraft:smelting", "minecraft:furnace", "熔炉烧炼", "smelting", ["assets/minecraft/textures/block/furnace_front.png", "assets/minecraft/textures/blocks/furnace_front_off.png"]),
        new("minecraft:blasting", "minecraft:blast_furnace", "高炉熔炼", "smelting", ["assets/minecraft/textures/block/blast_furnace_front.png"]),
        new("minecraft:smoking", "minecraft:smoker", "烟熏炉烹饪", "smelting", ["assets/minecraft/textures/block/smoker_front.png"]),
        new("minecraft:campfire_cooking", "minecraft:campfire", "营火烹饪", "smelting", ["assets/minecraft/textures/item/campfire.png"]),
        new("minecraft:stonecutting", "minecraft:stonecutter", "切石机", "stonecutting", ["assets/minecraft/textures/block/stonecutter_side.png"]),
        new("minecraft:smithing_transform", "minecraft:smithing_table", "锻造台", "smithing", ["assets/minecraft/textures/block/smithing_table_front.png"]),
        new("minecraft:smithing_trim", "minecraft:smithing_table", "锻造台（纹饰）", "smithing", ["assets/minecraft/textures/block/smithing_table_top.png"]),

        // 主流魔法/科技模组 JEI 催化器映射（神秘时代、深渊世界、植物魔法、自然灵气、血魔法、世界内流体合成、模块化机械）
        new("thaumcraft:infusion", "thaumcraft:infusion_matrix", "神秘时代 · 注魔合成", "machine", ["assets/thaumcraft/textures/blocks/matrix_cost.png", "assets/thaumcraft/textures/blocks/matrix_speed.png"]),
        new("thaumcraft:arcane", "thaumcraft:arcane_workbench", "神秘时代 · 奥术工作台", "grid3x3", ["assets/thaumcraft/textures/blocks/arcane_workbench_top.png"]),
        new("thaumcraft:crucible", "thaumcraft:crucible", "神秘时代 · 坩埚炼金", "in_world", ["assets/thaumcraft/textures/blocks/crucible_side.png"]),
        new("abyssalcraft:ritual", "abyssalcraft:necronomicon", "深渊世界 · 深渊仪式", "machine", ["assets/abyssalcraft/textures/gui/necronomicon.png", "assets/abyssalcraft/textures/blocks/altar.png"]),
        new("abyssalcraft:transmutation", "abyssalcraft:transmutator", "深渊世界 · 嬗变器", "machine", ["assets/abyssalcraft/textures/blocks/altar.png"]),
        new("botania:mana_infusion", "botania:pool", "植物魔法 · 魔力池灌注", "in_world", ["assets/botania/textures/blocks/pool_infinite.png", "assets/botania/textures/gui/manainfusionoverlay.png"]),
        new("botania:pure_daisy", "botania:specialflower", "植物魔法 · 白雏菊转化", "in_world", ["assets/botania/textures/blocks/livingrock.png"]),
        new("botania:runic_altar", "botania:runealtar", "植物魔法 · 符文祭坛", "machine", ["assets/botania/textures/blocks/runic_altar_side.png"]),
        new("botania:elven_trade", "botania:alfheimportal", "植物魔法 · 精灵门交易", "in_world", ["assets/botania/textures/blocks/livingwood.png"]),
        new("naturesaura:altar", "naturesaura:nature_altar", "自然灵气 · 自然祭坛", "machine", ["assets/naturesaura/textures/blocks/nature_altar.png", "assets/naturesaura/textures/gui/jei/altar.png"]),
        new("naturesaura:tree_ritual", "naturesaura:wood_stand", "自然灵气 · 森林仪式", "machine", ["assets/naturesaura/textures/items/aura_bottle.png"]),
        new("bloodmagic:altar", "bloodmagic:altar", "血魔法 · 血之祭坛", "machine", ["assets/bloodmagic/textures/blocks/bloodaltar_side.png"]),
        new("inworldcrafting:fluid_to_item", "minecraft:water_bucket", "世界内流体转化（投掷）", "in_world", ["assets/minecraft/textures/item/water_bucket.png", "assets/minecraft/textures/items/bucket_water.png"]),
        new("inworldcrafting:fluid_to_fluid", "minecraft:water_bucket", "世界内流体转换", "in_world", ["assets/minecraft/textures/item/water_bucket.png", "assets/minecraft/textures/items/bucket_water.png"]),
        new("inworldcrafting:explode_item", "minecraft:tnt", "世界内爆炸转化", "in_world", ["assets/minecraft/textures/block/tnt_side.png", "assets/minecraft/textures/blocks/tnt_side.png"]),
        new("inworldcrafting:burn_item", "minecraft:flint_and_steel", "世界内火焰转化", "in_world", ["assets/minecraft/textures/item/flint_and_steel.png", "assets/minecraft/textures/items/flint_and_steel.png"]),
        new("inworldcrafting:item_to_block", "minecraft:grass_block", "世界内物品转方块", "in_world", ["assets/minecraft/textures/block/grass_block_side.png"]),
        new("modularmachinery:", "modularmachinery:blockcontroller", "模块化机械", "machine", ["assets/modularmachinery/textures/blocks/blockcontroller.png", "assets/modularmachinery/textures/blocks/overlay_controller.png"]),
        new("avaritia:extreme_crafting", "avaritia:extreme_crafting_table", "无尽贪婪 · 终极工作台", "machine", ["assets/avaritia/textures/blocks/extreme_crafting_table_top.png"]),
        new("extendedcrafting:", "extendedcrafting:table_ultimate", "扩展合成", "machine", ["assets/extendedcrafting/textures/blocks/table_ultimate_top.png"]),
    ];

    public static CategoryCatalystSpec Resolve(string recipeType)
    {
        var key = recipeType.Trim().ToLowerInvariant();
        foreach (var spec in BuiltInSpecs)
        {
            if (key.Equals(spec.CategoryPattern, StringComparison.OrdinalIgnoreCase) ||
                (spec.CategoryPattern.EndsWith(':') && key.StartsWith(spec.CategoryPattern, StringComparison.OrdinalIgnoreCase)))
            {
                return spec;
            }
        }

        if (key.Contains("inworld", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("fluid_transform", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("crucible", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("pure_daisy", StringComparison.OrdinalIgnoreCase))
        {
            return new CategoryCatalystSpec(key, "minecraft:water_bucket", recipeType, "in_world", []);
        }

        return new CategoryCatalystSpec(key, key, recipeType, "machine", []);
    }

    public static IReadOnlyList<string> MatchCategoriesForTexturePath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        var matched = new List<string>();
        foreach (var spec in BuiltInSpecs)
        {
            if (spec.TextureCandidates.Any(c => string.Equals(c, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                matched.Add(spec.CategoryPattern);
            }
        }

        return matched;
    }
}

internal static class ModularMachineBlueprintParser
{
    private const int MaxVoxelAxis = 48;
    private const int MaxEmittedVoxels = 4096;

    public static ModularMachineBlueprint? TryParse(
        byte[] jsonBytes,
        string sourcePath,
        Func<string, string> resolveDisplayName)
    {
        try
        {
            var span = jsonBytes.Length >= 3 && jsonBytes[0] == 0xEF && jsonBytes[1] == 0xBB && jsonBytes[2] == 0xBF
                ? jsonBytes.AsMemory(3)
                : jsonBytes.AsMemory();
            using var doc = JsonDocument.Parse(span, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var machineId = root.TryGetProperty("registryname", out var rn) && rn.ValueKind == JsonValueKind.String
                ? rn.GetString()!.Trim().ToLowerInvariant()
                : Path.GetFileNameWithoutExtension(sourcePath).ToLowerInvariant();
            var rawName = root.TryGetProperty("localizedname", out var ln) && ln.ValueKind == JsonValueKind.String
                ? StripFormatting(ln.GetString()!)
                : machineId;
            var colorHex = root.TryGetProperty("color", out var col) && col.ValueKind == JsonValueKind.String
                ? NormalizeHexColor(col.GetString()!)
                : "#7C5CFF";
            var hasFactory = root.TryGetProperty("has-factory", out var hf) && hf.ValueKind == JsonValueKind.True;
            var factoryOnly = root.TryGetProperty("factory-only", out var fo) && fo.ValueKind == JsonValueKind.True;

            var blocks = new List<MachineBlueprintBlock>();
            var hasControllerAtOrigin = false;
            if (root.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var xs = ReadCoordList(part, "x");
                    var ys = ReadCoordList(part, "y");
                    var zs = ReadCoordList(part, "z");
                    var elements = ReadElements(part);
                    if (elements.Count == 0)
                    {
                        continue;
                    }

                    var selectorTag = part.TryGetProperty("selector-tag", out var st) && st.ValueKind == JsonValueKind.String
                        ? st.GetString()
                        : null;
                    var primary = elements[0];

                    foreach (var x in xs)
                    {
                        foreach (var y in ys)
                        {
                            foreach (var z in zs)
                            {
                                if (x == 0 && y == 0 && z == 0)
                                {
                                    hasControllerAtOrigin = true;
                                }

                                blocks.Add(new MachineBlueprintBlock(x, y, z, primary, elements, selectorTag));
                                if (blocks.Count >= 65536)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            if (!hasControllerAtOrigin)
            {
                blocks.Insert(0, new MachineBlueprintBlock(0, 0, 0, "modularmachinery:blockcontroller", ["modularmachinery:blockcontroller"], "controller"));
            }

            if (blocks.Count == 0)
            {
                return null;
            }

            var minX = blocks.Min(b => b.X);
            var maxX = blocks.Max(b => b.X);
            var minY = blocks.Min(b => b.Y);
            var maxY = blocks.Max(b => b.Y);
            var minZ = blocks.Min(b => b.Z);
            var maxZ = blocks.Max(b => b.Z);

            var sizeX = Math.Max(1, maxX - minX + 1);
            var sizeY = Math.Max(1, maxY - minY + 1);
            var sizeZ = Math.Max(1, maxZ - minZ + 1);

            var shifted = blocks.Select(b => b with { X = b.X - minX, Y = b.Y - minY, Z = b.Z - minZ }).ToList();
            var materials = shifted
                .GroupBy(b => b.PrimaryBlockId, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var cnt = g.Count();
                    return new MachineBlockMaterial(g.Key, resolveDisplayName(g.Key), cnt, cnt / 64, cnt % 64);
                })
                .OrderByDescending(m => m.Count)
                .ThenBy(m => m.BlockId, StringComparer.Ordinal)
                .ToList();

            return new ModularMachineBlueprint(
                machineId,
                string.IsNullOrWhiteSpace(rawName) ? machineId : rawName,
                colorHex,
                hasFactory,
                factoryOnly,
                sourcePath,
                sizeX,
                sizeY,
                sizeZ,
                shifted.Count,
                shifted,
                materials);
        }
        catch
        {
            return null;
        }
    }

    public static object BuildNativeUiVoxelDocument(ModularMachineBlueprint bp)
    {
        var maxAxis = Math.Max(bp.SizeX, Math.Max(bp.SizeY, bp.SizeZ));
        var step = maxAxis > MaxVoxelAxis ? (int)Math.Ceiling(maxAxis / (double)MaxVoxelAxis) : 1;
        var sx = Math.Max(1, (int)Math.Ceiling(bp.SizeX / (double)step));
        var sy = Math.Max(1, (int)Math.Ceiling(bp.SizeY / (double)step));
        var sz = Math.Max(1, (int)Math.Ceiling(bp.SizeZ / (double)step));

        var palette = new List<string>();
        var colorByBlock = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var voxels = new List<int[]>();
        var seenCoords = new HashSet<(int, int, int)>();

        foreach (var block in bp.Blocks)
        {
            var vx = Math.Clamp(block.X / step, 0, sx - 1);
            var vy = Math.Clamp(block.Y / step, 0, sy - 1);
            var vz = Math.Clamp(block.Z / step, 0, sz - 1);
            if (!seenCoords.Add((vx, vy, vz)))
            {
                continue;
            }

            if (!colorByBlock.TryGetValue(block.PrimaryBlockId, out var colorIdx))
            {
                colorIdx = palette.Count;
                palette.Add(ChooseBlockColorHex(block.PrimaryBlockId, bp.ColorHex));
                colorByBlock[block.PrimaryBlockId] = colorIdx;
            }

            voxels.Add([vx, vy, vz, colorIdx]);
            if (voxels.Count >= MaxEmittedVoxels)
            {
                break;
            }
        }

        return new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = $"多方块结构：{bp.DisplayName}",
            children = new object[]
            {
                new
                {
                    type = "text",
                    text = $"机器 ID：{bp.MachineId} · 尺寸 {bp.SizeX}×{bp.SizeY}×{bp.SizeZ} · 共 {bp.TotalBlockCount} 个方块（{bp.Materials.Count} 种材料）{(bp.HasFactory ? " · 支持工厂并行" : string.Empty)}",
                },
                new
                {
                    type = "voxel3d",
                    id = "mm-structure-preview",
                    sizeX = sx,
                    sizeY = sy,
                    sizeZ = sz,
                    caption = $"{bp.DisplayName}（{bp.SizeX}×{bp.SizeY}×{bp.SizeZ}，{bp.TotalBlockCount} 方块{(step > 1 ? $"，下采样 1:{step}" : string.Empty)}）",
                    yaw = 38.0,
                    pitch = 24.0,
                    zoom = 1.0,
                    palette,
                    voxels,
                },
            },
        };
    }

    /// <summary>导出标准 Minecraft 原版 Structure .nbt（GZip 压缩），可直接交给 ecl.schematic-preview 做 2D 分层切片与 3D 预览。</summary>
    public static byte[] ExportVanillaStructureNbtBytes(ModularMachineBlueprint bp)
    {
        var sizeList = NbtTag.List("size", NbtTagType.Int);
        sizeList.AddTo(NbtTag.Of(NbtTagType.Int, string.Empty, bp.SizeX));
        sizeList.AddTo(NbtTag.Of(NbtTagType.Int, string.Empty, bp.SizeY));
        sizeList.AddTo(NbtTag.Of(NbtTagType.Int, string.Empty, bp.SizeZ));

        var paletteMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var paletteList = NbtTag.List("palette", NbtTagType.Compound);
        var blocksList = NbtTag.List("blocks", NbtTagType.Compound);

        foreach (var b in bp.Blocks)
        {
            var baseName = StripMeta(b.PrimaryBlockId);
            if (!paletteMap.TryGetValue(baseName, out var stateIdx))
            {
                stateIdx = paletteMap.Count;
                paletteMap[baseName] = stateIdx;
                paletteList.AddTo(NbtTag.Compound().Add("Name", NbtTagType.String, baseName));
            }

            var posList = NbtTag.List("pos", NbtTagType.Int);
            posList.AddTo(NbtTag.Of(NbtTagType.Int, string.Empty, b.X));
            posList.AddTo(NbtTag.Of(NbtTagType.Int, string.Empty, b.Y));
            posList.AddTo(NbtTag.Of(NbtTagType.Int, string.Empty, b.Z));

            blocksList.AddTo(NbtTag.Compound()
                .Add("state", NbtTagType.Int, stateIdx)
                .Add(posList));
        }

        var root = NbtTag.Compound()
            .Add("DataVersion", NbtTagType.Int, 1343) // 1.12.2 DataVersion（兼容 1.12.2–1.21+ 原版结构解析）
            .Add(sizeList)
            .Add(paletteList)
            .Add(blocksList)
            .Add(NbtTag.List("entities", NbtTagType.Compound));

        using var ms = new MemoryStream();
        NbtFile.Write(ms, root, NbtCompression.Gzip);
        return ms.ToArray();
    }

    private static List<int> ReadCoordList(JsonElement part, string propName)
    {
        if (!part.TryGetProperty(propName, out var el))
        {
            return [0];
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var single))
        {
            return [single];
        }

        var result = new List<int>();
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.TryGetInt32(out var v))
                {
                    result.Add(v);
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Object &&
                 el.TryGetProperty("min", out var minEl) && minEl.TryGetInt32(out var min) &&
                 el.TryGetProperty("max", out var maxEl) && maxEl.TryGetInt32(out var max))
        {
            var lo = Math.Min(min, max);
            var hi = Math.Min(lo + 64, Math.Max(min, max));
            for (var v = lo; v <= hi; v++)
            {
                result.Add(v);
            }
        }

        return result.Count > 0 ? result : [0];
    }

    private static List<string> ReadElements(JsonElement part)
    {
        var list = new List<string>();
        if (!part.TryGetProperty("elements", out var el))
        {
            return list;
        }

        if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
        {
            list.Add(el.GetString()!.Trim().ToLowerInvariant());
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    list.Add(item.GetString()!.Trim().ToLowerInvariant());
                }
            }
        }

        return list;
    }

    private static string ChooseBlockColorHex(string blockId, string machineAccentHex)
    {
        if (blockId.Contains("controller", StringComparison.OrdinalIgnoreCase))
        {
            return "#F59E0B";
        }

        if (blockId.Contains("input", StringComparison.OrdinalIgnoreCase))
        {
            return "#22C55E";
        }

        if (blockId.Contains("output", StringComparison.OrdinalIgnoreCase))
        {
            return "#EF4444";
        }

        if (blockId.Contains("glass", StringComparison.OrdinalIgnoreCase) || blockId.Contains("ice", StringComparison.OrdinalIgnoreCase))
        {
            return "#38BDF8";
        }

        if (blockId.Contains("casing", StringComparison.OrdinalIgnoreCase))
        {
            return machineAccentHex == "#000000" ? "#6366F1" : machineAccentHex;
        }

        // 确定性哈希分配区分色板
        var hash = 17;
        foreach (var ch in blockId)
        {
            hash = unchecked(hash * 31 + ch);
        }

        string[] palette = ["#94A3B8", "#64748B", "#818CF8", "#A78BFA", "#34D399", "#FBBF24", "#FB923C", "#F472B6", "#60A5FA"];
        return palette[Math.Abs(hash) % palette.Length];
    }

    private static string NormalizeHexColor(string raw)
    {
        var clean = raw.Trim().TrimStart('#');
        if (clean.Length == 6 && clean.All(Uri.IsHexDigit))
        {
            return "#" + clean.ToUpperInvariant();
        }

        return "#7C5CFF";
    }

    private static string StripFormatting(string text)
    {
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

        return sb.ToString().Trim();
    }

    private static string StripMeta(string id)
    {
        var at = id.IndexOf('@');
        return at > 0 ? id[..at] : id;
    }
}
