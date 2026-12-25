// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ecl.App.Converters;
using Ecl.App.Localization;
using Ecl.App.Services;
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
            var darkColors = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/ECL;component/Themes/ThemeColors.Dark.xaml", UriKind.Absolute),
            };
            application.Resources.MergedDictionaries.Add(darkColors);
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/ECL;component/Themes/Theme.xaml", UriKind.Absolute),
            });
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/ECL;component/Themes/Material3Tokens.xaml", UriKind.Absolute),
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
            application.Resources["DeploymentStatusBrush"] = new DeploymentStatusToBrushConverter();
            application.Resources["ContentVersionStatusBrush"] = new ContentVersionStatusToBrushConverter();
            application.Resources["JavaValidationStateBrush"] = new JavaValidationStateToBrushConverter();
            application.Resources["AdditionRowStateBrush"] = new AdditionRowStateToBrushConverter();
            application.Resources["StorageSegmentBrush"] = new StorageSegmentBrushConverter();

            // 共享画刷绑定到 ThemePalette；先填入默认 Dark，再冻结以支持跨 UI 线程访问。
            ThemePalette.Current.Apply(darkColors);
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
