// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.App.Services.Updates;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Localization;
using Xunit;

namespace Ecl.App.Tests.About;

/// <summary>
/// 关于页面（hints/ui/pages/about.md）：版本/频道/架构来自真实构建信息；更新检查只把
/// <see cref="IUpdateCheckService"/> 的真实结论映射成文案；项目协作保持原生项目中心语义；
/// 外部链接与第三方许可证文本的失败路径可观察。
/// </summary>
public sealed class AboutPageTests
{
    [Fact]
    public void VersionAndChannelComeFromRealBuildMetadata()
    {
        var host = new Host();

        Assert.Equal(BuildInfo.Version, host.Page.VersionText);
        Assert.False(string.IsNullOrWhiteSpace(host.Page.ArchitectureText));
        Assert.Contains("Stable", host.Page.ChannelText);
        Assert.Contains("main", host.Page.ChannelText);
        Assert.Contains("尚未检查更新", host.Page.UpdateStatusText);
        Assert.True(host.Page.CanCheckForUpdates);
        Assert.True(host.Page.IsUpdateCheckButtonEnabled);
    }

    [Fact]
    public void ChannelAliasIsShownFromTheConfiguredSetting()
    {
        var host = new Host();
        host.Settings.Values["launcher.updateChannel"] = "dev";

        host.Page.Activate();

        Assert.Contains("Beta", host.Page.ChannelText);
        Assert.Contains("dev", host.Page.ChannelText);
    }

    [Fact]
    public async Task DisabledAutoCheckStillAllowsManualCheckAndDisablesAutoSubOptions()
    {
        var host = new Host();
        host.Settings.Values["launcher.checkUpdates"] = "false";
        host.Page.Activate();

        Assert.False(host.Page.AutoCheckUpdates);
        Assert.False(host.Page.CanEditAutoUpdateOptions);
        Assert.True(host.Page.IsUpdateCheckButtonEnabled);
        Assert.Contains("关闭", host.Page.UpdateStatusText);

        host.Updates.Reports.Enqueue(new UpdateCheckReport(
            UpdateCheckOutcome.UpToDate,
            "main",
            "0.9.4",
            "0.9.4",
            null,
            null,
            null,
            null));
        await host.Page.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Equal(1, host.Updates.Calls);
        Assert.Contains("最新", host.Page.UpdateStatusText);
    }

    [Fact]
    public void WindowsUpdateSettingsPersistChannelAutoCheckAutoUpdateAndInterval()
    {
        var host = new Host();
        host.Settings.Values["launcher.updateChannel"] = "stable";
        host.Page.Activate();

        Assert.Equal("main", host.Page.SelectedUpdateChannel!.Value);

        host.Page.SelectedUpdateChannel = host.Page.UpdateChannelChoices.Single(c => c.Value == "nightly");
        Assert.Equal("nightly", host.Settings.Values["launcher.updateChannel"]);

        host.Page.AutoInstallUpdates = true;
        Assert.Equal("true", host.Settings.Values[LauncherKeys.AutoUpdate]);

        host.Page.SelectedUpdateInterval = host.Page.UpdateIntervalChoices.Single(c => c.Value == LauncherKeys.UpdateCheckIntervals.Weekly);
        Assert.Equal(LauncherKeys.UpdateCheckIntervals.Weekly, host.Settings.Values[LauncherKeys.UpdateCheckInterval]);
    }

    [Fact]
    public async Task AvailableUpdateShowsReleaseNotesAndSupportsInAppInstallAndRestart()
    {
        var appUpdate = new FakeAppUpdateService();
        var host = new Host(appUpdate);
        host.Updates.Reports.Enqueue(new UpdateCheckReport(
            UpdateCheckOutcome.UpdateAvailable,
            "dev",
            "0.9.4",
            "0.9.5",
            "release notes",
            DateTimeOffset.Parse("2026-11-15T00:00:00Z", CultureInfo.InvariantCulture),
            null,
            null));

        await host.Page.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Equal(1, host.Updates.Calls);
        Assert.Contains("0.9.5", host.Page.UpdateStatusText);
        Assert.Contains("Beta", host.Page.UpdateStatusText);
        Assert.True(host.Page.HasUpdateDetail);
        Assert.Contains("release notes", host.Page.UpdateDetailText);
        Assert.True(host.Page.CanInstallUpdate);

        await host.Page.InstallUpdateCommand.ExecuteAsync(null);
        Assert.Equal(1, appUpdate.InstallCalls);
        Assert.True(host.Page.IsRestartPending);
        Assert.False(host.Page.CanInstallUpdate);

        host.Page.RestartToApplyUpdateCommand.Execute(null);
        Assert.Equal(1, appUpdate.RestartCalls);
    }

    [Fact]
    public async Task LatestVersionIsReportedAsSuch()
    {
        var host = new Host();
        host.Updates.Reports.Enqueue(new UpdateCheckReport(
            UpdateCheckOutcome.UpToDate,
            "main",
            "0.8.0",
            "0.8.0",
            null,
            null,
            null,
            null));

        await host.Page.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Contains("最新", host.Page.UpdateStatusText);
        Assert.False(host.Page.HasUpdateDetail);
    }

    [Fact]
    public async Task UnavailableCheckOffersARetryWithoutExposingUpdateSourceInternals()
    {
        var host = new Host();
        host.Updates.Reports.Enqueue(new UpdateCheckReport(
            UpdateCheckOutcome.Unavailable,
            "main",
            "0.8.0",
            null,
            null,
            null,
            "update.feed_not_configured",
            "未配置更新源。"));

        await host.Page.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Contains("未配置更新源", host.Page.UpdateStatusText);
        Assert.Contains("稍后重试", host.Page.UpdateDetailText);
        Assert.DoesNotContain("ECL_UPDATE_FEED", host.Page.UpdateDetailText, StringComparison.Ordinal);
        Assert.True(host.Page.CanCheckForUpdates);
        Assert.True(host.Page.IsUpdateCheckButtonEnabled);
    }

    [Fact]
    public async Task FailedCheckKeepsTheFailureReasonVisible()
    {
        var host = new Host();
        host.Updates.Reports.Enqueue(new UpdateCheckReport(
            UpdateCheckOutcome.Failed,
            "main",
            "0.8.0",
            null,
            null,
            null,
            "update.check_failed",
            "网络不可达"));

        await host.Page.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Contains("网络不可达", host.Page.UpdateStatusText);
        Assert.True(host.Page.IsUpdateCheckButtonEnabled);
    }

    [Fact]
    public void ProjectCenterStateFollowsRealAdditionRecords()
    {
        var host = new Host();
        Assert.Contains("未安装", host.Page.ProjectCenterStatusText);

        host.Service.Installed.Add(Installed("ecl.github-project-center", enabled: true));
        host.Page.Activate();
        Assert.Contains("已启用", host.Page.ProjectCenterStatusText);

        host.Service.Installed[0] = Installed("ecl.github-project-center", enabled: false);
        host.Page.Activate();
        Assert.Contains("已禁用", host.Page.ProjectCenterStatusText);

        host.Service.Corrupt = true;
        host.Page.Activate();
        Assert.Contains("损坏", host.Page.ProjectCenterStatusText);
        Assert.Contains("ecl.github-project-center", host.Page.ProjectCenterRequirementText);
    }

    [Fact]
    public void ProjectCenterManagementUsesTheShellProvidedEntry()
    {
        var host = new Host();
        var invoked = 0;
        host.Page.OpenAdditionsManagement = () => invoked++;

        host.Page.OpenProjectCenterManagementCommand.Execute(null);

        Assert.Equal(1, invoked);
    }

    [Fact]
    public void ProjectLinksOpenConfirmedOfficialResources()
    {
        var host = new Host();

        host.Page.OpenRepositoryCommand.Execute(null);
        host.Page.OpenDocumentationCommand.Execute(null);
        host.Page.OpenLicenseCommand.Execute(null);
        host.Page.OpenContributorsCommand.Execute(null);

        Assert.Contains("https://github.com/hellokug2699/Ender-Craft-Launcher", host.Links.Opened);
        Assert.Contains("https://github.com/hellokug2699/Ender-Craft-Launcher/tree/nightly/docs", host.Links.Opened);
        Assert.Contains("https://github.com/hellokug2699/Ender-Craft-Launcher/blob/nightly/LICENSE", host.Links.Opened);
        Assert.Contains("https://github.com/hellokug2699/Ender-Craft-Launcher/graphs/contributors", host.Links.Opened);
        Assert.Empty(host.Page.StatusMessage);
    }

    [Fact]
    public void FailedLinkOpenIsReportedWithoutCrashingThePage()
    {
        var host = new Host();
        host.Links.Result = false;

        host.Page.OpenRepositoryCommand.Execute(null);

        Assert.NotEmpty(host.Page.StatusMessage);
        Assert.True(host.Page.HasStatusMessage);
    }

    [Fact]
    public void ThirdPartyLicenseTextOpensTheBundledFileAndMissingTextIsMarked()
    {
        var host = new Host();
        var component = Assert.Single(host.Page.ThirdPartyComponents);
        Assert.Contains("HarmonyOS Sans", component.Name);
        Assert.True(component.HasLicenseText);

        host.Page.OpenThirdPartyLicenseCommand.Execute(component);
        Assert.Contains(component.LicensePath, host.Links.Opened);

        var missing = new ThirdPartyComponentViewModel(
            "Component",
            "未声明",
            "License",
            "Copyright",
            "missing.txt",
            hasLicenseText: false);
        host.Page.StatusMessage = string.Empty;
        host.Page.OpenThirdPartyLicenseCommand.Execute(missing);
        Assert.NotEmpty(host.Page.StatusMessage);
    }

    [Fact]
    public void ContributorsUseACollectiveNameWithoutInventedHeadcounts()
    {
        var host = new Host();

        Assert.Equal("ECL Contributors", host.Page.ContributorsName);
        Assert.DoesNotContain("Contributors:", host.Page.ContributorsName);
    }

    [Fact]
    public void TheViewContainsTheApprovedSingleColumnSections()
    {
        var xaml = ReadSource("src/ECL.App/Views/AboutView.xaml");

        foreach (var key in new[]
                 {
                     "about.update.section",
                     "about.version.section",
                     "about.links.section",
                     "about.license.section",
                     "about.thirdParty.section",
                     "about.contributors.section",
                     "about.disclaimer",
                     "CheckForUpdatesCommand",
                     "InstallUpdateCommand",
                     "RestartToApplyUpdateCommand",
                     "AutoCheckUpdates",
                     "AutoInstallUpdates",
                     "SelectedUpdateChannel",
                     "OpenThirdPartyLicenseCommand",
                 })
        {
            Assert.Contains(key, xaml, StringComparison.Ordinal);
        }

        Assert.Contains("ThirdPartyComponentTemplate", xaml, StringComparison.Ordinal);
        // 关于页不使用横向 Tab，也不暴露私有 Core 仓库或数据目录。
        Assert.DoesNotContain("<TabControl", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Ender-Craft-Launcher-Core", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("DataDirectory", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("about.license.note", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("about.thirdParty.note", xaml, StringComparison.Ordinal);
    }

    private static InstalledAddition Installed(string id, bool enabled) =>
        new(
            AdditionId.Parse(id),
            AdditionType.Feature,
            Ecl.Deployment.ReleaseVersion.Parse("1.0.0"),
            Path.Combine(Path.GetTempPath(), "ecl-about-tests", id),
            "Ecl.TestAddition.dll",
            enabled,
            DataSchemaVersion: 1,
            Files: [],
            DateTimeOffset.Parse("2026-11-01T10:00:00Z", CultureInfo.InvariantCulture));

    private sealed class Host
    {
        public Host(IAppUpdateService? appUpdate = null)
        {
            Settings = new FakeSettingsService();
            Service = new FakeAdditionsService();
            Updates = new FakeUpdateCheckScheduler();
            Links = new FakeExternalLinkService();
            Page = new AboutViewModel(
                Updates,
                Settings,
                Service,
                Links,
                new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN")),
                appUpdate: appUpdate);
        }

        public FakeSettingsService Settings { get; }

        public FakeAdditionsService Service { get; }

        public FakeUpdateCheckScheduler Updates { get; }

        public FakeExternalLinkService Links { get; }

        public AboutViewModel Page { get; }
    }

    private sealed class FakeAppUpdateService : IAppUpdateService
    {
        public int InstallCalls { get; private set; }

        public int RestartCalls { get; private set; }

        public Task<AppUpdateResult> DownloadAndApplyAsync(
            UpdateCheckReport report,
            IProgress<AppUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            InstallCalls++;
            progress?.Report(new AppUpdateProgress(AppUpdateStage.PendingRestart, 100, "ready"));
            return Task.FromResult(new AppUpdateResult(
                true,
                true,
                report.AvailableVersion,
                "ECL.Bootstrapper.exe",
                null,
                $"ECL {report.AvailableVersion} 已准备就绪。"));
        }

        public bool RestartToApply(AppUpdateResult result)
        {
            RestartCalls++;
            return true;
        }
    }

    private sealed class FakeExternalLinkService : IExternalLinkService
    {
        public List<string> Opened { get; } = [];

        public bool Result { get; set; } = true;

        public bool Open(string target)
        {
            Opened.Add(target);
            return Result;
        }
    }

    private static string ReadSource(string relativePath)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ECL.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var path = Path.Combine(root!.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"找不到页面源文件：{path}");
        return File.ReadAllText(path);
    }
}
