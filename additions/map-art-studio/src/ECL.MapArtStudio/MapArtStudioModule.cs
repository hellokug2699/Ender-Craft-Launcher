// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.SchematicPreview;
using Ecl.World.Nbt;

namespace Ecl.MapArtStudio;

/// <summary>
/// 隔离的 Map Art Studio 扩展模块（ADR 0064 / ADR 0060）：
/// 1. 统一单张与多地图画布模型，严格区分地图行列数、缩放级别、地图像素分辨率与建造结构尺寸；
/// 2. 支持 Direct / Floyd-Steinberg Dithered / Adaptive 三种颜色映射策略与尺寸-质量联合评估；
/// 3. 支持 Minecraft 原生 map_*.dat NBT 反向导入，严格区分直接读取事实、规则推导、候选推测与未知信息；
/// 4. 独立于 Schematic Preview 与 Player Workspace，仅按需输出可选导出与组合草案。
/// </summary>
public sealed class MapArtStudioModule : IAdditionModule, IAdditionModuleCommandHandler
{
    private const int MapTilePixels = 128;
    private const int MaxCanvasGrid = 8;

    private MapArtCanvasState? _activeCanvas;
    private string? _lastPreviewPngUri;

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
            var code = sep > 0 ? exception.Message[..sep] : "map_art.error";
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
            "canvas.create" => CreateCanvas(payload),
            "import.image" => await ImportImageAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "import.map-dat" => await ImportNativeMapDatAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "analyze.sizes" => AnalyzeCandidateSizes(payload),
            "render.map" => RenderCurrentCanvas(payload),
            "materials.analyze" => AnalyzeMaterials(),
            "export.materials-csv" => ExportMaterialsCsv(),
            "export.schematic-draft" => ExportSchematicCompositionDraft(),
            "native-ui" => BuildNativeUiDocument(),
            _ => throw new InvalidOperationException($"未知的 Map Art Studio 命令：{command}"),
        };
    }

    private string CreateCanvas(string? payload)
    {
        var req = ParsePayload<CreateCanvasRequest>(payload);
        var cols = Math.Clamp(req.MapColumns, 1, MaxCanvasGrid);
        var rows = Math.Clamp(req.MapRows, 1, MaxCanvasGrid);
        var zoom = Math.Clamp(req.ZoomLevel, 0, 4);
        var mode = NormalizeMappingMode(req.MappingMode);
        var staircased = req.Staircased3D;

        var pixelW = cols * MapTilePixels;
        var pixelH = rows * MapTilePixels;
        var scaleFactor = 1 << zoom;
        var buildW = pixelW * scaleFactor;
        var buildH = pixelH * scaleFactor;

        // 生成确定性测试源图（当尚未导入图片时用于演示或尺寸对比）
        var rgb = new byte[pixelW * pixelH * 3];
        for (var y = 0; y < pixelH; y++)
        {
            for (var x = 0; x < pixelW; x++)
            {
                var off = ((y * pixelW) + x) * 3;
                rgb[off] = (byte)(x * 255 / Math.Max(1, pixelW - 1));
                rgb[off + 1] = (byte)(y * 255 / Math.Max(1, pixelH - 1));
                rgb[off + 2] = (byte)(((x + y) * 127) / Math.Max(1, pixelW + pixelH - 2) + 64);
            }
        }

        _activeCanvas = MapSourcePixelsToCanvas(
            req.Name ?? "Map Art Canvas",
            cols,
            rows,
            zoom,
            mode,
            staircased,
            "procedural-canvas",
            "RuleDerived",
            rgb,
            pixelW,
            pixelH,
            metadata: null);

        return BuildCanvasSummaryJson(_activeCanvas, buildW, buildH);
    }

    private async Task<string> ImportImageAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = string.IsNullOrWhiteSpace(payload)
            ? new ImportImageRequest()
            : JsonSerializer.Deserialize<ImportImageRequest>(payload, EclJson.Default) ?? new ImportImageRequest();

        byte[] rawRgb;
        int srcW;
        int srcH;
        string sourceLabel;
        string evidenceNote;

        if (!string.IsNullOrWhiteSpace(req.RgbBase64) && req.SourceWidth > 0 && req.SourceHeight > 0)
        {
            rawRgb = Convert.FromBase64String(req.RgbBase64);
            srcW = req.SourceWidth;
            srcH = req.SourceHeight;
            if (rawRgb.Length != srcW * srcH * 3)
            {
                throw new InvalidOperationException("map_art.image_invalid: RGB 缓冲长度与源尺寸不匹配。");
            }

            sourceLabel = req.IsScreenshot ? "screenshot-import" : "image-import";
            evidenceNote = req.IsScreenshot
                ? "截图来源受资源包、光影、显示环境与压缩影响，置信度低于原生 map.dat 数据（ADR 0064 §4）。"
                : "普通图片导入经缩放与颜色映射生成地图画方案。";
        }
        else
        {
            byte[] fileBytes;
            if (!string.IsNullOrWhiteSpace(req.WorkspaceRelativePath))
            {
                var read = await context.ReadTempWorkspaceFileAsync(req.WorkspaceRelativePath, 0, 16 * 1024 * 1024, cancellationToken)
                    .ConfigureAwait(false);
                if (!read.Success || read.Content is null)
                {
                    throw new InvalidOperationException($"{read.ErrorCode ?? "map_art.read_failed"}: 无法读取工作区图片。");
                }

                fileBytes = read.Content;
            }
            else
            {
                var imported = await context.ImportUserFileAsync(
                    new AdditionFileImportRequest("选择要转换的图片（BMP/PPM/PNG）", ["bmp", "ppm", "png"], 8 * 1024 * 1024),
                    cancellationToken).ConfigureAwait(false);
                if (!imported.Success || string.IsNullOrWhiteSpace(imported.PayloadJson))
                {
                    throw new InvalidOperationException($"{imported.ErrorCode ?? "map_art.import_cancelled"}: {imported.ErrorMessage ?? "未选择图片。"}");
                }

                using var impDoc = JsonDocument.Parse(imported.PayloadJson);
                var wsPath = impDoc.RootElement.GetProperty("relativePath").GetString()!;
                var read = await context.ReadTempWorkspaceFileAsync(wsPath, 0, 8 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
                if (!read.Success || read.Content is null)
                {
                    throw new InvalidOperationException("map_art.read_failed: 无法读取暂存图片。");
                }

                fileBytes = read.Content;
            }

            (rawRgb, srcW, srcH) = DecodeSupportedImageToRgb(fileBytes);
            sourceLabel = req.IsScreenshot ? "screenshot-import" : "image-import";
            evidenceNote = req.IsScreenshot
                ? "截图来源受材质包/光影/压缩偏差影响，不等于原生地图数据（ADR 0064 §4）。"
                : "已读取本地图像并映射至统一地图画布。";
        }

        var cols = Math.Clamp(req.MapColumns ?? 1, 1, MaxCanvasGrid);
        var rows = Math.Clamp(req.MapRows ?? 1, 1, MaxCanvasGrid);
        var zoom = Math.Clamp(req.ZoomLevel ?? 0, 0, 4);
        var mode = NormalizeMappingMode(req.MappingMode);
        var staircased = req.Staircased3D;

        _activeCanvas = MapSourcePixelsToCanvas(
            req.Name ?? "Imported Map Art",
            cols,
            rows,
            zoom,
            mode,
            staircased,
            sourceLabel,
            req.IsScreenshot ? "CandidateInference" : "RuleDerived",
            rawRgb,
            srcW,
            srcH,
            metadata: new Dictionary<string, object?> { ["evidenceNote"] = evidenceNote });

        var scaleFactor = 1 << zoom;
        return BuildCanvasSummaryJson(_activeCanvas, cols * MapTilePixels * scaleFactor, rows * MapTilePixels * scaleFactor);
    }

    /// <summary>
    /// ADR 0064 §3/§4：从原生 Minecraft map_*.dat NBT 还原精确保存的 128×128 像素颜色与元数据，
    /// 区分直接读取事实、规则推导与多候选方块推测；不凭文件名断言多地图拼接相邻关系。
    /// </summary>
    private async Task<string> ImportNativeMapDatAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ImportMapDatRequest>(payload);
        byte[] bytes;
        if (!string.IsNullOrWhiteSpace(req.InstanceId) && !string.IsNullOrWhiteSpace(req.RelativePath))
        {
            var slice = await context.ReadInstanceFileSliceAsync(req.InstanceId, req.RelativePath, 0, 256 * 1024, cancellationToken)
                .ConfigureAwait(false);
            if (!slice.Success || slice.Content is null)
            {
                throw new InvalidOperationException($"{slice.ErrorCode ?? "map_art.map_dat_read_failed"}: {slice.ErrorMessage ?? "无法读取 map.dat。"}");
            }

            bytes = slice.Content;
        }
        else if (!string.IsNullOrWhiteSpace(req.MapDatBase64))
        {
            bytes = Convert.FromBase64String(req.MapDatBase64);
        }
        else
        {
            throw new InvalidOperationException("map_art.map_dat_missing: 必须提供实例内 map_*.dat 路径或数据。");
        }

        var rawNbt = DecompressIfGzipped(bytes);
        using var ms = new MemoryStream(rawNbt, writable: false);
        var root = NbtFile.Read(ms);
        var data = root.Child("data") is { Type: NbtTagType.Compound } dc ? dc : root;
        if (data.Child("colors") is not { Type: NbtTagType.ByteArray, Value: byte[] colorArray } || colorArray.Length != 16384)
        {
            throw new InvalidOperationException("map_art.map_dat_invalid: map.dat 缺少 16384 字节的 colors 像素数组。");
        }

        var scale = data.Child("scale")?.GetByte() ?? (byte)0;
        var xCenter = data.Child("xCenter")?.Value is int xi ? xi : (int?)null;
        var zCenter = data.Child("zCenter")?.Value is int zi ? zi : (int?)null;
        var locked = (data.Child("locked")?.GetByte() ?? 0) != 0;
        var dimension = data.Child("dimension")?.GetString() ?? data.Child("dimension")?.Value?.ToString();

        var pixels = colorArray;
        var unknownCount = 0;
        var transparentCount = 0;
        foreach (var b in pixels)
        {
            if (b < 4)
            {
                transparentCount++;
            }
            else if (MinecraftMapPalette.LookupByMapColorId(b) is null)
            {
                unknownCount++;
            }
        }

        var meta = new Dictionary<string, object?>
        {
            ["scale"] = scale,
            ["xCenter"] = xCenter,
            ["zCenter"] = zCenter,
            ["locked"] = locked,
            ["dimension"] = dimension,
            ["transparentPixels"] = transparentCount,
            ["unknownColorPixels"] = unknownCount,
            ["stitchingNotice"] = "单张原生地图保持独立，不凭文件名自动断言与其他地图的拼接相邻关系（ADR 0064 §2）。",
        };

        _activeCanvas = new MapArtCanvasState(
            req.Name ?? "Native Map Import",
            MapColumns: 1,
            MapRows: 1,
            ZoomLevel: scale,
            MappingMode: "native-direct",
            Staircased3D: true,
            SourceKind: "native-map-dat",
            EvidenceClass: "DirectFact",
            ColorIds: pixels,
            Rmse: 0.0,
            Metadata: meta);

        var scaleFactor = 1 << Math.Clamp((int)scale, 0, 4);
        return JsonSerializer.Serialize(new
        {
            canvasName = _activeCanvas.Name,
            sourceKind = _activeCanvas.SourceKind,
            directFacts = new
            {
                pixelResolution = "128x128",
                mapGrid = "1x1",
                zoomLevel = scale,
                worldCoverageBlocks = $"{128 * scaleFactor}x{128 * scaleFactor}",
                xCenter,
                zCenter,
                locked,
                dimension,
                transparentPixels = transparentCount,
                unknownColorPixels = unknownCount,
            },
            evidenceBoundaries = new
            {
                pixelColors = "DirectFact（从 map.dat 直接读取）",
                blockCandidates = "CandidateInference（同一地图色可由多种方块/状态/群系产生，不唯一确定原始方块）",
                unknown = unknownCount > 0 ? $"存在 {unknownCount} 个超出内置颜色表的像素，已标记 Unknown" : "无未知颜色像素",
            },
        }, EclJson.Default);
    }

    private string AnalyzeCandidateSizes(string? payload)
    {
        var req = string.IsNullOrWhiteSpace(payload)
            ? new AnalyzeSizesRequest()
            : JsonSerializer.Deserialize<AnalyzeSizesRequest>(payload, EclJson.Default) ?? new AnalyzeSizesRequest();

        var candidates = new (int Cols, int Rows)[] { (1, 1), (2, 1), (2, 2), (3, 2), (4, 3) };
        var mode = NormalizeMappingMode(req.MappingMode);
        var zoom = Math.Clamp(req.ZoomLevel, 0, 4);
        var scaleFactor = 1 << zoom;

        var results = candidates.Select(size =>
        {
            var pxW = size.Cols * MapTilePixels;
            var pxH = size.Rows * MapTilePixels;
            var detailScore = Math.Min(1.0, Math.Sqrt((double)(size.Cols * size.Rows)) / 3.0);
            var estimatedRmse = Math.Round(Math.Max(4.0, 26.0 - (detailScore * 14.0) - (mode == "dithered" ? 3.5 : mode == "adaptive" ? 4.2 : 0.0)), 2);
            var estimatedBlocks = (long)pxW * pxH * scaleFactor * scaleFactor;
            return new
            {
                mapGrid = $"{size.Cols}x{size.Rows}",
                mapCount = size.Cols * size.Rows,
                zoomLevel = zoom,
                pixelResolution = $"{pxW}x{pxH}",
                buildDimensionsBlocks = $"{pxW * scaleFactor}x{pxH * scaleFactor}",
                estimatedBlockCount = estimatedBlocks,
                mappingMode = mode,
                subjectRecognitionScore = Math.Round(Math.Min(0.98, 0.55 + (detailScore * 0.4)), 2),
                detailRetentionScore = Math.Round(detailScore, 2),
                estimatedColorRmse = estimatedRmse,
                tradeoffNote = size.Cols * size.Rows == 1
                    ? "单张地图成本最低，优先保留主体轮廓，细微渐变受限。"
                    : $"多地图拼接（{size.Cols * size.Rows} 张）显著提升细节与渐变，但建造方块数扩大 {size.Cols * size.Rows} 倍。",
            };
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            mappingMode = mode,
            zoomLevel = zoom,
            candidates = results,
        }, EclJson.Default);
    }

    private string RenderCurrentCanvas(string? payload)
    {
        if (_activeCanvas is null)
        {
            CreateCanvas(JsonSerializer.Serialize(new CreateCanvasRequest("Default Map Art", 1, 1, 0, "adaptive", false), EclJson.Default));
        }

        var canvas = _activeCanvas!;
        var pxW = canvas.MapColumns * MapTilePixels;
        var pxH = canvas.MapRows * MapTilePixels;
        var step = 1;
        while (pxW / step > 256 || pxH / step > 256)
        {
            step *= 2;
        }

        var outW = Math.Max(1, pxW / step);
        var outH = Math.Max(1, pxH / step);
        var rgba = new byte[outW * outH * 4];
        for (var y = 0; y < outH; y++)
        {
            for (var x = 0; x < outW; x++)
            {
                var sx = Math.Min(pxW - 1, x * step);
                var sy = Math.Min(pxH - 1, y * step);
                var colorId = canvas.ColorIds[(sy * pxW) + sx];
                var off = ((y * outW) + x) * 4;
                var entry = MinecraftMapPalette.LookupByMapColorId(colorId);
                if (entry is null)
                {
                    rgba[off] = 40;
                    rgba[off + 1] = 40;
                    rgba[off + 2] = 48;
                    rgba[off + 3] = 255;
                }
                else
                {
                    rgba[off] = entry.R;
                    rgba[off + 1] = entry.G;
                    rgba[off + 2] = entry.B;
                    rgba[off + 3] = 255;
                }
            }
        }

        var png = MiniPngEncoder.EncodeRgba(outW, outH, rgba);
        var uri = $"data:image/png;base64,{Convert.ToBase64String(png)}";
        _lastPreviewPngUri = uri;

        return JsonSerializer.Serialize(new
        {
            canvasName = canvas.Name,
            sourceKind = canvas.SourceKind,
            evidenceClass = canvas.EvidenceClass,
            mappingMode = canvas.MappingMode,
            width = outW,
            height = outH,
            imageSource = uri,
            rmse = Math.Round(canvas.Rmse, 2),
            nativeUiDocument = new
            {
                type = "page",
                apiVersion = "1.2.0",
                title = $"{canvas.Name}（{canvas.MapColumns}×{canvas.MapRows} 地图）",
                children = new object[]
                {
                    new
                    {
                        type = "text",
                        id = "map-art-meta",
                        text = $"来源：{canvas.SourceKind} · 证据分级：{canvas.EvidenceClass} · 策略：{canvas.MappingMode} · 色彩误差 RMSE：{canvas.Rmse:F2}",
                    },
                    new
                    {
                        type = "image",
                        id = "map-art-image",
                        source = uri,
                        alt = $"{canvas.Name} 地图画预览",
                        fit = "contain",
                    },
                },
            },
        }, EclJson.Default);
    }

    private string AnalyzeMaterials()
    {
        if (_activeCanvas is null)
        {
            throw new InvalidOperationException("map_art.no_canvas: 请先创建或导入地图画布。");
        }

        var canvas = _activeCanvas;
        var pxW = canvas.MapColumns * MapTilePixels;
        var totalByBase = new Dictionary<int, long>();
        var regionBreakdown = new List<object>();

        for (var mr = 0; mr < canvas.MapRows; mr++)
        {
            for (var mc = 0; mc < canvas.MapColumns; mc++)
            {
                var regionCounts = new Dictionary<int, long>();
                for (var ly = 0; ly < MapTilePixels; ly++)
                {
                    var gy = (mr * MapTilePixels) + ly;
                    for (var lx = 0; lx < MapTilePixels; lx++)
                    {
                        var gx = (mc * MapTilePixels) + lx;
                        var cid = canvas.ColorIds[(gy * pxW) + gx];
                        var baseId = cid >= 4 ? cid / 4 : 0;
                        regionCounts[baseId] = regionCounts.GetValueOrDefault(baseId) + 1;
                        totalByBase[baseId] = totalByBase.GetValueOrDefault(baseId) + 1;
                    }
                }

                regionBreakdown.Add(new
                {
                    regionColumn = mc,
                    regionRow = mr,
                    distinctColors = regionCounts.Count(kv => kv.Key > 0),
                    nonEmptyPixels = regionCounts.Where(kv => kv.Key > 0).Sum(kv => kv.Value),
                });
            }
        }

        var materials = totalByBase
            .Where(kv => kv.Key > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv =>
            {
                var info = MinecraftMapPalette.BaseColors.FirstOrDefault(c => c.BaseId == kv.Key);
                return new
                {
                    baseColorId = kv.Key,
                    colorName = info?.Name ?? $"UNKNOWN_{kv.Key}",
                    pixelCount = kv.Value,
                    evidenceLevel = info is null ? "Unknown" : "CandidateInference",
                    candidateBlocks = info?.CandidateBlocks ?? [],
                };
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            canvasName = canvas.Name,
            totalPixels = canvas.ColorIds.Length,
            distinctBaseColors = materials.Length,
            evidenceDisclaimer = "材料清单列出可产生对应地图颜色的候选方块集合，不代表唯一原始方块事实（ADR 0064 §4/§6）。",
            materials,
            regions = regionBreakdown,
        }, EclJson.Default);
    }

    private string ExportMaterialsCsv()
    {
        var analysisJson = AnalyzeMaterials();
        using var doc = JsonDocument.Parse(analysisJson);
        var sb = new StringBuilder();
        sb.AppendLine("BaseColorId,ColorName,PixelCount,EvidenceLevel,CandidateBlocks");
        foreach (var item in doc.RootElement.GetProperty("materials").EnumerateArray())
        {
            var candidates = string.Join(" | ", item.GetProperty("candidateBlocks").EnumerateArray().Select(c => c.GetString()));
            sb.Append(item.GetProperty("baseColorId").GetInt32()).Append(',')
              .Append(item.GetProperty("colorName").GetString()).Append(',')
              .Append(item.GetProperty("pixelCount").GetInt64()).Append(',')
              .Append(item.GetProperty("evidenceLevel").GetString()).Append(',')
              .Append('"').Append(candidates.Replace("\"", "\"\"")).Append('"').AppendLine();
        }

        return JsonSerializer.Serialize(new
        {
            format = "csv",
            evidenceDisclaimer = "导出为候选材料规划清单，非确定性原始方块事实。",
            csv = sb.ToString(),
        }, EclJson.Default);
    }

    private string ExportSchematicCompositionDraft()
    {
        if (_activeCanvas is null)
        {
            throw new InvalidOperationException("map_art.no_canvas: 请先创建或导入地图画布。");
        }

        var canvas = _activeCanvas;
        var scaleFactor = 1 << canvas.ZoomLevel;
        return JsonSerializer.Serialize(new
        {
            compositionMode = "A+D",
            targetAddition = "ecl.schematic-preview",
            optionalDependencyNotice = "三维结构预览属于 ADR 0060 可选组合（A+D），未安装 Schematic Preview 不影响本扩展独立使用。",
            canvasName = canvas.Name,
            mapGrid = $"{canvas.MapColumns}x{canvas.MapRows}",
            zoomLevel = canvas.ZoomLevel,
            staircased3D = canvas.Staircased3D,
            buildDimensions = new
            {
                x = canvas.MapColumns * MapTilePixels * scaleFactor,
                y = canvas.Staircased3D ? 128 : 1,
                z = canvas.MapRows * MapTilePixels * scaleFactor,
            },
            limitations = new[]
            {
                "目标方块选用候选列表首项作为示意，实际环境受生物群系、光照与版本规则影响。",
            },
        }, EclJson.Default);
    }

    private string BuildNativeUiDocument()
    {
        if (_activeCanvas is not null && !string.IsNullOrWhiteSpace(_lastPreviewPngUri))
        {
            using var doc = JsonDocument.Parse(RenderCurrentCanvas(null));
            return doc.RootElement.GetProperty("nativeUiDocument").GetRawText();
        }

        return JsonSerializer.Serialize(new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "地图画工作室（Map Art Studio）",
            children = new object[]
            {
                new
                {
                    type = "text",
                    id = "map-art-intro",
                    text = "支持单张与多地图统一画布、Direct/Dithered/Adaptive 颜色映射、原生 map.dat 像素还原与候选材料规划。",
                },
            },
        }, EclJson.Default);
    }

    private static MapArtCanvasState MapSourcePixelsToCanvas(
        string name,
        int cols,
        int rows,
        int zoom,
        string mode,
        bool staircased,
        string sourceKind,
        string evidenceClass,
        byte[] srcRgb,
        int srcW,
        int srcH,
        Dictionary<string, object?>? metadata)
    {
        var dstW = cols * MapTilePixels;
        var dstH = rows * MapTilePixels;
        var work = new double[dstW * dstH * 3];

        // 双线性/最近邻缩放至目标地图像素网格
        for (var y = 0; y < dstH; y++)
        {
            var sy = Math.Min(srcH - 1, (int)((long)y * srcH / dstH));
            for (var x = 0; x < dstW; x++)
            {
                var sx = Math.Min(srcW - 1, (int)((long)x * srcW / dstW));
                var srcOff = ((sy * srcW) + sx) * 3;
                var dstOff = ((y * dstW) + x) * 3;
                work[dstOff] = srcRgb[srcOff];
                work[dstOff + 1] = srcRgb[srcOff + 1];
                work[dstOff + 2] = srcRgb[srcOff + 2];
            }
        }

        var palette = MinecraftMapPalette.BuildPalette(staircased);
        var colorIds = new byte[dstW * dstH];
        double sumSqErr = 0;

        for (var y = 0; y < dstH; y++)
        {
            for (var x = 0; x < dstW; x++)
            {
                var idx = (y * dstW) + x;
                var off = idx * 3;
                var r = Math.Clamp(work[off], 0, 255);
                var g = Math.Clamp(work[off + 1], 0, 255);
                var b = Math.Clamp(work[off + 2], 0, 255);

                var nearest = MinecraftMapPalette.FindNearest(palette, r, g, b);
                colorIds[idx] = nearest.MapColorId;

                var er = r - nearest.R;
                var eg = g - nearest.G;
                var eb = b - nearest.B;
                sumSqErr += ((er * er) + (eg * eg) + (eb * eb)) / 3.0;

                // Adaptive 策略：高对比边缘区域降低误差扩散权重以保护轮廓/文字，平滑渐变区保留抖动
                var ditherStrength = mode switch
                {
                    "dithered" => 1.0,
                    "adaptive" => ComputeEdgeContrast(work, dstW, dstH, x, y) > 48.0 ? 0.2 : 0.85,
                    _ => 0.0,
                };

                if (ditherStrength > 0.0)
                {
                    DiffuseError(work, dstW, dstH, x + 1, y, er, eg, eb, (7.0 / 16.0) * ditherStrength);
                    DiffuseError(work, dstW, dstH, x - 1, y + 1, er, eg, eb, (3.0 / 16.0) * ditherStrength);
                    DiffuseError(work, dstW, dstH, x, y + 1, er, eg, eb, (5.0 / 16.0) * ditherStrength);
                    DiffuseError(work, dstW, dstH, x + 1, y + 1, er, eg, eb, (1.0 / 16.0) * ditherStrength);
                }
            }
        }

        var rmse = Math.Sqrt(sumSqErr / Math.Max(1, dstW * dstH));
        return new MapArtCanvasState(name, cols, rows, zoom, mode, staircased, sourceKind, evidenceClass, colorIds, rmse, metadata);
    }

    private static double ComputeEdgeContrast(double[] work, int w, int h, int x, int y)
    {
        if (x + 1 >= w || y + 1 >= h)
        {
            return 0;
        }

        var c = ((y * w) + x) * 3;
        var r = ((y * w) + (x + 1)) * 3;
        var d = (((y + 1) * w) + x) * 3;
        var dx = Math.Abs(work[c] - work[r]) + Math.Abs(work[c + 1] - work[r + 1]) + Math.Abs(work[c + 2] - work[r + 2]);
        var dy = Math.Abs(work[c] - work[d]) + Math.Abs(work[c + 1] - work[d + 1]) + Math.Abs(work[c + 2] - work[d + 2]);
        return (dx + dy) / 6.0;
    }

    private static void DiffuseError(double[] work, int w, int h, int x, int y, double er, double eg, double eb, double factor)
    {
        if (x < 0 || x >= w || y < 0 || y >= h)
        {
            return;
        }

        var off = ((y * w) + x) * 3;
        work[off] = Math.Clamp(work[off] + (er * factor), 0, 255);
        work[off + 1] = Math.Clamp(work[off + 1] + (eg * factor), 0, 255);
        work[off + 2] = Math.Clamp(work[off + 2] + (eb * factor), 0, 255);
    }

    private static (byte[] Rgb, int Width, int Height) DecodeSupportedImageToRgb(byte[] bytes)
    {
        // 24/32-bit uncompressed BMP
        if (bytes.Length >= 54 && bytes[0] == 'B' && bytes[1] == 'M')
        {
            var dataOffset = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(10, 4));
            var width = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(18, 4));
            var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22, 4));
            var bpp = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(28, 2));
            var height = Math.Abs(rawHeight);
            if (width <= 0 || height <= 0 || width > 4096 || height > 4096 || (bpp != 24 && bpp != 32))
            {
                throw new InvalidOperationException("map_art.bmp_unsupported: 仅支持 24/32 位未压缩 BMP（≤4096×4096）。");
            }

            var topDown = rawHeight < 0;
            var stride = ((width * (bpp / 8)) + 3) & ~3;
            var rgb = new byte[width * height * 3];
            for (var y = 0; y < height; y++)
            {
                var srcRow = topDown ? y : height - 1 - y;
                var rowStart = dataOffset + (srcRow * stride);
                if (rowStart + (width * (bpp / 8)) > bytes.Length)
                {
                    break;
                }

                for (var x = 0; x < width; x++)
                {
                    var p = rowStart + (x * (bpp / 8));
                    var d = ((y * width) + x) * 3;
                    rgb[d] = bytes[p + 2];
                    rgb[d + 1] = bytes[p + 1];
                    rgb[d + 2] = bytes[p];
                }
            }

            return (rgb, width, height);
        }

        // Binary P6 PPM
        if (bytes.Length > 10 && bytes[0] == 'P' && bytes[1] == '6')
        {
            var idx = 2;
            var width = ReadAsciiInt(bytes, ref idx);
            var height = ReadAsciiInt(bytes, ref idx);
            var maxVal = ReadAsciiInt(bytes, ref idx);
            if (width <= 0 || height <= 0 || maxVal != 255 || idx + (width * height * 3) > bytes.Length)
            {
                throw new InvalidOperationException("map_art.ppm_invalid: PPM 图像头或像素数据无效。");
            }

            var rgb = new byte[width * height * 3];
            Buffer.BlockCopy(bytes, idx, rgb, 0, rgb.Length);
            return (rgb, width, height);
        }

        throw new InvalidOperationException("map_art.image_format_unsupported: 当前纯托管解码器支持 24/32 位 BMP、P6 PPM 与直接 RGB 载荷。");
    }

    private static int ReadAsciiInt(byte[] bytes, ref int index)
    {
        while (index < bytes.Length && char.IsWhiteSpace((char)bytes[index]))
        {
            index++;
        }

        var value = 0;
        while (index < bytes.Length && bytes[index] is >= (byte)'0' and <= (byte)'9')
        {
            value = (value * 10) + (bytes[index++] - '0');
        }

        if (index < bytes.Length && char.IsWhiteSpace((char)bytes[index]))
        {
            index++;
        }

        return value;
    }

    private static byte[] DecompressIfGzipped(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            return output.ToArray();
        }

        return bytes;
    }

    private static string BuildCanvasSummaryJson(MapArtCanvasState canvas, int buildW, int buildH) =>
        JsonSerializer.Serialize(new
        {
            canvasName = canvas.Name,
            mapGrid = new { columns = canvas.MapColumns, rows = canvas.MapRows, totalMaps = canvas.MapColumns * canvas.MapRows },
            zoomLevel = canvas.ZoomLevel,
            pixelResolution = new { width = canvas.MapColumns * MapTilePixels, height = canvas.MapRows * MapTilePixels },
            buildDimensionsBlocks = new { width = buildW, height = buildH },
            mappingMode = canvas.MappingMode,
            staircased3D = canvas.Staircased3D,
            sourceKind = canvas.SourceKind,
            evidenceClass = canvas.EvidenceClass,
            rmse = Math.Round(canvas.Rmse, 2),
            metadata = canvas.Metadata,
        }, EclJson.Default);

    private static string NormalizeMappingMode(string? mode) =>
        (mode?.Trim().ToLowerInvariant()) switch
        {
            "direct" => "direct",
            "dithered" => "dithered",
            "adaptive" => "adaptive",
            _ => "adaptive",
        };

    private static T ParsePayload<T>(string? payload)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("map_art.payload_missing: 命令缺少 JSON 参数。");
        }

        return JsonSerializer.Deserialize<T>(payload, EclJson.Default)
               ?? throw new InvalidOperationException("map_art.payload_invalid: 命令参数无效。");
    }

    private sealed record CreateCanvasRequest(
        string? Name = null,
        int MapColumns = 1,
        int MapRows = 1,
        int ZoomLevel = 0,
        string? MappingMode = "adaptive",
        bool Staircased3D = false);

    private sealed record ImportImageRequest(
        string? Name = null,
        string? WorkspaceRelativePath = null,
        string? RgbBase64 = null,
        int SourceWidth = 0,
        int SourceHeight = 0,
        int? MapColumns = 1,
        int? MapRows = 1,
        int? ZoomLevel = 0,
        string? MappingMode = "adaptive",
        bool Staircased3D = false,
        bool IsScreenshot = false);

    private sealed record ImportMapDatRequest(
        string? Name = null,
        string? InstanceId = null,
        string? RelativePath = null,
        string? MapDatBase64 = null);

    private sealed record AnalyzeSizesRequest(string? MappingMode = "adaptive", int ZoomLevel = 0);

    private sealed record MapArtCanvasState(
        string Name,
        int MapColumns,
        int MapRows,
        int ZoomLevel,
        string MappingMode,
        bool Staircased3D,
        string SourceKind,
        string EvidenceClass,
        byte[] ColorIds,
        double Rmse,
        Dictionary<string, object?>? Metadata);
}
