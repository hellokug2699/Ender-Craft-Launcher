// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows.Data;

namespace Ecl.App.Converters;

/// <summary>
/// Compares two bound values as case-insensitive strings to highlight active tabs or filter chips.
/// </summary>
public sealed class EqualityToBooleanConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values is not { Length: >= 2 } || values[0] is null || values[1] is null)
        {
            return false;
        }

        var left = System.Convert.ToString(values[0], CultureInfo.InvariantCulture)?.Trim();
        var right = System.Convert.ToString(values[1], CultureInfo.InvariantCulture)?.Trim();
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
