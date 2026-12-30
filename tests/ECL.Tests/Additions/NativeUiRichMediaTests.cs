// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Additions;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>
/// Native UI v1.1 富媒体协议：API 版本协商、image/canvas/model3d/waveform 描述符校验与边界。
/// 富媒体节点只能携带受校验的只读描述数据，不能引用任意 URL、脚本或超限载荷。
/// </summary>
public sealed class NativeUiRichMediaTests
{
    private const string OnePixelPng =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

    private static string RichDocument() =>
        $$"""
        {"type":"page","title":"Rich","apiVersion":"1.1.0","children":[
          {"type":"section","title":"Media","children":[
            {"type":"image","id":"map","source":"data:image/png;base64,{{OnePixelPng}}","alt":"map preview","fit":"contain"},
            {"type":"canvas","id":"regions","width":512,"height":256,"background":"#102030","primitives":[
              {"type":"rect","x":4,"y":8,"width":32,"height":16,"fill":"#ff0000","stroke":"#00ff00","strokeWidth":1},
              {"type":"line","x1":0,"y1":0,"x2":100,"y2":100,"stroke":"#ffffff"},
              {"type":"text","x":10,"y":20,"text":"spawn","fill":"#ffffff","size":14}
            ]},
            {"type":"model3d","id":"player","kind":"player","variant":"slim","texture":"data:image/png;base64,{{OnePixelPng}}","caption":"Player","yaw":30,"pitch":-10,"zoom":1.5},
            {"type":"waveform","id":"wave","label":"track","peaks":[0,0.25,0.5,1],"durationMs":2000,"positionMs":500},
            {"type":"button","label":"Reload","command":"reload-preview"}
          ]}
        ]}
        """;

    [Fact]
    public void RichMediaDocumentIsAcceptedWithNegotiatedVersionAndBoundedDescriptors()
    {
        var parsed = NativeUiValidator.Validate(RichDocument());
        Assert.True(parsed.IsSuccess, parsed.Error?.ToString());
        var document = parsed.Value!;
        Assert.Equal("1.1.0", document.ApiVersion);
        var section = Assert.Single(document.Children);
        Assert.Equal(5, section.Children!.Count);

        var image = section.Children[0];
        Assert.Equal("image", image.Type);
        Assert.Equal("map", image.Id);
        Assert.StartsWith("data:image/png;base64,", image.Source, StringComparison.Ordinal);
        Assert.Equal("map preview", image.Alt);
        Assert.Equal("contain", image.Fit);

        var canvas = section.Children[1];
        Assert.Equal("canvas", canvas.Type);
        Assert.Equal(512, canvas.Width);
        Assert.Equal(256, canvas.Height);
        Assert.Equal("#102030", canvas.Background);
        Assert.Equal(3, canvas.Primitives!.Count);
        Assert.Equal("rect", canvas.Primitives[0].Type);
        Assert.Equal(4d, canvas.Primitives[0].X);
        Assert.Equal("#ff0000", canvas.Primitives[0].Fill);
        Assert.Equal("line", canvas.Primitives[1].Type);
        Assert.Equal(100d, canvas.Primitives[1].X2);
        Assert.Equal("text", canvas.Primitives[2].Type);
        Assert.Equal("spawn", canvas.Primitives[2].Text);
        Assert.Equal(14d, canvas.Primitives[2].Size);

        var model = section.Children[2];
        Assert.Equal("model3d", model.Type);
        Assert.Equal("slim", model.Variant);
        Assert.Equal(30d, model.Yaw);
        Assert.Equal(-10d, model.Pitch);
        Assert.Equal(1.5d, model.Zoom);
        Assert.StartsWith("data:image/png;base64,", model.Source, StringComparison.Ordinal);

        var waveform = section.Children[3];
        Assert.Equal("waveform", waveform.Type);
        Assert.Equal([0d, 0.25d, 0.5d, 1d], waveform.Peaks);
        Assert.Equal(2000, waveform.DurationMs);
        Assert.Equal(500, waveform.PositionMs);
        Assert.Equal("track", waveform.Label);
    }

    [Fact]
    public void BaseVersionDocumentsRemainSupportedAndRejectRichMedia()
    {
        var legacy = NativeUiValidator.Validate(
            """
            {"type":"page","title":"Legacy","children":[{"type":"text","text":"hello"}]}
            """);
        Assert.True(legacy.IsSuccess, legacy.Error?.ToString());
        Assert.Equal("1.0.0", legacy.Value!.ApiVersion);

        var explicitBase = NativeUiValidator.Validate(
            """{"type":"page","title":"Legacy","apiVersion":"1.0.0","children":[{"type":"text","text":"hello"}]}""");
        Assert.True(explicitBase.IsSuccess, explicitBase.Error?.ToString());

        // 未声明 apiVersion 的文档按 1.0.0 处理，不能使用 v1.1 富媒体节点。
        var implicitBaseWithRich = NativeUiValidator.Validate(
            $$"""{"type":"page","title":"X","children":[{"type":"image","source":"data:image/png;base64,{{OnePixelPng}}"}]}""");
        Assert.Equal("additions.native_ui_invalid", implicitBaseWithRich.Error?.Code);
        Assert.Contains("1.0.0", implicitBaseWithRich.Error?.Message ?? string.Empty, StringComparison.Ordinal);

        var explicitBaseWithRich = NativeUiValidator.Validate(
            $$"""{"type":"page","title":"X","apiVersion":"1.0.0","children":[{"type":"canvas","width":10,"height":10,"primitives":[]}]}""");
        Assert.Equal("additions.native_ui_invalid", explicitBaseWithRich.Error?.Code);

        Assert.Equal(
            "additions.native_ui_api_unsupported",
            NativeUiValidator.Validate(
                """{"type":"page","title":"X","apiVersion":"9.9.9","children":[]}""").Error?.Code);
        Assert.Equal(
            "additions.native_ui_api_unsupported",
            NativeUiValidator.Validate(
                """{"type":"page","title":"X","apiVersion":2,"children":[]}""").Error?.Code);
    }

    [Fact]
    public void CapabilityNegotiationReportsNodeTypesAndLimitsPerVersion()
    {
        var latest = NativeUiSdk.Negotiate();
        Assert.True(latest.IsSuccess);
        Assert.Equal("1.2.0", latest.Value!.ApiVersion);
        Assert.Contains("model3d", latest.Value.NodeTypes);
        Assert.Contains("voxel3d", latest.Value.NodeTypes);
        Assert.Contains("mapview", latest.Value.NodeTypes);
        Assert.Equal(NativeUiSdk.MaxDocumentBytes, latest.Value.MaxDocumentBytes);
        Assert.Equal(NativeUiSdk.MaxImageBytes, latest.Value.MaxImageBytes);

        var richVersion = NativeUiSdk.Negotiate("1.1.0");
        Assert.True(richVersion.IsSuccess);
        Assert.Equal(NativeUiSdk.RichMediaNodeTypes, richVersion.Value!.RichMediaViews);
        Assert.DoesNotContain("voxel3d", richVersion.Value.NodeTypes);

        var baseVersion = NativeUiSdk.Negotiate("1.0.0");
        Assert.True(baseVersion.IsSuccess);
        Assert.Equal(NativeUiSdk.BaseNodeTypes, baseVersion.Value!.NodeTypes);
        Assert.Empty(baseVersion.Value.RichMediaViews);

        Assert.Equal("additions.native_ui_api_unsupported", NativeUiSdk.Negotiate("2.0.0").Error?.Code);
    }

    [Fact]
    public void SpatialVersionAcceptsBoundedVoxel3DAndMapViewAndRejectsInEarlierVersions()
    {
        var spatialDoc = $$"""
            {"type":"page","title":"Spatial","apiVersion":"1.2.0","children":[
              {"type":"voxel3d","id":"schem","sizeX":4,"sizeY":3,"sizeZ":4,"palette":["#44aa44","#888888"],"voxels":[[0,0,0,0],[1,0,0,1]],"caption":"Demo","yaw":45,"pitch":20,"zoom":1.2},
              {"type":"mapview","id":"worldmap","width":512,"height":512,"background":"#111827","caption":"Overworld","zoom":1.5,"centerX":0,"centerZ":0,"tiles":[
                {"x":0,"z":0,"label":"r.0.0","color":"#22c55e","selected":true},
                {"x":1,"z":0,"label":"r.1.0","image":"data:image/png;base64,{{OnePixelPng}}","selected":false}
              ]}
            ]}
            """;

        var parsed = NativeUiValidator.Validate(spatialDoc);
        Assert.True(parsed.IsSuccess, parsed.Error?.ToString());
        Assert.Equal("1.2.0", parsed.Value!.ApiVersion);
        Assert.Equal(2, parsed.Value.Children.Count);

        var voxel = parsed.Value.Children[0];
        Assert.Equal("voxel3d", voxel.Type);
        Assert.Equal(4, voxel.SizeX);
        Assert.Equal(2, voxel.Palette!.Count);
        Assert.Equal(2, voxel.Voxels!.Count);

        var map = parsed.Value.Children[1];
        Assert.Equal("mapview", map.Type);
        Assert.Equal(2, map.Tiles!.Count);
        Assert.True(map.Tiles[0].Selected);

        // 1.1.0 文档不允许使用 1.2.0 空间节点。
        var wrongVersion = NativeUiValidator.Validate(
            """{"type":"page","title":"Old","apiVersion":"1.1.0","children":[{"type":"voxel3d","sizeX":2,"sizeY":2,"sizeZ":2,"palette":["#ffffff"],"voxels":[]}]}""");
        Assert.Equal("additions.native_ui_invalid", wrongVersion.Error?.Code);

        // 越界体素与非法调色板索引被拒绝。
        var outOfBounds = NativeUiValidator.Validate(
            """{"type":"page","title":"Bad","apiVersion":"1.2.0","children":[{"type":"voxel3d","sizeX":2,"sizeY":2,"sizeZ":2,"palette":["#ffffff"],"voxels":[[2,0,0,0]]}]}""");
        Assert.Equal("additions.native_ui_invalid", outOfBounds.Error?.Code);

        // mapview 瓦片不允许外部 URL。
        var unsafeTile = NativeUiValidator.Validate(
            """{"type":"page","title":"Bad","apiVersion":"1.2.0","children":[{"type":"mapview","width":100,"height":100,"tiles":[{"x":0,"z":0,"image":"https://example.com/t.png"}]}]}""");
        Assert.Equal("additions.native_ui_invalid", unsafeTile.Error?.Code);
    }

    [Fact]
    public void RichMediaValidationRejectsUnsafeOrOversizedDescriptors()
    {
        static string Page(string children) =>
            $$"""{"type":"page","title":"X","apiVersion":"1.1.0","children":[{{children}}]}""";

        // 图像：只允许受支持类型的内联 data 图像，拒绝任意 URL、脚本类型、未知属性与超限载荷。
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"image","source":"https://example.com/a.png"}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"image","source":"data:image/svg+xml;base64,PHN2Zz48L3N2Zz4="}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"image","source":"data:image/png;base64,not-base64!!"}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page($$"""{"type":"image","source":"data:image/png;base64,{{OnePixelPng}}","fit":"fill"}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page($$"""{"type":"image","source":"data:image/png;base64,{{OnePixelPng}}","onclick":"run"}""")).Error?.Code);

        var oversizedImage = Convert.ToBase64String(new byte[NativeUiSdk.MaxImageBytes + 1]);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page($$"""{"type":"image","source":"data:image/png;base64,{{oversizedImage}}"}""")).Error?.Code);

        var manyImages = string.Join(',', Enumerable.Repeat(
            $$"""{"type":"image","source":"data:image/png;base64,{{OnePixelPng}}"}""",
            NativeUiSdk.MaxImagesPerDocument + 1));
        Assert.Equal("additions.native_ui_invalid", NativeUiValidator.Validate(Page(manyImages)).Error?.Code);

        // 画布：尺寸、颜色、图元类型与图元数量均受限。
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"canvas","width":0,"height":10,"primitives":[]}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"canvas","width":10,"height":10,"background":"red","primitives":[]}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"canvas","width":10,"height":10,"primitives":[{"type":"script","x":0,"y":0}]}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"canvas","width":10,"height":10,"primitives":[{"type":"line","x1":0,"y1":0,"x2":10,"y2":10,"stroke":"#fff"}]}""")).Error?.Code);

        var manyPrimitives = string.Join(',', Enumerable.Repeat(
            """{"type":"line","x1":0,"y1":0,"x2":1,"y2":1,"stroke":"#ffffff"}""",
            NativeUiSdk.MaxCanvasPrimitives + 1));
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page($$"""{"type":"canvas","width":10,"height":10,"primitives":[{{manyPrimitives}}]}""")).Error?.Code);

        // 3D 模型：仅支持 player 描述符与 PNG 皮肤；不支持任意模型/网格。
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"model3d","kind":"creeper","variant":"classic"}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"model3d","kind":"player","variant":"wide"}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"model3d","kind":"player","variant":"classic","texture":"https://example.com/skin.png"}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"model3d","kind":"player","variant":"classic","zoom":10}""")).Error?.Code);

        // 波形：采样值必须在 0–1、至少 2 个采样、时长与位置合法。
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"waveform","peaks":[1],"durationMs":1000}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"waveform","peaks":[0,1.5],"durationMs":1000}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"waveform","peaks":[0,0.5],"durationMs":1000,"positionMs":2000}""")).Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(Page("""{"type":"waveform","peaks":[0,0.5],"durationMs":0}""")).Error?.Code);

        // 文档总量上限：超过 512 KiB 直接拒绝，不解析。
        var hugeText = new string('x', NativeUiSdk.MaxDocumentBytes);
        Assert.Equal(
            "additions.native_ui_too_large",
            NativeUiValidator.Validate($$"""{"type":"page","title":"X","children":[{"type":"text","text":"{{hugeText}}"}]}""").Error?.Code);
    }
}
