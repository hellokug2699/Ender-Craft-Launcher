// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.App.Dialogs;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels.Settings;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Deployment;
using Ecl.Download;
using Xunit;

namespace Ecl.App.Tests.Settings;

/// <summary>
/// 设置中心「扩展管理」页（settings-additions.md §3/§5/§7/§9）：
/// 真实安装记录与状态、只由显式操作读取的目录、依赖与 Core API 阻塞、
/// 禁停/移除/回滚的真实写入边界，以及不伪造权限清单或沙箱承诺。
/// </summary>
public sealed class AdditionsPageTests
{
    static AdditionsPageTests() => TestApplication.Ensure();

    [Fact]
    public void ActivatingThePageReadsOnlyLocalState()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha"));
        host.Service.Installed.Add(Installed("ecl.beta", enabled: false));

        host.Page.Activate();

        // 进入页面不请求目录、不发起网络：目录读取必须是显式操作。
        Assert.Equal(0, host.Service.CatalogCalls);
        Assert.Equal(2, host.Page.Installed.Count);
        Assert.Equal("已安装 2 个扩展", host.Page.InstalledCountText);
        Assert.False(host.Page.CanResetDefaults);
        Assert.Empty(host.Page.SearchEntries);
        Assert.False(host.Page.Highlight("ecl.alpha"));
    }

    [Fact]
    public void EmptyStateUsesConciseStatusMessages()
    {
        var host = new PageHost();
        host.Page.Activate();

        Assert.False(host.Page.HasInstalled);
        Assert.False(host.Page.HasAvailable);
        Assert.Contains("尚未安装任何扩展", host.Page.InstalledEmptyMessage);
        Assert.Equal("没有可安装的扩展。", host.Page.AvailableEmptyMessage);
        Assert.Contains("尚未读取官方扩展目录", host.Page.CatalogStatus);
    }

    [Fact]
    public async Task InstalledRowsUseCatalogNamesOnlyWhenTheCatalogProvidesThem()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha", version: "1.2.0"));
        host.Service.Catalog = Snapshot(Entry("ecl.alpha", name: "Alpha Toolkit", description: "Alpha purpose"));

        host.Page.Activate();
        Assert.Equal("ecl.alpha", Assert.Single(host.Page.Installed).Name);
        Assert.False(host.Page.Installed[0].HasDescription);

        await host.Page.CheckCatalogCommand.ExecuteAsync(null);

        var row = Assert.Single(host.Page.Installed);
        Assert.Equal("Alpha Toolkit", row.Name);
        Assert.Equal("Alpha purpose", row.Description);
        Assert.True(row.HasDescription);
        Assert.Equal("ecl.alpha", row.IdText);
        Assert.Equal("1.2.0", row.VersionText);
        Assert.Equal("功能扩展", row.TypeText);
        Assert.Contains("已启用", row.StatusText);
        Assert.Equal(AdditionRowState.Enabled, row.State);
    }

    [Fact]
    public async Task MissingRequiredDependenciesBlockEnablingWithoutWritingState()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha", enabled: false, dependencies: ["ecl.beta"]));
        host.Page.Activate();

        var row = Assert.Single(host.Page.Installed);
        Assert.Equal(AdditionRowState.MissingDependency, row.State);
        Assert.Contains("依赖缺失", row.StatusText);
        Assert.False(row.CanToggle);
        Assert.Contains("ecl.beta", row.EnableBlockedReason);

        // 启用被阻止时只报告真实原因，不写任何状态。
        await host.Page.ToggleEnabledCommand.ExecuteAsync(row);
        Assert.Empty(host.Service.EnabledRequests);
        Assert.Equal(row.EnableBlockedReason, host.Page.StatusMessage);
    }

    [Fact]
    public void CoreApiIncompatibleInstalledRecordsCannotBeEnabled()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha", enabled: false, coreMin: "2.0.0", coreMax: "3.0.0"));
        host.Page.Activate();

        var row = Assert.Single(host.Page.Installed);
        Assert.Equal(AdditionRowState.Incompatible, row.State);
        Assert.False(row.CanToggle);
        Assert.Contains("2.0.0", row.EnableBlockedReason);
        Assert.Contains("Core API", row.CompatibilityText);
    }

    [Fact]
    public async Task DisablingIsAllowedAndWritesOnlyTheEnabledFlag()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha"));
        host.Page.Activate();
        var row = Assert.Single(host.Page.Installed);

        await host.Page.ToggleEnabledCommand.ExecuteAsync(row);

        Assert.Equal(new[] { (AdditionId.Parse("ecl.alpha"), false) }, host.Service.EnabledRequests);
        Assert.False(Assert.Single(host.Page.Installed).IsEnabled);
        Assert.Contains("已禁用", host.Page.StatusMessage);
    }

    [Fact]
    public async Task RemovalIsBlockedWhileAnotherInstalledAdditionDependsOnIt()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.beta"));
        host.Service.Installed.Add(Installed("ecl.alpha", enabled: false, dependencies: ["ecl.beta"]));
        host.Page.Activate();

        var beta = host.Page.Installed.Single(row => row.IdText == "ecl.beta");
        Assert.False(beta.CanRemove);
        Assert.Contains("ecl.alpha", beta.RemoveBlockedReason);

        await host.Page.RemoveCommand.ExecuteAsync(beta);
        Assert.Equal(0, host.Service.UninstallCalls);
        Assert.Equal(beta.RemoveBlockedReason, host.Page.StatusMessage);
    }

    [Fact]
    public async Task RemovalConfirmsFirstAndCallsTheDomainUninstall()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha"));
        host.Page.Activate();
        var row = Assert.Single(host.Page.Installed);

        host.Dialogs.ConfirmResult = false;
        await host.Page.RemoveCommand.ExecuteAsync(row);
        Assert.Equal(0, host.Service.UninstallCalls);

        host.Dialogs.ConfirmResult = true;
        await host.Page.RemoveCommand.ExecuteAsync(row);
        Assert.Equal(1, host.Service.UninstallCalls);
        Assert.Empty(host.Page.Installed);
        Assert.Contains("已移除", host.Page.StatusMessage);
    }

    [Fact]
    public async Task RollbackIsOfferedOnlyWithAPreviousVersionAndConfirmsFirst()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha", previous: "0.9.0"));
        host.Page.Activate();
        var row = Assert.Single(host.Page.Installed);
        Assert.True(row.CanRollback);
        Assert.Contains("0.9.0", row.PreviousVersionText);

        host.Dialogs.ConfirmResult = false;
        await host.Page.RollbackCommand.ExecuteAsync(row);
        Assert.Equal(0, host.Service.RollbackCalls);

        host.Dialogs.ConfirmResult = true;
        await host.Page.RollbackCommand.ExecuteAsync(row);
        Assert.Equal(1, host.Service.RollbackCalls);
        Assert.Equal("0.9.0", Assert.Single(host.Page.Installed).VersionText);
    }

    [Fact]
    public void CorruptStateFileKeepsThePageReadOnly()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha"));
        host.Service.Corrupt = true;
        host.Service.CorruptError = "扩展状态文件损坏：unexpected end of JSON";
        host.Page.Activate();

        Assert.True(host.Page.IsStateCorrupt);
        Assert.Contains("unexpected end of JSON", host.Page.StateError);
        var row = Assert.Single(host.Page.Installed);
        Assert.False(row.CanToggle);
        Assert.False(row.CanRemove);
        Assert.Contains("状态文件损坏", row.EnableBlockedReason);
    }

    [Fact]
    public async Task CatalogIsReadOnlyOnExplicitCheckAndListsAddableEntries()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.installed"));
        host.Service.Catalog = Snapshot(
            Entry("ecl.installed", name: "Installed"),
            Entry("ecl.withdrawn", withdrawn: true),
            Entry(
                "ecl.alpha",
                name: "Alpha",
                description: "Alpha purpose",
                size: 3 * 1024 * 1024,
                dependencies: [Dependency("ecl.beta", "1.2.0")],
                platforms: ["windows"]),
            Entry("ecl.beta", name: "Beta", coreMax: "2.0.0"));

        host.Page.Activate();
        Assert.Empty(host.Page.Available);

        await host.Page.CheckCatalogCommand.ExecuteAsync(null);

        Assert.Equal(1, host.Service.CatalogCalls);
        // 已安装与已撤回的条目不会出现在“可安装”列表里。
        Assert.Equal(["ecl.alpha", "ecl.beta"], host.Page.Available.Select(row => row.IdText));
        var alpha = host.Page.Available.Single(row => row.IdText == "ecl.alpha");
        Assert.Equal("Alpha", alpha.Name);
        Assert.Equal("3 MB", alpha.SizeText);
        Assert.Contains("ecl.beta 1.2.0+", alpha.DependenciesText);
        Assert.Contains("1.0.0", alpha.CompatibilityText);
        Assert.Contains("windows", alpha.PlatformsText);
        Assert.Contains("签名验证", host.Page.CatalogStatus);
        Assert.Contains("2 个", host.Page.AvailableCountText);
    }

    [Fact]
    public async Task CatalogFailuresKeepTheRealReasonInsteadOfAnEmptyCatalog()
    {
        var host = new PageHost();
        host.Service.CatalogError = new EclError(
            "additions.catalog_not_configured",
            "当前版本没有内置官方扩展目录，也没有配置目录地址。");

        await host.Page.CheckCatalogCommand.ExecuteAsync(null);

        Assert.Empty(host.Page.Available);
        // 已知错误码走本地化文案；不会显示为“目录为空”。
        Assert.Contains("尚未配置扩展目录", host.Page.CatalogStatus);
        Assert.DoesNotContain("目录中没有可安装", host.Page.CatalogStatus);
    }

    [Fact]
    public async Task OfficialAdditionsCatalogDefaultsToDedicatedAdditionsRepoAndSupportsUpdateAll()
    {
        Assert.Contains("Ender-Craft-Launcher-Additions", AdditionCatalogDefaults.OfficialCatalogUrl, StringComparison.Ordinal);
        Assert.Contains("Ender-Craft-Launcher-Additions", AdditionCatalogDefaults.OfficialReleaseDownloadBaseUrl, StringComparison.Ordinal);

        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha", version: "1.0.0"));
        host.Service.Catalog = Snapshot(Entry("ecl.alpha", name: "Alpha", version: "1.2.0"));
        host.Page.Activate();

        await host.Page.CheckCatalogCommand.ExecuteAsync(null);
        Assert.True(host.Page.HasUpdatableAdditions);

        await host.Page.PlanUpdateAllCommand.ExecuteAsync(null);
        Assert.True(host.Page.HasPlan);
        Assert.Contains("Alpha", host.Page.Plan!.Items[0].Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CachedCatalogIsMarkedAsPossiblyOutdated()
    {
        var host = new PageHost();
        host.Service.Catalog = CachedSnapshot(
            Entry("ecl.alpha", name: "Alpha"),
            "使用本地缓存的扩展目录。");

        await host.Page.CheckCatalogCommand.ExecuteAsync(null);

        Assert.Contains("缓存", host.Page.CatalogStatus);
        Assert.Contains("使用本地缓存的扩展目录", host.Page.CatalogStatus);
    }

    [Fact]
    public async Task PlanPreviewShowsRealEntriesAndRequiresConfirmationBeforeInstalling()
    {
        var host = new PageHost();
        host.Service.Catalog = Snapshot(Entry("ecl.alpha", name: "Alpha", size: 4096));

        await host.Page.CheckCatalogCommand.ExecuteAsync(null);
        await host.Page.PlanCommand.ExecuteAsync("ecl.alpha");

        Assert.NotNull(host.Page.Plan);
        var item = Assert.Single(host.Page.Plan!.Items);
        Assert.Equal("安装", item.KindText);
        Assert.Equal("Alpha", item.Title);
        Assert.Equal("4 KB", item.SizeText);
        Assert.Equal("将安装 1 个、更新 0 个扩展。", host.Page.Plan.SummaryText);
        Assert.Equal(0, host.Service.ApplyCalls);

        host.Dialogs.ConfirmResult = false;
        await host.Page.ConfirmPlanCommand.ExecuteAsync(null);
        Assert.Equal(0, host.Service.ApplyCalls);
        Assert.Contains("已取消", host.Page.StatusMessage);

        host.Dialogs.ConfirmResult = true;
        await host.Page.ConfirmPlanCommand.ExecuteAsync(null);
        Assert.Equal(1, host.Service.ApplyCalls);
        Assert.Null(host.Page.Plan);
        Assert.Equal("Alpha", Assert.Single(host.Page.Installed).Name);
        Assert.Contains("已完成安装或更新", host.Page.StatusMessage);
    }

    [Fact]
    public async Task PlanRequiresTheCatalogAndReportsAlreadyCurrentTargets()
    {
        var host = new PageHost();
        await host.Page.PlanCommand.ExecuteAsync("ecl.alpha");
        Assert.Contains("检查目录更新", host.Page.StatusMessage);
        Assert.Equal(0, host.Service.PlanCalls);

        host.Service.Catalog = Snapshot(Entry("ecl.alpha", version: "1.0.0"));
        host.Service.Installed.Add(Installed("ecl.alpha", version: "1.0.0"));
        await host.Page.CheckCatalogCommand.ExecuteAsync(null);
        await host.Page.PlanCommand.ExecuteAsync("ecl.alpha");

        Assert.Null(host.Page.Plan);
        Assert.Contains("已安装且无需更新", host.Page.StatusMessage);
    }

    [Fact]
    public async Task UpdatesAreOfferedWhenTheCatalogHasANewerVersion()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha", version: "1.0.0"));
        host.Service.Catalog = Snapshot(Entry("ecl.alpha", version: "1.1.0", name: "Alpha"));

        await host.Page.CheckCatalogCommand.ExecuteAsync(null);

        var row = Assert.Single(host.Page.Installed);
        Assert.True(row.HasUpdate);
        Assert.True(row.CanUpdate);
        Assert.Contains("1.1.0", row.UpdateText);

        await host.Page.PlanCommand.ExecuteAsync("ecl.alpha");
        Assert.Equal("更新", Assert.Single(host.Page.Plan!.Items).KindText);
    }

    [Fact]
    public async Task SearchAndStatusFiltersOnlyNarrowTheInstalledTable()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha", enabled: true));
        host.Service.Installed.Add(Installed("ecl.beta", enabled: false));
        host.Service.Catalog = Snapshot(Entry("ecl.available", name: "Gamma"));
        await host.Page.CheckCatalogCommand.ExecuteAsync(null);
        host.Page.Activate();

        host.Page.FilterText = "alpha";
        Assert.Equal(["ecl.alpha"], host.Page.Installed.Select(row => row.IdText));
        Assert.Single(host.Page.Available);

        host.Page.FilterText = string.Empty;
        host.Page.SelectedStatusFilter = host.Page.StatusFilters.Single(
            filter => filter.Value == AdditionStatusFilterValues.Disabled);
        Assert.Equal(["ecl.beta"], host.Page.Installed.Select(row => row.IdText));

        host.Page.SelectedStatusFilter = host.Page.StatusFilters.Single(
            filter => filter.Value == AdditionStatusFilterValues.MissingDependency);
        Assert.Empty(host.Page.Installed);
        Assert.True(host.Page.IsInstalledFilteredEmpty);
        Assert.Contains("没有符合", host.Page.InstalledFilteredEmptyMessage);
    }

    [Fact]
    public async Task DomainFailuresAreReportedInsteadOfSuccess()
    {
        var host = new PageHost();
        host.Service.Installed.Add(Installed("ecl.alpha"));
        host.Service.SetEnabledError = new EclError("additions.state_write_failed", "写入扩展状态失败。");
        host.Page.Activate();

        await host.Page.ToggleEnabledCommand.ExecuteAsync(Assert.Single(host.Page.Installed));

        Assert.Equal("写入扩展状态失败。", host.Page.StatusMessage);
        Assert.True(Assert.Single(host.Page.Installed).IsEnabled);
    }

    [Fact]
    public void InstallationNoteReflectsImplementedConsentAndIsolationBoundaries()
    {
        var host = new PageHost();
        host.Page.Activate();

        Assert.Equal(4, host.Page.Boundaries.Items.Count);
        Assert.Contains("自身数据目录", host.Page.Boundaries.Items[0].Reason);
        Assert.DoesNotContain("ADR", host.Page.Boundaries.Items[0].Reason, StringComparison.Ordinal);
        Assert.Contains("沙箱", host.Page.Boundaries.Items[1].Title);
        Assert.Contains("独立宿主进程", host.Page.Boundaries.Items[1].Reason);
        Assert.Contains("不是操作系统级沙箱", host.Page.Boundaries.Items[1].Reason);
        Assert.Contains("HTTPS", host.Page.Boundaries.Items[2].Reason);
        Assert.DoesNotContain("ADR", host.Page.Boundaries.Items[2].Reason, StringComparison.Ordinal);
        Assert.Contains("发布者", host.Page.Boundaries.Items[3].Title);
        Assert.Contains("keyId", host.Page.Boundaries.Items[3].Reason);

        Assert.Contains("逐项授权弹窗", host.Page.AuthorizationNote);
        Assert.Contains("5 秒", host.Page.AuthorizationNote);
    }

    [Fact]
    public async Task ConsentDialogIsRequiredBeforeApplyingAPlanWithNewCapabilities()
    {
        var host = new PageHost();
        var entry = Entry("ecl.alpha", name: "Alpha");
        host.Service.Catalog = Snapshot(entry);
        host.Service.ConsentPrompt = new AdditionConsentPrompt(
        [
            new AdditionConsentPromptEntry(
                entry,
                "ecl-additions",
                SignatureVerified: true,
                IsUpdate: false,
                RequiresAuthorization: true,
                [
                    new AdditionCapabilityPrompt(
                        AdditionCapabilityCatalog.Supported[0],
                        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: true),
                        AlreadyGranted: false),
                ]),
        ]);
        await host.Page.CheckCatalogCommand.ExecuteAsync(null);
        await host.Page.PlanCommand.ExecuteAsync("ecl.alpha");

        // 用户拒绝或关闭授权弹窗：不执行安装。
        host.DialogEngine.Result = new DialogResult(DialogOutcome.Cancel);
        await host.Page.ConfirmPlanCommand.ExecuteAsync(null);
        Assert.Equal(0, host.Service.ApplyCalls);
        Assert.Contains("已取消", host.Page.StatusMessage);
        Assert.IsType<Ecl.App.Dialogs.ViewModels.AdditionConsentDialogViewModel>(host.DialogEngine.LastRequest!.Content);

        // 用户完成逐项授权后点击允许：把明确选择传给领域服务。
        var decision = new AdditionConsentDecision(
            [entry.Id],
            [new AdditionCapabilityApproval(entry.Id, AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: true)],
            DateTimeOffset.UtcNow);
        host.DialogEngine.Result = new DialogResult(DialogOutcome.Primary, decision);
        await host.Page.ConfirmPlanCommand.ExecuteAsync(null);

        Assert.Equal(1, host.Service.ApplyCalls);
        Assert.Same(decision, host.Service.LastDecision);
        Assert.Contains("已完成安装", host.Page.StatusMessage);
    }

    [Fact]
    public async Task PermissionsDialogShowsStatesAndRevokesThroughDomainService()
    {
        var host = new PageHost();
        var entry = Entry("ecl.alpha", name: "Alpha");
        host.Service.Catalog = Snapshot(entry);
        host.Service.Installed.Add(Installed("ecl.alpha"));
        host.Service.CapabilityStates.Add(new AdditionCapabilityState(
            AdditionCapabilityCatalog.Supported[0],
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
            Granted: true,
            DateTimeOffset.Parse("2026-12-26T10:00:00Z", CultureInfo.InvariantCulture)));
        await host.Page.CheckCatalogCommand.ExecuteAsync(null);
        host.Page.Activate();

        var row = Assert.Single(host.Page.Installed);
        host.DialogEngine.Result = new DialogResult(DialogOutcome.Secondary);

        await host.Page.ShowPermissionsCommand.ExecuteAsync(row);

        var permissions = Assert.IsType<Ecl.App.Dialogs.ViewModels.AdditionPermissionsDialogViewModel>(
            host.DialogEngine.LastRequest!.Content);
        await permissions.LoadAsync();
        var capability = Assert.Single(permissions.Capabilities);
        Assert.True(capability.IsGranted);
        Assert.Contains("已授予", capability.StatusText);

        await permissions.ToggleCommand.ExecuteAsync(capability);
        Assert.Equal([(AdditionId.Parse("ecl.alpha"), AdditionCapabilityCatalog.SelfDataRead)], host.Service.RevokedCapabilities);
        Assert.False(Assert.Single(permissions.Capabilities).IsGranted);
    }

    [Fact]
    public void StatusFilterOptionsExposeLocalizedNamesToAutomation()
    {
        var host = new PageHost();

        Assert.All(host.Page.StatusFilters, filter => Assert.Equal(filter.DisplayName, filter.ToString()));
        Assert.Equal("全部状态", host.Page.StatusFilters[0].DisplayName);
    }

    [Fact]
    public async Task PromptBannerShowsBeforeCatalogReadAndLocalImportEnforcesTierBAndTierCFlows()
    {
        var host = new PageHost();
        host.Page.Activate();
        Assert.True(host.Page.ShowCatalogPromptBanner);

        // B 档（本地 .zip 命中已签名目录 SHA-256，无新增能力）：确认后直接安装。
        var tierBEntry = Entry("ecl.tier-b-demo", version: "1.0.0", name: "Tier B Demo");
        var tierBPrompt = new AdditionConsentPrompt(
        [
            new AdditionConsentPromptEntry(
                tierBEntry,
                "ecl-additions",
                SignatureVerified: true,
                IsUpdate: false,
                RequiresAuthorization: false,
                Capabilities: []),
        ]);
        const string tierBZip = "C:\\fake\\ecl.tier-b-demo-1.0.0.zip";
        host.Dialogs.PickedOpenFiles = [tierBZip];
        host.Dialogs.ConfirmResult = true;
        host.Service.LocalInspections[tierBZip] = Result<LocalAdditionPackageInspection>.Ok(
            new LocalAdditionPackageInspection(
                tierBZip,
                tierBEntry,
                "ecl-additions",
                SignatureVerified: true,
                IsUpdate: false,
                tierBPrompt,
                AdditionInstallVerificationMode.LocalPackageCatalogVerified));

        await host.Page.ImportLocalPackageCommand.ExecuteAsync(null);
        Assert.Equal(1, host.Service.LocalInstallCalls);
        Assert.Single(host.Page.Installed, row => row.IdText == "ecl.tier-b-demo");

        // C 档（离线未验签，即使 0 能力）：强制弹出带 5 秒倒计时的风险警示弹窗。
        var tierCEntry = Entry("ecl.tier-c-demo", version: "1.0.0", name: "Tier C Demo");
        var tierCPrompt = new AdditionConsentPrompt(
        [
            new AdditionConsentPromptEntry(
                tierCEntry,
                "local-import",
                SignatureVerified: false,
                IsUpdate: false,
                RequiresAuthorization: true,
                Capabilities: []),
        ]);
        const string tierCZip = "C:\\fake\\ecl.tier-c-demo-1.0.0.zip";
        host.Dialogs.PickedOpenFiles = [tierCZip];
        host.Service.LocalInspections[tierCZip] = Result<LocalAdditionPackageInspection>.Ok(
            new LocalAdditionPackageInspection(
                tierCZip,
                tierCEntry,
                "local-import",
                SignatureVerified: false,
                IsUpdate: false,
                tierCPrompt,
                AdditionInstallVerificationMode.OfflineUnverified));
        var tierCDecision = new AdditionConsentDecision([tierCEntry.Id], [], DateTimeOffset.UtcNow);
        host.DialogEngine.Result = new DialogResult(DialogOutcome.Primary, tierCDecision);

        await host.Page.ImportLocalPackageCommand.ExecuteAsync(null);

        var consentVm = Assert.IsType<Ecl.App.Dialogs.ViewModels.AdditionConsentDialogViewModel>(host.DialogEngine.LastRequest!.Content);
        Assert.True(consentVm.IsOfflineUnverified);
        Assert.Equal(5, consentVm.SecondsRemaining);
        Assert.Contains("已知风险，继续安装（5s）", consentVm.ApproveText);
        Assert.Equal(2, host.Service.LocalInstallCalls);
        Assert.Single(host.Page.Installed, row => row.IdText == "ecl.tier-c-demo");
    }

    [Fact]
    public async Task AdditionsServiceInstallsLocalZipOfflineAndFallsBackToBundledSignedCatalog()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-offline-additions-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var service = new AdditionsService(
                new AppPaths(tempRoot),
                new FailingDownloadService(),
                new FailingHttpClientProvider());

            // 1. 离线回退到随程序附带的签名官方扩展目录（包含 25 个官方扩展）
            var catalogResult = await service.GetCatalogAsync(refresh: true);
            Assert.True(catalogResult.IsSuccess, catalogResult.Error?.Message);
            Assert.True(catalogResult.Value!.FromCache);
            Assert.True(catalogResult.Value.Catalog.Additions.Count >= 25);

            // 2. 纯离线解析并安装本地 .zip 扩展包（无需联网，完整校验 addition.json 与逐文件 SHA-256）
            var payloadBytes = Encoding.UTF8.GetBytes("offline-addition-assembly-stub");
            var payloadHash = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
            var manifestJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                id = "ecl.offline-local",
                version = "1.0.0",
                entryAssembly = "Ecl.OfflineLocal.dll",
                files = new[]
                {
                    new { path = "Ecl.OfflineLocal.dll", size = payloadBytes.Length, sha256 = payloadHash },
                },
                capabilities = new[]
                {
                    new { id = AdditionCapabilityCatalog.SelfDataRead, version = "1.0.0", required = true },
                },
            });

            var zipPath = Path.Combine(service.GetImportsDirectory(), "ecl.offline-local-1.0.0.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("addition.json").Open(), new UTF8Encoding(false)))
                {
                    writer.Write(manifestJson);
                }

                using var payloadStream = archive.CreateEntry("Ecl.OfflineLocal.dll").Open();
                payloadStream.Write(payloadBytes, 0, payloadBytes.Length);
            }

            var inspected = await service.InspectLocalPackageAsync(zipPath);
            Assert.True(inspected.IsSuccess, inspected.Error?.Message);
            Assert.Equal("ecl.offline-local", inspected.Value!.Entry.Id.Value);
            Assert.False(inspected.Value.SignatureVerified);
            Assert.Equal(AdditionInstallVerificationMode.OfflineUnverified, inspected.Value.VerificationMode);
            Assert.True(inspected.Value.ConsentPrompt.RequiresConsent);

            var stateChangedFired = false;
            service.StateChanged += (_, _) => stateChangedFired = true;
            var decision = new AdditionConsentDecision(
                [inspected.Value.Entry.Id],
                [new AdditionCapabilityApproval(inspected.Value.Entry.Id, AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: true)],
                DateTimeOffset.UtcNow);
            var installed = await service.InstallLocalPackageAsync(inspected.Value, decision);
            Assert.True(installed.IsSuccess, installed.Error?.Message);
            Assert.True(stateChangedFired);
            Assert.True(File.Exists(Path.Combine(installed.Value!.Directory, "Ecl.OfflineLocal.dll")));
            Assert.Contains(service.LoadState().Document.Additions, item => item.Id.Value == "ecl.offline-local" && item.Enabled);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void InstallDataMigrationCopiesLegacyDataAndRewritesInstalledAdditionPaths()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-legacy-migrate-{Guid.NewGuid():N}");
        var legacyRoot = Path.Combine(tempRoot, "legacy-localappdata");
        var installRoot = Path.Combine(tempRoot, "install-root");
        var versionDir = Path.Combine(installRoot, "versions", "0.9.4");
        Directory.CreateDirectory(Path.Combine(legacyRoot, "config"));
        Directory.CreateDirectory(Path.Combine(legacyRoot, "additions", "packages", "ecl.demo", "1.0.0"));
        Directory.CreateDirectory(versionDir);

        try
        {
            File.WriteAllText(Path.Combine(installRoot, "current.json"), "{}");
            File.WriteAllText(Path.Combine(legacyRoot, "config", "global.json"), """{"launcher.language":"zh-CN"}""");
            File.WriteAllText(
                Path.Combine(legacyRoot, "additions", "packages", "ecl.demo", "1.0.0", "Ecl.Demo.dll"),
                "demo-dll");

            var legacyRecordDir = Path.Combine(legacyRoot, "additions", "packages", "ecl.demo", "1.0.0");
            var legacyStore = new AdditionStateStore(Path.Combine(legacyRoot, "additions", "installed.json"));
            var saveResult = legacyStore.Save(new InstalledAdditionsDocument
            {
                Additions =
                [
                    new InstalledAddition(
                        AdditionId.Parse("ecl.demo"),
                        AdditionType.Feature,
                        ReleaseVersion.Parse("1.0.0"),
                        legacyRecordDir,
                        "Ecl.Demo.dll",
                        Enabled: true,
                        DataSchemaVersion: null,
                        Files: [],
                        DateTimeOffset.UtcNow),
                ],
            });
            Assert.True(saveResult.IsSuccess);

            var installedPaths = AppPaths.Create(baseDirectory: versionDir);
            Assert.Equal(Path.Combine(installRoot, "data"), installedPaths.Root);
            Assert.Equal(Path.Combine(installRoot, "additions"), installedPaths.AdditionsDirectory);

            var migrated = InstallDataMigration.MigrateLegacyIfNeeded(installedPaths, legacyRoot);
            Assert.True(migrated);
            Assert.True(File.Exists(Path.Combine(installedPaths.Root, "config", "global.json")));
            Assert.True(File.Exists(Path.Combine(installedPaths.AdditionsDirectory, "packages", "ecl.demo", "1.0.0", "Ecl.Demo.dll")));

            var migratedState = new AdditionStateStore(Path.Combine(installedPaths.AdditionsDirectory, "installed.json")).Load();
            Assert.False(migratedState.IsCorrupt);
            var migratedRecord = Assert.Single(migratedState.Document.Additions);
            Assert.Equal(
                Path.GetFullPath(Path.Combine(installedPaths.AdditionsDirectory, "packages", "ecl.demo", "1.0.0")),
                Path.GetFullPath(migratedRecord.Directory));

            // 写入迁移标记后，第二次启动不再重复迁移。
            Assert.False(InstallDataMigration.MigrateLegacyIfNeeded(installedPaths, legacyRoot));
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task InspectLocalPackageRejectsTamperedKnownOfficialVersionInsteadOfDowngradingToTierC()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-tampered-zip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var service = new AdditionsService(
                new AppPaths(tempRoot),
                new FailingDownloadService(),
                new FailingHttpClientProvider());

            // 从随程序附带的已签名官方目录中取一条已收录扩展，构造同 ID 同版本但内容被篡改的 .zip。
            var catalog = await service.GetCatalogAsync(refresh: true);
            Assert.True(catalog.IsSuccess);
            var targetEntry = catalog.Value!.Catalog.Additions.First(item => item.Type == AdditionType.Data);

            var tamperedBytes = Encoding.UTF8.GetBytes("tampered-data-payload");
            var tamperedHash = Convert.ToHexString(SHA256.HashData(tamperedBytes)).ToLowerInvariant();
            var manifestJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                id = targetEntry.Id.Value,
                version = targetEntry.Version.ToString(),
                dataSchemaVersion = targetEntry.DataSchemaVersion ?? 1,
                files = new[]
                {
                    new { path = "data.json", size = tamperedBytes.Length, sha256 = tamperedHash },
                },
            });

            var zipPath = Path.Combine(service.GetImportsDirectory(), $"{targetEntry.Id.Value}-{targetEntry.Version}.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("addition.json").Open(), new UTF8Encoding(false)))
                {
                    writer.Write(manifestJson);
                }

                using var payloadStream = archive.CreateEntry("data.json").Open();
                payloadStream.Write(tamperedBytes, 0, tamperedBytes.Length);
            }

            var inspected = await service.InspectLocalPackageAsync(zipPath);
            Assert.False(inspected.IsSuccess);
            Assert.Equal("additions.local_package_hash_mismatch", inspected.Error?.Code);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static InstalledAddition Installed(
        string id,
        string version = "1.0.0",
        bool enabled = true,
        string[]? dependencies = null,
        string? coreMin = null,
        string? coreMax = null,
        string? previous = null,
        AdditionType type = AdditionType.Feature) =>
        new(
            AdditionId.Parse(id),
            type,
            ReleaseVersion.Parse(version),
            Path.Combine(Path.GetTempPath(), "ecl-additions-tests", id, version),
            "Ecl.TestAddition.dll",
            enabled,
            DataSchemaVersion: 1,
            Files: [],
            DateTimeOffset.Parse("2026-11-01T10:00:00Z", CultureInfo.InvariantCulture),
            previous is null ? null : ReleaseVersion.Parse(previous))
        {
            Dependencies = dependencies?.Select(AdditionId.Parse).ToArray() ?? [],
            CoreApiMin = coreMin is null ? null : ReleaseVersion.Parse(coreMin),
            CoreApiMax = coreMax is null ? null : ReleaseVersion.Parse(coreMax),
        };

    private static AdditionEntry Entry(
        string id,
        string version = "1.0.0",
        string? name = null,
        string? description = null,
        long size = 2048,
        IReadOnlyList<AdditionDependency>? dependencies = null,
        string coreMin = "1.0.0",
        string coreMax = "9.9.9",
        IReadOnlyList<string>? platforms = null,
        bool withdrawn = false) =>
        new(
            AdditionId.Parse(id),
            AdditionType.Feature,
            name ?? id,
            description ?? "test addition",
            ReleaseVersion.Parse(version),
            new AdditionPackage($"https://example.invalid/{id}-{version}.zip", size, new string('a', 64)),
            new AdditionCoreApiRange(ReleaseVersion.Parse(coreMin), ReleaseVersion.Parse(coreMax)),
            dependencies ?? [],
            [],
            DataSchemaVersion: null,
            platforms ?? [],
            withdrawn);

    private static AdditionDependency Dependency(string id, string minVersion) =>
        new(AdditionId.Parse(id), ReleaseVersion.Parse(minVersion));

    private static AdditionCatalogSnapshot Snapshot(params AdditionEntry[] entries) =>
        BuildSnapshot(entries, fromCache: false, warnings: []);

    private static AdditionCatalogSnapshot CachedSnapshot(AdditionEntry entry, params string[] warnings) =>
        BuildSnapshot([entry], fromCache: true, warnings);

    private static AdditionCatalogSnapshot BuildSnapshot(
        AdditionEntry[] entries,
        bool fromCache,
        IReadOnlyList<string> warnings) =>
        new(
            new AdditionCatalog(
                AdditionCatalogParser.CurrentSchemaVersion,
                AdditionCoreApi.Version,
                entries),
            fromCache,
            DateTimeOffset.UtcNow,
            warnings);

    private sealed class PageHost
    {
        public PageHost()
        {
            Dialogs = new FakeDialogService();
            Service = new FakeAdditionsService();
            DialogEngine = new FakeDialogEngine();
            Page = new SettingsAdditionsPageViewModel(
                Service,
                Dialogs,
                new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN")),
                DialogEngine);
        }

        public FakeDialogService Dialogs { get; }

        public FakeDialogEngine DialogEngine { get; }

        public FakeAdditionsService Service { get; }

        public SettingsAdditionsPageViewModel Page { get; }
    }


    private sealed class FakeDialogEngine : Ecl.App.Dialogs.IDialogEngine
    {
        public bool IsAvailable { get; set; } = true;

        public Ecl.App.Dialogs.DialogRequest? LastRequest { get; private set; }

        public Ecl.App.Dialogs.DialogResult Result { get; set; } = new(Ecl.App.Dialogs.DialogOutcome.Cancel);

        public Ecl.App.Dialogs.DialogResult Show(Ecl.App.Dialogs.DialogRequest request)
        {
            LastRequest = request;
            return Result;
        }

        public Task<Ecl.App.Dialogs.DialogResult> ShowAsync(
            Ecl.App.Dialogs.DialogRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(Result);
        }

        public bool CloseTop(Ecl.App.Dialogs.DialogOutcome outcome) => false;
    }

    private sealed class FakeDialogService : IDialogService
    {
        public bool ConfirmResult { get; set; } = true;

        public bool Confirm(
            string title,
            string message,
            string? acknowledgementToken = null,
            ConfirmationKind kind = ConfirmationKind.Mandatory) => ConfirmResult;

        public InstanceDeletionChoice ChooseInstanceDeletion(
            string title,
            string message,
            bool canDeleteManagedData) => InstanceDeletionChoice.Cancel;

        public void ShowInfo(string title, string message)
        {
        }

        public void ShowError(string title, string message)
        {
        }

        public IReadOnlyList<string> PickedOpenFiles { get; set; } = [];

        public string? PickOpenFile(string title, string filter) => null;

        public IReadOnlyList<string> PickOpenFiles(string title, string filter) => PickedOpenFiles;

        public string? PickSaveFile(string title, string filter, string? defaultFileName = null) => null;

        public string? PickFolder(string title) => null;

        public bool OpenUrl(string url) => false;
    }

    private sealed class FailingDownloadService : IDownloadService
    {
        public Task<DownloadBatchResult> DownloadAsync(
            IReadOnlyList<DownloadRequest> requests,
            IProgress<DownloadProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Offline test: download disabled.");

        public Task<string> DownloadTextAsync(
            IReadOnlyList<Uri> urls,
            string? expectedHash = null,
            long? expectedSize = null,
            HashingAlgorithm algorithm = HashingAlgorithm.Sha1,
            CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Offline test: download disabled.");
    }

    private sealed class FailingHttpClientProvider : IHttpClientProvider
    {
        public HttpClient CreateClient() => new(new OfflineHandler());

        private sealed class OfflineHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                throw new HttpRequestException("Offline test: network unreachable.");
        }
    }
}
