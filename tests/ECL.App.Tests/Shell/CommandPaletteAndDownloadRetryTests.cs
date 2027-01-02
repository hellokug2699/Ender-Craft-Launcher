// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Ecl.App.Services.Downloads;
using Ecl.App.Shell;
using Ecl.App.Tests.Support;
using Ecl.Core.Localization;
using Xunit;

namespace Ecl.App.Tests.Shell;

public sealed class CommandPaletteAndDownloadRetryTests
{
    static CommandPaletteAndDownloadRetryTests() => TestApplication.Ensure();

    [Fact]
    public void CommandPaletteFiltersNavigatesAndExecutesSelectedCommand()
    {
        string? executed = null;
        var palette = new CommandPaletteViewModel(() =>
        [
            new CommandPaletteItem("nav:home", "导航", "主页", "返回主页", "home", () => executed = "home"),
            new CommandPaletteItem("inst:gtnh", "快速启动", "启动 GTNH 2.8.4", "1.7.10 · Forge", "gtnh lwjgl3ify", () => executed = "gtnh"),
            new CommandPaletteItem("tool:recipe", "工具中心", "配方浏览器", "JEI 类配方查询", "recipe jei", () => executed = "recipe"),
        ]);

        palette.OpenCommand.Execute(null);
        Assert.True(palette.IsOpen);
        Assert.Equal(3, palette.Results.Count);

        palette.Query = "gtnh";
        var single = Assert.Single(palette.Results);
        Assert.Equal("inst:gtnh", single.Id);

        palette.ExecuteItemCommand.Execute(null);
        Assert.False(palette.IsOpen);
        Assert.Equal("gtnh", executed);
    }

    [Fact]
    public void DownloadTaskItemExposesRetryAndSwitchMirrorActionsOnlyWhenFailed()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var manager = new DownloadTaskManager(localizer);
        using var cts = new CancellationTokenSource();

        var retried = false;
        var switched = false;
        var task = manager.RegisterContentTask("Sodium", "0.6.0", "Survival", cts);
        task.RetryAction = () => retried = true;
        task.SwitchMirrorRetryAction = () => switched = true;

        Assert.False(task.CanRetry);
        Assert.False(task.CanSwitchMirrorRetry);

        task.MarkFailed("网络连接超时");

        Assert.True(task.CanRetry);
        Assert.True(task.CanSwitchMirrorRetry);

        task.RetryCommand.Execute(null);
        task.SwitchMirrorRetryCommand.Execute(null);
        Assert.True(retried);
        Assert.True(switched);
    }
}
