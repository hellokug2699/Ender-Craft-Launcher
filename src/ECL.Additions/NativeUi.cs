// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Core;

namespace Ecl.Additions;

/// <summary>Native UI v1.1 富媒体画布图元（只描述矢量与文字，不接受任意脚本、像素缓冲或宿主对象）。</summary>
public sealed record NativeUiCanvasPrimitive(
    string Type,
    double X,
    double Y,
    double? Width = null,
    double? Height = null,
    double? X1 = null,
    double? Y1 = null,
    double? X2 = null,
    double? Y2 = null,
    string? Stroke = null,
    double? StrokeWidth = null,
    string? Fill = null,
    string? Text = null,
    double? Size = null);

/// <summary>Native UI v1.2 只读体素预览单个体素坐标与调色板索引。</summary>
public sealed record NativeUiVoxel(int X, int Y, int Z, int ColorIndex);

/// <summary>Native UI v1.2 只读地图瓦片描述符（世界/Region 坐标、颜色或内联 PNG 与选中态）。</summary>
public sealed record NativeUiMapTile(
    int X,
    int Z,
    string? Label = null,
    string? Color = null,
    string? Image = null,
    bool Selected = false);

/// <summary>Native UI SDK 节点：由宿主校验并映射为原生控件，Addition 不能注入任意 XAML/WebView/脚本。</summary>
public sealed record NativeUiNode(
    string Type,
    string? Id = null,
    string? Title = null,
    string? Text = null,
    string? Label = null,
    string? Placeholder = null,
    string? Command = null,
    string? Value = null,
    IReadOnlyList<string>? Items = null,
    IReadOnlyList<NativeUiNode>? Children = null,
    string? Source = null,
    string? Alt = null,
    string? Fit = null,
    int? Width = null,
    int? Height = null,
    string? Background = null,
    IReadOnlyList<NativeUiCanvasPrimitive>? Primitives = null,
    string? Variant = null,
    double? Yaw = null,
    double? Pitch = null,
    double? Zoom = null,
    IReadOnlyList<double>? Peaks = null,
    int? DurationMs = null,
    int? PositionMs = null,
    int? SizeX = null,
    int? SizeY = null,
    int? SizeZ = null,
    IReadOnlyList<string>? Palette = null,
    IReadOnlyList<NativeUiVoxel>? Voxels = null,
    IReadOnlyList<NativeUiMapTile>? Tiles = null,
    double? CenterX = null,
    double? CenterZ = null);

/// <summary>Native UI SDK 文档：单个 page 根、协商后的 API 版本与有界原生组件树。</summary>
public sealed record NativeUiDocument(
    string Title,
    IReadOnlyList<NativeUiNode> Children,
    string ApiVersion = NativeUiSdk.BaseApiVersion);

/// <summary>主机协商后向调用方返回的 Native UI 能力：API 版本、可用节点类型与硬上限。</summary>
public sealed record NativeUiCapabilities(
    string ApiVersion,
    IReadOnlyList<string> NodeTypes,
    IReadOnlyList<string> RichMediaViews,
    int MaxDocumentBytes,
    int MaxNodes,
    int MaxDepth,
    int MaxImageBytes);

/// <summary>Native UI SDK 版本与宿主能力协商基线（ADR 0055 §6）。</summary>
public static class NativeUiSdk
{
    /// <summary>基础组件协议版本：仅 page/section/text/list/input/button。</summary>
    public const string BaseApiVersion = "1.0.0";

    /// <summary>富媒体协议版本：在基础组件上增加 image/canvas/model3d/waveform 只读视图描述符。</summary>
    public const string RichMediaApiVersion = "1.1.0";

    /// <summary>空间与地图视图协议版本：在 1.1.0 上增加 voxel3d 与 mapview 只读视图描述符。</summary>
    public const string SpatialApiVersion = "1.2.0";

    public const string ApiVersion = SpatialApiVersion;
    public const int MaxDocumentBytes = 512 * 1024;
    public const int MaxNodes = 300;
    public const int MaxDepth = 10;
    public const int MaxTitleLength = 120;
    public const int MaxTextLength = 2000;
    public const int MaxLabelLength = 200;
    public const int MaxInputValueLength = 2000;
    public const int MaxListItems = 200;
    public const int MaxListItemLength = 500;
    public const int MaxCommandLength = 48;
    public const int MaxImageBytes = 128 * 1024;
    public const int MaxImagesPerDocument = 8;
    public const int MaxCanvasPrimitives = 1000;
    public const int MaxCanvasDimension = 4096;
    public const int MaxCanvasTextLength = 200;
    public const int MaxWaveformPeaks = 2048;
    public const int MaxVoxelDimension = 64;
    public const int MaxVoxelPalette = 256;
    public const int MaxVoxelsPerNode = 16_384;
    public const int MaxMapTiles = 64;

    public static IReadOnlyList<string> SupportedApiVersions { get; } = [BaseApiVersion, RichMediaApiVersion, SpatialApiVersion];

    public static IReadOnlyList<string> BaseNodeTypes { get; } =
        ["page", "section", "text", "list", "input", "button"];

    public static IReadOnlyList<string> RichMediaNodeTypes { get; } =
        ["image", "canvas", "model3d", "waveform"];

    public static IReadOnlyList<string> SpatialNodeTypes { get; } =
        ["voxel3d", "mapview"];

    public static IReadOnlyList<string> SupportedNodeTypes { get; } =
        [.. BaseNodeTypes, .. RichMediaNodeTypes, .. SpatialNodeTypes];

    public static bool IsSupportedApiVersion(string? apiVersion) =>
        !string.IsNullOrWhiteSpace(apiVersion) &&
        SupportedApiVersions.Contains(apiVersion.Trim(), StringComparer.Ordinal);

    /// <summary>
    /// API 版本协商：显式请求必须属于受支持版本；未请求时按当前最新版本协商。
    /// 组件能力随版本变化，调用方不能只比较版本字符串而忽略节点类型集合（ADR 0055 §6）。
    /// </summary>
    public static Result<NativeUiCapabilities> Negotiate(string? requestedApiVersion = null)
    {
        var version = string.IsNullOrWhiteSpace(requestedApiVersion)
            ? ApiVersion
            : requestedApiVersion.Trim();
        if (!IsSupportedApiVersion(version))
        {
            return Result<NativeUiCapabilities>.Fail(
                "additions.native_ui_api_unsupported",
                $"不支持的 Native UI API 版本：{requestedApiVersion}");
        }

        IReadOnlyList<string> nodeTypes;
        IReadOnlyList<string> richViews;
        if (string.Equals(version, BaseApiVersion, StringComparison.Ordinal))
        {
            nodeTypes = BaseNodeTypes;
            richViews = [];
        }
        else if (string.Equals(version, RichMediaApiVersion, StringComparison.Ordinal))
        {
            nodeTypes = [.. BaseNodeTypes, .. RichMediaNodeTypes];
            richViews = RichMediaNodeTypes;
        }
        else
        {
            nodeTypes = SupportedNodeTypes;
            richViews = [.. RichMediaNodeTypes, .. SpatialNodeTypes];
        }

        return Result<NativeUiCapabilities>.Ok(new NativeUiCapabilities(
            version,
            nodeTypes,
            richViews,
            MaxDocumentBytes,
            MaxNodes,
            MaxDepth,
            MaxImageBytes));
    }
}

/// <summary>
/// Native UI Host 的声明式文档校验器：只接受支持的原生组件类型与属性，强制深度/节点/文本/列表/富媒体上限，
/// 拒绝重复 input ID、未知字段、任意源地址与任意命令名；输出结构化文档供宿主渲染与动作路由。
/// v1.1.0 富媒体节点只能描述只读媒体视图（内联图像、矢量画布、玩家模型、波形），不接受脚本、像素缓冲或宿主对象。
/// </summary>
public static class NativeUiValidator
{
    private static readonly string[] ImageMediaTypes = ["data:image/png;base64", "data:image/jpeg;base64", "data:image/webp;base64"];
    private static readonly string[] PngMediaTypes = ["data:image/png;base64"];

    public static Result<NativeUiDocument> Validate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Result<NativeUiDocument>.Fail("additions.native_ui_empty", "原生界面文档为空。");
        }

        if (Encoding.UTF8.GetByteCount(json) > NativeUiSdk.MaxDocumentBytes)
        {
            return Result<NativeUiDocument>.Fail(
                "additions.native_ui_too_large",
                $"原生界面文档超过 {NativeUiSdk.MaxDocumentBytes} 字节上限。");
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String ||
                !string.Equals(typeElement.GetString(), "page", StringComparison.Ordinal))
            {
                return Result<NativeUiDocument>.Fail("additions.native_ui_root_invalid", "原生界面根节点必须是 page。");
            }

            var apiVersion = NativeUiSdk.BaseApiVersion;
            if (root.TryGetProperty("apiVersion", out var versionElement))
            {
                if (versionElement.ValueKind != JsonValueKind.String ||
                    !NativeUiSdk.IsSupportedApiVersion(versionElement.GetString()))
                {
                    return Result<NativeUiDocument>.Fail(
                        "additions.native_ui_api_unsupported",
                        $"不支持的 Native UI API 版本：{versionElement}");
                }

                apiVersion = versionElement.GetString()!.Trim();
            }

            if (!TryValidateProperties(root, "page", out var error) ||
                !TryReadString(root, "title", NativeUiSdk.MaxTitleLength, required: true, out var title, out error))
            {
                return Result<NativeUiDocument>.Fail("additions.native_ui_invalid", error ?? "page 属性无效。");
            }

            var context = new ValidationContext(apiVersion);
            var children = ParseChildren(root, depth: 1, context, out error);
            if (children is null)
            {
                return Result<NativeUiDocument>.Fail("additions.native_ui_invalid", error ?? "page 子节点无效。");
            }

            if (context.NodeCount > NativeUiSdk.MaxNodes)
            {
                return Result<NativeUiDocument>.Fail("additions.native_ui_too_large", $"原生界面节点超过 {NativeUiSdk.MaxNodes} 个上限。");
            }

            return Result<NativeUiDocument>.Ok(new NativeUiDocument(title!, children, apiVersion));
        }
        catch (JsonException exception)
        {
            return Result<NativeUiDocument>.Fail("additions.native_ui_invalid_json", $"原生界面文档不是有效 JSON：{exception.Message}");
        }
    }

    /// <summary>按文档顺序收集全部 input 的当前默认值，用于宿主向按钮命令提交输入。</summary>
    public static IReadOnlyDictionary<string, string> CollectInputs(NativeUiDocument document)
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        Collect(document.Children, inputs);
        return inputs;

        static void Collect(IEnumerable<NativeUiNode>? nodes, Dictionary<string, string> target)
        {
            if (nodes is null)
            {
                return;
            }

            foreach (var node in nodes)
            {
                if (string.Equals(node.Type, "input", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(node.Id))
                {
                    target[node.Id] = node.Value ?? string.Empty;
                }

                Collect(node.Children, target);
            }
        }
    }

    private static IReadOnlyList<NativeUiNode>? ParseChildren(
        JsonElement parent,
        int depth,
        ValidationContext context,
        out string? error)
    {
        error = null;
        if (depth > NativeUiSdk.MaxDepth)
        {
            error = $"原生界面嵌套超过 {NativeUiSdk.MaxDepth} 层上限。";
            return null;
        }

        if (!parent.TryGetProperty("children", out var childrenElement) || childrenElement.ValueKind != JsonValueKind.Array)
        {
            error = "page/section 节点必须包含 children 数组。";
            return null;
        }

        var children = new List<NativeUiNode>();
        foreach (var child in childrenElement.EnumerateArray())
        {
            if (child.ValueKind != JsonValueKind.Object ||
                !child.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                error = "子节点必须是带 type 的对象。";
                return null;
            }

            var type = typeElement.GetString() ?? string.Empty;
            var baseAllowed = type is "section" or "text" or "list" or "input" or "button";
            var richAllowed = context.AllowsRichMedia && type is "image" or "canvas" or "model3d" or "waveform";
            var spatialAllowed = context.AllowsSpatial && type is "voxel3d" or "mapview";
            if (!baseAllowed && !richAllowed && !spatialAllowed)
            {
                error = $"不支持的原生组件类型（或当前 API 版本 {context.ApiVersion} 不支持）：{type}";
                return null;
            }

            context.NodeCount++;
            if (context.NodeCount > NativeUiSdk.MaxNodes)
            {
                error = $"原生界面节点超过 {NativeUiSdk.MaxNodes} 个上限。";
                return null;
            }

            if (!TryValidateProperties(child, type, out error))
            {
                return null;
            }

            if (!TryReadOptionalString(child, "id", 64, out var id, out error))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(id))
            {
                if (!context.Ids.Add(id!))
                {
                    error = $"原生界面节点 id 重复：{id}";
                    return null;
                }
            }

            switch (type)
            {
                case "section":
                    if (!TryReadOptionalString(child, "title", NativeUiSdk.MaxTitleLength, out var sectionTitle, out error) ||
                        string.IsNullOrWhiteSpace(sectionTitle))
                    {
                        error ??= "section 节点必须提供 title。";
                        return null;
                    }

                    var nested = ParseChildren(child, depth + 1, context, out error);
                    if (nested is null)
                    {
                        return null;
                    }

                    children.Add(new NativeUiNode("section", Id: id, Title: sectionTitle, Children: nested));
                    break;

                case "text":
                    if (!TryReadString(child, "text", NativeUiSdk.MaxTextLength, required: true, out var text, out error))
                    {
                        return null;
                    }

                    children.Add(new NativeUiNode("text", Id: id, Text: text));
                    break;

                case "list":
                    var items = ParseList(child, out error);
                    if (items is null)
                    {
                        return null;
                    }

                    children.Add(new NativeUiNode("list", Id: id, Items: items));
                    break;

                case "input":
                    if (string.IsNullOrWhiteSpace(id) ||
                        !TryReadString(child, "label", NativeUiSdk.MaxLabelLength, required: true, out var label, out error) ||
                        !TryReadOptionalString(child, "placeholder", NativeUiSdk.MaxLabelLength, out var placeholder, out error) ||
                        !TryReadOptionalString(child, "value", NativeUiSdk.MaxInputValueLength, out var value, out error))
                    {
                        error ??= "input 节点必须提供 id 与 label。";
                        return null;
                    }

                    children.Add(new NativeUiNode("input", Id: id, Label: label, Placeholder: placeholder, Value: value ?? string.Empty));
                    break;

                case "button":
                    if (!TryReadString(child, "label", NativeUiSdk.MaxLabelLength, required: true, out var buttonLabel, out error) ||
                        !TryReadString(child, "command", NativeUiSdk.MaxCommandLength, required: true, out var command, out error) ||
                        !IsValidCommand(command!))
                    {
                        error ??= $"button 节点必须提供合法 command（[a-z][a-z0-9_-]*，上限 {NativeUiSdk.MaxCommandLength}）。";
                        return null;
                    }

                    children.Add(new NativeUiNode("button", Id: id, Label: buttonLabel, Command: command));
                    break;

                case "image":
                    {
                        if (!TryReadString(child, "source", NativeUiSdk.MaxImageBytes * 2, required: true, out var source, out error) ||
                            !TryReadOptionalString(child, "alt", NativeUiSdk.MaxLabelLength, out var alt, out error) ||
                            !TryReadOptionalString(child, "fit", 16, out var fit, out error) ||
                            !TryDecodeDataImage(source, ImageMediaTypes, context, out error))
                        {
                            return null;
                        }

                        if (fit is not null && fit is not ("contain" or "cover" or "stretch"))
                        {
                            error = "image.fit 只能是 contain、cover 或 stretch。";
                            return null;
                        }

                        children.Add(new NativeUiNode("image", Id: id, Source: source, Alt: alt, Fit: fit ?? "contain"));
                        break;
                    }

                case "canvas":
                    {
                        if (!TryReadInt(child, "width", 1, NativeUiSdk.MaxCanvasDimension, required: true, out var canvasWidth, out error) ||
                            !TryReadInt(child, "height", 1, NativeUiSdk.MaxCanvasDimension, required: true, out var canvasHeight, out error) ||
                            !TryReadOptionalString(child, "background", 9, out var background, out error))
                        {
                            return null;
                        }

                        if (background is not null && !IsValidColor(background))
                        {
                            error = "canvas.background 必须是 #RRGGBB 或 #RRGGBBAA 颜色。";
                            return null;
                        }

                        var primitives = ParsePrimitives(child, out error);
                        if (primitives is null)
                        {
                            return null;
                        }

                        children.Add(new NativeUiNode(
                            "canvas",
                            Id: id,
                            Width: canvasWidth,
                            Height: canvasHeight,
                            Background: background,
                            Primitives: primitives));
                        break;
                    }

                case "model3d":
                    {
                        if (!TryReadString(child, "kind", 24, required: true, out var kind, out error) ||
                            !string.Equals(kind, "player", StringComparison.Ordinal) ||
                            !TryReadString(child, "variant", 16, required: true, out var variant, out error) ||
                            !TryReadOptionalString(child, "texture", NativeUiSdk.MaxImageBytes * 2, out var texture, out error) ||
                            !TryReadOptionalString(child, "caption", NativeUiSdk.MaxLabelLength, out var caption, out error) ||
                            !TryReadOptionalNumber(child, "yaw", -360d, 360d, out var yaw, out error) ||
                            !TryReadOptionalNumber(child, "pitch", -90d, 90d, out var pitch, out error) ||
                            !TryReadOptionalNumber(child, "zoom", 0.25d, 4d, out var zoom, out error))
                        {
                            error ??= "model3d 节点必须提供 kind=player 与 variant=classic|slim。";
                            return null;
                        }

                        if (variant is not ("classic" or "slim"))
                        {
                            error = "model3d.variant 只能是 classic 或 slim。";
                            return null;
                        }

                        if (texture is not null && !TryDecodeDataImage(texture, PngMediaTypes, context, out error))
                        {
                            return null;
                        }

                        children.Add(new NativeUiNode(
                            "model3d",
                            Id: id,
                            Source: texture,
                            Alt: caption,
                            Variant: variant,
                            Yaw: yaw ?? 0d,
                            Pitch: pitch ?? 0d,
                            Zoom: zoom ?? 1d));
                        break;
                    }

                case "waveform":
                    {
                        var peaks = ParsePeaks(child, context, out error);
                        if (peaks is null ||
                            !TryReadInt(child, "durationMs", 1, 86_400_000, required: true, out var durationMs, out error) ||
                            !TryReadOptionalInt(child, "positionMs", 0, durationMs!.Value, out var positionMs, out error) ||
                            !TryReadOptionalString(child, "label", NativeUiSdk.MaxLabelLength, out var waveformLabel, out error))
                        {
                            return null;
                        }

                        children.Add(new NativeUiNode(
                            "waveform",
                            Id: id,
                            Label: waveformLabel,
                            Peaks: peaks,
                            DurationMs: durationMs,
                            PositionMs: positionMs ?? 0));
                        break;
                    }

                case "voxel3d":
                    {
                        if (!TryReadInt(child, "sizeX", 1, NativeUiSdk.MaxVoxelDimension, required: true, out var sizeX, out error) ||
                            !TryReadInt(child, "sizeY", 1, NativeUiSdk.MaxVoxelDimension, required: true, out var sizeY, out error) ||
                            !TryReadInt(child, "sizeZ", 1, NativeUiSdk.MaxVoxelDimension, required: true, out var sizeZ, out error) ||
                            !TryReadOptionalString(child, "caption", NativeUiSdk.MaxLabelLength, out var caption, out error) ||
                            !TryReadOptionalNumber(child, "yaw", -360d, 360d, out var yaw, out error) ||
                            !TryReadOptionalNumber(child, "pitch", -90d, 90d, out var pitch, out error) ||
                            !TryReadOptionalNumber(child, "zoom", 0.25d, 4d, out var zoom, out error))
                        {
                            return null;
                        }

                        var palette = ParsePalette(child, out error);
                        if (palette is null)
                        {
                            return null;
                        }

                        var voxels = ParseVoxels(child, sizeX!.Value, sizeY!.Value, sizeZ!.Value, palette.Count, out error);
                        if (voxels is null)
                        {
                            return null;
                        }

                        children.Add(new NativeUiNode(
                            "voxel3d",
                            Id: id,
                            Alt: caption,
                            SizeX: sizeX,
                            SizeY: sizeY,
                            SizeZ: sizeZ,
                            Palette: palette,
                            Voxels: voxels,
                            Yaw: yaw ?? 35d,
                            Pitch: pitch ?? 25d,
                            Zoom: zoom ?? 1d));
                        break;
                    }

                case "mapview":
                    {
                        if (!TryReadInt(child, "width", 1, NativeUiSdk.MaxCanvasDimension, required: true, out var mapWidth, out error) ||
                            !TryReadInt(child, "height", 1, NativeUiSdk.MaxCanvasDimension, required: true, out var mapHeight, out error) ||
                            !TryReadOptionalColor(child, "background", out var mapBackground, out error) ||
                            !TryReadOptionalString(child, "caption", NativeUiSdk.MaxLabelLength, out var mapCaption, out error) ||
                            !TryReadOptionalNumber(child, "zoom", 0.25d, 8d, out var mapZoom, out error) ||
                            !TryReadOptionalNumber(child, "centerX", -1_000_000d, 1_000_000d, out var centerX, out error) ||
                            !TryReadOptionalNumber(child, "centerZ", -1_000_000d, 1_000_000d, out var centerZ, out error))
                        {
                            return null;
                        }

                        var tiles = ParseMapTiles(child, context, out error);
                        if (tiles is null)
                        {
                            return null;
                        }

                        children.Add(new NativeUiNode(
                            "mapview",
                            Id: id,
                            Width: mapWidth,
                            Height: mapHeight,
                            Background: mapBackground,
                            Alt: mapCaption,
                            Zoom: mapZoom ?? 1d,
                            CenterX: centerX ?? 0d,
                            CenterZ: centerZ ?? 0d,
                            Tiles: tiles));
                        break;
                    }
            }
        }

        return children;
    }

    private static IReadOnlyList<string>? ParseList(JsonElement node, out string? error)
    {
        error = null;
        if (!node.TryGetProperty("items", out var itemsElement) || itemsElement.ValueKind != JsonValueKind.Array)
        {
            error = "list 节点必须包含 items 字符串数组。";
            return null;
        }

        var items = new List<string>();
        foreach (var item in itemsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = "list items 只能包含字符串。";
                return null;
            }

            var value = item.GetString() ?? string.Empty;
            if (value.Length > NativeUiSdk.MaxListItemLength)
            {
                error = $"list 单项超过 {NativeUiSdk.MaxListItemLength} 字符上限。";
                return null;
            }

            if (items.Count >= NativeUiSdk.MaxListItems)
            {
                error = $"list 项数超过 {NativeUiSdk.MaxListItems} 上限。";
                return null;
            }

            items.Add(value);
        }

        return items;
    }

    private static IReadOnlyList<NativeUiCanvasPrimitive>? ParsePrimitives(JsonElement node, out string? error)
    {
        error = null;
        if (!node.TryGetProperty("primitives", out var primitivesElement) || primitivesElement.ValueKind != JsonValueKind.Array)
        {
            error = "canvas 节点必须包含 primitives 数组。";
            return null;
        }

        var primitives = new List<NativeUiCanvasPrimitive>();
        foreach (var item in primitivesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                error = "canvas 图元必须是带 type 的对象。";
                return null;
            }

            if (primitives.Count >= NativeUiSdk.MaxCanvasPrimitives)
            {
                error = $"canvas 图元超过 {NativeUiSdk.MaxCanvasPrimitives} 个上限。";
                return null;
            }

            var type = typeElement.GetString();
            double x;
            double y;
            switch (type)
            {
                case "rect":
                    {
                        if (!TryValidatePrimitiveProperties(item, "rect", out error) ||
                            !RequireNumber(item, "x", 0d, 8192d, out x, out error) ||
                            !RequireNumber(item, "y", 0d, 8192d, out y, out error) ||
                            !RequireNumber(item, "width", 0d, NativeUiSdk.MaxCanvasDimension, out var width, out error) ||
                            !RequireNumber(item, "height", 0d, NativeUiSdk.MaxCanvasDimension, out var height, out error) ||
                            !TryReadOptionalColor(item, "fill", out var fill, out error) ||
                            !TryReadOptionalColor(item, "stroke", out var stroke, out error) ||
                            !TryReadOptionalNumber(item, "strokeWidth", 0d, 64d, out var strokeWidth, out error))
                        {
                            return null;
                        }

                        primitives.Add(new NativeUiCanvasPrimitive(
                            "rect",
                            x,
                            y,
                            Width: width,
                            Height: height,
                            Fill: fill,
                            Stroke: stroke,
                            StrokeWidth: strokeWidth));
                        break;
                    }

                case "line":
                    {
                        if (!TryValidatePrimitiveProperties(item, "line", out error) ||
                            !RequireNumber(item, "x1", 0d, 8192d, out var x1, out error) ||
                            !RequireNumber(item, "y1", 0d, 8192d, out var y1, out error) ||
                            !RequireNumber(item, "x2", 0d, 8192d, out var x2, out error) ||
                            !RequireNumber(item, "y2", 0d, 8192d, out var y2, out error) ||
                            !TryReadRequiredColor(item, "stroke", out var lineStroke, out error) ||
                            !TryReadOptionalNumber(item, "strokeWidth", 0d, 64d, out var lineWidth, out error))
                        {
                            return null;
                        }

                        primitives.Add(new NativeUiCanvasPrimitive(
                            "line",
                            0d,
                            0d,
                            X1: x1,
                            Y1: y1,
                            X2: x2,
                            Y2: y2,
                            Stroke: lineStroke,
                            StrokeWidth: lineWidth ?? 1d));
                        break;
                    }

                case "text":
                    {
                        if (!TryValidatePrimitiveProperties(item, "text", out error) ||
                            !RequireNumber(item, "x", 0d, 8192d, out x, out error) ||
                            !RequireNumber(item, "y", 0d, 8192d, out y, out error) ||
                            !TryReadString(item, "text", NativeUiSdk.MaxCanvasTextLength, required: true, out var text, out error) ||
                            !TryReadOptionalColor(item, "fill", out var textFill, out error) ||
                            !TryReadOptionalNumber(item, "size", 6d, 256d, out var size, out error))
                        {
                            return null;
                        }

                        primitives.Add(new NativeUiCanvasPrimitive(
                            "text",
                            x,
                            y,
                            Fill: textFill,
                            Text: text,
                            Size: size ?? 12d));
                        break;
                    }

                default:
                    error = $"不支持的 canvas 图元类型：{type}";
                    return null;
            }
        }

        return primitives;
    }

    private static IReadOnlyList<double>? ParsePeaks(JsonElement node, ValidationContext context, out string? error)
    {
        error = null;
        if (!node.TryGetProperty("peaks", out var peaksElement) || peaksElement.ValueKind != JsonValueKind.Array)
        {
            error = "waveform 节点必须包含 peaks 数值数组。";
            return null;
        }

        var peaks = new List<double>();
        foreach (var item in peaksElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number ||
                !item.TryGetDouble(out var peak) ||
                !double.IsFinite(peak) ||
                peak is < 0d or > 1d)
            {
                error = "waveform.peaks 只能是 0–1 之间的有限数值。";
                return null;
            }

            if (peaks.Count >= NativeUiSdk.MaxWaveformPeaks)
            {
                error = $"waveform.peaks 超过 {NativeUiSdk.MaxWaveformPeaks} 个上限。";
                return null;
            }

            peaks.Add(peak);
        }

        if (peaks.Count < 2)
        {
            error = "waveform.peaks 至少需要 2 个采样值。";
            return null;
        }

        context.PeakCount += peaks.Count;
        if (context.PeakCount > NativeUiSdk.MaxWaveformPeaks * 4)
        {
            error = "原生界面文档中的 waveform 采样总数超出上限。";
            return null;
        }

        return peaks;
    }

    private static IReadOnlyList<string>? ParsePalette(JsonElement node, out string? error)
    {
        error = null;
        if (!node.TryGetProperty("palette", out var element) || element.ValueKind != JsonValueKind.Array)
        {
            error = "voxel3d 节点必须包含 palette 颜色数组。";
            return null;
        }

        var colors = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } color || !IsValidColor(color))
            {
                error = "voxel3d.palette 只能包含 #RRGGBB 或 #RRGGBBAA 颜色字符串。";
                return null;
            }

            if (colors.Count >= NativeUiSdk.MaxVoxelPalette)
            {
                error = $"voxel3d.palette 超过 {NativeUiSdk.MaxVoxelPalette} 项上限。";
                return null;
            }

            colors.Add(color);
        }

        if (colors.Count == 0)
        {
            error = "voxel3d.palette 至少需要 1 个颜色。";
            return null;
        }

        return colors;
    }

    private static IReadOnlyList<NativeUiVoxel>? ParseVoxels(
        JsonElement node,
        int sizeX,
        int sizeY,
        int sizeZ,
        int paletteCount,
        out string? error)
    {
        error = null;
        if (!node.TryGetProperty("voxels", out var element) || element.ValueKind != JsonValueKind.Array)
        {
            error = "voxel3d 节点必须包含 voxels 数组。";
            return null;
        }

        var voxels = new List<NativeUiVoxel>();
        foreach (var item in element.EnumerateArray())
        {
            if (voxels.Count >= NativeUiSdk.MaxVoxelsPerNode)
            {
                error = $"voxel3d.voxels 超过 {NativeUiSdk.MaxVoxelsPerNode} 个体素上限。";
                return null;
            }

            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 4)
            {
                error = "voxel3d.voxels 每项必须是 [x, y, z, colorIndex] 四元组。";
                return null;
            }

            if (!item[0].TryGetInt32(out var x) || x < 0 || x >= sizeX ||
                !item[1].TryGetInt32(out var y) || y < 0 || y >= sizeY ||
                !item[2].TryGetInt32(out var z) || z < 0 || z >= sizeZ ||
                !item[3].TryGetInt32(out var colorIndex) || colorIndex < 0 || colorIndex >= paletteCount)
            {
                error = "voxel3d.voxels 坐标或调色板索引越界。";
                return null;
            }

            voxels.Add(new NativeUiVoxel(x, y, z, colorIndex));
        }

        return voxels;
    }

    private static IReadOnlyList<NativeUiMapTile>? ParseMapTiles(
        JsonElement node,
        ValidationContext context,
        out string? error)
    {
        error = null;
        if (!node.TryGetProperty("tiles", out var element) || element.ValueKind != JsonValueKind.Array)
        {
            error = "mapview 节点必须包含 tiles 数组。";
            return null;
        }

        var tiles = new List<NativeUiMapTile>();
        foreach (var item in element.EnumerateArray())
        {
            if (tiles.Count >= NativeUiSdk.MaxMapTiles)
            {
                error = $"mapview.tiles 超过 {NativeUiSdk.MaxMapTiles} 块瓦片上限。";
                return null;
            }

            if (item.ValueKind != JsonValueKind.Object)
            {
                error = "mapview.tiles 每项必须是对象。";
                return null;
            }

            foreach (var property in item.EnumerateObject())
            {
                if (property.Name is not ("x" or "z" or "label" or "color" or "image" or "selected"))
                {
                    error = $"mapview.tile 包含不支持的属性：{property.Name}";
                    return null;
                }
            }

            if (!TryReadInt(item, "x", -1_000_000, 1_000_000, required: true, out var x, out error) ||
                !TryReadInt(item, "z", -1_000_000, 1_000_000, required: true, out var z, out error) ||
                !TryReadOptionalString(item, "label", 64, out var label, out error) ||
                !TryReadOptionalColor(item, "color", out var color, out error) ||
                !TryReadOptionalString(item, "image", NativeUiSdk.MaxImageBytes * 2, out var image, out error))
            {
                return null;
            }

            if (image is not null && !TryDecodeDataImage(image, PngMediaTypes, context, out error))
            {
                return null;
            }

            var selected = false;
            if (item.TryGetProperty("selected", out var selectedElement))
            {
                if (selectedElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "mapview.tile.selected 必须是布尔值。";
                    return null;
                }

                selected = selectedElement.GetBoolean();
            }

            tiles.Add(new NativeUiMapTile(x!.Value, z!.Value, label, color, image, selected));
        }

        return tiles;
    }

    private static bool TryValidateProperties(JsonElement node, string type, out string? error)
    {
        error = null;
        foreach (var property in node.EnumerateObject())
        {
            var allowed = type switch
            {
                "page" => property.Name is "type" or "title" or "children" or "apiVersion",
                "section" => property.Name is "type" or "id" or "title" or "children",
                "text" => property.Name is "type" or "id" or "text",
                "list" => property.Name is "type" or "id" or "items",
                "input" => property.Name is "type" or "id" or "label" or "placeholder" or "value",
                "button" => property.Name is "type" or "id" or "label" or "command",
                "image" => property.Name is "type" or "id" or "source" or "alt" or "fit",
                "canvas" => property.Name is "type" or "id" or "width" or "height" or "background" or "primitives",
                "model3d" => property.Name is "type" or "id" or "kind" or "variant" or "texture" or "caption" or "yaw" or "pitch" or "zoom",
                "waveform" => property.Name is "type" or "id" or "peaks" or "durationMs" or "positionMs" or "label",
                "voxel3d" => property.Name is "type" or "id" or "sizeX" or "sizeY" or "sizeZ" or "palette" or "voxels" or "caption" or "yaw" or "pitch" or "zoom",
                "mapview" => property.Name is "type" or "id" or "width" or "height" or "background" or "caption" or "zoom" or "centerX" or "centerZ" or "tiles",
                _ => false,
            };
            if (!allowed)
            {
                error = $"{type} 节点包含不支持的属性：{property.Name}";
                return false;
            }
        }

        return true;
    }

    private static bool TryValidatePrimitiveProperties(JsonElement node, string type, out string? error)
    {
        error = null;
        foreach (var property in node.EnumerateObject())
        {
            var allowed = type switch
            {
                "rect" => property.Name is "type" or "x" or "y" or "width" or "height" or "fill" or "stroke" or "strokeWidth",
                "line" => property.Name is "type" or "x1" or "y1" or "x2" or "y2" or "stroke" or "strokeWidth",
                "text" => property.Name is "type" or "x" or "y" or "text" or "fill" or "size",
                _ => false,
            };
            if (!allowed)
            {
                error = $"{type} 图元包含不支持的属性：{property.Name}";
                return false;
            }
        }

        return true;
    }

    private static bool TryDecodeDataImage(
        string? source,
        IReadOnlyList<string> allowedHeaders,
        ValidationContext context,
        out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(source))
        {
            error = "image source 不能为空。";
            return false;
        }

        var comma = source.IndexOf(',');
        if (!source.StartsWith("data:", StringComparison.Ordinal) || comma < 0)
        {
            // 只允许内联 data 图像；拒绝任意 URL / 文件路径 / 宿主资源地址。
            error = "image source 只允许 data:image/(png|jpeg|webp);base64 内联图像。";
            return false;
        }

        var header = source[..comma];
        if (!allowedHeaders.Contains(header, StringComparer.Ordinal))
        {
            error = $"image source 媒体类型不受支持：{header}";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(source[(comma + 1)..]);
        }
        catch (FormatException)
        {
            error = "image source 不是有效的 Base64。";
            return false;
        }

        if (bytes.Length == 0 || bytes.Length > NativeUiSdk.MaxImageBytes)
        {
            error = $"image 大小必须在 1–{NativeUiSdk.MaxImageBytes} 字节之间。";
            return false;
        }

        context.ImageCount++;
        if (context.ImageCount > NativeUiSdk.MaxImagesPerDocument)
        {
            error = $"原生界面文档内联图像数量超过 {NativeUiSdk.MaxImagesPerDocument} 个上限。";
            return false;
        }

        return true;
    }

    private static bool TryReadString(
        JsonElement node,
        string name,
        int maxLength,
        bool required,
        out string? value,
        out string? error)
    {
        error = null;
        value = null;
        if (!node.TryGetProperty(name, out var element))
        {
            if (required)
            {
                error = $"缺少必填属性：{name}";
                return false;
            }

            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            error = $"属性 {name} 必须是字符串。";
            return false;
        }

        value = element.GetString();
        if (value is null || (required && string.IsNullOrWhiteSpace(value)) || value.Length > maxLength)
        {
            error = $"属性 {name} 为空或超过 {maxLength} 字符上限。";
            return false;
        }

        return true;
    }

    private static bool TryReadOptionalString(
        JsonElement node,
        string name,
        int maxLength,
        out string? value,
        out string? error)
    {
        value = null;
        if (!node.TryGetProperty(name, out var element))
        {
            error = null;
            return true;
        }

        return TryReadString(node, name, maxLength, required: false, out value, out error);
    }

    private static bool TryReadOptionalColor(JsonElement node, string name, out string? value, out string? error)
    {
        if (!TryReadOptionalString(node, name, 9, out value, out error))
        {
            return false;
        }

        if (value is not null && !IsValidColor(value))
        {
            error = $"属性 {name} 必须是 #RRGGBB 或 #RRGGBBAA 颜色。";
            return false;
        }

        return true;
    }

    private static bool TryReadRequiredColor(JsonElement node, string name, out string? value, out string? error)
    {
        if (!TryReadString(node, name, 9, required: true, out value, out error))
        {
            return false;
        }

        if (!IsValidColor(value!))
        {
            error = $"属性 {name} 必须是 #RRGGBB 或 #RRGGBBAA 颜色。";
            return false;
        }

        return true;
    }

    private static bool IsValidColor(string value)
    {
        if (value.Length is not (7 or 9) || value[0] != '#')
        {
            return false;
        }

        for (var index = 1; index < value.Length; index++)
        {
            if (!Uri.IsHexDigit(value[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool RequireNumber(
        JsonElement node,
        string name,
        double min,
        double max,
        out double value,
        out string? error)
    {
        value = 0d;
        if (!TryReadNumber(node, name, min, max, required: true, out var parsed, out error))
        {
            return false;
        }

        value = parsed!.Value;
        return true;
    }

    private static bool TryReadOptionalNumber(
        JsonElement node,
        string name,
        double min,
        double max,
        out double? value,
        out string? error) =>
        TryReadNumber(node, name, min, max, required: false, out value, out error);

    private static bool TryReadNumber(
        JsonElement node,
        string name,
        double min,
        double max,
        bool required,
        out double? value,
        out string? error)
    {
        error = null;
        value = null;
        if (!node.TryGetProperty(name, out var element))
        {
            if (required)
            {
                error = $"缺少必填数值属性：{name}";
                return false;
            }

            return true;
        }

        if (element.ValueKind != JsonValueKind.Number ||
            !element.TryGetDouble(out var parsed) ||
            !double.IsFinite(parsed) ||
            parsed < min ||
            parsed > max)
        {
            error = $"属性 {name} 必须是 {min}–{max} 范围内的有限数值。";
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryReadInt(
        JsonElement node,
        string name,
        int min,
        int max,
        bool required,
        out int? value,
        out string? error)
    {
        error = null;
        value = null;
        if (!TryReadNumber(node, name, min, max, required, out var parsed, out error))
        {
            return false;
        }

        if (parsed is not null)
        {
            if (Math.Abs(parsed.Value - Math.Round(parsed.Value)) > double.Epsilon)
            {
                error = $"属性 {name} 必须是整数。";
                return false;
            }

            value = (int)Math.Round(parsed.Value);
        }

        return true;
    }

    private static bool TryReadOptionalInt(
        JsonElement node,
        string name,
        int min,
        int max,
        out int? value,
        out string? error) =>
        TryReadInt(node, name, min, max, required: false, out value, out error);

    private static bool IsValidCommand(string command)
    {
        if (command.Length is < 1 or > NativeUiSdk.MaxCommandLength || command[0] is < 'a' or > 'z')
        {
            return false;
        }

        return command.All(character => character is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');
    }

    private sealed class ValidationContext(string apiVersion)
    {
        public string ApiVersion { get; } = apiVersion;

        public bool AllowsRichMedia =>
            string.Equals(ApiVersion, NativeUiSdk.RichMediaApiVersion, StringComparison.Ordinal) ||
            string.Equals(ApiVersion, NativeUiSdk.SpatialApiVersion, StringComparison.Ordinal);

        public bool AllowsSpatial =>
            string.Equals(ApiVersion, NativeUiSdk.SpatialApiVersion, StringComparison.Ordinal);

        public int NodeCount { get; set; }

        public int ImageCount { get; set; }

        public int PeakCount { get; set; }

        public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);
    }
}
