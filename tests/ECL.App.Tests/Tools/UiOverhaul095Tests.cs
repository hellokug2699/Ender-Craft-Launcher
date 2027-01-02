// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.App.Shell;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.App.Workspace.ViewModels;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Deployment;
using Ecl.Minecraft.Instances;
using Xunit;

namespace Ecl.App.Tests.Tools;

public sealed class UiOverhaul095Tests
{
    [Fact]
    public async Task ToolsViewModelAndRail_HideInternalDependenciesAndShowRealStatusBadges()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var additions = new TestAdditions();
        var additionStatus = localizer.Get("tools.entry.status.addition");
        var userTool = new ToolsCenterTool("recipe-explorer", "配方图鉴", "JEI 配方", additionStatus, null, new object(), additionId: "ecl.recipe-explorer");
        var internalDep = new ToolsCenterTool("ai-agent-runtime", "AI 运行时", "底层依赖", additionStatus, null, new object(), additionId: "ecl.ai-agent-runtime", isInternalDependency: true);
        var disabledTool = new ToolsCenterTool("shader-studio", "光影工作室", "预览", additionStatus, null, new object(), additionId: "ecl.shader-studio");
        var catalog = new StaticCatalog(userTool, internalDep, disabledTool);

        var toolsVm = new ToolsViewModel(additions, catalog, localizer);
        var railVm = new AuxiliaryRailViewModel(new FakeSettingsService(), toolsVm);

        additions.Items.Add(MakeInstalled("ecl.recipe-explorer", enabled: true));
        additions.Items.Add(MakeInstalled("ecl.shader-studio", enabled: false));
        await toolsVm.ActivateAsync();

        // 真实状态徽标与主按钮文案随安装态联动
        Assert.Equal("已就绪", userTool.RuntimeStatusBadge);
        Assert.Equal("打开", userTool.PrimaryActionLabel);
        Assert.Equal("已禁用", disabledTool.RuntimeStatusBadge);
        Assert.Equal("去启用", disabledTool.PrimaryActionLabel);

        // 底层依赖默认隐藏，显式搜索时可查到
        Assert.DoesNotContain(internalDep, toolsVm.FilteredExtensionTools);
        Assert.DoesNotContain(internalDep, railVm.VisibleTools);
        Assert.Same(toolsVm.Tools, railVm.Tools);

        toolsVm.ToolSearchQuery = "ai-agent-runtime";
        Assert.Contains(internalDep, toolsVm.FilteredExtensionTools);

        railVm.SearchQuery = "ai-agent-runtime";
        Assert.Contains(internalDep, railVm.VisibleTools);
    }

    [Fact]
    public void MusicCloud_IsCloudVisibleOnlyWhenInstalledOrActive()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var additions = new TestAdditions();
        using var cloud = new MusicCloudViewModel(localizer, audio: null, additions: additions);

        Assert.False(cloud.IsCloudVisible);
        additions.Items.Add(MakeInstalled("ecl.music-player", enabled: true));
        cloud.RefreshInstallationState();
        Assert.True(cloud.IsCloudVisible);
    }

    [Fact]
    public void Stage3Pages_ExposeStructuredChoicesInsteadOfRawTextPrompts()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var feature = new StubFeatureService();
        var instances = new StubInstances();

        var shader = new ShaderStudioPageViewModel(instances, feature, localizer);
        Assert.True(shader.HasPrimaryInputChoices);
        Assert.True(shader.HasSecondaryInputChoices);
        Assert.Contains("standard-natural", shader.PrimaryInputChoices, StringComparer.Ordinal);
        Assert.Contains("sunset", shader.SecondaryInputChoices, StringComparer.Ordinal);

        var ai = new AiPageViewModel(instances, feature, localizer);
        Assert.True(ai.HasSecondaryInputChoices);
        Assert.Contains("diagnostic", ai.SecondaryInputChoices, StringComparer.Ordinal);

        var browser = new BrowserPageViewModel(feature, localizer);
        Assert.True(browser.HasSecondaryInputChoices);
        Assert.Contains("bing", browser.SecondaryInputChoices, StringComparer.Ordinal);
    }

    [Fact]
    public void InstanceExtensionShortcut_FormatsInstalledAndUninstalledLabels()
    {
        var installed = new InstanceExtensionShortcut("recipe-explorer", "配方图鉴", "ecl.recipe-explorer", IsInstalled: true);
        var missing = new InstanceExtensionShortcut("shader-studio", "光影工作室", "ecl.shader-studio", IsInstalled: false);
        Assert.Equal("配方图鉴", installed.DisplayLabel);
        Assert.Equal("光影工作室（未装）", missing.DisplayLabel);
    }

    private static InstalledAddition MakeInstalled(string id, bool enabled) =>
        new(
            AdditionId.Parse(id),
            AdditionType.Feature,
            ReleaseVersion.Parse("0.1.0"),
            Path.Combine(Path.GetTempPath(), "ecl-ui095", id),
            "Dummy.dll",
            enabled,
            DataSchemaVersion: null,
            Files: [],
            DateTimeOffset.UtcNow);

    private sealed class StaticCatalog(params ToolsCenterTool[] tools) : IToolsCenterCatalog
    {
        public IReadOnlyList<ToolsCenterTool> GetTools() => tools;
    }

    private sealed class TestAdditions : IAdditionsService
    {
        public List<InstalledAddition> Items { get; } = [];

        public AdditionStateLoad LoadState() =>
            new(new InstalledAdditionsDocument { Additions = [.. Items] }, IsCorrupt: false, Error: null);

        public Task<Result<AdditionCatalogSnapshot>> GetCatalogAsync(bool refresh = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<AdditionInstallPlan>> CreatePlanAsync(IReadOnlyList<AdditionId> targets, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<AdditionConsentPrompt>> CreateConsentPromptAsync(AdditionInstallPlan plan, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> ApplyPlanAsync(AdditionInstallPlan plan, AdditionConsentDecision? decision = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<IReadOnlyList<AdditionCapabilityState>>> GetCapabilityStatesAsync(AdditionId id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> RevokeCapabilityAsync(AdditionId id, string capabilityId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> GrantCapabilityAsync(AdditionId id, string capabilityId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> SetEnabledAsync(AdditionId id, bool enabled, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> UninstallAsync(AdditionId id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<InstalledAddition>> RollbackAsync(AdditionId id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubFeatureService : IAdditionFeatureService
    {
        public Task<Result<AdditionFeatureState>> GetStateAsync(AdditionId id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionFeatureState>.Ok(new AdditionFeatureState(false, false, false, null, null, [])));

        public Task<Result<string?>> ExecuteCommandAsync(
            AdditionId id,
            string command,
            string? payload = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string?>.Fail("not_installed", "not installed"));

        public Task<Result<byte[]>> ReadDataFileAsync(
            AdditionId id,
            string relativePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<byte[]>.Fail("not_installed", "not installed"));
    }

    private sealed class StubInstances : IInstanceService
    {
        public Task<IReadOnlyList<GameInstance>> GetInstancesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GameInstance>>([]);

        public Task<GameInstance?> GetAsync(string instanceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<GameInstance?>(null);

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
            throw new NotSupportedException();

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
