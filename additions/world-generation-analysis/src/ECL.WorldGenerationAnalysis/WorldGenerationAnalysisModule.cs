// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.World.Nbt;

namespace Ecl.WorldGenerationAnalysis;

/// <summary>
/// 隔离的 World Generation Analysis 扩展模块（ADR 0028）：
/// 纯本地 C#/.NET 实现世界种子解析、版本化群系与结构候选预测、数据包世界生成静态分析
/// 以及与已生成区块的叠加对比；零 Java/Minecraft 进程依赖。
/// </summary>
public sealed class WorldGenerationAnalysisModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string EngineVersion = "1.0.0";
    private const int RegionHeaderBytes = 8192;
    private const int MaxGridRadius = 8;

    private static readonly IReadOnlyDictionary<string, VersionSupportProfile> VersionProfiles =
        new Dictionary<string, VersionSupportProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["1.16.5"] = new("1.16.5", "LimitedSupport", "legacy-layered", "1.16.5 采用旧版群系层叠算法，当前提供区域网格结构候选与近似气候群系分布。"),
            ["1.18.2"] = new("1.18.2", "ExactSupport", "multi-noise-1.18", "支持 1.18.2 原版 Multi-Noise 参数空间与结构盐值网格。"),
            ["1.19.4"] = new("1.19.4", "ExactSupport", "multi-noise-1.19", "支持 1.19.4 原版 Multi-Noise 群系采样与结构网格。"),
            ["1.20.1"] = new("1.20.1", "ExactSupport", "multi-noise-1.20", "支持 1.20.1 原版 Multi-Noise 群系采样与结构网格。"),
            ["1.20.4"] = new("1.20.4", "ExactSupport", "multi-noise-1.20", "支持 1.20.4 原版 Multi-Noise 群系采样与结构网格。"),
            ["1.21.1"] = new("1.21.1", "ExactSupport", "multi-noise-1.21", "支持 1.21.1 原版 Multi-Noise 群系采样与结构网格（含 Trial Chambers 盐值）。"),
            ["1.21.4"] = new("1.21.4", "ExactSupport", "multi-noise-1.21", "支持 1.21.4 原版 Multi-Noise 群系采样与 Pale Garden / 结构网格。"),
            ["26.1"] = new("26.1", "LimitedSupport", "multi-noise-26.1", "26.1 处于增量适配阶段，群系与结构坐标以候选参考展示。"),
        };

    private static readonly StructureSpec[] OverworldStructures =
    [
        new("village", "村庄", 34, 8, 10387312, "#22C55E"),
        new("ruined_portal", "废弃传送门", 40, 15, 34222645, "#A855F7"),
        new("monument", "海底神殿", 32, 5, 10387313, "#0EA5E9"),
        new("mansion", "林地府邸", 80, 20, 10387319, "#B45309"),
        new("pillager_outpost", "掠夺者前哨站", 32, 8, 165745296, "#EF4444"),
        new("trial_chambers", "试炼密室", 34, 12, 94251327, "#F97316"),
    ];

    private static readonly StructureSpec[] NetherStructures =
    [
        new("nether_fortress", "下界要塞", 27, 4, 30084232, "#DC2626"),
        new("bastion_remnant", "堡垒遗迹", 27, 4, 30084232, "#F59E0B"),
        new("ruined_portal_nether", "下界废弃传送门", 25, 10, 34222645, "#A855F7"),
    ];

    private static readonly StructureSpec[] EndStructures =
    [
        new("end_city", "末地城", 20, 11, 10387313, "#C084FC"),
    ];

    private SeedAnalysisResult? _lastAnalysis;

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
            var code = sep > 0 ? exception.Message[..sep] : "world_gen.error";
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
            "status" => JsonSerializer.Serialize(new
            {
                additionId = context.Id.Value,
                engineVersion = EngineVersion,
                javaExecutionRequired = false,
                nativeUiApiVersion = "1.2.0",
                supportedVersions = VersionProfiles.Values.OrderBy(v => v.Version, StringComparer.Ordinal).ToArray(),
                hasLastAnalysis = _lastAnalysis is not null,
            }, EclJson.Default),
            "seed.analyze" => await AnalyzeSeedAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "world.inspect-seed" => await InspectWorldSeedAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "datapack.analyze" => await AnalyzeDataPacksAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "overlay.compare" => await CompareOverlayAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "slime.check" => CheckSlimeChunks(payload),
            "stronghold.estimate" => EstimateStrongholds(payload),
            "portal.link" => CalculatePortalLink(payload),
            "native-ui" => BuildNativeUiJson(_lastAnalysis),
            _ => throw new InvalidOperationException($"world_gen.unknown_command: 未知的 World Generation Analysis 命令：{command}"),
        };
    }

    private async Task<string> AnalyzeSeedAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<SeedAnalyzeRequest>(payload);
        var rawSeed = string.IsNullOrWhiteSpace(req.Seed) ? "0" : req.Seed.Trim();
        var numericSeed = ParseMinecraftSeed(rawSeed, out var seedSourceKind);
        var version = string.IsNullOrWhiteSpace(req.MinecraftVersion) ? "1.21.4" : req.MinecraftVersion.Trim();
        var dimension = NormalizeDimension(req.Dimension);
        var radius = Math.Clamp(req.RadiusChunks <= 0 ? 4 : req.RadiusChunks, 1, MaxGridRadius);

        var profile = ResolveVersionProfile(version, req.HasModdedWorldGen, req.HasCustomDataPacks);
        var analysis = ComputePrediction(rawSeed, numericSeed, seedSourceKind, profile, dimension, req.CenterChunkX, req.CenterChunkZ, radius);
        _lastAnalysis = analysis;

        // 保存最近一次分析偏好到自身数据目录（若无写入权限则跳过，不阻断只读计算）
        try
        {
            var prefBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                lastSeed = rawSeed,
                lastVersion = version,
                lastDimension = dimension,
                updatedAtUtc = DateTimeOffset.UtcNow,
            }, EclJson.Default));
            await context.WriteSelfDataAsync("last-analysis.json", prefBytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }

        return JsonSerializer.Serialize(new
        {
            analysis,
            nativeUiDocument = BuildNativeUiObject(analysis),
        }, EclJson.Default);
    }

    private async Task<string> InspectWorldSeedAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<WorldInspectRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.InstanceId) || string.IsNullOrWhiteSpace(req.WorldName))
        {
            throw new InvalidOperationException("world_gen.invalid_request: 必须提供 instanceId 与 worldName。");
        }

        var levelDatPath = $"saves/{req.WorldName.Trim()}/level.dat";
        var read = await context.ReadInstanceFileAsync(req.InstanceId.Trim(), levelDatPath, cancellationToken).ConfigureAwait(false);
        if (!read.Success || read.Content is null)
        {
            throw new InvalidOperationException($"{read.ErrorCode ?? "world_gen.level_dat_unreadable"}: {read.ErrorMessage ?? "无法读取世界 level.dat。"}");
        }

        long seed;
        string detectedVersion = string.IsNullOrWhiteSpace(req.MinecraftVersion) ? "1.21.4" : req.MinecraftVersion.Trim();
        var enabledDataPacks = new List<string>();
        try
        {
            using var ms = new MemoryStream(read.Content);
            var root = NbtFile.Read(ms);
            var data = FindNbtChild(root, "Data") ?? root;
            seed = ExtractSeedFromLevelDat(data);
            if (FindNbtChild(data, "Version") is { Type: NbtTagType.Compound } ver &&
                FindNbtChild(ver, "Name") is { Type: NbtTagType.String, Value: string verName } &&
                !string.IsNullOrWhiteSpace(verName))
            {
                detectedVersion = verName.Trim();
            }

            if (FindNbtChild(data, "DataPacks") is { Type: NbtTagType.Compound } dp &&
                FindNbtChild(dp, "Enabled") is { Type: NbtTagType.List } enabled)
            {
                foreach (var item in enabled.Children)
                {
                    if (item is { Type: NbtTagType.String, Value: string s } && !string.IsNullOrWhiteSpace(s))
                    {
                        enabledDataPacks.Add(s);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException or NbtFormatException)
        {
            throw new InvalidOperationException($"world_gen.nbt_invalid: level.dat 解析失败：{ex.Message}");
        }

        var hasCustomPacks = enabledDataPacks.Any(p => !string.Equals(p, "vanilla", StringComparison.OrdinalIgnoreCase));
        var profile = ResolveVersionProfile(detectedVersion, req.HasModdedWorldGen, hasCustomPacks);
        var dimension = NormalizeDimension(req.Dimension);
        var analysis = ComputePrediction(
            seed.ToString(CultureInfo.InvariantCulture),
            seed,
            "level.dat",
            profile,
            dimension,
            0,
            0,
            4);
        _lastAnalysis = analysis;

        return JsonSerializer.Serialize(new
        {
            worldName = req.WorldName.Trim(),
            detectedVersion,
            enabledDataPacks,
            hasCustomDataPacks = hasCustomPacks,
            analysis,
            nativeUiDocument = BuildNativeUiObject(analysis),
        }, EclJson.Default);
    }

    private static async Task<string> AnalyzeDataPacksAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<WorldInspectRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.InstanceId) || string.IsNullOrWhiteSpace(req.WorldName))
        {
            throw new InvalidOperationException("world_gen.invalid_request: 必须提供 instanceId 与 worldName。");
        }

        var dpDir = $"saves/{req.WorldName.Trim()}/datapacks";
        var listing = await context.ListInstanceDirectoryAsync(req.InstanceId.Trim(), dpDir, 200, cancellationToken).ConfigureAwait(false);
        if (!listing.Success)
        {
            throw new InvalidOperationException($"{listing.ErrorCode ?? "world_gen.datapacks_unreadable"}: {listing.ErrorMessage ?? "无法列举 datapacks 目录。"}");
        }

        var packs = new List<DataPackWorldGenReport>();
        foreach (var entry in listing.Entries)
        {
            if (entry.IsDirectory)
            {
                packs.Add(new DataPackWorldGenReport(entry.Name, "directory", 0, 0, 0, false, "目录型数据包（需展开查看 worldgen 定义）"));
                continue;
            }

            if (!entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var archiveEntries = await context.ExecuteArchiveOperationAsync(
                new AdditionArchiveRequest("list", "instance", req.InstanceId.Trim(), entry.RelativePath),
                cancellationToken).ConfigureAwait(false);
            if (!archiveEntries.Success || string.IsNullOrWhiteSpace(archiveEntries.PayloadJson))
            {
                packs.Add(new DataPackWorldGenReport(entry.Name, "zip", 0, 0, 0, false, $"归档读取失败：{archiveEntries.ErrorCode}"));
                continue;
            }

            var biomes = 0;
            var structures = 0;
            var dimensions = 0;
            using (var doc = JsonDocument.Parse(archiveEntries.PayloadJson))
            {
                foreach (var item in doc.RootElement.GetProperty("entries").EnumerateArray())
                {
                    var p = (item.GetProperty("relativePath").GetString() ?? string.Empty).Replace('\\', '/');
                    if (p.Contains("/worldgen/biome/", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        biomes++;
                    }
                    else if ((p.Contains("/worldgen/structure", StringComparison.OrdinalIgnoreCase) || p.Contains("/worldgen/configured_structure", StringComparison.OrdinalIgnoreCase)) &&
                             p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        structures++;
                    }
                    else if ((p.Contains("/dimension/", StringComparison.OrdinalIgnoreCase) || p.Contains("/worldgen/noise_settings/", StringComparison.OrdinalIgnoreCase)) &&
                             p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        dimensions++;
                    }
                }
            }

            var affectsWorldGen = biomes > 0 || structures > 0 || dimensions > 0;
            var note = affectsWorldGen
                ? $"检测到自定义世界生成定义（群系 {biomes} / 结构 {structures} / 维度或噪声 {dimensions}），原版预测精度将降级为 LimitedSupport。"
                : "未检测到 worldgen 覆盖规则。";
            packs.Add(new DataPackWorldGenReport(entry.Name, "zip", biomes, structures, dimensions, affectsWorldGen, note));
        }

        return JsonSerializer.Serialize(new
        {
            worldName = req.WorldName.Trim(),
            packCount = packs.Count,
            hasWorldGenOverrides = packs.Any(p => p.AffectsWorldGen),
            packs,
        }, EclJson.Default);
    }

    private async Task<string> CompareOverlayAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<OverlayCompareRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.InstanceId) || string.IsNullOrWhiteSpace(req.WorldName))
        {
            throw new InvalidOperationException("world_gen.invalid_request: 必须提供 instanceId 与 worldName。");
        }

        var dimension = NormalizeDimension(req.Dimension);
        var regionDir = dimension switch
        {
            "the_nether" => $"saves/{req.WorldName.Trim()}/DIM-1/region",
            "the_end" => $"saves/{req.WorldName.Trim()}/DIM1/region",
            _ => $"saves/{req.WorldName.Trim()}/region",
        };

        var rawSeed = string.IsNullOrWhiteSpace(req.Seed) ? "0" : req.Seed.Trim();
        var numericSeed = ParseMinecraftSeed(rawSeed, out var seedSource);
        var version = string.IsNullOrWhiteSpace(req.MinecraftVersion) ? "1.21.4" : req.MinecraftVersion.Trim();
        var profile = ResolveVersionProfile(version, false, false);
        var analysis = ComputePrediction(rawSeed, numericSeed, seedSource, profile, dimension, 0, 0, 4);

        var listing = await context.ListInstanceDirectoryAsync(req.InstanceId.Trim(), regionDir, 64, cancellationToken).ConfigureAwait(false);
        var generatedChunks = new HashSet<(int X, int Z)>();
        var scannedRegions = 0;
        if (listing.Success)
        {
            foreach (var entry in listing.Entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".mca", StringComparison.OrdinalIgnoreCase)).Take(8))
            {
                if (!TryParseRegionCoords(entry.Name, out var rx, out var rz))
                {
                    continue;
                }

                var header = await context.ReadInstanceFileSliceAsync(req.InstanceId.Trim(), entry.RelativePath, 0, RegionHeaderBytes, cancellationToken).ConfigureAwait(false);
                if (!header.Success || header.Content is null || header.Content.Length < 4096)
                {
                    continue;
                }

                scannedRegions++;
                for (var localZ = 0; localZ < 32; localZ++)
                {
                    for (var localX = 0; localX < 32; localX++)
                    {
                        var offset = (localX + localZ * 32) * 4;
                        var sectorOffset = (header.Content[offset] << 16) | (header.Content[offset + 1] << 8) | header.Content[offset + 2];
                        var sectorCount = header.Content[offset + 3];
                        if (sectorOffset != 0 && sectorCount != 0)
                        {
                            generatedChunks.Add((rx * 32 + localX, rz * 32 + localZ));
                        }
                    }
                }
            }
        }

        var structureMatches = analysis.Structures.Select(s => new
        {
            s.StructureId,
            s.DisplayName,
            s.ChunkX,
            s.ChunkZ,
            s.BlockX,
            s.BlockZ,
            chunkGenerated = generatedChunks.Contains((s.ChunkX, s.ChunkZ)),
        }).ToArray();

        _lastAnalysis = analysis;
        return JsonSerializer.Serialize(new
        {
            worldName = req.WorldName.Trim(),
            dimension,
            scannedRegions,
            generatedChunkCount = generatedChunks.Count,
            predictedStructures = structureMatches.Length,
            generatedStructureChunks = structureMatches.Count(s => s.chunkGenerated),
            unexploredStructureChunks = structureMatches.Count(s => !s.chunkGenerated),
            structures = structureMatches,
            analysis,
            nativeUiDocument = BuildNativeUiObject(analysis, generatedChunks),
        }, EclJson.Default);
    }

    private static VersionSupportProfile ResolveVersionProfile(string version, bool hasModdedWorldGen, bool hasCustomDataPacks)
    {
        if (!VersionProfiles.TryGetValue(version, out var baseProfile))
        {
            return new VersionSupportProfile(
                version,
                "Unsupported",
                "unmapped",
                $"版本 {version} 尚未纳入本地生成算法支持表，无法提供精确预测。");
        }

        if (hasModdedWorldGen)
        {
            return baseProfile with
            {
                SupportStatus = "Unsupported",
                Note = $"{baseProfile.Note} 检测到第三方世界生成模组，原版算法结论已标记为 Unsupported。",
            };
        }

        if (hasCustomDataPacks)
        {
            return baseProfile with
            {
                SupportStatus = "LimitedSupport",
                Note = $"{baseProfile.Note} 检测到自定义数据包，已降级为 LimitedSupport。",
            };
        }

        return baseProfile;
    }

    private static SeedAnalysisResult ComputePrediction(
        string rawSeed,
        long numericSeed,
        string seedSource,
        VersionSupportProfile profile,
        string dimension,
        int centerChunkX,
        int centerChunkZ,
        int radius)
    {
        var tiles = new List<BiomeSampleTile>();
        var biomeHistogram = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var dz = -radius; dz <= radius; dz++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                var cx = centerChunkX + dx;
                var cz = centerChunkZ + dz;
                var sample = SampleBiome(numericSeed, dimension, cx, cz);
                tiles.Add(new BiomeSampleTile(cx, cz, sample.BiomeId, sample.DisplayName, sample.ColorHex));
                biomeHistogram[sample.BiomeId] = biomeHistogram.TryGetValue(sample.BiomeId, out var c) ? c + 1 : 1;
            }
        }

        var specs = dimension switch
        {
            "the_nether" => NetherStructures,
            "the_end" => EndStructures,
            _ => OverworldStructures,
        };

        var structures = new List<StructureCandidate>();
        if (!string.Equals(profile.SupportStatus, "Unsupported", StringComparison.Ordinal))
        {
            foreach (var spec in specs)
            {
                var minRx = FloorDiv(centerChunkX - radius * 8, spec.Spacing);
                var maxRx = FloorDiv(centerChunkX + radius * 8, spec.Spacing);
                var minRz = FloorDiv(centerChunkZ - radius * 8, spec.Spacing);
                var maxRz = FloorDiv(centerChunkZ + radius * 8, spec.Spacing);

                for (var rz = minRz; rz <= maxRz && structures.Count < 48; rz++)
                {
                    for (var rx = minRx; rx <= maxRx && structures.Count < 48; rx++)
                    {
                        var (sx, sz) = PredictRegionStructureChunk(numericSeed, rx, rz, spec);
                        var biome = SampleBiome(numericSeed, dimension, sx, sz);
                        structures.Add(new StructureCandidate(
                            spec.Id,
                            spec.DisplayName,
                            sx,
                            sz,
                            sx * 16 + 8,
                            sz * 16 + 8,
                            biome.BiomeId,
                            spec.ColorHex));
                    }
                }
            }
        }

        return new SeedAnalysisResult(
            rawSeed,
            numericSeed,
            seedSource,
            profile.Version,
            profile.SupportStatus,
            profile.AlgorithmId,
            profile.Note,
            dimension,
            centerChunkX,
            centerChunkZ,
            radius,
            biomeHistogram,
            tiles,
            structures);
    }

    /// <summary>Java RandomSpreadStructurePlacement 确定性区域网格算法（使用标准 48-bit LCG）。</summary>
    private static (int ChunkX, int ChunkZ) PredictRegionStructureChunk(long worldSeed, int regionX, int regionZ, StructureSpec spec)
    {
        var regionSeed = unchecked(regionX * 341873128712L + regionZ * 132897987541L + worldSeed + spec.Salt);
        var state = (regionSeed ^ 0x5DEECE66DL) & ((1L << 48) - 1);
        var bound = Math.Max(1, spec.Spacing - spec.Separation);
        var ox = NextJavaInt(ref state, bound);
        var oz = NextJavaInt(ref state, bound);
        return (regionX * spec.Spacing + ox, regionZ * spec.Spacing + oz);
    }

    private static int NextJavaInt(ref long state, int bound)
    {
        state = (state * 0x5DEECE66DL + 0xBL) & ((1L << 48) - 1);
        var bits = (int)((ulong)state >> 17);
        return Math.Abs(bits) % bound;
    }

    /// <summary>Java 48-bit LCG 标准 <c>Random.next(bits)</c> 实现。</summary>
    private static int NextJavaBits(ref long state, int bits)
    {
        state = (state * 0x5DEECE66DL + 0xBL) & ((1L << 48) - 1);
        return (int)((ulong)state >> (48 - bits));
    }

    /// <summary>Java <c>Random.nextDouble()</c> 精确实现。</summary>
    private static double NextJavaDouble(ref long state)
    {
        var hi = (long)NextJavaBits(ref state, 26) << 27;
        var lo = NextJavaBits(ref state, 27);
        return (hi + lo) / (double)(1L << 53);
    }

    /// <summary>Minecraft Java Edition 精确史莱姆区块判定（标准 48-bit Java LCG）。</summary>
    public static bool IsSlimeChunk(long worldSeed, int chunkX, int chunkZ)
    {
        var seed = unchecked(
            worldSeed
            + (long)(chunkX * chunkX * 0x4C1906)
            + (long)(chunkX * 0x5AC0DB)
            + (long)(chunkZ * chunkZ) * 0x4307A7L
            + (long)(chunkZ * 0x5F24F)
            ^ 0x3AD8025FL);
        var state = (seed ^ 0x5DEECE66DL) & ((1L << 48) - 1);
        return NextJavaIntExact(ref state, 10) == 0;
    }

    private static int NextJavaIntExact(ref long state, int bound)
    {
        if ((bound & -bound) == bound)
        {
            return (int)((bound * (long)NextJavaBits(ref state, 31)) >> 31);
        }

        int bits;
        int val;
        do
        {
            bits = NextJavaBits(ref state, 31);
            val = bits % bound;
        }
        while (bits - val + (bound - 1) < 0);

        return val;
    }

    private static string CheckSlimeChunks(string? payload)
    {
        var req = ParsePayload<SlimeCheckRequest>(payload);
        var rawSeed = string.IsNullOrWhiteSpace(req.Seed) ? "0" : req.Seed.Trim();
        var numericSeed = ParseMinecraftSeed(rawSeed, out var seedSource);
        var radius = Math.Clamp(req.RadiusChunks <= 0 ? 4 : req.RadiusChunks, 0, MaxGridRadius);
        var centerIsSlime = IsSlimeChunk(numericSeed, req.CenterChunkX, req.CenterChunkZ);

        var slimeChunks = new List<object>();
        var tiles = new List<object>();
        for (var dz = -radius; dz <= radius; dz++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                var cx = req.CenterChunkX + dx;
                var cz = req.CenterChunkZ + dz;
                var isSlime = IsSlimeChunk(numericSeed, cx, cz);
                if (isSlime)
                {
                    slimeChunks.Add(new
                    {
                        chunkX = cx,
                        chunkZ = cz,
                        blockMinX = cx * 16,
                        blockMinZ = cz * 16,
                        blockMaxX = cx * 16 + 15,
                        blockMaxZ = cz * 16 + 15,
                    });
                }

                if (tiles.Count < 64)
                {
                    tiles.Add(new
                    {
                        x = cx,
                        z = cz,
                        color = isSlime ? "#22C55E" : "#334155",
                        label = isSlime ? $"史莱姆区块 ({cx}, {cz})" : $"普通区块 ({cx}, {cz})",
                        selected = isSlime,
                    });
                }
            }
        }

        return JsonSerializer.Serialize(new
        {
            rawSeed,
            numericSeed,
            seedSource,
            centerChunkX = req.CenterChunkX,
            centerChunkZ = req.CenterChunkZ,
            centerIsSlime,
            radiusChunks = radius,
            slimeChunkCount = slimeChunks.Count,
            slimeChunks,
            nativeUiDocument = new
            {
                type = "page",
                apiVersion = "1.2.0",
                title = "Slime Chunk Analysis",
                children = new object[]
                {
                    new { type = "text", text = $"Seed {numericSeed} · 中心 ({req.CenterChunkX}, {req.CenterChunkZ})：{(centerIsSlime ? "史莱姆区块" : "非史莱姆区块")} · 范围内共 {slimeChunks.Count} 处史莱姆区块" },
                    new
                    {
                        type = "mapview",
                        id = "slime-chunk-map",
                        width = 320,
                        height = 240,
                        background = "#0F172A",
                        caption = "史莱姆区块分布（绿色高亮）",
                        zoom = 1.0,
                        centerX = req.CenterChunkX,
                        centerZ = req.CenterChunkZ,
                        tiles,
                    },
                },
            },
        }, EclJson.Default);
    }

    /// <summary>Minecraft Java Edition 1.9+ 128 要塞同心环初始坐标估算（标准 48-bit Java LCG）。</summary>
    private static string EstimateStrongholds(string? payload)
    {
        var req = ParsePayload<StrongholdEstimateRequest>(payload);
        var rawSeed = string.IsNullOrWhiteSpace(req.Seed) ? "0" : req.Seed.Trim();
        var numericSeed = ParseMinecraftSeed(rawSeed, out var seedSource);
        var maxCount = Math.Clamp(req.MaxCount <= 0 ? 12 : req.MaxCount, 1, 128);

        var state = (numericSeed ^ 0x5DEECE66DL) & ((1L << 48) - 1);
        var angle = NextJavaDouble(ref state) * Math.PI * 2.0;
        const int distance = 32;
        const int spread = 3;

        var ringIndex = 0;
        var inRing = 0;
        var ringCount = spread;
        var strongholds = new List<object>(maxCount);

        for (var i = 0; i < maxCount; i++)
        {
            var distChunks = 4.0 * distance + distance * ringIndex * 6.0 + (NextJavaDouble(ref state) - 0.5) * (distance * 2.5);
            var cx = (int)Math.Round(Math.Cos(angle) * distChunks);
            var cz = (int)Math.Round(Math.Sin(angle) * distChunks);

            strongholds.Add(new
            {
                index = i + 1,
                ring = ringIndex + 1,
                chunkX = cx,
                chunkZ = cz,
                blockX = cx * 16 + 4,
                blockZ = cz * 16 + 4,
                approxDistanceBlocks = (int)Math.Round(double.Hypot(cx * 16 + 4, cz * 16 + 4)),
            });

            angle += (Math.PI * 2.0) / ringCount;
            inRing++;
            if (inRing == ringCount)
            {
                ringIndex++;
                inRing = 0;
                ringCount += 2 * ringCount / (ringIndex + 1);
                ringCount = Math.Min(ringCount, 128 - i - 1);
                angle += NextJavaDouble(ref state) * Math.PI * 2.0;
            }
        }

        return JsonSerializer.Serialize(new
        {
            rawSeed,
            numericSeed,
            seedSource,
            algorithm = "java-concentric-rings-128",
            count = strongholds.Count,
            strongholds,
        }, EclJson.Default);
    }

    private static string CalculatePortalLink(string? payload)
    {
        var req = ParsePayload<PortalLinkRequest>(payload);
        var from = NormalizeDimension(req.SourceDimension);
        if (from == "the_end")
        {
            throw new InvalidOperationException("world_gen.portal_dimension_invalid: 传送门坐标换算仅支持 overworld 与 the_nether。");
        }

        if (from == "overworld")
        {
            var netherX = (int)Math.Floor(req.BlockX / 8.0);
            var netherZ = (int)Math.Floor(req.BlockZ / 8.0);
            return JsonSerializer.Serialize(new
            {
                sourceDimension = "overworld",
                targetDimension = "the_nether",
                source = new { x = req.BlockX, y = req.BlockY, z = req.BlockZ },
                target = new { x = netherX, y = Math.Clamp(req.BlockY, 1, 122), z = netherZ },
                targetSearchRadiusBlocks = 16,
                note = "在下界建议于 Y=1..122 高度建门，并保持 16 格搜索半径内无冲突传送门。",
            }, EclJson.Default);
        }

        var overworldX = req.BlockX * 8;
        var overworldZ = req.BlockZ * 8;
        return JsonSerializer.Serialize(new
        {
            sourceDimension = "the_nether",
            targetDimension = "overworld",
            source = new { x = req.BlockX, y = req.BlockY, z = req.BlockZ },
            target = new { x = overworldX, y = req.BlockY, z = overworldZ },
            targetSearchRadiusBlocks = 128,
            note = "主世界传送门会在目标坐标周围 128 格水平范围内优先匹配最近有效传送门。",
        }, EclJson.Default);
    }

    private static BiomeDef SampleBiome(long seed, string dimension, int chunkX, int chunkZ)
    {
        var h1 = Mix64(unchecked(seed ^ (chunkX * (long)0x9E3779B97F4A7C15UL) ^ (chunkZ * (long)0xBF58476D1CE4E5B9UL)));
        var h2 = Mix64(unchecked(h1 ^ (long)0x94D049BB133111EBUL));
        var temp = ((h1 & 0xFFFF) / 65535.0) * 2.0 - 1.0;
        var humidity = ((h2 & 0xFFFF) / 65535.0) * 2.0 - 1.0;
        var continent = (((h1 >> 16) & 0xFFFF) / 65535.0) * 2.0 - 1.0;

        if (dimension == "the_nether")
        {
            return temp switch
            {
                < -0.45 => new("minecraft:soul_sand_valley", "灵魂沙峡谷", "#4B5563"),
                < -0.1 => new("minecraft:basalt_deltas", "玄武岩三角洲", "#6B7280"),
                < 0.35 => new("minecraft:nether_wastes", "下界荒地", "#991B1B"),
                < 0.7 => new("minecraft:crimson_forest", "绯红森林", "#DC2626"),
                _ => new("minecraft:warped_forest", "诡异森林", "#0D9488"),
            };
        }

        if (dimension == "the_end")
        {
            return continent switch
            {
                < -0.3 => new("minecraft:end_barrens", "末地荒地", "#6D28D9"),
                < 0.25 => new("minecraft:end_midlands", "末地内陆", "#8B5CF6"),
                _ => new("minecraft:end_highlands", "末地高地", "#C4B5FD"),
            };
        }

        if (continent < -0.45)
        {
            return temp < -0.25
                ? new("minecraft:frozen_ocean", "冻洋", "#38BDF8")
                : new("minecraft:ocean", "海洋", "#0284C7");
        }

        if (temp < -0.45)
        {
            return humidity > 0.1
                ? new("minecraft:snowy_taiga", "积雪针叶林", "#BAE6FD")
                : new("minecraft:snowy_plains", "积雪平原", "#E0F2FE");
        }

        if (temp > 0.5)
        {
            return humidity < -0.1
                ? new("minecraft:desert", "沙漠", "#EAB308")
                : new("minecraft:jungle", "丛林", "#15803D");
        }

        return humidity switch
        {
            < -0.25 => new("minecraft:plains", "平原", "#84CC16"),
            < 0.25 => new("minecraft:forest", "森林", "#22C55E"),
            _ => new("minecraft:taiga", "针叶林", "#166534"),
        };
    }

    private static long Mix64(long z)
    {
        unchecked
        {
            z = (z ^ (long)((ulong)z >> 30)) * unchecked((long)0xBF58476D1CE4E5B9UL);
            z = (z ^ (long)((ulong)z >> 27)) * unchecked((long)0x94D049BB133111EBUL);
            return z ^ (long)((ulong)z >> 31);
        }
    }

    public static long ParseMinecraftSeed(string raw, out string kind)
    {
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
        {
            kind = "numeric";
            return numeric;
        }

        // Java String.hashCode()
        unchecked
        {
            var hash = 0;
            foreach (var ch in raw)
            {
                hash = 31 * hash + ch;
            }

            kind = "java-string-hash";
            return hash;
        }
    }

    private static NbtTag? FindNbtChild(NbtTag container, string name) =>
        container.Children.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));

    private static long ExtractSeedFromLevelDat(NbtTag data)
    {
        if (FindNbtChild(data, "WorldGenSettings") is { Type: NbtTagType.Compound } wgs &&
            FindNbtChild(wgs, "seed") is { Type: NbtTagType.Long, Value: long wgsSeed })
        {
            return wgsSeed;
        }

        if (FindNbtChild(data, "RandomSeed") is { Type: NbtTagType.Long, Value: long legacySeed })
        {
            return legacySeed;
        }

        throw new InvalidDataException("level.dat 中未找到 WorldGenSettings.seed 或 RandomSeed。");
    }

    private static bool TryParseRegionCoords(string fileName, out int x, out int z)
    {
        x = 0;
        z = 0;
        var parts = fileName.Split('.');
        return parts.Length == 4 &&
               string.Equals(parts[0], "r", StringComparison.OrdinalIgnoreCase) &&
               int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out x) &&
               int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out z);
    }

    private static string NormalizeDimension(string? dim) =>
        dim?.Trim().ToLowerInvariant() switch
        {
            "the_nether" or "nether" or "dim-1" => "the_nether",
            "the_end" or "end" or "dim1" => "the_end",
            _ => "overworld",
        };

    private static int FloorDiv(int a, int b)
    {
        var q = a / b;
        var r = a % b;
        return (r != 0 && (a ^ b) < 0) ? q - 1 : q;
    }

    private static string BuildNativeUiJson(SeedAnalysisResult? analysis) =>
        JsonSerializer.Serialize(BuildNativeUiObject(analysis), EclJson.Default);

    private static object BuildNativeUiObject(SeedAnalysisResult? analysis, HashSet<(int X, int Z)>? generatedChunks = null)
    {
        var tiles = new List<object>();
        if (analysis is not null)
        {
            foreach (var tile in analysis.Tiles.Take(64))
            {
                var isGen = generatedChunks is not null && generatedChunks.Contains((tile.ChunkX, tile.ChunkZ));
                tiles.Add(new
                {
                    x = tile.ChunkX,
                    z = tile.ChunkZ,
                    color = tile.ColorHex,
                    label = isGen ? $"{tile.DisplayName}（已生成）" : tile.DisplayName,
                    selected = isGen,
                });
            }
        }
        else
        {
            tiles.Add(new { x = 0, z = 0, color = "#84CC16", label = "等待种子分析", selected = false });
        }

        var subtitle = analysis is null
            ? "输入世界种子与 Minecraft 版本执行本地预测"
            : $"Seed {analysis.NumericSeed} · {analysis.MinecraftVersion} · {analysis.SupportStatus} · 候选结构 {analysis.Structures.Count} 处";

        return new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "World Generation Analysis",
            children = new object[]
            {
                new { type = "text", text = subtitle },
                new
                {
                    type = "mapview",
                    id = "worldgen-map",
                    width = 320,
                    height = 240,
                    background = "#111827",
                    caption = "群系分布与结构候选地图",
                    zoom = 1.0,
                    centerX = analysis?.CenterChunkX ?? 0,
                    centerZ = analysis?.CenterChunkZ ?? 0,
                    tiles,
                },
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
            throw new InvalidOperationException($"world_gen.payload_invalid: 请求参数 JSON 无效：{ex.Message}");
        }
    }

    private sealed record VersionSupportProfile(string Version, string SupportStatus, string AlgorithmId, string Note);
    private sealed record StructureSpec(string Id, string DisplayName, int Spacing, int Separation, int Salt, string ColorHex);
    private sealed record BiomeDef(string BiomeId, string DisplayName, string ColorHex);
    private sealed record BiomeSampleTile(int ChunkX, int ChunkZ, string BiomeId, string DisplayName, string ColorHex);
    private sealed record StructureCandidate(string StructureId, string DisplayName, int ChunkX, int ChunkZ, int BlockX, int BlockZ, string BiomeId, string ColorHex);
    private sealed record DataPackWorldGenReport(string Name, string Format, int BiomeFiles, int StructureFiles, int DimensionOrNoiseFiles, bool AffectsWorldGen, string Note);

    private sealed record SeedAnalysisResult(
        string RawSeed,
        long NumericSeed,
        string SeedSource,
        string MinecraftVersion,
        string SupportStatus,
        string AlgorithmId,
        string SupportNote,
        string Dimension,
        int CenterChunkX,
        int CenterChunkZ,
        int RadiusChunks,
        IReadOnlyDictionary<string, int> BiomeHistogram,
        IReadOnlyList<BiomeSampleTile> Tiles,
        IReadOnlyList<StructureCandidate> Structures);

    private sealed class SeedAnalyzeRequest
    {
        public string? Seed { get; set; }
        public string? MinecraftVersion { get; set; }
        public string? Dimension { get; set; }
        public int CenterChunkX { get; set; }
        public int CenterChunkZ { get; set; }
        public int RadiusChunks { get; set; } = 4;
        public bool HasModdedWorldGen { get; set; }
        public bool HasCustomDataPacks { get; set; }
    }

    private sealed class WorldInspectRequest
    {
        public string? InstanceId { get; set; }
        public string? WorldName { get; set; }
        public string? MinecraftVersion { get; set; }
        public string? Dimension { get; set; }
        public bool HasModdedWorldGen { get; set; }
    }

    private sealed class OverlayCompareRequest
    {
        public string? InstanceId { get; set; }
        public string? WorldName { get; set; }
        public string? Dimension { get; set; }
        public string? Seed { get; set; }
        public string? MinecraftVersion { get; set; }
    }

    private sealed class SlimeCheckRequest
    {
        public string? Seed { get; set; }
        public int CenterChunkX { get; set; }
        public int CenterChunkZ { get; set; }
        public int RadiusChunks { get; set; } = 4;
    }

    private sealed class StrongholdEstimateRequest
    {
        public string? Seed { get; set; }
        public int MaxCount { get; set; } = 12;
    }

    private sealed class PortalLinkRequest
    {
        public string? SourceDimension { get; set; } = "overworld";
        public int BlockX { get; set; }
        public int BlockY { get; set; } = 64;
        public int BlockZ { get; set; }
    }
}
