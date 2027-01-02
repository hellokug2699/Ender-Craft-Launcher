// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.App.Workspace.ViewModels;
using Ecl.Core;
using Ecl.Core.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.App.Tests.Shell;

public sealed class DeepAuditAppFixesTests
{
    [Fact]
    public void EnvironmentVariables_ParseAndFormatRoundTripsCleanly()
    {
        const string input = "# comment line\nMESA_GL_VERSION_OVERRIDE=4.6\nFOO=bar=baz\ninvalidline\n";
        var parsed = InstanceRuntimeSettingsViewModel.ParseEnvironmentVariables(input);
        Assert.NotNull(parsed);
        Assert.Equal(2, parsed!.Count);
        Assert.Equal("4.6", parsed["MESA_GL_VERSION_OVERRIDE"]);
        Assert.Equal("bar=baz", parsed["FOO"]);

        var formatted = InstanceRuntimeSettingsViewModel.FormatEnvironmentVariables(parsed);
        Assert.Contains("FOO=bar=baz", formatted, StringComparison.Ordinal);
        Assert.Contains("MESA_GL_VERSION_OVERRIDE=4.6", formatted, StringComparison.Ordinal);
        Assert.Null(InstanceRuntimeSettingsViewModel.ParseEnvironmentVariables("   \n# only comment"));
    }

    [Fact]
    public void ToolsViewModel_PersistsAndReloadsFavoritesAcrossInstances()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-tool-favs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new AppPaths(tempRoot);
            var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
            var additions = new StubAdditionsService();
            var catalog = new StubToolsCatalog();

            var vm1 = new ToolsViewModel(additions, catalog, localizer, NullLogger<ToolsViewModel>.Instance, paths);
            var tool1 = vm1.Tools.First(t => t.Key == "ecl.recipe-explorer");
            Assert.False(tool1.IsFavorite);
            Assert.Equal("☆ 收藏", tool1.FavoriteButtonText);

            vm1.ToggleFavoriteToolCommand.Execute(tool1);
            Assert.True(tool1.IsFavorite);
            Assert.Equal("★ 已收藏", tool1.FavoriteButtonText);
            Assert.True(File.Exists(Path.Combine(paths.ConfigDirectory, "tool-favorites.json")));

            // 第二次创建 ToolsViewModel（模拟重启 ECL）
            var catalog2 = new StubToolsCatalog();
            var vm2 = new ToolsViewModel(additions, catalog2, localizer, NullLogger<ToolsViewModel>.Instance, paths);
            var tool2 = vm2.Tools.First(t => t.Key == "ecl.recipe-explorer");
            Assert.True(tool2.IsFavorite);
            Assert.Equal("★ 已收藏", tool2.FavoriteButtonText);
            Assert.True(vm2.IsToolFavorite("ecl.recipe-explorer"));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class StubToolsCatalog : IToolsCenterCatalog
    {
        public IReadOnlyList<ToolsCenterTool> GetTools() =>
        [
            new("ecl.recipe-explorer", "配方图鉴", "desc", "扩展", null, new object()),
            new("ecl.nbt-explorer", "NBT 查看器", "desc", "扩展", null, new object()),
        ];
    }

    private sealed class StubAdditionsService : IAdditionsService
    {
        public event EventHandler? StateChanged
        {
            add { }
            remove { }
        }

        public Ecl.Additions.AdditionStateLoad LoadState() =>
            new(new Ecl.Additions.InstalledAdditionsDocument(), IsCorrupt: false, Error: null);

        public Task<Ecl.Core.Result<Ecl.Additions.AdditionCatalogSnapshot>> GetCatalogAsync(
            bool refresh = false,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Ecl.Core.Result<Ecl.Additions.AdditionInstallPlan>> CreatePlanAsync(
            IReadOnlyList<Ecl.Additions.AdditionId> targets,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Ecl.Core.Result<Ecl.Additions.AdditionConsentPrompt>> CreateConsentPromptAsync(
            Ecl.Additions.AdditionInstallPlan plan,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Ecl.Core.Result> ApplyPlanAsync(
            Ecl.Additions.AdditionInstallPlan plan,
            Ecl.Additions.AdditionConsentDecision? decision = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Ecl.Core.Result<IReadOnlyList<Ecl.Additions.AdditionCapabilityState>>> GetCapabilityStatesAsync(
            Ecl.Additions.AdditionId id,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Ecl.Core.Result> RevokeCapabilityAsync(
            Ecl.Additions.AdditionId id,
            string capabilityId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Ecl.Core.Result> GrantCapabilityAsync(
            Ecl.Additions.AdditionId id,
            string capabilityId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Ecl.Core.Result> SetEnabledAsync(
            Ecl.Additions.AdditionId id,
            bool enabled,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Ecl.Core.Result> UninstallAsync(
            Ecl.Additions.AdditionId id,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Ecl.Core.Result<Ecl.Additions.InstalledAddition>> RollbackAsync(
            Ecl.Additions.AdditionId id,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
