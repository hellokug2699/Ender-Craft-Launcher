// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Ecl.App.Services;

/// <summary>
/// 同步 Windows 10/11 原生窗口标题栏的深浅色外观（DWMWA_USE_IMMERSIVE_DARK_MODE），
/// 使主窗口、启动屏、下载任务窗及独立工作区窗口在深色/浅色主题下与界面融为一体。
/// </summary>
public static class WindowTitleBarTheme
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    private static bool _currentIsDark = true;
    private static bool _classHandlerRegistered;

    public static void Initialize(bool isDark)
    {
        _currentIsDark = isDark;
        if (!_classHandlerRegistered)
        {
            _classHandlerRegistered = true;
            EventManager.RegisterClassHandler(
                typeof(Window),
                FrameworkElement.LoadedEvent,
                new RoutedEventHandler(OnAnyWindowLoaded));
        }

        ApplyToOpenWindows(isDark);
    }

    public static void ApplyToOpenWindows(bool isDark)
    {
        _currentIsDark = isDark;
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        foreach (Window window in app.Windows)
        {
            Apply(window, isDark);
        }
    }

    public static void Apply(Window window, bool isDark)
    {
        if (!OperatingSystem.IsWindows() || window is null)
        {
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var enabled = isDark ? 1 : 0;
        var hr = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        if (hr != 0)
        {
            _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeLegacy, ref enabled, sizeof(int));
        }
    }

    private static void OnAnyWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window)
        {
            Apply(window, _currentIsDark);
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);
}
