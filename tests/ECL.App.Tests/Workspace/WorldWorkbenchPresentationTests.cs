// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Xunit;

namespace Ecl.App.Tests.Workspace;

/// <summary>实例工作台顶部页签必须使用 ECL 主题模板，不能回退到白底系统 TabItem。</summary>
public sealed class WorldWorkbenchPresentationTests
{
    [Fact]
    public void WorkbenchTabsUseThemedRoundedTemplateInsteadOfDefaultChrome()
    {
        var xaml = ReadSource("src/ECL.App/Views/WorldWorkbenchWindow.xaml");

        Assert.Contains("x:Key=\"WorldWorkbenchTabControlStyle\" TargetType=\"TabControl\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"WorldWorkbenchTabItemStyle\" TargetType=\"TabItem\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource WorldWorkbenchTabControlStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemContainerStyle=\"{StaticResource WorldWorkbenchTabItemStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ContentSource=\"SelectedContent\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"{StaticResource MdShapeMedium}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Property=\"IsSelected\" Value=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MdPrimaryContainerBrush", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<TabControl Grid.Row=\"1\" Background=\"Transparent\" BorderThickness=\"0\">", xaml, StringComparison.Ordinal);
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
