// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Additions;
using Ecl.App.Controls.NativeUi;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.App.Views;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;
using Xunit;

namespace Ecl.App.Tests.Tools;

/// <summary>
/// Native UI v1.1/v1.2 真实 WPF 富媒体、3D 玩家模型、3D 体素网格与 2D 地图视图宿主测试，
/// 以及阶段 1 补全的 Vanilla Toolkit 离线计算与 NBT Region 区块浏览页面测试。
/// </summary>
public sealed class NativeUiRichMediaHostTests
{
    private const string OnePixelPng =
        "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

    [Fact]
    public async Task WpfRichMediaControlsRenderImageCanvasWaveformPlayer3DVoxel3DAndMapView()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(() =>
        {
            TestApplication.Ensure();
            var imageControl = new NativeUiImageControl
            {
                Block = new NativeUiHostBlock(NativeUiHostBlockKind.Image, 0)
                {
                    Source = OnePixelPng,
                    Alt = "preview",
                    Fit = "contain",
                },
            };
            Assert.True(imageControl.HasDecodedImage);

            var invalidImage = new NativeUiImageControl
            {
                Block = new NativeUiHostBlock(NativeUiHostBlockKind.Image, 0)
                {
                    Source = "https://example.com/blocked.png",
                    Alt = "blocked",
                },
            };
            Assert.False(invalidImage.HasDecodedImage);

            var canvasControl = new NativeUiCanvasControl
            {
                Block = new NativeUiHostBlock(NativeUiHostBlockKind.Canvas, 0)
                {
                    Width = 256,
                    Height = 128,
                    Background = "#102030",
                    Primitives =
                    [
                        new NativeUiCanvasPrimitive("rect", 1, 2, Width: 20, Height: 10, Fill: "#ff0000"),
                        new NativeUiCanvasPrimitive("line", 0, 0, X1: 0, Y1: 0, X2: 50, Y2: 50, Stroke: "#ffffff"),
                        new NativeUiCanvasPrimitive("text", 4, 4, Text: "chunk", Fill: "#ffffff", Size: 12),
                    ],
                },
            };
            Assert.Equal(3, canvasControl.RenderedPrimitiveCount);

            var waveformControl = new NativeUiWaveformControl
            {
                Block = new NativeUiHostBlock(NativeUiHostBlockKind.Waveform, 0)
                {
                    Label = "C418",
                    Peaks = [0.1, 0.5, 0.8, 0.3],
                    DurationMs = 10_000,
                    PositionMs = 2_500,
                },
            };
            Assert.Equal(4, waveformControl.PeakCount);

            var playerControl = new PlayerModel3DControl
            {
                Block = new NativeUiHostBlock(NativeUiHostBlockKind.Model3D, 0)
                {
                    Source = OnePixelPng,
                    Variant = "slim",
                    Alt = "Player",
                    Yaw = 25,
                    Pitch = -10,
                    Zoom = 1.2,
                },
            };
            Assert.Equal(6, playerControl.MeshPartCount);
            Assert.Equal("slim", playerControl.ActiveVariant);
            Assert.True(playerControl.HasSkinTexture);

            // 两个相邻体素共有 1 个贴合面，面剔除后应只输出 10 个可见面（而非 12 个）。
            var voxelControl = new Voxel3DPreviewControl
            {
                Block = new NativeUiHostBlock(NativeUiHostBlockKind.Voxel3D, 0)
                {
                    SizeX = 4,
                    SizeY = 4,
                    SizeZ = 4,
                    Palette = ["#44aa44", "#888888"],
                    Voxels =
                    [
                        new NativeUiVoxel(0, 0, 0, 0),
                        new NativeUiVoxel(1, 0, 0, 1),
                    ],
                    Alt = "Two Voxels",
                },
            };
            Assert.Equal(2, voxelControl.RenderedVoxelCount);
            Assert.Equal(10, voxelControl.EmittedFaceCount);

            var mapControl = new MapRegionViewControl
            {
                Block = new NativeUiHostBlock(NativeUiHostBlockKind.MapView, 0)
                {
                    Width = 512,
                    Height = 512,
                    Zoom = 1.5,
                    Tiles =
                    [
                        new NativeUiMapTile(0, 0, "r.0.0", "#22c55e", Selected: true),
                        new NativeUiMapTile(1, 0, "r.1.0", Image: OnePixelPng, Selected: false),
                    ],
                },
            };
            Assert.Equal(2, mapControl.RenderedTileCount);
            Assert.Equal(1.5d, mapControl.CurrentZoom);

            var hostView = new NativeUiHostView();
            Assert.NotNull(hostView);
        });
    }

    [Fact]
    public void VanillaToolkitPageComputesOfflineCoordinatesXpAnvilAndVersionedCommands()
    {
        var vm = new VanillaToolkitPageViewModel(
            new StubRegionNbtFeatureService(),
            new JsonLocalizer(System.Globalization.CultureInfo.GetCultureInfo("zh-CN")));

        vm.CoordXText = "160";
        vm.CoordYText = "64";
        vm.CoordZText = "-32";
        vm.CoordFromNether = false;
        vm.CalculateCoordinatesCommand.Execute(null);
        Assert.Contains("20", vm.CoordinateResultText, StringComparison.Ordinal);
        Assert.Contains("r.0.-1.mca", vm.CoordinateResultText, StringComparison.Ordinal);

        vm.XpFromLevelText = "0";
        vm.XpToLevelText = "30";
        vm.CalculateExperienceCommand.Execute(null);
        Assert.Contains("1,395", vm.XpResultText, StringComparison.Ordinal);

        vm.AnvilTargetWorkText = "3";
        vm.AnvilSacrificeWorkText = "2";
        vm.AnvilBaseCostText = "5";
        vm.AnvilEnchantmentsText = "infinity, mending";
        vm.CalculateAnvilCommand.Execute(null);
        Assert.Contains("infinity", vm.AnvilResultText, StringComparison.Ordinal);

        vm.CommandVersionText = "1.21.1";
        vm.RefreshCommandTemplatesCommand.Execute(null);
        Assert.Contains(vm.CommandTemplates, item => item.Id == "give" && item.Syntax.Contains("<components>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NbtExplorerPageScansRegionChunksAndInspectsSelectedChunk()
    {
        var featureService = new StubRegionNbtFeatureService();
        var instances = new FakeInstanceService();
        instances.Instances.Add(new GameInstance
        {
            Id = "inst-1",
            Name = "Demo",
            GameVersion = "1.20.1",
            VersionId = "1.20.1",
            Loader = "vanilla",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        var vm = new NbtExplorerPageViewModel(
            instances,
            featureService,
            new JsonLocalizer(System.Globalization.CultureInfo.GetCultureInfo("zh-CN")));

        await vm.ActivateAsync();
        Assert.True(vm.IsReady);

        vm.RelativePath = "saves/Demo/region/r.0.0.mca";
        await vm.ScanRegionCommand.ExecuteAsync(null);
        Assert.True(vm.HasRegionChunks);
        Assert.Single(vm.RegionChunks);
        Assert.Equal(2, vm.SelectedRegionChunk!.LocalX);

        await vm.InspectRegionChunkCommand.ExecuteAsync(null);
        Assert.True(vm.HasNodes);
        Assert.Contains(vm.Nodes, row => row.Name == "DataVersion" && row.Value == "3465");
    }

    private sealed class StubRegionNbtFeatureService : IAdditionFeatureService
    {
        public Task<Result<AdditionFeatureState>> GetStateAsync(AdditionId id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionFeatureState>.Ok(new AdditionFeatureState(true, true, true, "0.1.0", null, [])));

        public Task<Result<string?>> ExecuteCommandAsync(
            AdditionId id,
            string command,
            string? payload = null,
            CancellationToken cancellationToken = default)
        {
            if (command == "region-chunks")
            {
                return Task.FromResult(Result<string?>.Ok(
                    """{"summary":{"totalSlots":1024,"presentChunks":1},"chunks":[{"localX":2,"localZ":5,"chunkX":2,"chunkZ":5,"byteLength":4096}]}"""));
            }

            if (command == "region-chunk-inspect")
            {
                return Task.FromResult(Result<string?>.Ok(
                    """{"summary":{"totalNodes":2,"returnedNodes":2,"truncated":false},"nodes":[{"path":"","name":"","type":"Compound","value":"<复合>","depth":0},{"path":"DataVersion","name":"DataVersion","type":"Int","value":"3465","depth":1}]}"""));
            }

            return Task.FromResult(Result<string?>.Fail("unexpected", command));
        }

        public Task<Result<byte[]>> ReadDataFileAsync(AdditionId id, string relativePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<byte[]>.Fail("unsupported", "unsupported"));
    }
}
