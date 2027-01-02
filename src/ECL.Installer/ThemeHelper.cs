// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Ecl.Installer;

/// <summary>
/// 安装程序跟随 Windows 系统深浅色模式并同步 DWM 标题栏颜色。
/// </summary>
internal static class SystemThemeHelper
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    private static bool _isDark = true;
    private static bool _registered;

    public static void ApplySystemTheme(ResourceDictionary resources)
    {
        var isLight = ReadSystemIsLight();
        _isDark = !isLight;

        if (!_registered)
        {
            _registered = true;
            EventManager.RegisterClassHandler(
                typeof(Window),
                FrameworkElement.LoadedEvent,
                new RoutedEventHandler(OnWindowLoaded));
        }

        if (isLight)
        {
            SetBrush(resources, "MdSurfaceBrush", 0xF7, 0xF8, 0xFC);
            SetBrush(resources, "MdSurfaceContainerLowBrush", 0xFF, 0xFF, 0xFF);
            SetBrush(resources, "MdSurfaceContainerHighBrush", 0xEE, 0xF0, 0xF6);
            SetBrush(resources, "MdSurfaceContainerHighestBrush", 0xE2, 0xE6, 0xF0);
            SetBrush(resources, "MdOnSurfaceBrush", 0x17, 0x1A, 0x24);
            SetBrush(resources, "MdOnSurfaceVariantBrush", 0x5A, 0x62, 0x76);
            SetBrush(resources, "MdPrimaryBrush", 0x6B, 0x4E, 0xD8);
            SetBrush(resources, "MdPrimaryHoverBrush", 0x5B, 0x3E, 0xC8);
            SetBrush(resources, "MdPrimaryPressedBrush", 0x4D, 0x33, 0xB0);
            SetBrush(resources, "MdOnPrimaryBrush", 0xFF, 0xFF, 0xFF);
            SetBrush(resources, "MdOutlineBrush", 0x9A, 0xA2, 0xB6);
            SetBrush(resources, "MdOutlineVariantBrush", 0xD6, 0xDB, 0xE7);
            SetBrush(resources, "MdPrimaryContainerBrush", 0xED, 0xE7, 0xFF);
            SetBrush(resources, "MdOutlinePrimaryBrush", 0xC7, 0xB5, 0xFA);
            SetBrush(resources, "MdWarningBrush", 0xA8, 0x6A, 0x00);
            SetBrush(resources, "MdSuccessBrush", 0x17, 0x7D, 0x4B);
            SetBrush(resources, "MdErrorBrush", 0xC6, 0x2E, 0x3A);
        }
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window || !OperatingSystem.IsWindows())
        {
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var enabled = _isDark ? 1 : 0;
        var hr = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        if (hr != 0)
        {
            _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeLegacy, ref enabled, sizeof(int));
        }
    }

    private static bool ReadSystemIsLight()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue(AppsUseLightThemeValue) is int value && value != 0;
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static void SetBrush(ResourceDictionary resources, string key, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        resources[key] = brush;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);
}
