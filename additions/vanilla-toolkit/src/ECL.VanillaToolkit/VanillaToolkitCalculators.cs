// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;

namespace Ecl.VanillaToolkit;

/// <summary>
/// Vanilla Toolkit 离线结构化工具集合（ADR 0040 §1/§2/§4/§7/§8）：
/// 提供显式标注 Minecraft 适用版本与精确/近似性质的坐标/传送门/区块计算、经验等级换算、
/// 铁砧惩罚与附魔兼容性计算，以及版本标注的原版指令语法辅助。完全离线，不捆绑游戏资产，不依赖网络。
/// </summary>
public static class VanillaToolkitCalculators
{
    public sealed record CoordinateResult(
        string SourceDimension,
        int InputX,
        int InputY,
        int InputZ,
        int OverworldX,
        int OverworldZ,
        int NetherX,
        int NetherZ,
        int ChunkX,
        int ChunkZ,
        int LocalChunkX,
        int LocalChunkZ,
        int RegionX,
        int RegionZ,
        string RegionFileName,
        string VersionScope,
        string AccuracyNote);

    public sealed record ExperienceResult(
        int Level,
        long TotalExperienceAtLevel,
        int ExperienceForNextLevel,
        long DeltaExperience,
        int TargetLevel,
        string VersionScope,
        string AccuracyNote);

    public sealed record AnvilCalculationResult(
        int TargetPriorWork,
        int SacrificePriorWork,
        int BaseCombineCost,
        int PriorWorkPenalty,
        int RenameCost,
        int TotalLevelCost,
        bool SurvivalTooExpensive,
        int ResultingPriorWork,
        IReadOnlyList<string> Conflicts,
        string VersionScope,
        string AccuracyNote);

    public sealed record CommandTemplate(
        string Id,
        string Name,
        string Syntax,
        string Example,
        string VersionScope,
        string VersionNote);

    private static readonly string[][] MutuallyExclusiveEnchantmentGroups =
    [
        ["sharpness", "smite", "bane_of_arthropods", "density", "breach"],
        ["protection", "fire_protection", "blast_protection", "projectile_protection"],
        ["silk_touch", "fortune"],
        ["infinity", "mending"],
        ["depth_strider", "frost_walker"],
        ["riptide", "loyalty"],
        ["riptide", "channeling"],
        ["multishot", "piercing"],
    ];

    public static CoordinateResult CalculateCoordinates(int x, int y, int z, bool fromNether)
    {
        var overworldX = fromNether ? x * 8 : x;
        var overworldZ = fromNether ? z * 8 : z;
        var netherX = fromNether ? x : (int)Math.Floor(x / 8d);
        var netherZ = fromNether ? z : (int)Math.Floor(z / 8d);
        var chunkX = x >> 4;
        var chunkZ = z >> 4;
        var localX = x & 15;
        var localZ = z & 15;
        var regionX = chunkX >> 5;
        var regionZ = chunkZ >> 5;

        return new CoordinateResult(
            fromNether ? "the_nether" : "overworld",
            x,
            y,
            z,
            overworldX,
            overworldZ,
            netherX,
            netherZ,
            chunkX,
            chunkZ,
            localX,
            localZ,
            regionX,
            regionZ,
            $"r.{regionX}.{regionZ}.mca",
            "Minecraft 1.13–1.21+（原版默认 1:8 主世界/下界坐标缩放）",
            "精确整数换算；实际传送门连接还受游戏内搜索半径与障碍地形影响，请以游戏内落点为准。");
    }

    /// <summary>按 Minecraft 1.8+ 原版分段经验公式计算累计经验与跨级差值。</summary>
    public static ExperienceResult CalculateExperience(int currentLevel, int targetLevel)
    {
        var from = Math.Clamp(currentLevel, 0, 21863);
        var to = Math.Clamp(targetLevel, 0, 21863);
        var totalFrom = TotalExperienceForLevel(from);
        var totalTo = TotalExperienceForLevel(to);
        return new ExperienceResult(
            from,
            totalFrom,
            ExperienceToNextLevel(from),
            Math.Abs(totalTo - totalFrom),
            to,
            "Minecraft 1.8–1.21+（原版经验分段公式）",
            "精确公式计算；不包含模组对经验曲线的修改。");
    }

    public static long TotalExperienceForLevel(int level)
    {
        if (level <= 0)
        {
            return 0;
        }

        long l = level;
        if (level <= 16)
        {
            return (l * l) + (6 * l);
        }

        if (level <= 31)
        {
            return (long)Math.Round((2.5d * l * l) - (40.5d * l) + 360d, MidpointRounding.AwayFromZero);
        }

        return (long)Math.Round((4.5d * l * l) - (162.5d * l) + 2220d, MidpointRounding.AwayFromZero);
    }

    public static int ExperienceToNextLevel(int level)
    {
        if (level < 0)
        {
            return 7;
        }

        if (level <= 15)
        {
            return (2 * level) + 7;
        }

        if (level <= 30)
        {
            return (5 * level) - 38;
        }

        return (9 * level) - 158;
    }

    /// <summary>计算铁砧累计惩罚、总经验等级消耗与附魔互斥冲突。</summary>
    public static AnvilCalculationResult CalculateAnvil(
        int targetPriorWork,
        int sacrificePriorWork,
        int baseCombineCost,
        bool rename,
        IReadOnlyList<string>? enchantments = null)
    {
        var leftWork = Math.Clamp(targetPriorWork, 0, 10);
        var rightWork = Math.Clamp(sacrificePriorWork, 0, 10);
        var baseCost = Math.Clamp(baseCombineCost, 0, 100);
        var penalty = ((1 << leftWork) - 1) + ((1 << rightWork) - 1);
        var renameCost = rename ? 1 : 0;
        var total = baseCost + penalty + renameCost;
        var nextWork = Math.Max(leftWork, rightWork) + 1;
        var conflicts = FindEnchantmentConflicts(enchantments);

        return new AnvilCalculationResult(
            leftWork,
            rightWork,
            baseCost,
            penalty,
            renameCost,
            total,
            SurvivalTooExpensive: total >= 40,
            ResultingPriorWork: nextWork,
            Conflicts: conflicts,
            VersionScope: "Minecraft 1.14–1.21+（Java 版原版铁砧惩罚 2^n - 1，生存上限 39 级）",
            AccuracyNote: "累计惩罚与生存 40 级「过于昂贵」阈值为原版规则；基础合并花费需按具体附魔乘数与物品/附魔书输入。");
    }

    public static IReadOnlyList<string> FindEnchantmentConflicts(IReadOnlyList<string>? enchantments)
    {
        if (enchantments is null || enchantments.Count < 2)
        {
            return [];
        }

        var normalized = enchantments
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim().ToLowerInvariant().Replace("minecraft:", string.Empty, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        var conflicts = new List<string>();
        foreach (var group in MutuallyExclusiveEnchantmentGroups)
        {
            var matched = group.Where(normalized.Contains).ToArray();
            if (matched.Length >= 2)
            {
                conflicts.Add(string.Join(" × ", matched));
            }
        }

        return conflicts;
    }

    public static IReadOnlyList<CommandTemplate> GetCommandTemplates(string minecraftVersion = "1.20.1")
    {
        var version = string.IsNullOrWhiteSpace(minecraftVersion) ? "1.20.1" : minecraftVersion.Trim();
        var usesComponents = IsComponentSyntaxVersion(version);
        return
        [
            new(
                "give",
                "/give 物品给予",
                usesComponents
                    ? "/give <targets> <item>[<components>] [<count>]"
                    : "/give <targets> <item>[{<nbt>}] [<count>]",
                usesComponents
                    ? "/give @p minecraft:diamond_sword[minecraft:custom_name='\"ECL Blade\"'] 1"
                    : "/give @p minecraft:diamond_sword{display:{Name:'{\"text\":\"ECL Blade\"}'}} 1",
                version,
                usesComponents
                    ? "1.20.5+ 使用物品组件语法 [...]，不再使用旧版物品 NBT {...}。"
                    : "1.13–1.20.4 使用物品 NBT {...}；1.20.5+ 已迁移为物品组件 [...] 。"),
            new(
                "tp",
                "/tp 传送坐标",
                "/tp [<targets>] <x> <y> <z> [<yaw> <pitch>]",
                "/tp @s 0 80 0",
                version,
                "1.13–1.21+ 通用语法；支持相对坐标 ~ 与局部坐标 ^。"),
            new(
                "locate",
                "/locate 定位结构或群系",
                "/locate structure|biome|poi <id>",
                "/locate structure minecraft:stronghold",
                version,
                "1.19+ 拆分为 structure / biome / poi 子命令；1.18.2 及更早版本语法不同。"),
            new(
                "fill",
                "/fill 填充方块区域",
                "/fill <from> <to> <block> [destroy|hollow|keep|outline|replace [<filter>]]",
                "/fill ~-5 ~ ~-5 ~5 ~ ~5 minecraft:stone keep",
                version,
                "单次默认最多 32,768 个方块（受 gamerule commandModificationBlockLimit 影响）。"),
            new(
                "effect",
                "/effect 状态效果",
                "/effect give <targets> <effect> [<seconds>|infinite] [<amplifier>] [<hideParticles>]",
                "/effect give @s minecraft:night_vision infinite 0 true",
                version,
                "infinite 关键字自 1.19.4 引入。"),
            new(
                "gamerule",
                "/gamerule 游戏规则",
                "/gamerule <rule> [<value>]",
                "/gamerule keepInventory true",
                version,
                "规则名称区分大小写；不同版本可用规则集不同。"),
        ];
    }

    private static bool IsComponentSyntaxVersion(string version)
    {
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }

        if (major > 1 || minor > 20)
        {
            return true;
        }

        return minor == 20 &&
               parts.Length >= 3 &&
               int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch) &&
               patch >= 5;
    }
}
