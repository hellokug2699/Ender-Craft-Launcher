// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ecl.Additions;

namespace Ecl.App.Controls.NativeUi;

/// <summary>
/// Native UI v1.1/v1.2 富媒体描述符的安全解析辅助：只接受经校验的内联 data 图像与 #RRGGBB[AA] 颜色，
/// 不发起网络请求、不读取本地文件路径、不执行脚本。
/// </summary>
internal static class NativeUiMediaParser
{
    public static bool TryDecodeDataImage(string? dataUri, out BitmapImage? bitmap)
    {
        bitmap = null;
        if (string.IsNullOrWhiteSpace(dataUri))
        {
            return false;
        }

        var comma = dataUri.IndexOf(',');
        if (!dataUri.StartsWith("data:image/", StringComparison.Ordinal) || comma < 0)
        {
            return false;
        }

        var header = dataUri[..comma];
        if (header is not ("data:image/png;base64" or "data:image/jpeg;base64" or "data:image/webp;base64"))
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(dataUri[(comma + 1)..]);
            if (bytes.Length == 0 || bytes.Length > NativeUiSdk.MaxImageBytes)
            {
                return false;
            }

            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            bitmap = image;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or IOException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>按协议解析 #RRGGBB 或 #RRGGBBAA（CSS 顺序，AA 在末尾）。</summary>
    public static bool TryParseColor(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value) || value[0] != '#' || value.Length is not (7 or 9))
        {
            return false;
        }

        if (!byte.TryParse(value.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(value.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(value.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return false;
        }

        byte a = 255;
        if (value.Length == 9 &&
            !byte.TryParse(value.AsSpan(7, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a))
        {
            return false;
        }

        color = Color.FromArgb(a, r, g, b);
        return true;
    }

    public static SolidColorBrush CreateBrush(string? hex, Color fallback)
    {
        var resolved = TryParseColor(hex, out var parsed) ? parsed : fallback;
        var brush = new SolidColorBrush(resolved);
        brush.Freeze();
        return brush;
    }
}
