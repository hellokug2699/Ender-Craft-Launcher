// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Ecl.App.Services;
using Ecl.App.Shell.Notifications;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.App.Views;
using Xunit;

namespace Ecl.App.Tests.Lifecycle;

/// <summary>
/// F-12 新增视图必须在真实主题资源下可加载：静态资源名写错或缺少样式
/// 应在测试阶段暴露，而不是等到用户打开设置页或关闭窗口时。
/// </summary>
public sealed class UiResourcesLoadTests
{
    [Fact]
    public void EveryParameterlessUserControlLoadsWithTheGlobalMaterialTheme()
    {
        using var ui = new UiThread();
        ui.Invoke(() => TestApplication.Run(() =>
        {
            var controlTypes = typeof(App).Assembly
                .GetTypes()
                .Where(type =>
                    !type.IsAbstract &&
                    typeof(UserControl).IsAssignableFrom(type) &&
                    type.GetConstructor(Type.EmptyTypes) is not null)
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ToArray();

            Assert.True(controlTypes.Length >= 50, $"Expected broad page coverage, found {controlTypes.Length} controls.");
            foreach (var type in controlTypes)
            {
                var control = Assert.IsAssignableFrom<UserControl>(Activator.CreateInstance(type));
                Assert.NotNull(control.Content);
            }
        }));
    }

    [Fact]
    public void ContentDiscoveryLoadsWithTheMaterialTokenDictionary()
    {
        using var ui = new UiThread();
        ui.Invoke(() => TestApplication.Run(() =>
        {
            var content = new ContentDiscoveryView();

            Assert.NotNull(content.Content);
            Assert.NotNull(Application.Current.Resources["MdPrimaryBrush"]);
            Assert.NotNull(Application.Current.Resources["MdShapeMedium"]);
            Assert.NotNull(Application.Current.Resources["MdTitleLargeText"]);
        }));
    }

    [Fact]
    public void GeneralSettingsClosePromptAndNotificationViewsLoadWithTheRealTheme()
    {
        using var ui = new UiThread();
        ui.Invoke(() => TestApplication.Run(() =>
        {
            var settings = new SettingsGeneralPageView();
            Assert.NotNull(settings.Content);

            var closePrompt = new ClosePromptDialogView();
            Assert.NotNull(closePrompt.Content);

            var notifications = new NotificationHostView();
            Assert.NotNull(notifications.Content);
        }));
    }

    /// <summary>
    /// 日志工作区用浮层（搜索与过滤）、右侧证据栏与图标路径重构后，必须在真实主题下仍可加载：
    /// 缺少 StaticResource 会在用户打开日志页时才失败。
    /// </summary>
    [Fact]
    public void LogsWorkspaceViewLoadsWithTheRealTheme()
    {
        using var ui = new UiThread();
        ui.Invoke(() => TestApplication.Run(() =>
        {
            var logs = new LogSessionsView();
            Assert.NotNull(logs.Content);
            Assert.NotNull(logs.FindName("LogList"));
        }));
    }

    /// <summary>
    /// 右键菜单必须有深色主题样式：没有隐式样式时 WPF 会回落到系统浅色菜单，
    /// 在深色界面里就是一块白板（2026-11-21 维护者反馈）。
    /// </summary>
    [Fact]
    public void ContextMenusUseTheDarkThemeChrome()
    {
        using var ui = new UiThread();
        ui.Invoke(() => TestApplication.Run(() =>
        {
            var menu = new ContextMenu();
            var item = new MenuItem { Header = "示例菜单项" };
            menu.Items.Add(item);

            var resources = Application.Current.Resources;
            Assert.Same(resources[typeof(ContextMenu)], menu.Style);
            Assert.Same(resources[typeof(MenuItem)], item.Style);

            // 背景必须是主题表面色，而不是系统菜单色。
            Assert.Same(resources["MdSurfaceContainerLowBrush"], menu.Background);
            Assert.Same(resources["MdOnSurfaceBrush"], menu.Foreground);
            Assert.Same(resources["MdOnSurfaceBrush"], item.Foreground);
            Assert.NotNull(menu.Template);
            Assert.NotNull(item.Template);
        }));
    }

    [Fact]
    public void ComboBoxesInGlobalThemeAndToolsViewsRenderNonEmptyVisibleDropdownText()
    {
        using var ui = new UiThread();
        ui.Invoke(() => TestApplication.Run(() =>
        {
            var instances = new[]
            {
                new InstanceChoice("inst-1", "ECL 实机验收副本 1.20.1 · 1.20.1"),
                new InstanceChoice("inst-2", "GreedyCraft2 · 1.12.2"),
            };

            // 1. 测试全局主题下使用 NameItemTemplate（Stage2AdditionPageView / RecipeExplorerView）
            var stage2 = new Stage2AdditionPageView();
            var window = new Window
            {
                Width = 600,
                Height = 400,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = false,
                Left = -20000,
                Top = -20000,
                Content = stage2,
            };
            try
            {
                window.Show();
                var combo = FindDescendants<ComboBox>(stage2).First();
                combo.ItemsSource = instances;
                combo.SelectedItem = instances[0];
                combo.UpdateLayout();
                combo.IsDropDownOpen = true;
                combo.UpdateLayout();

                var popup = Assert.IsType<Popup>(combo.Template.FindName("PART_Popup", combo));
                Assert.True(popup.IsOpen);
                var container0 = Assert.IsType<ComboBoxItem>(combo.ItemContainerGenerator.ContainerFromIndex(0));
                var container1 = Assert.IsType<ComboBoxItem>(combo.ItemContainerGenerator.ContainerFromIndex(1));
                container0.ApplyTemplate();
                container1.ApplyTemplate();
                container0.UpdateLayout();
                container1.UpdateLayout();

                var tb0 = Assert.Single(FindDescendants<TextBlock>(container0));
                var tb1 = Assert.Single(FindDescendants<TextBlock>(container1));
                Assert.Equal("ECL 实机验收副本 1.20.1 · 1.20.1", tb0.Text);
                Assert.Equal("GreedyCraft2 · 1.12.2", tb1.Text);
                Assert.IsType<SolidColorBrush>(tb0.Foreground);
                Assert.Equal(255, ((SolidColorBrush)tb0.Foreground).Color.A);
                combo.IsDropDownOpen = false;

                // 2. 验证 RecipeExplorerView 同样正确渲染 InstanceChoice 下拉项
                var recipe = new RecipeExplorerView();
                window.Content = recipe;
                PumpLoaded();
                var recipeCombo = FindDescendants<ComboBox>(recipe).First();
                recipeCombo.ItemsSource = instances;
                recipeCombo.SelectedItem = instances[1];
                recipeCombo.UpdateLayout();
                recipeCombo.IsDropDownOpen = true;
                PumpLoaded();

                var recipeItem0 = Assert.IsType<ComboBoxItem>(recipeCombo.ItemContainerGenerator.ContainerFromIndex(0));
                recipeItem0.ApplyTemplate();
                recipeItem0.UpdateLayout();
                var recipeTb0 = Assert.Single(FindDescendants<TextBlock>(recipeItem0));
                Assert.Equal("ECL 实机验收副本 1.20.1 · 1.20.1", recipeTb0.Text);
                recipeCombo.IsDropDownOpen = false;

                // 3. 同时验证 DisplayMemberPath 在全局主题下的封闭选中框与展开列表项（即使条目类型未重写 ToString）
                var dmpCombo = new ComboBox
                {
                    ItemsSource = new[]
                    {
                        new UnformattedChoice("e1", "主世界实例 · 1.21.1"),
                        new UnformattedChoice("e2", "测试实例 · 1.20.1"),
                    },
                    DisplayMemberPath = "DisplayName",
                    SelectedIndex = 0,
                };
                window.Content = dmpCombo;
                PumpLoaded();
                dmpCombo.IsDropDownOpen = true;
                PumpLoaded();

                var dmpItem0 = Assert.IsType<ComboBoxItem>(dmpCombo.ItemContainerGenerator.ContainerFromIndex(0));
                dmpItem0.ApplyTemplate();
                dmpItem0.UpdateLayout();
                var dmpTb0 = Assert.Single(FindDescendants<TextBlock>(dmpItem0));
                Assert.Equal("主世界实例 · 1.21.1", dmpTb0.Text);

                var site = Assert.IsType<ContentPresenter>(dmpCombo.Template.FindName("ContentSite", dmpCombo));
                site.UpdateLayout();
                var siteTb = Assert.Single(FindDescendants<TextBlock>(site));
                Assert.Equal("主世界实例 · 1.21.1", siteTb.Text);
                dmpCombo.IsDropDownOpen = false;

                // 3. 验证纯字符串项（如 AvailableLoaders / SnapshotScope）
                var strCombo = new ComboBox
                {
                    ItemsSource = new[] { "vanilla", "fabric", "cleanroom" },
                    SelectedIndex = 0,
                };
                window.Content = strCombo;
                PumpLoaded();
                strCombo.IsDropDownOpen = true;
                PumpLoaded();

                var strItem0 = Assert.IsType<ComboBoxItem>(strCombo.ItemContainerGenerator.ContainerFromIndex(0));
                strItem0.ApplyTemplate();
                strItem0.UpdateLayout();
                var strTb0 = Assert.Single(FindDescendants<TextBlock>(strItem0));
                Assert.Equal("vanilla", strTb0.Text);
                strCombo.IsDropDownOpen = false;
            }
            finally
            {
                window.Close();
            }
        }));
    }

    private static void PumpLoaded()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Background,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var grandChild in FindDescendants<T>(child))
            {
                yield return grandChild;
            }
        }
    }

    private sealed record UnformattedChoice(string Id, string DisplayName);
}
