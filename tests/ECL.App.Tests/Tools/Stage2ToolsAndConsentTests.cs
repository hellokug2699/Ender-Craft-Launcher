// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows.Threading;
using Ecl.Additions;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.App.Views;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Deployment;
using Ecl.Minecraft.Instances;
using Xunit;

namespace Ecl.App.Tests.Tools;

public sealed class Stage2ToolsAndConsentTests
{
    private static readonly ILocalizer Localizer = new JsonLocalizer(new CultureInfo("zh-CN"));

    [Fact]
    public void ConsentDialogDisplaysMandatoryVerbatimWarningForMinecraftAudioBridge()
    {
        var bridgeCap = AdditionCapabilityCatalog.Supported.First(c => c.Id == AdditionCapabilityCatalog.MinecraftAudioBridge);
        Assert.True(bridgeCap.RequiresProcessModificationWarning);

        var entry = new AdditionEntry(
            AdditionId.Parse("ecl.music-player"),
            AdditionType.Feature,
            "ECL Music Player",
            "音乐播放器",
            ReleaseVersion.Parse("0.1.0"),
            new AdditionPackage("https://example.invalid/music.zip", 1024, new string('a', 64)),
            new AdditionCoreApiRange(ReleaseVersion.Parse("1.0.0"), ReleaseVersion.Parse("1.0.0")),
            [],
            [],
            null,
            ["windows"],
            false)
        {
            Capabilities =
            [
                new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.MinecraftAudioBridge, "1.0.0", false, "游戏内 BGM 控制"),
            ],
        };

        var prompt = new AdditionConsentPrompt([
            new AdditionConsentPromptEntry(
                entry,
                "ecl-additions",
                true,
                false,
                false,
                [new AdditionCapabilityPrompt(bridgeCap, entry.Capabilities[0], false)]),
        ]);

        var managedInstances = new[]
        {
            new GameInstance { Id = "legacy-forge", Name = "经典 Forge", GameVersion = "1.12.2", VersionId = "1.12.2-forge", Loader = "forge" },
            new GameInstance { Id = "cleanroom-112", Name = "Cleanroom 1.12", GameVersion = "1.12.2", VersionId = "1.12.2-cleanroom", Loader = "cleanroom" },
            new GameInstance { Id = "fabric-120", Name = "Fabric 1.20.1", GameVersion = "1.20.1", VersionId = "1.20.1-fabric", Loader = "fabric" },
            new GameInstance { Id = "next-26", Name = "新一代 26.1", GameVersion = "26.1", VersionId = "26.1", Loader = "vanilla" },
        };

        var vm = new AdditionConsentDialogViewModel(prompt, Localizer, bufferSeconds: 0, managedInstances: managedInstances);
        Assert.Single(vm.Entries);
        Assert.True(vm.Entries[0].RequiresProcessModificationWarning);
        Assert.Equal("此扩展会更改Minecraft进程", vm.Entries[0].ProcessModificationWarningHeadline);
        Assert.Equal("ECL 音乐播放器依靠Java Agent更改游戏内音量，以避免多音源冲突", vm.Entries[0].ProcessModificationWarningDetail);
        Assert.True(vm.Entries[0].HasAbaRecommendations);
        Assert.Equal(4, vm.Entries[0].AbaRecommendations.Count);
        Assert.Contains("Java 8", vm.Entries[0].AbaRecommendations[0].RecommendedVariant, StringComparison.Ordinal);
        Assert.Contains("Java 21", vm.Entries[0].AbaRecommendations[1].RecommendedVariant, StringComparison.Ordinal);
        Assert.Contains("Java 17", vm.Entries[0].AbaRecommendations[2].RecommendedVariant, StringComparison.Ordinal);
        Assert.Contains("Java 25", vm.Entries[0].AbaRecommendations[3].RecommendedVariant, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MusicPlayerPageAutoRecommendsAbaVariantByInstanceVersionAndLoader()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(() =>
        {
            TestApplication.Ensure();
            var instances = new StubInstanceService(
            [
                new GameInstance { Id = "i-forge-112", Name = "怀旧 1.12.2", GameVersion = "1.12.2", VersionId = "1.12.2-forge", Loader = "forge" },
                new GameInstance { Id = "i-cleanroom", Name = "Cleanroom", GameVersion = "1.12.2", VersionId = "1.12.2-cleanroom", Loader = "cleanroom" },
                new GameInstance { Id = "i-fabric-120", Name = "Fabric 1.20.1", GameVersion = "1.20.1", VersionId = "1.20.1-fabric", Loader = "fabric" },
                new GameInstance { Id = "i-neo-121", Name = "NeoForge 1.21.4", GameVersion = "1.21.4", VersionId = "1.21.4-neoforge", Loader = "neoforge" },
                new GameInstance { Id = "i-next-26", Name = "原版 26.1", GameVersion = "26.1", VersionId = "26.1", Loader = "vanilla" },
            ]);
            var fakeService = new UninstalledFeatureService();
            var audio = new HostManagedAudioPlaybackGateway(Dispatcher.CurrentDispatcher);
            var vm = new MusicPlayerPageViewModel(instances, fakeService, audio, Localizer);

            vm.ActivateAsync().GetAwaiter().GetResult();
            Assert.True(vm.ShowAbaRecommendationPanel);
            Assert.Equal(5, vm.Instances.Count);

            // 默认第一个实例（1.12.2 Forge）→ Java 8
            Assert.Equal(AudioBridgeRecommendationEngine.LegacyJava8VariantId, vm.SelectedAbaVariant!.Variant.VariantId);

            // 切换到 Cleanroom 1.12.2 → Java 21
            vm.SelectedInstance = vm.Instances[1];
            vm.RefreshAbaRecommendationCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Assert.Equal(AudioBridgeRecommendationEngine.ModernJava21VariantId, vm.SelectedAbaVariant!.Variant.VariantId);

            // 切换到 Fabric 1.20.1 → Java 17
            vm.SelectedInstance = vm.Instances[2];
            vm.RefreshAbaRecommendationCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Assert.Equal(AudioBridgeRecommendationEngine.ModernJava17VariantId, vm.SelectedAbaVariant!.Variant.VariantId);

            // 切换到 NeoForge 1.21.4 → Java 21
            vm.SelectedInstance = vm.Instances[3];
            vm.RefreshAbaRecommendationCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Assert.Equal(AudioBridgeRecommendationEngine.ModernJava21VariantId, vm.SelectedAbaVariant!.Variant.VariantId);

            // 切换到 26.1 Vanilla → Java 25
            vm.SelectedInstance = vm.Instances[4];
            vm.RefreshAbaRecommendationCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Assert.Equal(AudioBridgeRecommendationEngine.NextJava25VariantId, vm.SelectedAbaVariant!.Variant.VariantId);

            var view = new Stage2AdditionPageView { DataContext = vm };
            Assert.NotNull(view);
            audio.Dispose();
        });
    }

    [Fact]
    public async Task Stage2AdditionPagesRenderCleanlyAndStayFailClosedWhenUninstalled()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(() =>
        {
            TestApplication.Ensure();
            var fakeService = new UninstalledFeatureService();
            var audio = new HostManagedAudioPlaybackGateway(Dispatcher.CurrentDispatcher);

            Stage2AdditionPageViewModel[] pages =
            [
                new AppearanceEnhancePageViewModel(fakeService, Localizer),
                new MapArtStudioPageViewModel(fakeService, Localizer),
                new MediaEnginePageViewModel(fakeService, Localizer),
                new PlayerWorkspacePageViewModel(fakeService, Localizer),
            ];

            foreach (var page in pages)
            {
                page.ActivateAsync().GetAwaiter().GetResult();
                Assert.False(page.IsReady);
                Assert.True(page.ShowInstallHint);

                var view = new Stage2AdditionPageView { DataContext = page };
                Assert.NotNull(view);
            }

            // Core 音频快速暂停在无扩展 UI 激活时也可独立响应
            var pause = audio.QuickPauseAsync().GetAwaiter().GetResult();
            Assert.True(pause.IsSuccess);
            Assert.Equal("stopped", pause.Value!.State);
            audio.Dispose();
        });
    }

    private sealed class UninstalledFeatureService : IAdditionFeatureService
    {
        public Task<Result<AdditionFeatureState>> GetStateAsync(AdditionId id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionFeatureState>.Ok(new AdditionFeatureState(false, false, false, null, null, [])));

        public Task<Result<string?>> ExecuteCommandAsync(AdditionId id, string command, string? payload = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string?>.Fail("additions.not_installed", "未安装"));

        public Task<Result<byte[]>> ReadDataFileAsync(AdditionId id, string relativePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<byte[]>.Fail("additions.not_installed", "未安装"));
    }

    private sealed class StubInstanceService(IReadOnlyList<GameInstance> instances) : IInstanceService
    {
        public Task<IReadOnlyList<GameInstance>> GetInstancesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(instances);

        public Task<GameInstance?> GetAsync(string instanceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(instances.FirstOrDefault(i => i.Id == instanceId));

        public Task<Result<GameInstance>> CreateAsync(string name, string gameVersion, string loader = "vanilla", string? loaderVersion = null, string? fabricApiVersion = null, string? optiFineVersion = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<GameInstance>> UpdateConfigurationAsync(string instanceId, string gameVersion, string loader, string? loaderVersion = null, string? fabricApiVersion = null, string? optiFineVersion = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<GameInstance>> RestoreConfigurationAsync(GameInstance restorePoint, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> DeleteAsync(string instanceId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<InstanceDeletionPlan>> GetDeletionPlanAsync(string instanceId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> DeleteAsync(string instanceId, InstanceDeleteOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<DetectedVersion>> ScanVersionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DetectedVersion>>([]);

        public Task<Result<GameInstance>> ImportAsync(string versionId, string? name = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task TouchLastPlayedAsync(string instanceId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<Result<GameInstance>> RelocateAsync(string instanceId, string newGameDirectory, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<GameInstance>> CloneAsync(string sourceInstanceId, string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
