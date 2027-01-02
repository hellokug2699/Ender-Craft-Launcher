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
/// 安装程序跟随 Windows 系统深浅色模式并实时响应系统主题切换，同时同步 DWM 标题栏颜色。
/// 色板与 ECL 主程序 ThemeColors.Dark.xaml / ThemeColors.Light.xaml 保持一致。
/// </summary>
internal static class SystemThemeHelper
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    private static bool _isDark = true;
    private static bool _registered;
    private static ResourceDictionary? _resources;

    public static void ApplySystemTheme(ResourceDictionary resources)
    {
        _resources = resources;
        ApplyCurrentTheme();

        if (!_registered)
        {
            _registered = true;
            EventManager.RegisterClassHandler(
                typeof(Window),
                FrameworkElement.LoadedEvent,
                new RoutedEventHandler(OnWindowLoaded));

            if (OperatingSystem.IsWindows())
            {
                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            }
        }
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        _ = app.Dispatcher.BeginInvoke(() =>
        {
            ApplyCurrentTheme();
            foreach (Window window in app.Windows)
            {
                ApplyTitleBar(window);
            }
        });
    }

    private static void ApplyCurrentTheme()
    {
        if (_resources is null)
        {
            return;
        }

        var isLight = ReadSystemIsLight();
        _isDark = !isLight;

        if (isLight)
        {
            SetBrush(_resources, "MdBackgroundBrush", 0xF5, 0xF4, 0xF8);
            SetBrush(_resources, "MdSurfaceBrush", 0xF5, 0xF4, 0xF8);
            SetBrush(_resources, "MdSurfaceContainerLowBrush", 0xFF, 0xFF, 0xFF);
            SetBrush(_resources, "MdSurfaceContainerHighBrush", 0xF0, 0xEC, 0xF7);
            SetBrush(_resources, "MdSurfaceContainerHighestBrush", 0xE8, 0xE1, 0xF2);
            SetBrush(_resources, "MdProgressTrackBrush", 0xD5, 0xCE, 0xE4);
            SetBrush(_resources, "MdInputBrush", 0xFF, 0xFF, 0xFF);
            SetBrush(_resources, "MdOnSurfaceBrush", 0x29, 0x25, 0x36);
            SetBrush(_resources, "MdOnSurfaceVariantBrush", 0x4B, 0x45, 0x59);
            SetBrush(_resources, "MdPrimaryBrush", 0x70, 0x46, 0xB8);
            SetBrush(_resources, "MdPrimaryHoverBrush", 0x60, 0x39, 0x9F);
            SetBrush(_resources, "MdPrimaryPressedBrush", 0x4F, 0x2E, 0x87);
            SetBrush(_resources, "MdOnPrimaryBrush", 0xFF, 0xFF, 0xFF);
            SetBrush(_resources, "MdOutlineBrush", 0x80, 0x7A, 0x8F);
            SetBrush(_resources, "MdOutlineHoverBrush", 0x6A, 0x64, 0x78);
            SetBrush(_resources, "MdOutlineVariantBrush", 0xDE, 0xD9, 0xE8);
            SetBrush(_resources, "MdPrimaryContainerBrush", 0xEE, 0xE7, 0xF8);
            SetBrush(_resources, "MdOutlinePrimaryBrush", 0xD4, 0xC4, 0xED);
            SetBrush(_resources, "MdWarningBrush", 0x8A, 0x5E, 0x00);
            SetBrush(_resources, "MdWarningContainerBrush", 0xFF, 0xF6, 0xDD);
            SetBrush(_resources, "MdOutlineWarningBrush", 0xE8, 0xCD, 0x8A);
            SetBrush(_resources, "MdSuccessBrush", 0x18, 0x7A, 0x55);
            SetBrush(_resources, "MdSuccessContainerBrush", 0xE9, 0xF7, 0xEF);
            SetBrush(_resources, "MdOutlineSuccessBrush", 0xA8, 0xDF, 0xBE);
            SetBrush(_resources, "MdErrorBrush", 0xB0, 0x28, 0x35);
            SetBrush(_resources, "MdErrorHoverBrush", 0xFA, 0xDD, 0xE1);
            SetBrush(_resources, "MdErrorPressedBrush", 0xF4, 0xCC, 0xD2);
            SetBrush(_resources, "MdErrorContainerBrush", 0xFD, 0xEC, 0xEE);
            SetBrush(_resources, "MdOutlineErrorBrush", 0xF0, 0xC2, 0xC6);
            SetBrush(_resources, "MdScrollThumbBrush", 0x80, 0x7A, 0x8F);
            SetBrush(_resources, "MdScrollThumbHoverBrush", 0x6A, 0x64, 0x78);
        }
        else
        {
            SetBrush(_resources, "MdBackgroundBrush", 0x0F, 0x0E, 0x14);
            SetBrush(_resources, "MdSurfaceBrush", 0x0F, 0x0E, 0x14);
            SetBrush(_resources, "MdSurfaceContainerLowBrush", 0x17, 0x15, 0x1F);
            SetBrush(_resources, "MdSurfaceContainerHighBrush", 0x25, 0x21, 0x31);
            SetBrush(_resources, "MdSurfaceContainerHighestBrush", 0x2C, 0x26, 0x39);
            SetBrush(_resources, "MdProgressTrackBrush", 0x38, 0x32, 0x4B);
            SetBrush(_resources, "MdInputBrush", 0x1B, 0x18, 0x24);
            SetBrush(_resources, "MdOnSurfaceBrush", 0xF3, 0xF2, 0xF7);
            SetBrush(_resources, "MdOnSurfaceVariantBrush", 0xA6, 0xA2, 0xB5);
            SetBrush(_resources, "MdPrimaryBrush", 0xA8, 0x7E, 0xFF);
            SetBrush(_resources, "MdPrimaryHoverBrush", 0xB5, 0x92, 0xFF);
            SetBrush(_resources, "MdPrimaryPressedBrush", 0x95, 0x6C, 0xF5);
            SetBrush(_resources, "MdOnPrimaryBrush", 0x15, 0x0B, 0x26);
            SetBrush(_resources, "MdOutlineBrush", 0x7C, 0x76, 0x92);
            SetBrush(_resources, "MdOutlineHoverBrush", 0x93, 0x8E, 0xA7);
            SetBrush(_resources, "MdOutlineVariantBrush", 0x2B, 0x25, 0x39);
            SetBrush(_resources, "MdPrimaryContainerBrush", 0x27, 0x1E, 0x3D);
            SetBrush(_resources, "MdOutlinePrimaryBrush", 0x3D, 0x2C, 0x63);
            SetBrush(_resources, "MdWarningBrush", 0xE9, 0xB9, 0x49);
            SetBrush(_resources, "MdWarningContainerBrush", 0x33, 0x29, 0x0F);
            SetBrush(_resources, "MdOutlineWarningBrush", 0x5C, 0x4A, 0x1F);
            SetBrush(_resources, "MdSuccessBrush", 0x4B, 0xDA, 0x9F);
            SetBrush(_resources, "MdSuccessContainerBrush", 0x16, 0x29, 0x20);
            SetBrush(_resources, "MdOutlineSuccessBrush", 0x29, 0x52, 0x3D);
            SetBrush(_resources, "MdErrorBrush", 0xF4, 0x79, 0x7F);
            SetBrush(_resources, "MdErrorHoverBrush", 0x3B, 0x20, 0x29);
            SetBrush(_resources, "MdErrorPressedBrush", 0x47, 0x23, 0x2E);
            SetBrush(_resources, "MdErrorContainerBrush", 0x2E, 0x1A, 0x21);
            SetBrush(_resources, "MdOutlineErrorBrush", 0x4E, 0x27, 0x31);
            SetBrush(_resources, "MdScrollThumbBrush", 0x9A, 0x94, 0xAD);
            SetBrush(_resources, "MdScrollThumbHoverBrush", 0xAA, 0xA4, 0xBD);
        }
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window)
        {
            ApplyTitleBar(window);
        }
    }

    private static void ApplyTitleBar(Window window)
    {
        if (!OperatingSystem.IsWindows())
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
