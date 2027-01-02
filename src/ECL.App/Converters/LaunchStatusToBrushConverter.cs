// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using Ecl.Minecraft.Launch;

namespace Ecl.App.Converters;

public sealed class LaunchStatusToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        LaunchStepStatus.Success => Resolve("MdSuccessBrush", Color.FromRgb(0x4B, 0xDA, 0x9F)),
        LaunchStepStatus.Warning => Resolve("MdWarningBrush", Color.FromRgb(0xE9, 0xB9, 0x49)),
        LaunchStepStatus.Failed => Resolve("MdErrorBrush", Color.FromRgb(0xF4, 0x79, 0x7F)),
        _ => Resolve("MdOnSurfaceSubtleBrush", Color.FromRgb(0x93, 0x8E, 0xA7)),
    };

    private static Brush Resolve(string resourceKey, Color fallback) =>
        System.Windows.Application.Current?.TryFindResource(resourceKey) as Brush
        ?? new SolidColorBrush(fallback);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
