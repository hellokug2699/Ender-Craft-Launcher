// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.App.Views;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;
using Xunit;

namespace Ecl.App.Tests.Tools;

public sealed class Stage3ToolsTests
{
    private static readonly ILocalizer ZhLocalizer = new JsonLocalizer(new CultureInfo("zh-CN"));
    private static readonly ILocalizer EnLocalizer = new JsonLocalizer(new CultureInfo("en-US"));

    [Fact]
    public async Task AllSevenStage3AdditionPagesRenderCleanlyAndStayFailClosedWhenUninstalled()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(() => TestApplication.Run(() =>
        {
            var instances = new StubInstanceService(
            [
                new GameInstance { Id = "inst-1", Name = "Fabric 1.21.4", GameVersion = "1.21.4", VersionId = "1.21.4-fabric", Loader = "fabric" },
            ]);
            var fakeService = new UninstalledFeatureService();

            Stage2AdditionPageViewModel[] pages =
            [
                new WorldGenerationAnalysisPageViewModel(instances, fakeService, ZhLocalizer),
                new AiAgentRuntimePageViewModel(fakeService, ZhLocalizer),
                new AiPageViewModel(instances, fakeService, ZhLocalizer),
                new MultiplayerPageViewModel(instances, fakeService, ZhLocalizer),
                new ShaderStudioPageViewModel(instances, fakeService, ZhLocalizer),
                new PublisherTrustDatabasePageViewModel(fakeService, ZhLocalizer),
                new BrowserPageViewModel(fakeService, ZhLocalizer),
                new RecipeExplorerPageViewModel(instances, fakeService, ZhLocalizer),
            ];

            foreach (var page in pages)
            {
                page.ActivateAsync().GetAwaiter().GetResult();
                Assert.False(page.IsReady);
                Assert.True(page.ShowInstallHint);
                Assert.NotEmpty(page.Actions);
                Assert.False(string.IsNullOrWhiteSpace(page.Heading));
                Assert.False(string.IsNullOrWhiteSpace(page.BoundaryNotice));

                var view = new Stage2AdditionPageView { DataContext = page };
                Assert.NotNull(view);
                if (page is RecipeExplorerPageViewModel)
                {
                    var recipeView = new RecipeExplorerView { DataContext = page };
                    Assert.NotNull(recipeView);
                }
            }
        }));
    }

    [Fact]
    public void Stage3LocalizationCopyContainsNoRoboticDefensivePhrasing()
    {
        string[] banned = ["不保证", "不视为", "不能视为", "不代表", "不表示", "不能证明", "无法证明", "不宣称", "不承诺"];
        string[] keys =
        [
            "tools.entry.world-generation-analysis.description",
            "tools.entry.world-generation-analysis.boundary",
            "tools.entry.ai-agent-runtime.description",
            "tools.entry.ai-agent-runtime.boundary",
            "tools.entry.ai.description",
            "tools.entry.ai.boundary",
            "tools.entry.multiplayer.description",
            "tools.entry.multiplayer.boundary",
            "tools.entry.shader-studio.description",
            "tools.entry.shader-studio.boundary",
            "tools.entry.publisher-trust-database.description",
            "tools.entry.publisher-trust-database.boundary",
            "tools.entry.browser.description",
            "tools.entry.browser.boundary",
            "tools.entry.recipe-explorer.description",
            "tools.entry.recipe-explorer.boundary",
            "option.launcher.graphicsBackend.desc",
        ];

        foreach (var key in keys)
        {
            var zh = ZhLocalizer.Get(key);
            var en = EnLocalizer.Get(key);
            Assert.NotEqual(key, zh);
            Assert.NotEqual(key, en);
            foreach (var phrase in banned)
            {
                Assert.DoesNotContain(phrase, zh, StringComparison.Ordinal);
            }
        }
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
