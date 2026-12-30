// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using Ecl.App.Dialogs;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.App.Workspace;
using Ecl.App.Workspace.ViewModels;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Java;
using Ecl.Minecraft.Engine.Lifecycle;
using Ecl.Minecraft.Engine.Snapshots;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Java;
using Ecl.Minecraft.Loaders;
using Ecl.Minecraft.Mods;
using Ecl.Minecraft.Versions;
using Ecl.Operations;
using Ecl.Sessions;
using Xunit;

namespace Ecl.App.Tests.Workspace;

/// <summary>
/// 实例工作区「修改」页（B2 步骤 3b-4a）：只读变更计划、影响三档、Java/内容/任务/快照检查、
/// 状态机与生命周期。本步骤不得产生任何写调用，也不得把未知影响伪装成兼容。
/// </summary>
public sealed class InstanceModifyPageTests
{
    private static ILocalizer Localizer() => new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));

    [Fact]
    public void ShowsTheWorkspaceInstanceAndCurrentConfiguration()
    {
        using var harness = new Harness();
        var vm = harness.ViewModel;

        Assert.Equal("1-20-1-790872", vm.InstanceId);
        Assert.Equal("Test Instance", vm.InstanceName);
        Assert.Contains("1.20.1", vm.CurrentVersionText);
        Assert.Contains("Fabric 0.16.10", vm.CurrentLoaderText);
        Assert.Equal("无", vm.CurrentComponentsText);
        Assert.Equal(InstanceModifyPlanState.NotChecked, vm.PlanState);
        Assert.False(vm.HasPlan);
        Assert.Empty(vm.PlanItems);
        Assert.Equal(harness.Model.GameDirectory, vm.CurrentPath);
    }

    [Fact]
    public async Task LoadsCatalogAndFiltersLoadersByTargetVersion()
    {
        using var harness = new Harness();
        var vm = harness.ViewModel;

        await vm.EnsureLoadedAsync();

        Assert.Equal(new[] { "1.21", "1.20.1", "1.12.2" }, vm.TargetVersions.Select(choice => choice.Value));
        Assert.Equal("1.20.1", vm.SelectedTargetVersion!.Value);
        Assert.Equal(new[] { "vanilla", "fabric", "forge", "neoforge" }, vm.LoaderChoices.Select(choice => choice.Id));
        Assert.Contains("1.12.2", vm.LoaderFilterNote);
        Assert.Equal("fabric", vm.SelectedTargetLoader!.Id);
        Assert.Equal("0.16.10", vm.SelectedTargetLoaderVersion!.Value);
        Assert.Contains("0.92.2", vm.FabricApiText);

        // 切到 1.12.2 后 Cleanroom 才出现在加载器选项中。
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.12.2");
        await vm.PendingTargetRefresh;

        Assert.Contains("cleanroom", vm.LoaderChoices.Select(choice => choice.Id));
        Assert.Equal(string.Empty, vm.LoaderFilterNote);
    }

    [Fact]
    public async Task CleanroomIsNotOfferedForOtherVersions()
    {
        using var harness = new Harness(gameVersion: "1.12.2", loader: "cleanroom", loaderVersion: "0.3.4");
        var vm = harness.ViewModel;

        await vm.EnsureLoadedAsync();
        Assert.Contains("cleanroom", vm.LoaderChoices.Select(choice => choice.Id));
        Assert.Equal("cleanroom", vm.SelectedTargetLoader!.Id);

        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        Assert.DoesNotContain("cleanroom", vm.LoaderChoices.Select(choice => choice.Id));
        Assert.NotEqual("cleanroom", vm.SelectedTargetLoader!.Id);
        Assert.Contains("1.12.2", vm.LoaderFilterNote);
    }

    [Fact]
    public async Task UnchangedTargetRequiresActionAndSkipsHeavyChecks()
    {
        using var harness = new Harness();
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.NeedsAction, vm.PlanState);
        Assert.True(vm.HasActionItems);
        Assert.Contains(vm.ActionItems, text => text.Contains("没有可执行的变更"));
        Assert.Contains(vm.PlanItems, item => item.Detail.Contains("保持 1.20.1"));
        Assert.Equal(0, harness.Mods.ScanCalls);
        Assert.DoesNotContain(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.Downloads);
        Assert.Empty(vm.Blockers);
    }

    [Fact]
    public async Task RunningGameProcessMustBeClosedBeforeExecution()
    {
        using var harness = new Harness(configure: it => it.Sessions.Sessions.Add(
            Session("session-running", it.Model.Id, GameSessionState.Running, Environment.ProcessId)));
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.NeedsAction, vm.PlanState);
        Assert.Contains(vm.ActionItems, text => text.Contains("session-running"));
        var processItem = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.RunningProcess);
        Assert.Equal(ModifyPlanImpact.Warning, processItem.Impact);
        Assert.Contains("session-running", processItem.Detail);
    }

    [Fact]
    public async Task SessionWithoutProcessIdCannotBeProvenStopped()
    {
        using var harness = new Harness(configure: it => it.Sessions.Sessions.Add(
            Session("session-unverified", it.Model.Id, GameSessionState.Running, processId: null)));
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.NeedsAction, vm.PlanState);
        Assert.Contains(vm.ActionItems, text => text.Contains("session-unverified"));
    }

    [Fact]
    public async Task ExpiredSessionDoesNotBlockWhenTheProcessIsGone()
    {
        using var harness = new Harness(configure: it => it.Sessions.Sessions.Add(
            Session("session-stale", it.Model.Id, GameSessionState.Running, processId: 999_999)));
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.Executable, vm.PlanState);
        var processItem = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.RunningProcess);
        Assert.Equal(ModifyPlanImpact.Info, processItem.Impact);
    }

    [Fact]
    public async Task ActiveWriteTaskIsReportedAsUnresolvableConflict()
    {
        using var harness = new Harness(configure: it => it.Operations = new StubOperationService(
        [
            new OperationSnapshot
            {
                Id = Guid.NewGuid(),
                Kind = OperationKind.Install,
                Title = "安装",
                State = OperationState.Running,
                StartedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
        ]));
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.NeedsAction, vm.PlanState);
        Assert.Contains(vm.ActionItems, text => text.Contains("进行中的安装"));
        var tasks = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.WriteTasks);
        Assert.Equal(ModifyPlanImpact.Warning, tasks.Impact);
        Assert.Contains("进行中的安装", tasks.Detail);
    }

    [Fact]
    public async Task MissingGameDirectoryCannotExecute()
    {
        using var harness = new Harness(createGameDirectory: false);
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.NotExecutable, vm.PlanState);
        Assert.Contains(vm.Blockers, text => text.Contains("游戏目录不存在"));
    }

    [Fact]
    public async Task MissingLoaderVersionsCannotExecute()
    {
        using var harness = new Harness(configure: it => it.Loaders.ForgeVersions.Clear());
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();

        vm.SelectedTargetLoader = vm.LoaderChoices.First(choice => choice.Id == "forge");
        await vm.PendingTargetRefresh;

        Assert.Null(vm.SelectedTargetLoaderVersion);
        Assert.NotEmpty(vm.TargetLoadError);

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.NotExecutable, vm.PlanState);
        Assert.Contains(vm.Blockers, text => text.Contains("加载器版本"));
    }

    [Fact]
    public async Task MissingFabricApiVersionCannotExecute()
    {
        using var harness = new Harness(configure: it => it.Loaders.FabricApiByVersion.Clear());
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.NotExecutable, vm.PlanState);
        Assert.Contains(vm.Blockers, text => text.Contains("Fabric API"));
    }

    [Fact]
    public async Task ModImpactSeparatesCertainUnknownAndCompatible()
    {
        using var harness = new Harness(configure: it =>
        {
            it.Mods.Entries.AddRange(
            [
                Mod("old-only.jar", metadata: Metadata("old-only", "fabric", "[1.20,1.21)")),
                Mod("new-only.jar", metadata: Metadata("new-only", "fabric", "[1.21,1.22)")),
                Mod("unpinned.jar", metadata: Metadata("unpinned", "fabric", range: null)),
                Mod("no-meta.jar", metadata: null),
                Mod("old-disabled.jar", enabled: false, metadata: Metadata("old-disabled", "fabric", "[1.20,1.21)")),
            ]);
        });
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.Executable, vm.PlanState);

        var modsItems = vm.PlanItems.Where(item => item.Kind == ModifyPlanItemKind.Mods).ToArray();
        var certain = Assert.Single(modsItems, item => item.Impact == ModifyPlanImpact.Certain);
        Assert.Contains("old-only.jar", certain.Detail);
        Assert.DoesNotContain("new-only.jar", certain.Detail);
        Assert.DoesNotContain("old-disabled.jar", certain.Detail);

        var unknown = Assert.Single(modsItems, item => item.Impact == ModifyPlanImpact.Unknown);
        Assert.Contains("unpinned.jar", unknown.Detail);
        Assert.Contains("no-meta.jar", unknown.Detail);

        var compatible = Assert.Single(modsItems, item => item.Impact == ModifyPlanImpact.Info);
        Assert.Contains("1 个", compatible.Detail);

        // 确定不可用的模组必须给出具体后续处理项，而不是只显示一行汇总。
        Assert.Contains(vm.PlanItems, item =>
            item.Kind == ModifyPlanItemKind.Manual && item.Detail.Contains("old-only.jar"));
    }

    [Fact]
    public async Task UnknownModMetadataIsNeverReportedAsCompatible()
    {
        using var harness = new Harness(configure: it =>
        {
            it.Mods.Entries.Add(Mod("no-meta.jar", metadata: null));
        });
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        var modsItems = vm.PlanItems.Where(item => item.Kind == ModifyPlanItemKind.Mods).ToArray();
        Assert.DoesNotContain(modsItems, item => item.Impact == ModifyPlanImpact.Info && item.Detail.Contains("声明支持"));
        Assert.Contains(modsItems, item => item.Impact == ModifyPlanImpact.Unknown && item.Detail.Contains("no-meta.jar"));
    }

    [Fact]
    public async Task TargetJavaUsesInferenceAndMarksIncompatibility()
    {
        using var harness = new Harness();
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        var current = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.JavaCurrent);
        Assert.Equal(ModifyPlanImpact.Info, current.Impact);

        var target = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.JavaTarget);
        Assert.Equal(ModifyPlanImpact.Warning, target.Impact);
        Assert.Contains("Java 21+", target.Detail);
        Assert.Contains("可能需要", target.Detail);
        Assert.Contains("执行时会重新检查", target.Detail);
        Assert.Contains("版本过低", target.Detail);
    }

    [Fact]
    public async Task JavaRequirementStaysUnknownWhenNoRuntimeIsAvailable()
    {
        using var harness = new Harness(configure: it => it.Java.Runtime = null);
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        var target = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.JavaTarget);
        Assert.Equal(ModifyPlanImpact.Unknown, target.Impact);
        Assert.Contains("Java 21+", target.Detail);
        Assert.DoesNotContain("满足推断要求", target.Detail);
    }

    [Fact]
    public async Task ForgeTargetWithoutJavaCannotRunProcessors()
    {
        using var harness = new Harness(configure: it => it.Java.Runtime = null);
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetLoader = vm.LoaderChoices.First(choice => choice.Id == "forge");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.NotExecutable, vm.PlanState);
        Assert.Contains(vm.Blockers, text => text.Contains("processors"));
    }

    [Fact]
    public async Task OptiFineIsOnlyPreservedWhenItExistsForTheTarget()
    {
        using var harness = new Harness(
            gameVersion: "1.20.1",
            loader: "forge",
            loaderVersion: "47.2.0",
            optiFineVersion: "HD_U_I6:E7");
        var vm = harness.ViewModel;

        await vm.EnsureLoadedAsync();

        // 当前 OptiFine 版本在目标版本目录中不存在：不得自动换成别的版本。
        Assert.Null(vm.SelectedTargetOptiFine!.Value);
        Assert.Contains("HD_U_I6:E7", vm.OptiFineNote);

        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;
        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Contains(vm.PlanItems, item =>
            item.Kind == ModifyPlanItemKind.Manual && item.Detail.Contains("HD_U_I6:E7"));
        Assert.DoesNotContain(vm.PlanItems, item =>
            item.Kind == ModifyPlanItemKind.Downloads && item.Detail.Contains("OptiFine"));
    }

    [Fact]
    public async Task ComponentSectionOnlyExposesSupportedTargetComponents()
    {
        using var harness = new Harness();
        var vm = harness.ViewModel;

        // 尚未选择目标版本时没有“目标组合”，组件区域不出现。
        Assert.False(vm.ShowComponentsSection);

        await vm.EnsureLoadedAsync();
        Assert.True(vm.ShowComponentsSection);
        Assert.True(vm.ShowFabricApiRow);
        Assert.False(vm.ShowOptiFineRow);
        Assert.False(vm.ShowOptiFineControl);
        Assert.Equal("0.92.2", vm.TargetFabricApiText);

        vm.SelectedTargetLoader = vm.LoaderChoices.First(choice => choice.Id == "forge");
        await vm.PendingTargetRefresh;

        Assert.True(vm.ShowComponentsSection);
        Assert.False(vm.ShowFabricApiRow);
        Assert.True(vm.ShowOptiFineRow);
        Assert.True(vm.ShowOptiFineControl);
        Assert.Equal("无", vm.TargetFabricApiText);

        vm.SelectedTargetLoader = vm.LoaderChoices.First(choice => choice.Id == "neoforge");
        await vm.PendingTargetRefresh;

        // NeoForge 不在 ECL 的 OptiFine 支持范围内：不显示组件区域，也不显示空控件。
        Assert.False(vm.ShowComponentsSection);
        Assert.False(vm.ShowFabricApiRow);
        Assert.False(vm.ShowOptiFineRow);
        Assert.False(vm.ShowOptiFineControl);

        vm.SelectedTargetLoader = vm.LoaderChoices.First(choice => choice.Id == "vanilla");
        await vm.PendingTargetRefresh;
        Assert.False(vm.ShowComponentsSection);
    }

    [Fact]
    public async Task ForgeTargetWithoutOptiFineFilesShowsReadOnlyConclusion()
    {
        using var harness = new Harness(configure: it => it.Loaders.OptiFineByVersion.Remove("1.21"));
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;
        vm.SelectedTargetLoader = vm.LoaderChoices.First(choice => choice.Id == "forge");
        await vm.PendingTargetRefresh;

        Assert.True(vm.ShowOptiFineRow);
        Assert.False(vm.ShowOptiFineControl);
        Assert.Equal("不安装 OptiFine", vm.TargetOptiFineText);
        Assert.Contains("没有可用的 OptiFine 文件", vm.OptiFineNote);
    }

    [Fact]
    public async Task ExistingOptiFineOnUnsupportedTargetIsExplainedByThePlan()
    {
        using var harness = new Harness(
            gameVersion: "1.20.1",
            loader: "forge",
            loaderVersion: "47.2.0",
            optiFineVersion: "HD_U_I7:F1");
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();

        vm.SelectedTargetLoader = vm.LoaderChoices.First(choice => choice.Id == "vanilla");
        await vm.PendingTargetRefresh;

        Assert.False(vm.ShowComponentsSection);
        await vm.GeneratePlanCommand.ExecuteAsync(null);
        Assert.Contains(vm.PlanItems, item =>
            item.Kind == ModifyPlanItemKind.Manual && item.Detail.Contains("OptiFine"));
    }

    [Fact]
    public async Task DownloadsListRealArtifactsButNeverClaimsSizes()
    {
        using var harness = new Harness();
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        var downloads = vm.PlanItems.Where(item => item.Kind == ModifyPlanItemKind.Downloads).ToArray();
        Assert.Contains(downloads, item => item.Detail.Contains("客户端与依赖库"));
        Assert.Contains(downloads, item => item.Detail.Contains("资源文件"));
        Assert.Contains(downloads, item => item.Detail.Contains("Fabric 安装器"));
        Assert.Contains(downloads, item => item.Detail.Contains("Fabric API 0.100.0"));
        Assert.All(downloads, item => Assert.True(
            item.Detail.Contains("大小未知") || item.Detail.Contains("不下载任何文件")));
        Assert.DoesNotContain(downloads, item => item.Detail.Contains(" MB"));
    }

    [Fact]
    public async Task PlanAlsoReportsSnapshotAndDirectoryScope()
    {
        using var harness = new Harness();
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        var snapshot = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.Snapshot);
        Assert.Contains("完整实例快照", snapshot.Detail);
        Assert.Contains("游戏目录", snapshot.Detail);

        var identity = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.Instance);
        Assert.Contains("InstanceId", identity.Detail);
        Assert.Contains(harness.Model.Id, identity.Detail);

        var directory = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.Directory);
        Assert.Contains(harness.Model.GameDirectory!, directory.Detail);
    }

    [Fact]
    public async Task LoaderVersionOnlyChangeDoesNotReinterpretExistingModIssues()
    {
        using var harness = new Harness(configure: it => it.Mods.Entries.Add(
            Mod("already-broken.jar", metadata: Metadata("already-broken", "fabric", "[1.21,1.22)"))));
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();

        vm.SelectedTargetLoaderVersion = vm.LoaderVersions.Last();
        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(InstanceModifyPlanState.Executable, vm.PlanState);
        var mods = Assert.Single(vm.PlanItems, item => item.Kind == ModifyPlanItemKind.Mods);
        Assert.Equal(ModifyPlanImpact.Info, mods.Impact);
        Assert.Contains("不受本次变更影响", mods.Detail);
        Assert.Equal(0, harness.Mods.ScanCalls);
        Assert.DoesNotContain(vm.PlanItems, item =>
            item.Kind == ModifyPlanItemKind.Manual && item.Detail.Contains("already-broken.jar"));
    }

    [Fact]
    public async Task GeneratingAPlanCallsNoWriteApi()
    {
        using var harness = new Harness(configure: it => it.Mods.Entries.Add(
            Mod("mod.jar", metadata: Metadata("mod", "fabric", "[1.21,1.22)"))));
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;

        await vm.GeneratePlanCommand.ExecuteAsync(null);

        Assert.Equal(1, harness.Mods.ScanCalls);
        Assert.Empty(harness.Mods.ToggleCalls);
        Assert.Empty(harness.Mods.DeleteCalls);
        Assert.Empty(harness.Mods.ImportCalls);
        Assert.Equal(0, harness.Packs.WriteCalls);

        // 只生成计划：不创建快照、不调用领域重配置服务、不展示确认弹窗。
        Assert.Equal(0, harness.Snapshots.CreateCalls);
        Assert.Equal(0, harness.Snapshots.VerifyCalls);
        Assert.Empty(harness.Reconfigure.PlanCalls);
        Assert.Empty(harness.Reconfigure.Calls);
        Assert.Empty(harness.Dialogs.Requests);

        // 结构保证：页面没有直接写实例记录的依赖，也不直接调用安装服务；
        // 写入只能经领域生命周期服务与快照恢复服务。
        var dependencies = typeof(InstanceModifyViewModel)
            .GetConstructors()
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .ToArray();
        Assert.DoesNotContain(typeof(IInstanceService), dependencies);
        Assert.DoesNotContain(typeof(Ecl.Minecraft.Engine.Transactions.InstanceTransactionCoordinator), dependencies);
        Assert.DoesNotContain(typeof(Ecl.Minecraft.Install.IVersionInstallService), dependencies);
        Assert.Contains(typeof(IInstanceReconfigureService), dependencies);
    }

    [Fact]
    public async Task ExecutionRequiresConfirmationBeforeAnyWrite()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);
        harness.Dialogs.Outcome = DialogOutcome.Cancel;

        await harness.ViewModel.ExecuteCommand.ExecuteAsync(null);

        Assert.Equal(0, harness.Snapshots.CreateCalls);
        Assert.Empty(harness.Reconfigure.PlanCalls);
        Assert.Empty(harness.Reconfigure.Calls);
        Assert.Equal(InstanceModifyPlanState.Executable, harness.ViewModel.PlanState);
        Assert.Single(harness.Dialogs.Requests);
        Assert.IsType<ModifyConfirmDialogViewModel>(harness.Dialogs.Requests[0].Content);
    }

    [Fact]
    public async Task ExecutionUsesTheDomainLifecyclePlanAndItsSnapshot()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);

        await harness.ViewModel.ExecuteCommand.ExecuteAsync(null);

        var vm = harness.ViewModel;
        Assert.Equal(InstanceModifyPlanState.Succeeded, vm.PlanState);
        Assert.Contains("1.21", vm.ExecutionResult);
        Assert.False(vm.HasExecutionStage);
        Assert.Equal(1, harness.WorkspaceRefreshes);

        // 页面不再自建快照：计划与快照都由领域生命周期服务提供。
        Assert.Equal(0, harness.Snapshots.CreateCalls);
        Assert.Equal(0, harness.Snapshots.VerifyCalls);

        var planCall = Assert.Single(harness.Reconfigure.PlanCalls);
        Assert.Equal("1-20-1-790872", planCall.InstanceId);
        Assert.Equal("1.21", planCall.GameVersion);
        Assert.Equal("fabric", planCall.Loader);
        Assert.Equal("0.16.10", planCall.LoaderVersion);
        Assert.Equal("0.100.0", planCall.FabricApiVersion);
        Assert.Null(planCall.OptiFineVersion);

        var executeCall = Assert.Single(harness.Reconfigure.Calls);
        Assert.Equal("1.21", executeCall.GameVersion);
        Assert.Equal(FakeReconfigureService.DefaultSnapshotId, vm.SnapshotId);
        Assert.Contains("生命周期", vm.SnapshotSummary);
    }

    [Fact]
    public async Task LateProgressUpdateDoesNotResurrectExecutionStage()
    {
        using var harness = new Harness { HoldRefreshOpen = true };
        await PrepareExecutablePlanAsync(harness);

        // 用可排空的同步上下文把 Progress 回调排在“刷新仍挂起、PlanState 仍为 Executing”
        // 的窗口内执行；这是真实调度器上迟到阶段更新复现的条件。
        var context = new QueuedSynchronizationContext();
        var previous = SynchronizationContext.Current;
        Task execution;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            execution = harness.ViewModel.ExecuteCommand.ExecuteAsync(null);
            while (!execution.IsCompleted && context.RunPending() > 0)
            {
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.True(execution.IsCompleted, "执行应在手动同步上下文排空后完成。");
        await execution;

        Assert.Equal(InstanceModifyPlanState.Succeeded, harness.ViewModel.PlanState);
        Assert.False(harness.ViewModel.HasExecutionStage);
    }

    /// <summary>
    /// 仅捕获并排队异步回调，由测试显式排空，用于确定性地控制 Progress 回调的执行时机。
    /// </summary>
    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_queue)
            {
                _queue.Enqueue((d, state));
            }
        }

        public int RunPending(int limit = 1000)
        {
            var executed = 0;
            while (executed < limit)
            {
                (SendOrPostCallback Callback, object? State) next;
                lock (_queue)
                {
                    if (_queue.Count == 0)
                    {
                        break;
                    }

                    next = _queue.Dequeue();
                }

                next.Callback(next.State);
                executed++;
            }

            return executed;
        }
    }

    [Fact]
    public async Task ExecutionFailureWithRolledBackJournalIsNotReportedAsNeedingRecovery()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);
        harness.Reconfigure.ExecuteResult = _ => Result<InstanceReconfigureResult>.Fail(
            "install.download_failed",
            "下载失败（fake）。");
        harness.Reconfigure.JournalState = InstanceReconfigureState.RolledBack;
        harness.Reconfigure.JournalPath = Path.Combine(harness.Root, "instance-engine", "journal.json");

        await harness.ViewModel.ExecuteCommand.ExecuteAsync(null);

        var vm = harness.ViewModel;
        Assert.Equal(InstanceModifyPlanState.FailedRolledBack, vm.PlanState);
        Assert.True(vm.IsFailedRolledBack);
        Assert.False(vm.IsFailedNeedsRecovery);
        Assert.Contains("已确认回滚完整", vm.ExecutionResult);
        Assert.Contains("journal", vm.DiagnosticNote);
        Assert.True(vm.HasDiagnosticFile);
        Assert.False(vm.RestoreSnapshotCommand.CanExecute(null));
    }

    [Fact]
    public async Task ExecutionFailureNeedingRecoveryOffersControlledRestore()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);
        harness.Reconfigure.ExecuteResult = _ => Result<InstanceReconfigureResult>.Fail(
            "instance.lifecycle.needs_recovery",
            "回滚未能证明完成。");
        harness.Reconfigure.JournalState = InstanceReconfigureState.NeedsRecovery;
        harness.Reconfigure.JournalPath = null;

        await harness.ViewModel.ExecuteCommand.ExecuteAsync(null);

        var vm = harness.ViewModel;
        Assert.Equal(InstanceModifyPlanState.FailedNeedsRecovery, vm.PlanState);
        Assert.True(vm.IsFailedNeedsRecovery);
        Assert.Contains("回滚状态未能完全确认", vm.ExecutionResult);
        Assert.False(vm.HasDiagnosticFile);
        Assert.Equal(FakeReconfigureService.DefaultSnapshotId, vm.SnapshotId);
        Assert.True(vm.RestoreSnapshotCommand.CanExecute(null));

        harness.Dialogs.Outcome = DialogOutcome.Primary;
        await vm.RestoreSnapshotCommand.ExecuteAsync(null);

        var restore = Assert.Single(harness.Snapshots.RestoreCalls);
        Assert.Equal(FakeReconfigureService.DefaultSnapshotId, restore.SnapshotId);
        Assert.Equal(InstanceModifyPlanState.FailedRolledBack, vm.PlanState);
        Assert.Contains("已按快照", vm.RestoreStatus);
        Assert.Equal(1, harness.WorkspaceRefreshes);
    }

    [Fact]
    public async Task DomainPlanFailureStopsBeforeExecuting()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);
        harness.Reconfigure.PlanResult = Result<InstanceReconfigurePlan>.Fail(
            "instance.lifecycle.external_write_requires_confirmation",
            "目标是外部实例目录。");

        await harness.ViewModel.ExecuteCommand.ExecuteAsync(null);

        var vm = harness.ViewModel;
        Assert.Equal(InstanceModifyPlanState.FailedBeforeChange, vm.PlanState);
        Assert.Contains("变更计划未通过", vm.ExecutionResult);
        Assert.True(vm.IsFailedBeforeChange);
        Assert.Empty(harness.Reconfigure.Calls);
    }

    [Fact]
    public async Task DomainRejectionBeforeWritingIsReportedAsFailedBeforeChange()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);
        harness.Reconfigure.ExecuteResult = _ => Result<InstanceReconfigureResult>.Fail(
            "snapshot.incomplete",
            "变更前快照不完整");
        harness.Reconfigure.JournalState = InstanceReconfigureState.Planned;

        await harness.ViewModel.ExecuteCommand.ExecuteAsync(null);

        var vm = harness.ViewModel;
        Assert.Equal(InstanceModifyPlanState.FailedBeforeChange, vm.PlanState);
        Assert.Contains("快照不完整", vm.ExecutionResult);
        Assert.Single(harness.Reconfigure.Calls);
    }

    [Fact]
    public async Task RunningGameDetectedAfterPlanningStopsTheChange()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);

        // 生成计划后游戏启动：写入前必须重新检查，而不是沿用旧结论。
        harness.Sessions.Sessions.Add(Session("session-late", harness.Model.Id, GameSessionState.Running, Environment.ProcessId));

        await harness.ViewModel.ExecuteCommand.ExecuteAsync(null);

        var vm = harness.ViewModel;
        Assert.Equal(InstanceModifyPlanState.NeedsAction, vm.PlanState);
        Assert.Equal(0, harness.Snapshots.CreateCalls);
        Assert.Empty(harness.Reconfigure.PlanCalls);
        Assert.Empty(harness.Reconfigure.Calls);
        Assert.Contains(vm.ActionItems, text => text.Contains("session-late"));
    }

    [Fact]
    public async Task ChangingTheTargetAfterPlanningDisablesExecution()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);
        Assert.True(harness.ViewModel.ExecuteCommand.CanExecute(null));

        harness.ViewModel.SelectedTargetLoaderVersion = harness.ViewModel.LoaderVersions.Last();

        Assert.Equal(InstanceModifyPlanState.NotChecked, harness.ViewModel.PlanState);
        Assert.False(harness.ViewModel.ExecuteCommand.CanExecute(null));
        Assert.Empty(harness.Reconfigure.Calls);
    }

    [Fact]
    public async Task ExecutionReportsRealLifecycleStageAndRejectsDuplicateSubmit()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);
        harness.Reconfigure.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = harness.ViewModel.ExecuteCommand.ExecuteAsync(null);
        await WaitForAsync(() => harness.Reconfigure.Calls.Count == 1, "领域重配置服务应已开始执行");
        await WaitForAsync(() => harness.ViewModel.ExecutionStage.Contains("正在安装"), "执行阶段应显示领域执行进度");

        Assert.Equal(InstanceModifyPlanState.Executing, harness.ViewModel.PlanState);
        Assert.False(harness.ViewModel.ExecuteCommand.CanExecute(null));
        Assert.False(harness.ViewModel.GeneratePlanCommand.CanExecute(null));

        // 重复提交在同一次执行完成前不会产生第二次执行。
        await harness.ViewModel.ExecuteCommand.ExecuteAsync(null);
        Assert.Single(harness.Reconfigure.Calls);

        harness.Reconfigure.Gate.SetResult(true);
        await execution;
        Assert.Equal(InstanceModifyPlanState.Succeeded, harness.ViewModel.PlanState);
    }

    [Fact]
    public async Task ClosingThePageDuringExecutionDoesNotCancelTheTaskOrWriteBack()
    {
        using var harness = new Harness();
        await PrepareExecutablePlanAsync(harness);
        harness.Reconfigure.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = harness.ViewModel.ExecuteCommand.ExecuteAsync(null);
        await WaitForAsync(() => harness.Reconfigure.Calls.Count == 1, "领域重配置服务应已开始执行");

        harness.ViewModel.Dispose();
        harness.Reconfigure.Gate.SetResult(true);
        await execution.WaitAsync(TimeSpan.FromSeconds(5));

        // 任务继续执行（领域服务只调用一次），但页面不再回写执行结果。
        Assert.Single(harness.Reconfigure.Calls);
        Assert.Equal(InstanceModifyPlanState.Executing, harness.ViewModel.PlanState);
        Assert.DoesNotContain("已提交", harness.ViewModel.ExecutionResult);
        Assert.Equal(0, harness.WorkspaceRefreshes);
    }

    private static async Task WaitForAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new Xunit.Sdk.XunitException($"等待超时：{because}");
            }

            await Task.Delay(20);
        }
    }

    private static async Task PrepareExecutablePlanAsync(Harness harness)
    {
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;
        await vm.GeneratePlanCommand.ExecuteAsync(null);
        Assert.Equal(InstanceModifyPlanState.Executable, vm.PlanState);
    }

    [Fact]
    public async Task ChangingAnyTargetValueInvalidatesTheExistingPlan()
    {
        using var harness = new Harness();
        var vm = harness.ViewModel;
        await vm.EnsureLoadedAsync();
        vm.SelectedTargetVersion = vm.TargetVersions.First(choice => choice.Value == "1.21");
        await vm.PendingTargetRefresh;
        await vm.GeneratePlanCommand.ExecuteAsync(null);
        Assert.NotEqual(InstanceModifyPlanState.NotChecked, vm.PlanState);

        vm.SelectedTargetLoaderVersion = vm.LoaderVersions.Last();

        Assert.Equal(InstanceModifyPlanState.NotChecked, vm.PlanState);
        Assert.Empty(vm.PlanItems);
        Assert.Empty(vm.ActionItems);
        Assert.Empty(vm.Blockers);
        Assert.False(vm.HasPlan);
    }

    [Fact]
    public async Task DisposeStopsInFlightCatalogLoadFromWritingBack()
    {
        using var harness = new Harness(configure: it => it.Versions.Gate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously));
        var vm = harness.ViewModel;

        var loading = vm.EnsureLoadedAsync();
        vm.Dispose();
        harness.Versions.Gate!.SetResult(true);
        await loading;

        Assert.True(vm.IsDisposed);
        Assert.Empty(vm.TargetVersions);
        Assert.Empty(vm.LoaderVersions);
        Assert.Equal(InstanceModifyPlanState.NotChecked, vm.PlanState);
        Assert.False(vm.GeneratePlanCommand.CanExecute(null));
    }

    [Fact]
    public async Task TwoWorkspacesKeepIndependentTargetState()
    {
        using var first = new Harness();
        using var second = new Harness();
        await first.ViewModel.EnsureLoadedAsync();
        await second.ViewModel.EnsureLoadedAsync();

        first.ViewModel.SelectedTargetVersion = first.ViewModel.TargetVersions.First(choice => choice.Value == "1.12.2");
        await first.ViewModel.PendingTargetRefresh;

        Assert.Equal("1.12.2", first.ViewModel.SelectedTargetVersion!.Value);
        Assert.Equal("1.20.1", second.ViewModel.SelectedTargetVersion!.Value);
        Assert.Equal(InstanceModifyPlanState.NotChecked, second.ViewModel.PlanState);

        first.Dispose();

        Assert.True(first.ViewModel.IsDisposed);
        Assert.False(second.ViewModel.IsDisposed);
        Assert.Equal("1.20.1", second.ViewModel.SelectedTargetVersion!.Value);
    }

    private static GameLogSession Session(
        string sessionId,
        string instanceId,
        GameSessionState state,
        int? processId) =>
        new(
            new SessionManifest
            {
                SessionId = sessionId,
                InstanceId = instanceId,
                State = state,
                ProcessId = processId,
            },
            Path.GetTempPath());

    private static ModEntry Mod(
        string fileName,
        bool enabled = true,
        ModMetadata? metadata = null,
        IReadOnlyList<ModIssue>? issues = null) =>
        new(fileName, Path.Combine(Path.GetTempPath(), fileName), enabled, metadata, null, issues ?? []);

    private static ModMetadata Metadata(string modId, string platform, string? range) =>
        new(
            modId,
            modId,
            "1.0.0",
            null,
            platform switch
            {
                "fabric" => ModPlatform.Fabric,
                "forge" => ModPlatform.Forge,
                "neoforge" => ModPlatform.NeoForge,
                _ => ModPlatform.Unknown,
            },
            [new ModDependency("minecraft", true, range)],
            []);

    private sealed class Harness : IDisposable
    {
        public Harness(
            Action<Harness>? configure = null,
            string gameVersion = "1.20.1",
            string loader = "fabric",
            string? loaderVersion = "0.16.10",
            bool createGameDirectory = true,
            string? optiFineVersion = null)
        {
            Root = Directory.CreateTempSubdirectory("ecl-modify-").FullName;
            Events = [];
            Reconfigure = new FakeReconfigureService();
            Snapshots = new FakeSnapshotService(Events);
            var gameDirectory = Path.Combine(Root, "minecraft");
            if (createGameDirectory)
            {
                Directory.CreateDirectory(gameDirectory);
            }

            Model = new GameInstance
            {
                Id = "1-20-1-790872",
                Name = "Test Instance",
                GameVersion = gameVersion,
                VersionId = $"modded-{gameVersion}",
                Loader = loader,
                LoaderVersion = loaderVersion,
                OptiFineVersion = optiFineVersion,
                GameDirectory = gameDirectory,
            };

            Versions.Versions.AddRange(
            [
                new MinecraftGameVersion("1.21", MinecraftVersionKind.Release, new DateTimeOffset(2025, 6, 17, 0, 0, 0, TimeSpan.Zero)),
                new MinecraftGameVersion("1.20.1", MinecraftVersionKind.Release, new DateTimeOffset(2023, 6, 12, 0, 0, 0, TimeSpan.Zero)),
                new MinecraftGameVersion("1.12.2", MinecraftVersionKind.Release, new DateTimeOffset(2017, 9, 18, 0, 0, 0, TimeSpan.Zero)),
            ]);

            configure?.Invoke(this);

            var localizer = Localizer();
            var item = new InstanceItemViewModel(Model, localizer, new AppPaths(Root, Root));
            ViewModel = new InstanceModifyViewModel(
                new InstanceWorkspaceState(item),
                Versions,
                Loaders,
                Resolver,
                Java,
                Mods,
                Packs,
                Sessions,
                Operations,
                Reconfigure,
                Snapshots,
                Dialogs,
                localizer);
            ViewModel.WorkspaceRefresh = async () =>
            {
                WorkspaceRefreshes++;
                if (HoldRefreshOpen)
                {
                    await Task.Yield();
                }
            };
        }

        /// <summary>
        /// 让成功后的工作区刷新跨一个 await，给已排队的 Progress 回调留出执行窗口，
        /// 用于复现“迟到的阶段更新重新点亮执行状态”的竞态。
        /// </summary>
        public bool HoldRefreshOpen { get; set; }

        public FakeVersionCatalog Versions { get; } = new();

        public FakeLoaderCatalog Loaders { get; } = new();

        public FakeVersionResolver Resolver { get; } = new();

        public FakeJavaSelectionService Java { get; } = new();

        public FakeModService Mods { get; } = new();

        public FakeContentPackService Packs { get; } = new();

        public FakeGameSessionService Sessions { get; } = new();

        public FakeReconfigureService Reconfigure { get; }

        public FakeSnapshotService Snapshots { get; }

        public FakeDialogEngine Dialogs { get; } = new();

        /// <summary>跨服务的调用顺序：snapshot.create → snapshot.verify → install。</summary>
        public List<string> Events { get; }

        public int WorkspaceRefreshes { get; private set; }

        public IOperationService Operations { get; set; } = new StubOperationService();

        public string Root { get; }

        public GameInstance Model { get; }

        public InstanceModifyViewModel ViewModel { get; }

        public void Dispose()
        {
            ViewModel.Dispose();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 临时目录清理失败不影响测试结论。
            }
        }
    }

    private sealed class FakeVersionCatalog : IVersionCatalog
    {
        public List<MinecraftGameVersion> Versions { get; } = [];

        public TaskCompletionSource<bool>? Gate { get; set; }

        public async Task<Result<IReadOnlyList<MinecraftGameVersion>>> GetVersionsAsync(
            bool refresh = false,
            CancellationToken cancellationToken = default)
        {
            if (Gate is not null)
            {
                await Gate.Task.WaitAsync(cancellationToken);
            }

            return Result<IReadOnlyList<MinecraftGameVersion>>.Ok(Versions.ToArray());
        }
    }

    private sealed class FakeLoaderCatalog : ILoaderCatalog
    {
        public List<LoaderVersionInfo> FabricLoaders { get; } =
        [
            Loader("0.16.10"),
            Loader("0.16.9"),
        ];

        public List<LoaderVersionInfo> ForgeVersions { get; } = [Loader("47.2.0")];

        public List<LoaderVersionInfo> NeoForgeVersions { get; } = [Loader("21.1.0")];

        public List<LoaderVersionInfo> CleanroomVersions { get; } = [Loader("0.3.4")];

        public Dictionary<string, List<FabricApiVersionInfo>> FabricApiByVersion { get; } = new(StringComparer.Ordinal)
        {
            ["1.20.1"] = [Api("0.92.2")],
            ["1.21"] = [Api("0.100.0")],
            ["1.12.2"] = [Api("0.4.0")],
        };

        public Dictionary<string, List<OptiFineVersionInfo>> OptiFineByVersion { get; } = new(StringComparer.Ordinal)
        {
            ["1.20.1"] = [OptiFine("HD_U_I7", "F1")],
            ["1.21"] = [OptiFine("HD_U_I7", "F1")],
            ["1.12.2"] = [OptiFine("HD_U_C9", "E2")],
        };

        public Task<Result<IReadOnlyList<LoaderVersionInfo>>> GetFabricLoadersAsync(
            string gameVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<LoaderVersionInfo>>.Ok(FabricLoaders.ToArray()));

        public Task<Result<IReadOnlyList<LoaderVersionInfo>>> GetForgeVersionsAsync(
            string gameVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<LoaderVersionInfo>>.Ok(ForgeVersions.ToArray()));

        public Task<Result<IReadOnlyList<LoaderVersionInfo>>> GetNeoForgeVersionsAsync(
            string gameVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<LoaderVersionInfo>>.Ok(NeoForgeVersions.ToArray()));

        public Task<Result<IReadOnlyList<LoaderVersionInfo>>> GetCleanroomVersionsAsync(
            string gameVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<LoaderVersionInfo>>.Ok(CleanroomVersions.ToArray()));

        public Task<Result<IReadOnlyList<FabricApiVersionInfo>>> GetFabricApiVersionsAsync(
            string gameVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<FabricApiVersionInfo>>.Ok(
                FabricApiByVersion.TryGetValue(gameVersion, out var versions) ? versions.ToArray() : []));

        public Task<Result<IReadOnlyList<OptiFineVersionInfo>>> GetOptiFineVersionsAsync(
            string gameVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<OptiFineVersionInfo>>.Ok(
                OptiFineByVersion.TryGetValue(gameVersion, out var versions) ? versions.ToArray() : []));

        public Task<Result<string>> GetFabricProfileAsync(
            string gameVersion,
            string loaderVersion,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        private static LoaderVersionInfo Loader(string version) =>
            new(version, true, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));

        private static FabricApiVersionInfo Api(string version) =>
            new(version, "https://example.invalid/api.jar", $"fabric-api-{version}.jar", null, null, DateTimeOffset.UtcNow);

        private static OptiFineVersionInfo OptiFine(string type, string patch) =>
            new(type, patch, $"OptiFine_{type}_{patch}.jar", DateTimeOffset.UtcNow);
    }

    private sealed class FakeVersionResolver : IVersionResolver
    {
        public Task<Result<MinecraftVersion>> ResolveAsync(
            string versionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<MinecraftVersion>.Ok(new MinecraftVersion
            {
                Id = versionId,
                JavaVersion = new VersionJavaRequirement { MajorVersion = 17 },
            }));
    }

    private sealed class FakeJavaSelectionService : IJavaSelectionService
    {
        public JavaRuntime? Runtime { get; set; } = Java(17, "jdk-17.0.1");

        public Task<JavaSelectionResult> ResolveAsync(
            GameInstance instance,
            MinecraftVersion? version,
            CancellationToken cancellationToken = default)
        {
            var requirement = new JavaRequirement(17);
            return Task.FromResult(new JavaSelectionResult(
                Runtime,
                requirement,
                CompatibilityCheckEnabled: true,
                Compatibility: JavaCompatibility.Evaluate(requirement, Runtime),
                HasAnyDetectedJava: Runtime is not null,
                ExplicitPath: null,
                IsExplicitOverride: false,
                Warnings: [],
                MemoryMb: 4096));
        }

        public Task<EffectiveJavaRequirements> ResolveRequirementsAsync(
            GameInstance instance,
            MinecraftVersion? version,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(EffectiveJavaRequirements.FromRequirement(new JavaRequirement(17)));

        private static JavaRuntime Java(int major, string raw) =>
            new(
                $@"C:\Java\{raw}",
                $@"C:\Java\{raw}\bin\java.exe",
                "Eclipse Adoptium",
                "x64",
                new JavaVersion(major, 0, 1, raw));
    }

    private sealed class FakeModService : IModService
    {
        public List<ModEntry> Entries { get; } = [];

        public int ScanCalls { get; private set; }

        public List<(string FileName, bool Enabled)> ToggleCalls { get; } = [];

        public List<string> DeleteCalls { get; } = [];

        public List<IReadOnlyList<string>> ImportCalls { get; } = [];

        public Task<Result<ModScanReport>> ScanAsync(string instanceId, CancellationToken cancellationToken = default)
        {
            ScanCalls++;
            var entries = Entries.ToArray();
            return Task.FromResult(Result<ModScanReport>.Ok(new ModScanReport(
                instanceId,
                "mods",
                entries,
                entries.SelectMany(entry => entry.Issues).ToArray())));
        }

        public Task<Result> SetEnabledAsync(
            string instanceId,
            string fileName,
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            ToggleCalls.Add((fileName, enabled));
            return Task.FromResult(Result.Ok());
        }

        public Task<Result<ModBatchResult>> SetAllEnabledAsync(
            string instanceId,
            bool enabled,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ModBatchResult>.Ok(new ModBatchResult(0, [])));

        public Task<Result<ModBatchResult>> ImportAsync(
            string instanceId,
            IReadOnlyList<string> sourcePaths,
            bool overwrite = false,
            CancellationToken cancellationToken = default)
        {
            ImportCalls.Add(sourcePaths);
            return Task.FromResult(Result<ModBatchResult>.Ok(new ModBatchResult(0, [])));
        }

        public Task<Result> DeleteAsync(
            string instanceId,
            string fileName,
            CancellationToken cancellationToken = default)
        {
            DeleteCalls.Add(fileName);
            return Task.FromResult(Result.Ok());
        }
    }

    private sealed class FakeContentPackService : IContentPackService
    {
        public int WriteCalls { get; private set; }

        public Task<Result<ContentPackList>> ListAsync(
            string instanceId,
            ContentPackKind kind,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ContentPackList>.Ok(new ContentPackList(
                [],
                [],
                [],
                [],
                PackOptionsStatus.Valid,
                null)));

        public Task<Result<ContentPackEntry>> ImportAsync(
            string instanceId,
            ContentPackKind kind,
            string sourcePath,
            bool overwrite = false,
            CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            throw new NotSupportedException();
        }

        public Task<Result> DeleteAsync(
            string instanceId,
            ContentPackKind kind,
            string fileName,
            CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            throw new NotSupportedException();
        }

        public Task<Result> SetEnabledAsync(
            string instanceId,
            ContentPackKind kind,
            string fileName,
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            throw new NotSupportedException();
        }

        public Task<Result> ApplyAsync(
            string instanceId,
            ContentPackKind kind,
            IReadOnlyList<string> orderedFileNames,
            CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// 生命周期重配置服务替身：记录计划/执行调用，允许逐项注入计划、执行结果与 journal 状态。
    /// 页面不再自建快照，因此“成功”结果携带领域创建的变更前快照 ID。
    /// </summary>
    private sealed class FakeReconfigureService : IInstanceReconfigureService
    {
        public const string DefaultSnapshotId = "snap-before-change";

        public string FixedInstanceId { get; set; } = "1-20-1-790872";

        public List<ReconfigureCall> PlanCalls { get; } = [];

        public List<ReconfigureCall> Calls { get; } = [];

        public Result<InstanceReconfigurePlan>? PlanResult { get; set; }

        public Func<ReconfigureCall, Result<InstanceReconfigureResult>>? ExecuteResult { get; set; }

        public InstanceReconfigureState JournalState { get; set; } = InstanceReconfigureState.Completed;

        public string? JournalPath { get; set; }

        /// <summary>非空时执行停在进度回调之后，用于观察执行中状态。</summary>
        public TaskCompletionSource<bool>? Gate { get; set; }

        public Task<Result<InstanceReconfigurePlan>> PlanAsync(
            string instanceId,
            string gameVersion,
            string loader,
            string? loaderVersion = null,
            string? fabricApiVersion = null,
            string? optiFineVersion = null,
            bool externalWriteConfirmed = false,
            CancellationToken cancellationToken = default)
        {
            PlanCalls.Add(new ReconfigureCall(
                instanceId,
                gameVersion,
                loader,
                loaderVersion,
                fabricApiVersion,
                optiFineVersion));
            if (PlanResult is { } preset)
            {
                return Task.FromResult(preset);
            }

            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(Result<InstanceReconfigurePlan>.Ok(new InstanceReconfigurePlan(
                "plan-1",
                "plan-hash-1",
                now,
                now.AddMinutes(10),
                instanceId,
                "Test Instance",
                InstanceOwnership.EclManaged,
                "1.20.1",
                "0.16.10",
                gameVersion,
                loader,
                loaderVersion,
                fabricApiVersion,
                optiFineVersion,
                $"modded-{gameVersion}",
                RequiresSnapshot: true,
                RequiresGameClosed: true,
                externalWriteConfirmed,
                [],
                [],
                [],
                "test")));
        }

        public async Task<Result<InstanceReconfigureResult>> ExecuteAsync(
            InstanceReconfigurePlan plan,
            IProgress<InstanceReconfigureProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(new ReconfigureCall(
                plan.InstanceId,
                plan.TargetGameVersion,
                plan.TargetLoader,
                plan.TargetLoaderVersion,
                plan.TargetFabricApiVersion,
                plan.TargetOptiFineVersion));
            progress?.Report(new InstanceReconfigureProgress("files"));

            if (Gate is not null)
            {
                await Gate.Task;
            }

            if (ExecuteResult is { } factory)
            {
                return factory(Calls[^1]);
            }

            return Result<InstanceReconfigureResult>.Ok(new InstanceReconfigureResult(
                new GameInstance
                {
                    Id = plan.InstanceId,
                    Name = plan.InstanceName,
                    GameVersion = plan.TargetGameVersion,
                    Loader = plan.TargetLoader,
                    LoaderVersion = plan.TargetLoaderVersion,
                    VersionId = plan.TargetVersionId,
                },
                plan.PlanId,
                plan.PlanHash,
                DefaultSnapshotId,
                ["ok:fake"],
                MakeJournal(plan)));
        }

        public Task<Result<InstanceReconfigureJournal>> GetAsync(
            string planId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<InstanceReconfigureJournal>.Ok(MakeJournal(null)));

        public Task<Result<IReadOnlyList<InstanceReconfigureJournal>>> ListAsync(
            string instanceId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<InstanceReconfigureJournal>>.Ok([]));

        public string? GetJournalPath(string planId) => JournalPath;

        private InstanceReconfigureJournal MakeJournal(InstanceReconfigurePlan? plan) =>
            new(
                1,
                "Reconfigure",
                plan?.PlanId ?? "plan-1",
                plan?.PlanHash ?? "plan-hash-1",
                plan?.InstanceId ?? FixedInstanceId,
                plan?.InstanceName ?? "Test Instance",
                InstanceOwnership.EclManaged,
                JournalState.ToString(),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                null,
                null,
                JournalState is InstanceReconfigureState.RolledBack or
                    InstanceReconfigureState.NeedsRecovery or
                    InstanceReconfigureState.Completed
                    ? DefaultSnapshotId
                    : null,
                null,
                null,
                [],
                null,
                null,
                "test");
    }

    internal sealed record ReconfigureCall(
        string InstanceId,
        string GameVersion,
        string Loader,
        string? LoaderVersion,
        string? FabricApiVersion,
        string? OptiFineVersion);

    /// <summary>快照服务：记录创建/校验/恢复顺序，并允许注入失败。</summary>
    private sealed class FakeSnapshotService(List<string> events) : IInstanceSnapshotService
    {
        public int CreateCalls { get; private set; }

        public int VerifyCalls { get; private set; }

        public SnapshotCreateOptions? LastCreateOptions { get; private set; }

        public string CreatedSnapshotId { get; } = "snap-before-change";

        public string? LastVerifiedSnapshotId { get; private set; }

        public List<(string InstanceId, string SnapshotId)> RestoreCalls { get; } = [];

        public Func<string, Result<SnapshotManifest>>? CreateResult { get; set; }

        public SnapshotVerification? Verification { get; set; }

        public Result<SnapshotRestoreResult>? RestoreResult { get; set; }

        public Task<Result<SnapshotManifest>> CreateAsync(
            string instanceId,
            SnapshotCreateOptions options,
            IProgress<SnapshotProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            CreateCalls++;
            events.Add("snapshot.create");
            LastCreateOptions = options;
            progress?.Report(new SnapshotProgress("snapshot", 1, 2, "region/r.0.0.mca"));

            return Task.FromResult(CreateResult?.Invoke(instanceId) ?? Result<SnapshotManifest>.Ok(new SnapshotManifest(
                "1",
                CreatedSnapshotId,
                instanceId,
                "Test Instance",
                string.Empty,
                DateTimeOffset.UtcNow,
                SnapshotScope.Full,
                WorldName: null,
                IncludeRoots: [],
                ExcludeRoots: [],
                Files: [],
                TotalBytes: 0,
                Status: SnapshotStatus.Complete)));
        }

        public Task<Result<SnapshotVerification>> VerifyAsync(
            string instanceId,
            string snapshotId,
            CancellationToken cancellationToken = default)
        {
            VerifyCalls++;
            events.Add("snapshot.verify");
            LastVerifiedSnapshotId = snapshotId;
            var verification = Verification ?? new SnapshotVerification(snapshotId, true, 0, 0, 12, []);
            return Task.FromResult(Result<SnapshotVerification>.Ok(verification));
        }

        public Task<Result<SnapshotRestorePreview>> PreviewRestoreAsync(
            string instanceId,
            string snapshotId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SnapshotRestorePreview>.Fail(
                "snapshot.preview_required",
                "测试替身不提供恢复预览。"));

        public Task<Result<SnapshotRestoreResult>> RestoreAsync(
            string instanceId,
            string snapshotId,
            SnapshotRestoreOptions? options = null,
            IProgress<SnapshotProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            RestoreCalls.Add((instanceId, snapshotId));
            return Task.FromResult(RestoreResult ?? Result<SnapshotRestoreResult>.Ok(
                new SnapshotRestoreResult(snapshotId, "tx-restore", 3, 1, 0, "safety-snapshot", [])));
        }

        public Task<Result<IReadOnlyList<SnapshotManifest>>> ListAsync(
            string instanceId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<SnapshotManifest>>.Ok([]));

        public Task<Result<SnapshotManifest>> GetAsync(
            string instanceId,
            string snapshotId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<SnapshotDiffSummary>> DiffAsync(
            string instanceId,
            string snapshotId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> DeleteAsync(
            string instanceId,
            string snapshotId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<long>> PruneOrphansAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>确认弹窗替身：记录请求并返回预设结果（默认“确认”）。</summary>
    private sealed class FakeDialogEngine : IDialogEngine
    {
        public bool IsAvailable { get; set; } = true;

        public DialogOutcome Outcome { get; set; } = DialogOutcome.Primary;

        public List<DialogRequest> Requests { get; } = [];

        public DialogResult Show(DialogRequest request)
        {
            Requests.Add(request);
            return new DialogResult(Outcome);
        }

        public Task<DialogResult> ShowAsync(DialogRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new DialogResult(Outcome));
        }

        public bool CloseTop(DialogOutcome outcome) => false;
    }

    private sealed class FakeGameSessionService : IGameSessionService
    {
        public List<GameLogSession> Sessions { get; } = [];

        public GameLogSession? Get(string sessionId) =>
            Sessions.FirstOrDefault(session => session.SessionId == sessionId);

        public IReadOnlyList<GameLogSession> List() => Sessions.ToArray();

        public GameLogSession Create(SessionCreateRequest request) => throw new NotSupportedException();

        public void MarkState(string sessionId, GameSessionState state, string? detail = null)
        {
        }

        public void AttachProcess(
            string sessionId,
            int processId,
            DateTimeOffset processStartedAtUtc,
            string executablePath,
            string workingDirectory,
            string? captureHost = null,
            int? captureHostProcessId = null)
        {
        }

        public void RegisterArtifact(string sessionId, SessionArtifact artifact)
        {
        }

        public void SetCaptureFault(string sessionId, string fault)
        {
        }

        public void MarkCaptureDegraded(string sessionId, string reason)
        {
        }

        public void SetLogIsolation(string sessionId, string mode, string? fingerprint, string? warning)
        {
        }

        public void MarkCaptureHostLost(string sessionId, string reason)
        {
        }

        public void SetCaptureAccounting(
            string sessionId,
            string mode,
            long writtenBytes,
            long droppedBytes,
            string? warning = null)
        {
        }

        public void SetExitCode(string sessionId, int exitCode)
        {
        }

        public void AppendLaunchStage(string sessionId, LaunchStageEvent stage)
        {
        }

        public void SetLaunchJava(string sessionId, string? javaPath, string? javaVersion)
        {
        }

        public IReadOnlyList<SessionEvent> ReadEvents(string sessionId) => [];

        public SessionRecoveryReport Recover() => new(0, 0, 0, 0, []);
    }
}
