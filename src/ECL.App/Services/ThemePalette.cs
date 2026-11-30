// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Ecl.App.Services;

/// <summary>
/// ADR 0073：语义颜色的运行时来源。共享画刷与阴影通过 binding 引用本对象的索引器，
/// 而不是在画刷上直接写 Color。binding 表达式使 Freezable 不能被样式密封冻结，
/// 因此主题切换时所有既有画刷、转换器返回值与自绘控件都会同步更新。
/// 只在 UI 线程使用；应用在显示窗口前会先应用一次完整的主题字典。
/// </summary>
public sealed class ThemePalette : INotifyPropertyChanged
{
    private readonly Dictionary<string, Color> _colors = new(StringComparer.Ordinal);

    private double _shadowOpacity = 0.45;
    private double _dialogShadowOpacity = 0.55;

    public static ThemePalette Current { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public Color this[string key] =>
        _colors.TryGetValue(key, out var color) ? color : Colors.Transparent;

    public double ShadowOpacity
    {
        get => _shadowOpacity;
        private set => SetNumber(ref _shadowOpacity, value, nameof(ShadowOpacity));
    }

    public double DialogShadowOpacity
    {
        get => _dialogShadowOpacity;
        private set => SetNumber(ref _dialogShadowOpacity, value, nameof(DialogShadowOpacity));
    }

    /// <summary>把主题字典的 Color/Double 值写入调色板，并通知所有 binding 重新读取。</summary>
    public void Apply(ResourceDictionary source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var colorsChanged = false;
        foreach (var key in source.Keys.Cast<object>().OfType<string>())
        {
            switch (source[key])
            {
                case Color color:
                    if (!_colors.TryGetValue(key, out var existing) || existing != color)
                    {
                        _colors[key] = color;
                        colorsChanged = true;
                    }

                    break;
                case double number when string.Equals(key, "ShadowOpacity", StringComparison.Ordinal):
                    ShadowOpacity = number;
                    break;
                case double number when string.Equals(key, "DialogShadowOpacity", StringComparison.Ordinal):
                    DialogShadowOpacity = number;
                    break;
            }
        }

        if (colorsChanged)
        {
            OnPropertyChanged(Binding.IndexerName);
        }
    }

    private void SetNumber(ref double field, double value, string propertyName)
    {
        if (Math.Abs(field - value) < 0.0001)
        {
            return;
        }

        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
