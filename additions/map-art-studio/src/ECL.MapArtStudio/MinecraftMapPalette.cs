// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.MapArtStudio;

/// <summary>
/// Minecraft 原版地图基础颜色与候选方块表（ADR 0064 §4/§6）：
/// 每种地图颜色均可由多个候选方块产生，绝不把单一候选伪装成唯一原始方块事实。
/// </summary>
internal sealed record MapBaseColor(
    int BaseId,
    string Name,
    byte R,
    byte G,
    byte B,
    IReadOnlyList<string> CandidateBlocks);

internal sealed record MapShadeColor(
    byte MapColorId,
    int BaseId,
    int ShadeIndex,
    string BaseName,
    byte R,
    byte G,
    byte B,
    IReadOnlyList<string> CandidateBlocks);

internal static class MinecraftMapPalette
{
    private static readonly int[] ShadeMultipliers = [180, 220, 255, 135];

    public static IReadOnlyList<MapBaseColor> BaseColors { get; } =
    [
        new(1, "GRASS", 127, 178, 56, ["minecraft:grass_block", "minecraft:slime_block"]),
        new(2, "SAND", 247, 233, 163, ["minecraft:sand", "minecraft:sandstone", "minecraft:birch_planks", "minecraft:bone_block"]),
        new(3, "WOOL", 199, 199, 199, ["minecraft:cobweb", "minecraft:mushroom_stem"]),
        new(4, "FIRE", 255, 0, 0, ["minecraft:redstone_block", "minecraft:tnt", "minecraft:lava"]),
        new(5, "ICE", 160, 160, 255, ["minecraft:ice", "minecraft:packed_ice", "minecraft:blue_ice"]),
        new(6, "METAL", 167, 167, 167, ["minecraft:iron_block", "minecraft:grindstone"]),
        new(7, "PLANT", 0, 124, 0, ["minecraft:oak_leaves", "minecraft:spruce_leaves", "minecraft:fern"]),
        new(8, "SNOW", 255, 255, 255, ["minecraft:snow_block", "minecraft:white_wool", "minecraft:white_concrete"]),
        new(9, "CLAY", 164, 168, 184, ["minecraft:clay", "minecraft:infested_stone"]),
        new(10, "DIRT", 151, 109, 77, ["minecraft:dirt", "minecraft:jungle_planks", "minecraft:granite"]),
        new(11, "STONE", 112, 112, 112, ["minecraft:stone", "minecraft:cobblestone", "minecraft:andesite", "minecraft:gravel"]),
        new(12, "WATER", 64, 64, 255, ["minecraft:water"]),
        new(13, "WOOD", 143, 119, 72, ["minecraft:oak_planks", "minecraft:oak_log", "minecraft:crafting_table"]),
        new(14, "QUARTZ", 255, 252, 245, ["minecraft:quartz_block", "minecraft:diorite", "minecraft:sea_lantern"]),
        new(15, "COLOR_ORANGE", 216, 127, 51, ["minecraft:orange_wool", "minecraft:orange_concrete", "minecraft:pumpkin", "minecraft:copper_block"]),
        new(16, "COLOR_MAGENTA", 178, 76, 216, ["minecraft:magenta_wool", "minecraft:magenta_concrete", "minecraft:purpur_block"]),
        new(17, "COLOR_LIGHT_BLUE", 102, 153, 216, ["minecraft:light_blue_wool", "minecraft:light_blue_concrete"]),
        new(18, "COLOR_YELLOW", 229, 229, 51, ["minecraft:yellow_wool", "minecraft:yellow_concrete", "minecraft:hay_block", "minecraft:sponge"]),
        new(19, "COLOR_LIGHT_GREEN", 127, 204, 25, ["minecraft:lime_wool", "minecraft:lime_concrete", "minecraft:melon"]),
        new(20, "COLOR_PINK", 242, 127, 165, ["minecraft:pink_wool", "minecraft:pink_concrete"]),
        new(21, "COLOR_GRAY", 76, 76, 76, ["minecraft:gray_wool", "minecraft:gray_concrete", "minecraft:tinted_glass"]),
        new(22, "COLOR_LIGHT_GRAY", 153, 153, 153, ["minecraft:light_gray_wool", "minecraft:light_gray_concrete"]),
        new(23, "COLOR_CYAN", 76, 127, 153, ["minecraft:cyan_wool", "minecraft:cyan_concrete", "minecraft:prismarine"]),
        new(24, "COLOR_PURPLE", 127, 63, 178, ["minecraft:purple_wool", "minecraft:purple_concrete", "minecraft:amethyst_block"]),
        new(25, "COLOR_BLUE", 51, 76, 178, ["minecraft:blue_wool", "minecraft:blue_concrete"]),
        new(26, "COLOR_BROWN", 102, 76, 51, ["minecraft:brown_wool", "minecraft:brown_concrete", "minecraft:dark_oak_planks"]),
        new(27, "COLOR_GREEN", 102, 127, 51, ["minecraft:green_wool", "minecraft:green_concrete", "minecraft:dried_kelp_block"]),
        new(28, "COLOR_RED", 153, 51, 51, ["minecraft:red_wool", "minecraft:red_concrete", "minecraft:bricks", "minecraft:nether_wart_block"]),
        new(29, "COLOR_BLACK", 25, 25, 25, ["minecraft:black_wool", "minecraft:black_concrete", "minecraft:obsidian", "minecraft:coal_block"]),
        new(30, "GOLD", 250, 238, 77, ["minecraft:gold_block", "minecraft:raw_gold_block"]),
        new(31, "DIAMOND", 92, 219, 213, ["minecraft:diamond_block", "minecraft:prismarine_bricks", "minecraft:beacon"]),
        new(32, "LAPIS", 74, 128, 255, ["minecraft:lapis_block"]),
        new(33, "EMERALD", 0, 217, 58, ["minecraft:emerald_block"]),
        new(34, "PODZOL", 129, 86, 49, ["minecraft:spruce_planks", "minecraft:podzol", "minecraft:mangrove_roots"]),
        new(35, "NETHER", 112, 2, 0, ["minecraft:netherrack", "minecraft:nether_bricks", "minecraft:magma_block"]),
        new(36, "TERRACOTTA_WHITE", 209, 177, 161, ["minecraft:white_terracotta", "minecraft:calcite", "minecraft:cherry_planks"]),
        new(37, "TERRACOTTA_ORANGE", 159, 82, 36, ["minecraft:orange_terracotta"]),
        new(38, "TERRACOTTA_MAGENTA", 149, 87, 108, ["minecraft:magenta_terracotta"]),
        new(39, "TERRACOTTA_LIGHT_BLUE", 112, 108, 138, ["minecraft:light_blue_terracotta"]),
        new(40, "TERRACOTTA_YELLOW", 186, 133, 36, ["minecraft:yellow_terracotta"]),
        new(41, "TERRACOTTA_LIGHT_GREEN", 103, 117, 53, ["minecraft:lime_terracotta"]),
        new(42, "TERRACOTTA_PINK", 160, 77, 78, ["minecraft:pink_terracotta"]),
        new(43, "TERRACOTTA_GRAY", 57, 41, 35, ["minecraft:gray_terracotta", "minecraft:tuff"]),
        new(44, "TERRACOTTA_LIGHT_GRAY", 135, 107, 98, ["minecraft:light_gray_terracotta", "minecraft:mud_bricks"]),
        new(45, "TERRACOTTA_CYAN", 87, 92, 92, ["minecraft:cyan_terracotta", "minecraft:mud"]),
        new(46, "TERRACOTTA_PURPLE", 122, 73, 88, ["minecraft:purple_terracotta"]),
        new(47, "TERRACOTTA_BLUE", 76, 62, 92, ["minecraft:blue_terracotta"]),
        new(48, "TERRACOTTA_BROWN", 76, 50, 35, ["minecraft:brown_terracotta"]),
        new(49, "TERRACOTTA_GREEN", 76, 82, 42, ["minecraft:green_terracotta"]),
        new(50, "TERRACOTTA_RED", 142, 60, 46, ["minecraft:red_terracotta"]),
        new(51, "TERRACOTTA_BLACK", 37, 22, 16, ["minecraft:black_terracotta"]),
        new(52, "CRIMSON_NYLIUM", 189, 48, 49, ["minecraft:crimson_nylium"]),
        new(53, "CRIMSON_STEM", 148, 63, 97, ["minecraft:crimson_planks", "minecraft:crimson_stem"]),
        new(54, "WARPED_NYLIUM", 22, 126, 134, ["minecraft:warped_nylium", "minecraft:oxidized_copper"]),
        new(55, "WARPED_STEM", 58, 142, 140, ["minecraft:warped_planks", "minecraft:warped_stem"]),
        new(56, "WARPED_WART_BLOCK", 20, 180, 133, ["minecraft:warped_wart_block"]),
        new(57, "DEEPSLATE", 100, 100, 100, ["minecraft:deepslate", "minecraft:cobbled_deepslate"]),
        new(58, "RAW_IRON", 216, 175, 147, ["minecraft:raw_iron_block"]),
        new(59, "GLOW_LICHEN", 127, 167, 150, ["minecraft:verdant_froglight", "minecraft:glow_lichen"]),
    ];

    public static IReadOnlyList<MapShadeColor> BuildPalette(bool staircased3D)
    {
        var shades = staircased3D ? new[] { 0, 1, 2 } : new[] { 1 };
        var list = new List<MapShadeColor>(BaseColors.Count * shades.Length);
        foreach (var baseColor in BaseColors)
        {
            foreach (var shade in shades)
            {
                var mul = ShadeMultipliers[shade];
                var id = (byte)((baseColor.BaseId * 4) + shade);
                list.Add(new MapShadeColor(
                    id,
                    baseColor.BaseId,
                    shade,
                    baseColor.Name,
                    (byte)((baseColor.R * mul) / 255),
                    (byte)((baseColor.G * mul) / 255),
                    (byte)((baseColor.B * mul) / 255),
                    baseColor.CandidateBlocks));
            }
        }

        return list;
    }

    public static MapShadeColor? LookupByMapColorId(byte colorId)
    {
        if (colorId < 4)
        {
            return null;
        }

        var baseId = colorId / 4;
        var shade = colorId % 4;
        var baseColor = BaseColors.FirstOrDefault(item => item.BaseId == baseId);
        if (baseColor is null)
        {
            return null;
        }

        var mul = ShadeMultipliers[shade];
        return new MapShadeColor(
            colorId,
            baseId,
            shade,
            baseColor.Name,
            (byte)((baseColor.R * mul) / 255),
            (byte)((baseColor.G * mul) / 255),
            (byte)((baseColor.B * mul) / 255),
            baseColor.CandidateBlocks);
    }

    public static MapShadeColor FindNearest(IReadOnlyList<MapShadeColor> palette, double r, double g, double b)
    {
        var best = palette[0];
        var bestDist = double.MaxValue;
        for (var i = 0; i < palette.Count; i++)
        {
            var c = palette[i];
            var dr = r - c.R;
            var dg = g - c.G;
            var db = b - c.B;
            // 感知加权欧氏距离（红平均权重）
            var rMean = (r + c.R) * 0.5;
            var dist = ((2.0 + (rMean / 256.0)) * dr * dr) + (4.0 * dg * dg) + ((2.0 + ((255.0 - rMean) / 256.0)) * db * db);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = c;
            }
        }

        return best;
    }
}
