// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO;
using System.Linq;
using System.Security;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Ecl.Configuration.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Ecl.App.Services;

/// <summary>用户选择的主题模式（ADR 0073 §2）；持久化的是模式，不是解析后的主题。</summary>
public enum EclThemeMode
{
    System,
    Light,
    Dark,
}

/// <summary>实际生效的主题变体。</summary>
public enum ThemeVariant
{
    Dark,
    Light,
}

/// <summary>系统应用主题偏好来源；无法读取时返回 null，由解析器回退到 Dark。</summary>
public interface ISystemThemeSource
{
    bool? IsLightTheme { get; }

    event EventHandler? Changed;
}

/// <summary>
/// Windows 应用主题偏好：读取 HKCU Themes/Personalize 的 AppsUseLightTheme，
/// 并通过 SystemEvents.UserPreferenceChanged 接收系统主题变化。
/// </summary>
public sealed class WindowsSystemThemeSource : ISystemThemeSource, IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    private bool _subscribed;

    public WindowsSystemThemeSource()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _subscribed = true;
    }

    public bool? IsLightTheme => ReadIsLightTheme();

    public event EventHandler? Changed;

    public static bool? ReadIsLightTheme()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue(AppsUseLightThemeValue) is int value
                ? value != 0
                : null;
        }
        catch (Exception exception) when (
            exception is SecurityException or UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (!_subscribed)
        {
            return;
        }

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _subscribed = false;
    }
}

/// <summary>主题资源替换入口；测试使用替身验证解析与监听，不触碰真实 Application 资源。</summary>
public interface IThemeResourceApplier
{
    ThemeVariant? AppliedVariant { get; }

    void Apply(ThemeVariant variant);
}

/// <summary>
/// 通过替换应用资源中的颜色字典应用主题。共享画刷保持同一实例，
/// 其 Color 使用 DynamicResource，因此所有消费者（含转换器返回的画刷）同步更新。
/// </summary>
public sealed class WpfThemeResourceApplier : IThemeResourceApplier
{
    public const string MarkerKey = "ThemeVariantMarker";
    public const string DarkSource = "pack://application:,,,/ECL;component/Themes/ThemeColors.Dark.xaml";
    public const string LightSource = "pack://application:,,,/ECL;component/Themes/ThemeColors.Light.xaml";

    private readonly ResourceDictionary? _resources;

    public WpfThemeResourceApplier()
    {
    }

    /// <summary>测试可传入独立的资源树，避免改变进程级 Application 资源的线程归属。</summary>
    internal WpfThemeResourceApplier(ResourceDictionary resources)
    {
        ArgumentNullException.ThrowIfNull(resources);
        _resources = resources;
    }

    public ThemeVariant? AppliedVariant { get; private set; }

    public void Apply(ThemeVariant variant)
    {
        var resources = _resources ?? Application.Current?.Resources
            ?? throw new InvalidOperationException("WPF Application 尚未创建，无法应用主题。");
        var dictionaries = resources.MergedDictionaries;
        var index = FindThemeDictionary(dictionaries);
        if (index < 0)
        {
            throw new InvalidOperationException("应用资源中缺少主题颜色字典。");
        }

        dictionaries[index] = new ResourceDictionary
        {
            Source = new Uri(
                variant == ThemeVariant.Light ? LightSource : DarkSource,
                UriKind.Absolute),
        };
        AppliedVariant = variant;

        // 颜色字典热替换不保证 DynamicResource 立即重新求值；画刷实例又必须保持稳定，
        // 供 StaticResource、转换器和自绘控件继续使用。因此显式把共享画刷同步到新颜色。
        SyncBrushColors(resources, dictionaries);
    }

    private static void SyncBrushColors(
        ResourceDictionary resources,
        IList<ResourceDictionary> dictionaries)
    {
        var brushes = dictionaries.FirstOrDefault(dictionary => dictionary.Contains("BackgroundBrush"));
        if (brushes is null)
        {
            return;
        }

        foreach (var key in brushes.Keys
                     .Cast<object>()
                     .OfType<string>()
                     .Where(key => key.EndsWith("Brush", StringComparison.Ordinal))
                     .ToList())
        {
            if (brushes[key] is not SolidColorBrush brush || brush.IsFrozen)
            {
                continue;
            }

            var colorKey = string.Concat(key.AsSpan(0, key.Length - "Brush".Length), "Color");
            if (resources[colorKey] is Color color)
            {
                brush.Color = color;
            }
        }
    }

    public static int FindThemeDictionary(IList<ResourceDictionary> dictionaries)
    {
        ArgumentNullException.ThrowIfNull(dictionaries);

        for (var index = 0; index < dictionaries.Count; index++)
        {
            if (dictionaries[index].Contains(MarkerKey))
            {
                return index;
            }
        }

        return -1;
    }
}

public interface IThemeService
{
    EclThemeMode Mode { get; }

    ThemeVariant EffectiveVariant { get; }

    event EventHandler? Changed;

    /// <summary>重新读取偏好与系统主题并应用；设置变更与系统主题变化时自动调用。</summary>
    void Refresh();
}

public sealed class ThemeService : IThemeService, IDisposable
{
    private readonly ISettingsService _settings;
    private readonly ISystemThemeSource _systemTheme;
    private readonly IThemeResourceApplier _applier;
    private readonly Dispatcher? _dispatcher;
    private readonly ILogger<ThemeService>? _logger;

    private EclThemeMode _mode;
    private ThemeVariant _effective;
    private bool _disposed;

    public ThemeService(
        ISettingsService settings,
        ISystemThemeSource systemTheme,
        IThemeResourceApplier applier,
        Dispatcher? dispatcher = null,
        ILogger<ThemeService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(systemTheme);
        ArgumentNullException.ThrowIfNull(applier);

        _settings = settings;
        _systemTheme = systemTheme;
        _applier = applier;
        _dispatcher = dispatcher;
        _logger = logger;

        _mode = ThemeModeParser.Parse(settings.Get<string>(LauncherKeys.ThemeMode));
        _effective = ThemeResolver.Resolve(_mode, systemTheme.IsLightTheme);
        ApplyVariant(_effective);

        settings.Changed += OnSettingsChanged;
        systemTheme.Changed += OnSystemThemeChanged;
    }

    public EclThemeMode Mode => _mode;

    public ThemeVariant EffectiveVariant => _effective;

    public event EventHandler? Changed;

    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        // 设置服务与 SystemEvents 可能从非 UI 线程触发；读取、资源替换与画刷更新
        // 全部保持在 UI 线程，避免跨线程访问资源与 Freezable。
        if (_dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            try
            {
                dispatcher.BeginInvoke(new Action(Refresh));
            }
            catch (InvalidOperationException exception)
            {
                // Dispatcher 已在关闭：不再更新资源，避免退出阶段抛错。
                _logger?.LogDebug(exception, "主题切换在 Dispatcher 关闭后到达，已忽略。");
            }

            return;
        }

        var mode = ThemeModeParser.Parse(_settings.Get<string>(LauncherKeys.ThemeMode));
        _mode = mode;
        var variant = ThemeResolver.Resolve(mode, _systemTheme.IsLightTheme);
        ApplyVariant(variant);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        _systemTheme.Changed -= OnSystemThemeChanged;
    }

    private void ApplyVariant(ThemeVariant variant)
    {
        if (_applier.AppliedVariant == variant)
        {
            _effective = variant;
            return;
        }

        _applier.Apply(variant);
        _effective = variant;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (_disposed ||
            e.InstanceId is not null ||
            !string.Equals(e.Key, LauncherKeys.ThemeMode, StringComparison.Ordinal))
        {
            return;
        }

        Refresh();
    }

    private void OnSystemThemeChanged(object? sender, EventArgs e)
    {
        if (_disposed || _mode != EclThemeMode.System)
        {
            return;
        }

        Refresh();
    }
}

/// <summary>主题模式字符串解析；未知或缺失值按 System 处理。</summary>
public static class ThemeModeParser
{
    public static EclThemeMode Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        LauncherKeys.ThemeModes.Light => EclThemeMode.Light,
        LauncherKeys.ThemeModes.Dark => EclThemeMode.Dark,
        _ => EclThemeMode.System,
    };

    public static string ToSettingValue(EclThemeMode mode) => mode switch
    {
        EclThemeMode.Light => LauncherKeys.ThemeModes.Light,
        EclThemeMode.Dark => LauncherKeys.ThemeModes.Dark,
        _ => LauncherKeys.ThemeModes.System,
    };
}

/// <summary>SYSTEM 模式解析；系统偏好无法读取时回退 Dark（ADR 0073 §2）。</summary>
public static class ThemeResolver
{
    public static ThemeVariant Resolve(EclThemeMode mode, bool? systemIsLight) => mode switch
    {
        EclThemeMode.Light => ThemeVariant.Light,
        EclThemeMode.Dark => ThemeVariant.Dark,
        _ => systemIsLight == true ? ThemeVariant.Light : ThemeVariant.Dark,
    };
}

/// <summary>
/// 启动早期应用初始主题：SplashWindow 在 DI 容器建立前显示，必须先按持久化模式
/// 与系统偏好选择颜色字典，避免启动窗口闪烁或先深后浅。
/// </summary>
public static class ThemeBootstrap
{
    public static ThemeVariant ApplyInitial(string? persistedMode)
    {
        var mode = ThemeModeParser.Parse(persistedMode);
        var variant = ThemeResolver.Resolve(
            mode,
            mode == EclThemeMode.System ? WindowsSystemThemeSource.ReadIsLightTheme() : null);
        try
        {
            new WpfThemeResourceApplier().Apply(variant);
        }
        catch (Exception exception)
        {
            // 初始主题失败时保留 App.xaml 已合并的 Dark；不阻断启动。
            System.Diagnostics.Trace.WriteLine($"应用初始主题失败，保留默认 Dark：{exception.Message}");
        }

        return variant;
    }
}
