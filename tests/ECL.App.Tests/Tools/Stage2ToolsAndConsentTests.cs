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

        var vm = new AdditionConsentDialogViewModel(prompt, Localizer, bufferSeconds: 0);
        Assert.Single(vm.Entries);
        Assert.True(vm.Entries[0].RequiresProcessModificationWarning);
        Assert.Equal("此扩展会更改Minecraft进程", vm.Entries[0].ProcessModificationWarningHeadline);
        Assert.Equal("ECL 音乐播放器依靠Java Agent更改游戏内音量，以避免多音源冲突", vm.Entries[0].ProcessModificationWarningDetail);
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
}
