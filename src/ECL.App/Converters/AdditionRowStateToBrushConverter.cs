// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using Ecl.App.ViewModels.Settings;

namespace Ecl.App.Converters;

/// <summary>
/// 扩展行状态 → 语义色（settings-additions.md §3）。状态同时由文字表达，不只依赖颜色（ADR 0050）：
/// 已启用为成功色、已禁用为弱化色、依赖缺失为警告色、Core API 不兼容为危险色。
/// </summary>
public sealed class AdditionRowStateToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        AdditionRowState.Enabled => Resolve("MdSuccessBrush", Color.FromRgb(0x4B, 0xDA, 0x9F)),
        AdditionRowState.MissingDependency => Resolve("MdWarningBrush", Color.FromRgb(0xE9, 0xB9, 0x49)),
        AdditionRowState.Incompatible => Resolve("MdErrorBrush", Color.FromRgb(0xF4, 0x79, 0x7F)),
        _ => Resolve("MdOnSurfaceSubtleBrush", Color.FromRgb(0x93, 0x8E, 0xA7)),
    };

    private static Brush Resolve(string resourceKey, Color fallback) =>
        System.Windows.Application.Current?.TryFindResource(resourceKey) as Brush
        ?? new SolidColorBrush(fallback);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
