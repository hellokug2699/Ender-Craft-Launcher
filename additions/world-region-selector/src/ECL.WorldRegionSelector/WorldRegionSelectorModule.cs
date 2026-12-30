// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.World.Nbt;

namespace Ecl.WorldRegionSelector;

/// <summary>
/// 隔离的 World Region Selector 扩展模块（ADD-02 / ADR 0027、0030、0031）：
/// 只读发现受管理实例中的世界、多维度与 .mca Region 头摘要，维护指纹绑定选择集并生成 Native UI v1.2 mapview 预览。
/// 严格只读，不声明也不调用任何实例写入能力，不依赖 MCA Selector。
/// </summary>
public sealed partial class WorldRegionSelectorModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string ParserVersion = "1.0.0";
    private const int RegionHeaderBytes = 8192;
    private const int MaxPreviewTiles = 64;
    private const int MaxSelectionRanges = 256;

    private SelectionRecord? _activeSelection;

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
            var code = sep > 0 ? exception.Message[..sep] : "world_region_selector.error";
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
                parserVersion = ParserVersion,
                readOnlyPilot = true,
                nativeUiApiVersion = "1.2.0",
                hasSelection = _activeSelection is not null,
            }, EclJson.Default),
            "worlds.list" => await ListWorldsAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "regions.scan" => await ScanRegionsAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "preview.render" => await RenderPreviewAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "selection.set" => await SetSelectionAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiDocument(),
            _ => throw new InvalidOperationException($"未知的 World Region Selector 命令：{command}"),
        };
    }

    private static async Task<string> ListWorldsAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<WorldsListRequest>(payload);
        if (string.IsNullOrWhiteSpace(request.InstanceId))
        {
            throw new InvalidOperationException("additions.instance_id_invalid: 必须指定 instanceId。");
        }

        var saves = await context.ListInstanceDirectoryAsync(request.InstanceId, "saves", 2000, cancellationToken)
            .ConfigureAwait(false);
        if (!saves.Success)
        {
            throw new InvalidOperationException($"{saves.ErrorCode ?? "world.list_failed"}: {saves.ErrorMessage ?? "无法列举 saves 目录。"}");
        }

        var warnings = new List<string>();
        if (saves.Truncated)
        {
            warnings.Add("world.list_truncated: saves 目录超过 2000 项，仅返回前 2000 项。");
        }

        var worlds = new List<WorldSummaryDto>();
        foreach (var entry in saves.Entries.Where(item => item.IsDirectory).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (entry.IsLink)
            {
                warnings.Add($"world.link_skipped: 跳过链接目录 {entry.RelativePath}。");
                continue;
            }

            var worldChildren = await context.ListInstanceDirectoryAsync(request.InstanceId, entry.RelativePath, 200, cancellationToken)
                .ConfigureAwait(false);
            if (!worldChildren.Success)
            {
                warnings.Add($"world.unreadable: 无法列举世界目录 {entry.Name}（{worldChildren.ErrorCode}）。");
                continue;
            }

            var hasSessionLock = worldChildren.Entries.Any(child =>
                !child.IsDirectory && string.Equals(child.Name, "session.lock", StringComparison.OrdinalIgnoreCase));
            var levelDatEntry = worldChildren.Entries.FirstOrDefault(child =>
                !child.IsDirectory && string.Equals(child.Name, "level.dat", StringComparison.OrdinalIgnoreCase));

            var displayName = entry.Name;
            var levelFingerprint = string.Empty;
            if (levelDatEntry is not null && !levelDatEntry.IsLink)
            {
                var levelRead = await context.ReadInstanceFileAsync(request.InstanceId, levelDatEntry.RelativePath, cancellationToken)
                    .ConfigureAwait(false);
                if (levelRead.Success && levelRead.Content is { Length: > 0 })
                {
                    levelFingerprint = $"{levelDatEntry.Size}:{levelDatEntry.ModifiedAtUtc.UtcTicks}:{Convert.ToHexStringLower(SHA256.HashData(levelRead.Content))[..16]}";
                    displayName = TryReadLevelName(levelRead.Content) ?? entry.Name;
                }
            }

            var dimensions = await DiscoverDimensionsAsync(request.InstanceId, entry.RelativePath, worldChildren.Entries, context, cancellationToken)
                .ConfigureAwait(false);

            worlds.Add(new WorldSummaryDto(
                entry.Name,
                displayName,
                hasSessionLock,
                levelFingerprint,
                dimensions));
        }

        await TrySaveLastInstanceAsync(context, request.InstanceId, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            instanceId = request.InstanceId,
            scanStatus = saves.Truncated ? "Truncated" : "Complete",
            worlds,
            warnings,
        }, EclJson.Default);
    }

    private static async Task<IReadOnlyList<DimensionSummaryDto>> DiscoverDimensionsAsync(
        string instanceId,
        string worldRelativePath,
        IReadOnlyList<AdditionHostDirectoryEntry> children,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var result = new List<DimensionSummaryDto>();
        if (children.Any(item => item.IsDirectory && !item.IsLink && string.Equals(item.Name, "region", StringComparison.OrdinalIgnoreCase)))
        {
            result.Add(new DimensionSummaryDto("overworld", $"{worldRelativePath}/region"));
        }

        if (children.Any(item => item.IsDirectory && !item.IsLink && string.Equals(item.Name, "DIM-1", StringComparison.OrdinalIgnoreCase)))
        {
            result.Add(new DimensionSummaryDto("the_nether", $"{worldRelativePath}/DIM-1/region"));
        }

        if (children.Any(item => item.IsDirectory && !item.IsLink && string.Equals(item.Name, "DIM1", StringComparison.OrdinalIgnoreCase)))
        {
            result.Add(new DimensionSummaryDto("the_end", $"{worldRelativePath}/DIM1/region"));
        }

        var customRoot = children.FirstOrDefault(item =>
            item.IsDirectory && !item.IsLink && string.Equals(item.Name, "dimensions", StringComparison.OrdinalIgnoreCase));
        if (customRoot is not null)
        {
            var namespaces = await context.ListInstanceDirectoryAsync(instanceId, customRoot.RelativePath, 100, cancellationToken)
                .ConfigureAwait(false);
            if (namespaces.Success)
            {
                foreach (var ns in namespaces.Entries.Where(item => item.IsDirectory && !item.IsLink))
                {
                    var dims = await context.ListInstanceDirectoryAsync(instanceId, ns.RelativePath, 100, cancellationToken)
                        .ConfigureAwait(false);
                    if (!dims.Success)
                    {
                        continue;
                    }

                    foreach (var dim in dims.Entries.Where(item => item.IsDirectory && !item.IsLink))
                    {
                        result.Add(new DimensionSummaryDto(
                            $"dimensions/{ns.Name}/{dim.Name}",
                            $"{dim.RelativePath}/region"));
                    }
                }
            }
        }

        return result;
    }

    private static async Task<string> ScanRegionsAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<RegionsScanRequest>(payload);
        var regionDir = ResolveRegionDirectory(request.WorldId, request.DimensionKey);
        var listing = await context.ListInstanceDirectoryAsync(request.InstanceId, regionDir, 2000, cancellationToken)
            .ConfigureAwait(false);
        if (!listing.Success)
        {
            throw new InvalidOperationException($"{listing.ErrorCode ?? "world.dimension_missing"}: {listing.ErrorMessage ?? "维度 Region 目录不存在或不可读。"}");
        }

        var warnings = new List<string>();
        if (listing.Truncated)
        {
            warnings.Add("world.list_truncated: Region 目录超过 2000 项，仅扫描前 2000 项。");
        }

        var regions = new List<RegionSummaryDto>();
        foreach (var entry in listing.Entries.Where(item => !item.IsDirectory).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (entry.IsLink)
            {
                warnings.Add($"region.link_skipped: 跳过符号链接 {entry.RelativePath}。");
                continue;
            }

            var match = RegionFileRegex().Match(entry.Name);
            if (!match.Success)
            {
                continue;
            }

            var rx = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var rz = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var ext = match.Groups[3].Value.ToLowerInvariant();
            if (ext == "mcr")
            {
                regions.Add(new RegionSummaryDto(
                    rx,
                    rz,
                    entry.RelativePath,
                    entry.Size ?? 0,
                    entry.ModifiedAtUtc,
                    "Unsupported",
                    0,
                    0,
                    "legacy-mcr",
                    []));
                warnings.Add($"region.legacy_mcr: {entry.Name} 为旧 McRegion (.mcr) 格式，仅保留占位。");
                continue;
            }

            var slice = await context.ReadInstanceFileSliceAsync(request.InstanceId, entry.RelativePath, 0, RegionHeaderBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!slice.Success || slice.Content is null)
            {
                regions.Add(new RegionSummaryDto(
                    rx,
                    rz,
                    entry.RelativePath,
                    entry.Size ?? 0,
                    entry.ModifiedAtUtc,
                    "Corrupt",
                    0,
                    0,
                    string.Empty,
                    []));
                warnings.Add($"region.read_failed: 读取 {entry.Name} 失败（{slice.ErrorCode}）。");
                continue;
            }

            if (slice.Content.Length < RegionHeaderBytes)
            {
                regions.Add(new RegionSummaryDto(
                    rx,
                    rz,
                    entry.RelativePath,
                    slice.TotalBytes,
                    slice.ModifiedAtUtc,
                    "Corrupt",
                    0,
                    0,
                    string.Empty,
                    []));
                warnings.Add($"region.header_corrupt: {entry.Name} 文件头不足 8192 字节。");
                continue;
            }

            var parsed = ParseRegionHeader(rx, rz, slice.Content, slice.TotalBytes);
            var fingerprint = $"{slice.TotalBytes}:{slice.ModifiedAtUtc.UtcTicks}:{Convert.ToHexStringLower(SHA256.HashData(slice.Content))[..16]}";
            if (parsed.CorruptCount > 0)
            {
                warnings.Add($"region.header_corrupt: {entry.Name} 含 {parsed.CorruptCount} 个越界扇区记录。");
            }

            regions.Add(new RegionSummaryDto(
                rx,
                rz,
                entry.RelativePath,
                slice.TotalBytes,
                slice.ModifiedAtUtc,
                parsed.CorruptCount > 0 ? "Corrupt" : "HeaderOnly",
                parsed.PresentCount,
                parsed.CorruptCount,
                fingerprint,
                parsed.Chunks));
        }

        var combinedFingerprint = ComputeDimensionFingerprint(request.InstanceId, request.WorldId, request.DimensionKey, regions);
        var cacheJson = JsonSerializer.Serialize(new
        {
            parserVersion = ParserVersion,
            instanceId = request.InstanceId,
            worldId = request.WorldId,
            dimensionKey = request.DimensionKey,
            dimensionFingerprint = combinedFingerprint,
            regionCount = regions.Count,
            totalPresentChunks = regions.Sum(item => item.PresentChunkCount),
        }, EclJson.Default);
        await context.WriteTempWorkspaceFileAsync(
            $"headers/{SanitizePathToken(request.InstanceId)}-{SanitizePathToken(request.WorldId)}-{SanitizePathToken(request.DimensionKey)}.json",
            Encoding.UTF8.GetBytes(cacheJson),
            append: false,
            cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            instanceId = request.InstanceId,
            worldId = request.WorldId,
            dimensionKey = request.DimensionKey,
            readOnlyNotice = "只读首批：本扩展不修改任何世界或 Region 文件。",
            scanStatus = listing.Truncated ? "Truncated" : "Complete",
            dimensionFingerprint = combinedFingerprint,
            regions,
            warnings,
        }, EclJson.Default);
    }

    private async Task<string> RenderPreviewAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<PreviewRenderRequest>(payload);
        var scanJson = await ScanRegionsAsync(
            JsonSerializer.Serialize(new RegionsScanRequest(request.InstanceId, request.WorldId, request.DimensionKey), EclJson.Default),
            context,
            cancellationToken).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(scanJson);
        var root = doc.RootElement;
        var regions = root.GetProperty("regions");
        var warnings = new List<string>();
        foreach (var warning in root.GetProperty("warnings").EnumerateArray())
        {
            if (warning.GetString() is { } text)
            {
                warnings.Add(text);
            }
        }

        var tiles = new List<object>();
        var selectedRegions = _activeSelection?.SelectedRegionKeys ?? new HashSet<string>(StringComparer.Ordinal);
        var minRx = int.MaxValue;
        var maxRx = int.MinValue;
        var minRz = int.MaxValue;
        var maxRz = int.MinValue;

        var totalRegions = regions.GetArrayLength();
        var truncated = totalRegions > MaxPreviewTiles;
        if (truncated)
        {
            warnings.Add($"preview.tiles_truncated: Region 总数 {totalRegions} 超过单视图 {MaxPreviewTiles} 瓦片上限，仅显示前 {MaxPreviewTiles} 个。");
        }

        foreach (var region in regions.EnumerateArray().Take(MaxPreviewTiles))
        {
            var rx = region.GetProperty("rx").GetInt32();
            var rz = region.GetProperty("rz").GetInt32();
            var status = region.GetProperty("parseStatus").GetString() ?? "HeaderOnly";
            var present = region.GetProperty("presentChunkCount").GetInt32();
            var corrupt = region.GetProperty("corruptChunkCount").GetInt32();

            minRx = Math.Min(minRx, rx);
            maxRx = Math.Max(maxRx, rx);
            minRz = Math.Min(minRz, rz);
            maxRz = Math.Max(maxRz, rz);

            var color = status switch
            {
                "Corrupt" => "#D32F2F",
                "Unsupported" => "#F57C00",
                _ => present switch
                {
                    0 => "#455A64",
                    < 256 => "#2E7D32",
                    < 768 => "#43A047",
                    _ => "#66BB6A",
                },
            };
            var label = $"r.{rx}.{rz} ({present}/1024{(corrupt > 0 ? $" !{corrupt}" : string.Empty)})";
            var selected = selectedRegions.Contains($"{rx},{rz}");
            tiles.Add(new
            {
                x = rx,
                z = rz,
                label,
                color,
                selected,
            });
        }

        var centerX = minRx <= maxRx ? (minRx + maxRx) / 2.0 : 0.0;
        var centerZ = minRz <= maxRz ? (minRz + maxRz) / 2.0 : 0.0;
        var nativeUi = new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = $"{request.WorldId} · {request.DimensionKey}（只读 Region 地图）",
            children = new object[]
            {
                new
                {
                    type = "text",
                    id = "readonly-banner",
                    text = "只读首批：预览基于 Region 文件头存在性与完整性摘要着色（绿色=存在区块密度，红色=头损坏，橙色=旧 .mcr 格式），不修改世界文件。",
                },
                new
                {
                    type = "mapview",
                    id = "region-map",
                    width = 640,
                    height = 400,
                    centerX,
                    centerZ,
                    zoom = 1.0,
                    caption = $"已展示 {tiles.Count}/{totalRegions} 个 Region（HeaderOnly 存在性视图）",
                    tiles,
                },
            },
        };

        return JsonSerializer.Serialize(new
        {
            instanceId = request.InstanceId,
            worldId = request.WorldId,
            dimensionKey = request.DimensionKey,
            dimensionFingerprint = root.GetProperty("dimensionFingerprint").GetString(),
            truncated,
            bounds = minRx <= maxRx ? new { minRx, maxRx, minRz, maxRz } : null,
            legend = new object[]
            {
                new { status = "HeaderOnly (High Density)", color = "#66BB6A" },
                new { status = "HeaderOnly (Medium Density)", color = "#43A047" },
                new { status = "HeaderOnly (Low Density)", color = "#2E7D32" },
                new { status = "HeaderOnly (Empty)", color = "#455A64" },
                new { status = "Corrupt Header", color = "#D32F2F" },
                new { status = "Unsupported (.mcr)", color = "#F57C00" },
            },
            warnings,
            nativeUiDocument = nativeUi,
        }, EclJson.Default);
    }

    private async Task<string> SetSelectionAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<SelectionSetRequest>(payload);
        var mode = request.Mode?.Trim() ?? "Region";
        if (mode is not ("SingleChunk" or "Region" or "Rectangle"))
        {
            throw new InvalidOperationException("selection.invalid_bounds: 模式必须是 SingleChunk、Region 或 Rectangle。");
        }

        if (request.Ranges is null || request.Ranges.Count == 0 || request.Ranges.Count > MaxSelectionRanges)
        {
            throw new InvalidOperationException("selection.invalid_bounds: 必须提供 1–256 个有效坐标范围。");
        }

        var totalChunks = 0L;
        var regionKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var range in request.Ranges)
        {
            if (range.MinChunkX > range.MaxChunkX || range.MinChunkZ > range.MaxChunkZ)
            {
                throw new InvalidOperationException("selection.invalid_bounds: 最小区块坐标不得大于最大区块坐标。");
            }

            var width = (long)range.MaxChunkX - range.MinChunkX + 1;
            var height = (long)range.MaxChunkZ - range.MinChunkZ + 1;
            if (width > 1024 || height > 1024)
            {
                throw new InvalidOperationException("selection.invalid_bounds: 单段选择范围超过 1024×1024 区块预算。");
            }

            totalChunks += width * height;
            var minRx = (int)Math.Floor(range.MinChunkX / 32.0);
            var maxRx = (int)Math.Floor(range.MaxChunkX / 32.0);
            var minRz = (int)Math.Floor(range.MinChunkZ / 32.0);
            var maxRz = (int)Math.Floor(range.MaxChunkZ / 32.0);
            for (var rx = minRx; rx <= maxRx; rx++)
            {
                for (var rz = minRz; rz <= maxRz; rz++)
                {
                    regionKeys.Add($"{rx},{rz}");
                }
            }
        }

        var fingerprint = request.DimensionFingerprint;
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            var scanJson = await ScanRegionsAsync(
                JsonSerializer.Serialize(new RegionsScanRequest(request.InstanceId, request.WorldId, request.DimensionKey), EclJson.Default),
                context,
                cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(scanJson);
            fingerprint = doc.RootElement.GetProperty("dimensionFingerprint").GetString() ?? string.Empty;
        }

        _activeSelection = new SelectionRecord(
            request.InstanceId,
            request.WorldId,
            request.DimensionKey,
            mode,
            request.Ranges,
            totalChunks,
            fingerprint,
            DateTimeOffset.UtcNow,
            regionKeys);

        return JsonSerializer.Serialize(new
        {
            instanceId = _activeSelection.InstanceId,
            worldId = _activeSelection.WorldId,
            dimensionKey = _activeSelection.DimensionKey,
            mode = _activeSelection.Mode,
            ranges = _activeSelection.Ranges,
            chunkCount = _activeSelection.ChunkCount,
            regionCount = _activeSelection.SelectedRegionKeys.Count,
            fingerprint = _activeSelection.Fingerprint,
            createdAtUtc = _activeSelection.CreatedAtUtc,
            readOnly = true,
        }, EclJson.Default);
    }

    private string BuildNativeUiDocument()
    {
        var summaryText = _activeSelection is null
            ? "尚未选择区块或 Region。请在实例中选择世界与维度执行只读扫描。"
            : $"当前选择：{_activeSelection.WorldId} / {_activeSelection.DimensionKey}（{_activeSelection.Mode}，{_activeSelection.ChunkCount} 区块，指纹 {_activeSelection.Fingerprint}）。";
        return JsonSerializer.Serialize(new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "世界区域选择器（只读首批）",
            children = new object[]
            {
                new
                {
                    type = "text",
                    id = "intro",
                    text = summaryText,
                },
            },
        }, EclJson.Default);
    }

    private static (int PresentCount, int CorruptCount, IReadOnlyList<RegionChunkSummary> Chunks) ParseRegionHeader(
        int rx,
        int rz,
        byte[] header,
        long totalBytes)
    {
        var chunks = new List<RegionChunkSummary>();
        var present = 0;
        var corrupt = 0;
        for (var index = 0; index < 1024; index++)
        {
            var locOffset = index * 4;
            var sectorOffset = (header[locOffset] << 16) | (header[locOffset + 1] << 8) | header[locOffset + 2];
            var sectorCount = header[locOffset + 3];
            if (sectorOffset == 0 && sectorCount == 0)
            {
                continue;
            }

            var tsOffset = 4096 + (index * 4);
            var tsSeconds = ((uint)header[tsOffset] << 24) |
                            ((uint)header[tsOffset + 1] << 16) |
                            ((uint)header[tsOffset + 2] << 8) |
                            header[tsOffset + 3];
            var localX = index & 31;
            var localZ = (index >> 5) & 31;
            var byteEnd = (long)(sectorOffset + sectorCount) * 4096L;
            var isCorrupt = sectorOffset < 2 || sectorCount == 0 || byteEnd > totalBytes;
            if (isCorrupt)
            {
                corrupt++;
            }
            else
            {
                present++;
            }

            chunks.Add(new RegionChunkSummary(
                (rx * 32) + localX,
                (rz * 32) + localZ,
                index,
                sectorOffset,
                sectorCount,
                DateTimeOffset.FromUnixTimeSeconds(tsSeconds),
                isCorrupt ? "Corrupt" : "Present"));
        }

        return (present, corrupt, chunks);
    }

    private static string? TryReadLevelName(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var root = NbtFile.Read(ms);
            var name = root.Child("Data")?.Child("LevelName")?.GetString();
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name.Trim();
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    private static string ResolveRegionDirectory(string worldId, string dimensionKey)
    {
        if (string.IsNullOrWhiteSpace(worldId) || worldId.Contains('/') || worldId.Contains('\\') || worldId.Contains(".."))
        {
            throw new InvalidOperationException("additions.instance_path_invalid: 世界目录名无效。");
        }

        var dim = dimensionKey?.Trim() ?? "overworld";
        return dim switch
        {
            "overworld" => $"saves/{worldId}/region",
            "the_nether" => $"saves/{worldId}/DIM-1/region",
            "the_end" => $"saves/{worldId}/DIM1/region",
            _ when dim.StartsWith("dimensions/", StringComparison.Ordinal) && !dim.Contains("..") =>
                $"saves/{worldId}/{dim}/region",
            _ => throw new InvalidOperationException($"world.dimension_invalid: 维度标识无效：{dimensionKey}"),
        };
    }

    private static string ComputeDimensionFingerprint(
        string instanceId,
        string worldId,
        string dimensionKey,
        IReadOnlyList<RegionSummaryDto> regions)
    {
        var sb = new StringBuilder();
        sb.Append(instanceId).Append('|').Append(worldId).Append('|').Append(dimensionKey).Append('|').Append(ParserVersion);
        foreach (var r in regions)
        {
            sb.Append('|').Append(r.Rx).Append(',').Append(r.Rz).Append('=').Append(r.HeaderFingerprint);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..24];
    }

    private static async Task TrySaveLastInstanceAsync(
        AdditionHostContext context,
        string instanceId,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new { schemaVersion = 1, lastInstanceId = instanceId }, EclJson.Default);
        await context.WriteSelfDataAsync("settings.json", Encoding.UTF8.GetBytes(json), cancellationToken)
            .ConfigureAwait(false);
    }

    private static string SanitizePathToken(string raw) =>
        new string(raw.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());

    private static T ParsePayload<T>(string? payload)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("world.payload_missing: 命令缺少 JSON 参数。");
        }

        return JsonSerializer.Deserialize<T>(payload, EclJson.Default)
               ?? throw new InvalidOperationException("world.payload_invalid: 命令参数无效。");
    }

    [GeneratedRegex(@"^r\.(-?\d+)\.(-?\d+)\.(mca|mcr)$", RegexOptions.IgnoreCase)]
    private static partial Regex RegionFileRegex();

    private sealed record WorldsListRequest(string InstanceId);

    private sealed record RegionsScanRequest(string InstanceId, string WorldId, string DimensionKey);

    private sealed record PreviewRenderRequest(string InstanceId, string WorldId, string DimensionKey);

    private sealed record ChunkRangeDto(int MinChunkX, int MaxChunkX, int MinChunkZ, int MaxChunkZ);

    private sealed record SelectionSetRequest(
        string InstanceId,
        string WorldId,
        string DimensionKey,
        string Mode,
        IReadOnlyList<ChunkRangeDto> Ranges,
        string? DimensionFingerprint = null);

    private sealed record DimensionSummaryDto(string DimensionKey, string RegionDirectory);

    private sealed record WorldSummaryDto(
        string WorldId,
        string DisplayName,
        bool HasSessionLock,
        string LevelDatFingerprint,
        IReadOnlyList<DimensionSummaryDto> Dimensions);

    private sealed record RegionChunkSummary(
        int ChunkX,
        int ChunkZ,
        int LocalIndex,
        int SectorOffset,
        int SectorCount,
        DateTimeOffset TimestampUtc,
        string Status);

    private sealed record RegionSummaryDto(
        int Rx,
        int Rz,
        string RelativePath,
        long FileSize,
        DateTimeOffset ModifiedAtUtc,
        string ParseStatus,
        int PresentChunkCount,
        int CorruptChunkCount,
        string HeaderFingerprint,
        IReadOnlyList<RegionChunkSummary> Chunks);

    private sealed record SelectionRecord(
        string InstanceId,
        string WorldId,
        string DimensionKey,
        string Mode,
        IReadOnlyList<ChunkRangeDto> Ranges,
        long ChunkCount,
        string Fingerprint,
        DateTimeOffset CreatedAtUtc,
        HashSet<string> SelectedRegionKeys);
}
