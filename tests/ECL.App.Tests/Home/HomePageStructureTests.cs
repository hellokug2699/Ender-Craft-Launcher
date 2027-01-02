// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows.Media.Imaging;
using Ecl.App.Controls;
using Ecl.App.Services;
using Ecl.App.Tests.Support;

using Xunit;

namespace Ecl.App.Tests.Home;

/// <summary>
/// 主页页面结构回归（home.md §2、§6）：启动卡双区、中央实例切换栏、下方三块必须存在；
/// 主页不再包含旧的 Java 区域、免责声明小字与重复入口；实例工作区不再复制全局账号区块。
/// 说明：这是对 XAML 的结构断言，针对的是“重复入口/旧区域”这类不会通过 ViewModel 暴露的问题。
/// </summary>
public sealed class HomePageStructureTests
{
    [Fact]
    public void HomeViewContainsTheApprovedRegions()
    {
        var xaml = ReadSource("src/ECL.App/Views/HomeView.xaml");

        // 启动卡：左侧启动与总进度、右侧普通/高级、错误日志入口。
        Assert.Contains("Launch.LaunchCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("Launch.TotalProgressValue", xaml, StringComparison.Ordinal);
        Assert.Contains("Launch.Steps", xaml, StringComparison.Ordinal);
        Assert.Contains("Launch.LogLines", xaml, StringComparison.Ordinal);
        Assert.Contains("Launch.OpenErrorLogCommand", xaml, StringComparison.Ordinal);
        // 维护者要求移除主页的命令预览入口及相关实现。
        Assert.DoesNotContain("Launch.PreviewCommand", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Launch.PreviewText", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Launch.PreviewNote", xaml, StringComparison.Ordinal);

        // 中央实例切换栏：折叠四格、展开布局、编辑/删除模式、加载器色条。
        Assert.Contains("Switcher.Collapsed", xaml, StringComparison.Ordinal);
        Assert.Contains("Switcher.Layout", xaml, StringComparison.Ordinal);
        Assert.Contains("Switcher.ToggleEditModeCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("Switcher.ToggleDeleteModeCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("LoaderKindBrush", xaml, StringComparison.Ordinal);
        Assert.Contains("AllowDrop=\"True\"", xaml, StringComparison.Ordinal);

        // 下方三个等高区域：账号、实例工作区/下载中心入口、Multiplayer。
        Assert.Contains("MultiplayerTitle", xaml, StringComparison.Ordinal);
        Assert.Contains("OpenWorkspaceCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("OpenDownloadsCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("OpenAccountManagerCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("SkinPreview3DControl", xaml, StringComparison.Ordinal);
        Assert.Contains("CurrentFullSkinImage", xaml, StringComparison.Ordinal);
        Assert.Contains("IsCurrentSkinSlim", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ToggleAccountMenuCommand", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("NewAccountName", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Launcher.Accounts", xaml, StringComparison.Ordinal);
        Assert.Contains("MinHeight=\"200\"", xaml, StringComparison.Ordinal);
        // 窄窗口（1080×720 + 侧栏 + Inspector）必须有紧凑布局，而不是把文字裁切到不可读。
        Assert.Contains("IsCompactLayout", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void InstancesViewDoesNotShowHistoricalMigrationOrSourcePolicyHints()
    {
        var xaml = ReadSource("src/ECL.App/Views/InstancesView.xaml");

        Assert.DoesNotContain("instances.createMovedHint", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("instances.installMovedHint", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("instances.sources.hint", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void HomeViewNoLongerContainsRemovedDuplicateBlocks()
    {
        var xaml = ReadSource("src/ECL.App/Views/HomeView.xaml");

        // home.md §6：主页右侧 Java 版本区域、免责声明式小字与重复入口必须删除。
        Assert.DoesNotContain("运行环境", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Launcher.JavaStatus", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("快速入口", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("最近访问", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("最近一次启动", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("免责", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("home.footer", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void InstanceWorkspaceNoLongerDuplicatesTheGlobalAccountList()
    {
        var xaml = ReadSource("src/ECL.App/Views/InstanceBasicInfoView.xaml");

        Assert.DoesNotContain("Instances.Accounts", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("instances.accountTitle", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SignInMicrosoftCommand", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("AddThirdPartyAccountCommand", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void AccountManagerUsesLargeRowsAndUniformAddButtons()
    {
        var accountDialog = ReadSource("src/ECL.App/Dialogs/Views/AccountManagerDialogView.xaml");
        var offlineDialog = ReadSource("src/ECL.App/Dialogs/Views/OfflineAccountDialogView.xaml");

        // 账号选择项的缩略图与最小高度按下载中心条目规格放大，并保留三行可读信息。
        Assert.Contains("Width=\"56\"", accountDialog, StringComparison.Ordinal);
        Assert.Contains("Property=\"MinHeight\" Value=\"78\"", accountDialog, StringComparison.Ordinal);
        Assert.Contains("RenderOptions.BitmapScalingMode=\"NearestNeighbor\"", accountDialog, StringComparison.Ordinal);
        Assert.Contains("AvatarHint", accountDialog, StringComparison.Ordinal);

        // 离线、Microsoft 与 Authlib 都是同规格按钮；离线用户名不在账号列表中内联编辑。
        Assert.Contains("Command=\"{Binding Launcher.AddOfflineAccountCommand}\"", accountDialog, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding Launcher.SignInMicrosoftCommand}\"", accountDialog, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding Launcher.AddThirdPartyAccountCommand}\"", accountDialog, StringComparison.Ordinal);
        Assert.Contains("instances.addAccount", accountDialog, StringComparison.Ordinal);
        Assert.Contains("instances.signInMicrosoft", accountDialog, StringComparison.Ordinal);
        Assert.Contains("home.account.addAuthlib", accountDialog, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding CancelCommand}\"", offlineDialog, StringComparison.Ordinal);
        Assert.Contains("UsernameBox", offlineDialog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AccountSkinLoaderProducesFull64x64TextureAndSkinPreview3DRendersBothModels()
    {
        var skinPng = TestSkinPng.Create(64, 64, (x, y, px) =>
        {
            px[0] = (byte)((x * 4) & 0xFF);
            px[1] = (byte)((y * 4) & 0xFF);
            px[2] = 0x90;
            px[3] = 0xFF;
        });

        var loader = new AccountSkinImageLoader();
        var head = Assert.IsAssignableFrom<BitmapSource>(loader.Load(skinPng));
        Assert.Equal(8, head.PixelWidth);
        Assert.Equal(8, head.PixelHeight);

        var full = Assert.IsAssignableFrom<BitmapSource>(loader.LoadFullSkin(skinPng));
        Assert.Equal(64, full.PixelWidth);
        Assert.Equal(64, full.PixelHeight);
        Assert.True(full.IsFrozen);

        using var ui = new UiThread();
        await ui.InvokeAsync(() =>
        {
            var control = new SkinPreview3DControl
            {
                SkinSource = full,
                IsSlimModel = false,
            };
            Assert.NotNull(control.Child);

            control.IsSlimModel = true;
            Assert.True(control.IsSlimModel);
        });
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

