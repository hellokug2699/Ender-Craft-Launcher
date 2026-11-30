// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ecl.App.Converters;
using Ecl.App.Localization;
using Ecl.Core.Localization;

namespace Ecl.App.Tests.Support;

/// <summary>
/// 测试进程内唯一的 WPF <see cref="Application"/>。
/// Application 每进程只能创建一次，而 xUnit 会并行运行不同测试类，
/// 因此创建与检查必须在同一把进程级锁内完成；各测试类只通过这里获取。
/// </summary>
internal static class TestApplication
{
    private static readonly object Gate = new();

    public static void Run(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        lock (Gate)
        {
            Ensure();
            action();
        }
    }

    public static void Ensure()
    {
        lock (Gate)
        {
            LocalizationProvider.Current ??= new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));

            if (Application.Current is not null)
            {
                return;
            }

            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            // 与 App.xaml 相同的顺序：先颜色字典（默认 Dark），再共享样式与品牌资源。
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/ECL;component/Themes/ThemeColors.Dark.xaml", UriKind.Absolute),
            });
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/ECL;component/Themes/Theme.xaml", UriKind.Absolute),
            });
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/ECL;component/Themes/Brand.xaml", UriKind.Absolute),
            });

            // 与 App.xaml 保持同一组应用级转换器：页面与弹窗视图在测试环境中也必须能完整加载。
            application.Resources["BoolToVisibility"] = new BooleanToVisibilityConverter();
            application.Resources["InverseBoolToVisibility"] = new InverseBooleanToVisibilityConverter();
            application.Resources["InverseBoolean"] = new InverseBooleanConverter();
            application.Resources["StringToVisibility"] = new StringToVisibilityConverter();
            application.Resources["NullToVisibility"] = new NullToVisibilityConverter();
            application.Resources["LogLevelBrush"] = new LogLevelToBrushConverter();
            application.Resources["LoaderKindBrush"] = new LoaderKindToBrushConverter();
            application.Resources["StorageSegmentBrush"] = new StorageSegmentBrushConverter();

            // 主题画刷保持可更新（动态资源表达式使其无法自动冻结）；测试进程跨越多个
            // STA UI 线程并共享同一 Application，只有冻结后的画刷才能安全跨线程使用。
            // 运行时主题切换测试使用独立资源树，不影响这里的冻结。
            FreezeSharedBrushes(application);
        }
    }

    private static void FreezeSharedBrushes(Application application)
    {
        foreach (var dictionary in application.Resources.MergedDictionaries)
        {
            foreach (var key in dictionary.Keys.Cast<object>().OfType<string>().ToList())
            {
                if (dictionary[key] is not SolidColorBrush brush || brush.IsFrozen)
                {
                    continue;
                }

                // 先写入不同颜色再写回，强制移除 DynamicResource 表达式，再冻结。
                var color = brush.Color;
                brush.Color = Colors.Transparent;
                brush.Color = color;
                if (brush.CanFreeze)
                {
                    brush.Freeze();
                }
            }
        }
    }
}
