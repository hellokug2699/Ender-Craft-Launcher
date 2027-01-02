// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using Ecl.Java;

namespace Ecl.App.Converters;

/// <summary>
/// Java 验证状态 → 语义色（java-management.md §3.2.5）。
/// 可用为成功色、验证中为强调色、32 位为警告色、异常为危险色、信息未知为弱化色；
/// 状态同时由文字表达，不只依赖颜色（ADR 0050）。
/// </summary>
public sealed class JavaValidationStateToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        JavaRuntimeValidationState.Available => Resolve("MdSuccessBrush", Color.FromRgb(0x4B, 0xDA, 0x9F)),
        JavaRuntimeValidationState.Validating => Resolve("MdPrimaryBrush", Color.FromRgb(0xA8, 0x7E, 0xFF)),
        JavaRuntimeValidationState.Unsupported32Bit => Resolve("MdWarningBrush", Color.FromRgb(0xE9, 0xB9, 0x49)),
        JavaRuntimeValidationState.Failed => Resolve("MdErrorBrush", Color.FromRgb(0xF4, 0x79, 0x7F)),
        _ => Resolve("MdOnSurfaceSubtleBrush", Color.FromRgb(0x93, 0x8E, 0xA7)),
    };

    private static Brush Resolve(string resourceKey, Color fallback) =>
        System.Windows.Application.Current?.TryFindResource(resourceKey) as Brush
        ?? new SolidColorBrush(fallback);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
