// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using Ecl.App.Services.Downloads;
using Ecl.Core.Localization;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.Install;
using Xunit;

namespace Ecl.App.Tests.Downloads;

/// <summary>
/// 全局并发下载任务中心（DownloadTaskManager / DownloadTasksWindow / InstanceDownloadDetailView）：
/// 验证无任务隐藏入口、新任务置顶、实例+模组联合进度均值计算、失败标红且继续推进活动进度、
/// 全部完成标绿、取消下载、清除已完成记录与实例详情入口。
/// </summary>
public sealed class DownloadTaskManagerTests
{
    private static readonly ILocalizer Localizer =
        new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));

    [Fact]
    public void EntryIsHiddenUntilFirstDownloadStarts()
    {
        var manager = new DownloadTaskManager(Localizer);

        Assert.False(manager.HasAnyTasks);
        Assert.Equal(DownloadEntryBadgeState.Hidden, manager.EntryState);
        Assert.Equal(string.Empty, manager.EntryLabel);
        Assert.False(manager.CanClearHistory);
    }

    [Fact]
    public void ConcurrentInstanceAndModDownloadsOrderNewestFirstAndComputeAggregateProgress()
    {
        var manager = new DownloadTaskManager(Localizer);
        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();
        using var cts3 = new CancellationTokenSource();

        var inst1 = manager.RegisterInstanceTask("Survival", "1.21.4", "Fabric 0.16.10", false, null, null, cts1);
        var inst2 = manager.RegisterInstanceTask("GreedyCraft2", "1.12.2", "Cleanroom", false, null, null, cts2);
        var mod1 = manager.RegisterContentTask("Sodium", "mc1.21.4-0.6.5", "Survival", cts3);

        // 新任务在最上方，按时间倒序排列
        Assert.Equal([mod1.TaskId, inst2.TaskId, inst1.TaskId], manager.Tasks.Select(t => t.TaskId));
        Assert.True(manager.HasAnyTasks);
        Assert.Equal(3, manager.RunningCount);
        Assert.Equal(DownloadEntryBadgeState.Running, manager.EntryState);
        Assert.Equal("正在下载 3 项", manager.EntryLabel);
        Assert.True(manager.IsInstanceNameDownloading("Survival"));
        Assert.True(manager.IsInstanceNameDownloading("GreedyCraft2"));

        // 每个正在下载的实例（按其总进度）与模组各算 1 项：30%、60%、90% -> 均值 60%
        inst1.InstanceDetail!.ApplyInstallProgress(new InstallProgress(
            InstallStage.Libraries,
            "下载依赖库",
            CompletedFiles: 3,
            TotalFiles: 10,
            CompletedBytes: 300,
            TotalBytes: 1000,
            CurrentFile: "lwjgl.jar")
        {
            IsTotalBytesKnown = true,
        });
        inst2.UpdateProgress(60, indeterminate: false, "60%", "下载资源");
        mod1.ApplyContentProgress(new ContentProgress("download", "下载模组", 1, 1)
        {
            CompletedBytes = 900,
            TotalBytes = 1000,
        });

        Assert.Equal(60, manager.AggregateProgress, precision: 2);
        Assert.False(manager.IsAggregateIndeterminate);
    }

    [Fact]
    public void FailureSwitchesEntryToRedWhileActiveDownloadsStillAdvanceProgress()
    {
        var manager = new DownloadTaskManager(Localizer);
        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        var inst = manager.RegisterInstanceTask("TechPack", "1.20.1", "Forge 47.3.0", false, null, null, cts1);
        var mod = manager.RegisterContentTask("JEI", "15.20.0", "TechPack", cts2);

        inst.UpdateProgress(40, indeterminate: false, "40%", "正在下载客户端");
        mod.MarkFailed("网络超时");

        Assert.Equal(DownloadEntryBadgeState.HasFailure, manager.EntryState);
        Assert.Equal("有失败的下载任务", manager.EntryLabel);
        Assert.Equal(40, manager.AggregateProgress, precision: 2);
        Assert.True(mod.IsFailed);

        // 正在下载的实例继续推进，入口进度照常变化
        inst.UpdateProgress(80, indeterminate: false, "80%", "正在下载资源");
        Assert.Equal(80, manager.AggregateProgress, precision: 2);
        Assert.Equal(DownloadEntryBadgeState.HasFailure, manager.EntryState);
    }

    [Fact]
    public void AllSucceededShowsGreenEntryAndClearHistoryKeepsRunningTasksOnly()
    {
        var manager = new DownloadTaskManager(Localizer);
        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        var mod1 = manager.RegisterContentTask("Lithium", "0.14.0", "Survival", cts1);
        mod1.MarkSucceeded("已完成");

        Assert.Equal(DownloadEntryBadgeState.Completed, manager.EntryState);
        Assert.Equal("全部任务已完成", manager.EntryLabel);
        Assert.Equal(100, manager.AggregateProgress);
        Assert.True(manager.CanClearHistory);

        // 再启动一个进行中的任务，点击清除下载记录时只清除已完成项，不移除进行中项
        var inst = manager.RegisterInstanceTask("NewWorld", "1.21.4", "Vanilla", false, null, null, cts2);
        manager.ClearCompletedHistory();

        var remaining = Assert.Single(manager.Tasks);
        Assert.Equal(inst.TaskId, remaining.TaskId);
        Assert.Equal(DownloadEntryBadgeState.Running, manager.EntryState);

        // 进行中任务取消后再清除记录 -> 列表为空，入口隐藏
        inst.InstanceDetail!.CancelDownloadCommand.Execute(null);
        Assert.True(cts2.IsCancellationRequested);
        inst.InstanceDetail.MarkFailed("已取消", cancelled: true);

        manager.ClearCompletedHistory();
        Assert.Empty(manager.Tasks);
        Assert.False(manager.HasAnyTasks);
        Assert.Equal(DownloadEntryBadgeState.Hidden, manager.EntryState);
    }

    [Fact]
    public void InstanceDetailArrowInvokesCallbackOnlyForInstanceTasks()
    {
        var manager = new DownloadTaskManager(Localizer);
        DownloadTaskItem? opened = null;
        manager.OpenInstanceDetail = task => opened = task;

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();
        var inst = manager.RegisterInstanceTask("ServerPack", "1.21.1", "NeoForge", false, null, null, cts1);
        var mod = manager.RegisterContentTask("Iris", "1.8.0", "ServerPack", cts2);

        mod.OpenDetailCommand.Execute(null);
        Assert.Null(opened);

        inst.OpenDetailCommand.Execute(null);
        Assert.Same(inst, opened);
    }

    [Fact]
    public void DownloadTasksWindowAndDetailViewsContainRequiredElements()
    {
        var root = FindRepoRoot();
        var windowXaml = File.ReadAllText(Path.Combine(root, "src", "ECL.App", "Views", "DownloadTasksWindow.xaml"));
        Assert.Contains("ClearCompletedHistoryCommand", windowXaml, StringComparison.Ordinal);
        Assert.Contains("CancelCommand", windowXaml, StringComparison.Ordinal);
        Assert.Contains("OpenDetailCommand", windowXaml, StringComparison.Ordinal);
        Assert.Contains("MdSuccessBrush", windowXaml, StringComparison.Ordinal);
        Assert.Contains("MdWarningBrush", windowXaml, StringComparison.Ordinal);
        Assert.Contains("MdErrorBrush", windowXaml, StringComparison.Ordinal);

        var detailXaml = File.ReadAllText(Path.Combine(root, "src", "ECL.App", "Views", "InstanceDownloadDetailView.xaml"));
        Assert.Contains("CancelDownloadCommand", detailXaml, StringComparison.Ordinal);
        Assert.Contains("DownloadItems", detailXaml, StringComparison.Ordinal);
        Assert.Contains("DeploymentStatusBrush", detailXaml, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ECL.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
