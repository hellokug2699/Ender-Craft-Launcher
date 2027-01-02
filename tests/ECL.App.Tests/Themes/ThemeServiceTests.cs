// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Xml.Linq;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.Configuration.Settings;
using Xunit;

namespace Ecl.App.Tests.Themes;

/// <summary>
/// ADR 0073 主题层契约：模式解析与回退、系统跟随、显式模式不跟随系统、
/// 解析结果不写回偏好、两套颜色字典键名一致，以及替换颜色字典后既有画刷同步更新。
/// </summary>
public sealed class ThemeServiceTests
{
    private const string ThemeKey = "launcher.themeMode";

    [Theory]
    [InlineData(null, EclThemeMode.System)]
    [InlineData("", EclThemeMode.System)]
    [InlineData("system", EclThemeMode.System)]
    [InlineData("LIGHT", EclThemeMode.Light)]
    [InlineData(" dark ", EclThemeMode.Dark)]
    [InlineData("sepia", EclThemeMode.System)]
    public void ModeParserFallsBackToSystemForUnknownValues(string? raw, EclThemeMode expected)
    {
        Assert.Equal(expected, ThemeModeParser.Parse(raw));
    }

    [Theory]
    [InlineData(EclThemeMode.Light, null, ThemeVariant.Light)]
    [InlineData(EclThemeMode.Dark, true, ThemeVariant.Dark)]
    [InlineData(EclThemeMode.System, true, ThemeVariant.Light)]
    [InlineData(EclThemeMode.System, false, ThemeVariant.Dark)]
    [InlineData(EclThemeMode.System, null, ThemeVariant.Dark)]
    public void ResolverFollowsExplicitModesAndFallsBackToDark(
        EclThemeMode mode,
        bool? systemIsLight,
        ThemeVariant expected)
    {
        Assert.Equal(expected, ThemeResolver.Resolve(mode, systemIsLight));
    }

    [Fact]
    public void ConstructionAppliesPersistedExplicitMode()
    {
        var settings = new FakeSettingsService();
        settings.Values[ThemeKey] = "light";
        var system = new FakeSystemThemeSource { IsLightTheme = false };
        var applier = new FakeThemeApplier();
        using var service = new ThemeService(settings, system, applier);

        Assert.Equal(EclThemeMode.Light, service.Mode);
        Assert.Equal(ThemeVariant.Light, service.EffectiveVariant);
        Assert.Equal(ThemeVariant.Light, applier.AppliedVariant);
    }

    [Fact]
    public void SystemModeFollowsTheSystemPreference()
    {
        var settings = new FakeSettingsService();
        var system = new FakeSystemThemeSource { IsLightTheme = true };
        var applier = new FakeThemeApplier();
        using var service = new ThemeService(settings, system, applier);

        Assert.Equal(ThemeVariant.Light, service.EffectiveVariant);
    }

    [Fact]
    public void UnreadableSystemPreferenceFallsBackToDark()
    {
        var settings = new FakeSettingsService();
        var system = new FakeSystemThemeSource { IsLightTheme = null };
        var applier = new FakeThemeApplier();
        using var service = new ThemeService(settings, system, applier);

        Assert.Equal(ThemeVariant.Dark, service.EffectiveVariant);
    }

    [Fact]
    public void SystemModeAppliesSystemThemeChanges()
    {
        var settings = new FakeSettingsService();
        var system = new FakeSystemThemeSource { IsLightTheme = false };
        var applier = new FakeThemeApplier();
        using var service = new ThemeService(settings, system, applier);

        system.Set(true);
        Assert.Equal(ThemeVariant.Light, service.EffectiveVariant);
        Assert.Equal(ThemeVariant.Light, applier.AppliedVariant);

        system.Set(false);
        Assert.Equal(ThemeVariant.Dark, service.EffectiveVariant);
    }

    [Fact]
    public void ExplicitModeIgnoresSystemThemeChanges()
    {
        var settings = new FakeSettingsService();
        settings.Values[ThemeKey] = "dark";
        var system = new FakeSystemThemeSource { IsLightTheme = false };
        var applier = new FakeThemeApplier();
        using var service = new ThemeService(settings, system, applier);

        system.Set(true);

        Assert.Equal(ThemeVariant.Dark, service.EffectiveVariant);
        Assert.Single(applier.Applied);
    }

    [Fact]
    public void ChangingTheSettingAppliesTheNewModeImmediately()
    {
        var settings = new FakeSettingsService();
        var system = new FakeSystemThemeSource { IsLightTheme = false };
        var applier = new FakeThemeApplier();
        using var service = new ThemeService(settings, system, applier);

        settings.Values[ThemeKey] = "light";
        settings.RaiseChanged(ThemeKey);

        Assert.Equal(EclThemeMode.Light, service.Mode);
        Assert.Equal(ThemeVariant.Light, service.EffectiveVariant);
    }

    [Fact]
    public void OtherSettingChangesAndInstanceScopedWritesAreIgnored()
    {
        var settings = new FakeSettingsService();
        var system = new FakeSystemThemeSource { IsLightTheme = false };
        var applier = new FakeThemeApplier();
        using var service = new ThemeService(settings, system, applier);

        settings.RaiseChanged("launcher.fontSize");
        settings.RaiseChanged(ThemeKey, instanceId: "instance-1");

        Assert.Single(applier.Applied);
    }

    [Fact]
    public void ResolvedVariantIsNeverWrittenBackAsAMode()
    {
        var settings = new FakeSettingsService();
        var system = new FakeSystemThemeSource { IsLightTheme = true };
        using var service = new ThemeService(settings, system, new FakeThemeApplier());

        system.Set(true);
        system.Set(false);

        // 只持久化模式；解析结果不写回。
        Assert.False(settings.Values.ContainsKey(ThemeKey));
    }

    [Fact]
    public void DisposeStopsListening()
    {
        var settings = new FakeSettingsService();
        var system = new FakeSystemThemeSource { IsLightTheme = false };
        var applier = new FakeThemeApplier();
        var service = new ThemeService(settings, system, applier);
        service.Dispose();

        system.Set(true);
        settings.RaiseChanged(ThemeKey);

        Assert.Single(applier.Applied);
    }

    [Fact]
    public void ThemeDictionariesDefineTheSameSemanticKeys()
    {
        var dark = ReadThemeKeys("src/ECL.App/Themes/ThemeColors.Dark.xaml");
        var light = ReadThemeKeys("src/ECL.App/Themes/ThemeColors.Light.xaml");

        Assert.Equal(dark.Keys.OrderBy(key => key, StringComparer.Ordinal), light.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Equal("dark", ReadThemeMarker("src/ECL.App/Themes/ThemeColors.Dark.xaml"));
        Assert.Equal("light", ReadThemeMarker("src/ECL.App/Themes/ThemeColors.Light.xaml"));

        string[] requiredColors =
        [
            "BackgroundColor", "SidebarColor", "SurfaceColor", "SurfaceAltColor", "InputColor",
            "SurfaceHoverColor", "SurfacePressedColor", "BorderColor", "BorderSoftColor", "BorderStrongColor",
            "TextPrimaryColor", "TextSecondaryColor", "TextMutedColor", "AccentColor", "AccentHoverColor",
            "AccentPressedColor", "AccentSoftColor", "AccentGlowColor", "AccentBorderColor", "AccentTextColor",
            "SuccessColor", "WarningColor", "DangerColor", "ScrimColor", "PreviewOverlayColor",
            "ShadowColor", "DialogShadowColor", "StatusCircleFillColor",
            "ControlBorderColor", "ControlBorderHoverColor",
        ];
        foreach (var key in requiredColors)
        {
            Assert.True(dark.ContainsKey(key), $"Dark 缺少 {key}");
            Assert.True(light.ContainsKey(key), $"Light 缺少 {key}");
        }

        Assert.All(
            dark.Where(pair => pair.Key.EndsWith("Color", StringComparison.Ordinal)),
            pair => Assert.Equal("Color", pair.Value));
        Assert.All(
            light.Where(pair => pair.Key.EndsWith("Color", StringComparison.Ordinal)),
            pair => Assert.Equal("Color", pair.Value));
        Assert.Equal("Double", dark["ShadowOpacity"]);
        Assert.Equal("Double", dark["DialogShadowOpacity"]);
        Assert.Equal("Double", light["ShadowOpacity"]);
        Assert.Equal("Double", light["DialogShadowOpacity"]);
    }

    [Fact]
    public void SharedStylesDoNotDefineColorsAndUsePaletteBindings()
    {
        var theme = ReadSource("src/ECL.App/Themes/Theme.xaml");

        Assert.DoesNotContain("<Color x:Key=", theme, StringComparison.Ordinal);
        Assert.DoesNotContain("Color=\"{DynamicResource", theme, StringComparison.Ordinal);
        Assert.Contains(
            "Color=\"{Binding [BackgroundColor], Source={x:Static services:ThemePalette.Current}}\"",
            theme,
            StringComparison.Ordinal);
        Assert.Contains("PreviewOverlayBrush", theme, StringComparison.Ordinal);
        Assert.Contains("StatusCircleFillBrush", theme, StringComparison.Ordinal);
    }

    [Fact]
    public void MaterialPilotUsesCentralSemanticTokensWithoutASecondPalette()
    {
        var app = ReadSource("src/ECL.App/App.xaml");
        var material = ReadSource("src/ECL.App/Themes/Material3Tokens.xaml");
        var content = ReadSource("src/ECL.App/Views/ContentDiscoveryView.xaml");

        Assert.Contains("Themes/Material3Tokens.xaml", app, StringComparison.Ordinal);
        Assert.DoesNotContain("<Color x:Key=", material, StringComparison.Ordinal);
        Assert.DoesNotContain("=\"#", material, StringComparison.Ordinal);
        Assert.Contains("MdPrimaryBrush", material, StringComparison.Ordinal);
        Assert.Contains("MdShapeMedium", material, StringComparison.Ordinal);
        Assert.Contains("MdTitleLargeText", material, StringComparison.Ordinal);
        Assert.Contains("MdStateFocusOpacity", material, StringComparison.Ordinal);
        Assert.Contains("MdSurfaceContainerLowBrush", content, StringComparison.Ordinal);
        Assert.Contains("CoverFallback", content, StringComparison.Ordinal);
        Assert.Contains("WrapPanel", content, StringComparison.Ordinal);
        Assert.DoesNotContain("FontSize=\"9\"", content, StringComparison.Ordinal);
        Assert.DoesNotContain("FontSize=\"10\"", content, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryPageFamilyUsesMaterialRolesTypographyAndShapes()
    {
        var files = new DirectoryInfo(Path.GetDirectoryName(ReadSourceFile("src/ECL.App/Views/HomeView.xaml"))!)
            .EnumerateFiles("*.xaml", SearchOption.AllDirectories)
            .Concat(new DirectoryInfo(Path.GetDirectoryName(ReadSourceFile("src/ECL.App/Dialogs/Views/DialogHostView.xaml"))!).EnumerateFiles("*.xaml", SearchOption.AllDirectories))
            .Concat(new DirectoryInfo(Path.GetDirectoryName(ReadSourceFile("src/ECL.App/Shell/MainWindow.xaml"))!).EnumerateFiles("*.xaml", SearchOption.AllDirectories))
            .Concat(new DirectoryInfo(Path.GetDirectoryName(ReadSourceFile("src/ECL.App/Controls/PageHeader.xaml"))!).EnumerateFiles("*.xaml", SearchOption.AllDirectories))
            .ToArray();

        Assert.True(files.Length >= 45, $"Expected broad application coverage, found {files.Length} XAML files.");
        foreach (var file in files)
        {
            var text = File.ReadAllText(file.FullName);
            Assert.DoesNotContain("FontSize=\"9\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("FontSize=\"10\"", text, StringComparison.Ordinal);
            Assert.DoesNotMatch("CornerRadius=\"\\d+\"", text);
            Assert.DoesNotMatch("\\{DynamicResource (Surface|TextMuted|TextSecondary|Accent|Danger|Warning|Success)[A-Za-z]*Brush\\}", text);
        }
    }

    [Fact]
    public void InstallerWindowsUseItsCentralMaterialDictionary()
    {
        var app = ReadSource("src/ECL.Installer/App.xaml");
        Assert.Contains("MdSurfaceBrush", app, StringComparison.Ordinal);
        Assert.Contains("MdShapeLarge", app, StringComparison.Ordinal);
        Assert.Contains("MdBodyMediumText", app, StringComparison.Ordinal);

        foreach (var path in new[]
                 {
                     "src/ECL.Installer/MainWindow.xaml",
                     "src/ECL.Installer/IntegrityWindow.xaml",
                 })
        {
            var page = ReadSource(path);
            Assert.DoesNotContain("=\"#", page, StringComparison.Ordinal);
            Assert.DoesNotMatch("CornerRadius=\"\\d+\"", page);
            Assert.DoesNotContain("FontSize=\"9\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain("FontSize=\"10\"", page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SplashAndStatusCircleUseSemanticResourcesOnly()
    {
        var splash = ReadSource("src/ECL.App/SplashWindow.xaml");
        Assert.DoesNotContain("#", splash, StringComparison.Ordinal);
        Assert.Contains("{DynamicResource MdSurfaceBrush}", splash, StringComparison.Ordinal);

        var circle = ReadSource("src/ECL.App/Controls/SecurityStatusCircle.xaml");
        Assert.DoesNotContain("=\"White\"", circle, StringComparison.Ordinal);
        Assert.Contains("StatusCircleFillBrush", circle, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplierFindsTheMarkedThemeDictionary()
    {
        var dictionaries = new List<ResourceDictionary>
        {
            new(),
            new() { [WpfThemeResourceApplier.MarkerKey] = "dark" },
            new(),
        };

        Assert.Equal(1, WpfThemeResourceApplier.FindThemeDictionary(dictionaries));
        Assert.Equal(-1, WpfThemeResourceApplier.FindThemeDictionary([new ResourceDictionary()]));
    }

    [Fact]
    public void SwitchingTheColorDictionaryUpdatesExistingBrushes()
    {
        using var ui = new UiThread();
        var result = ui.Invoke(() =>
        {
            // 初始化 WPF 的 pack:// 解析（共享 Application 的画刷在 TestApplication 中冻结，
            // 本测试只使用独立资源树，不改变它们的线程归属）。
            TestApplication.Ensure();
            var resources = new ResourceDictionary();
            resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(WpfThemeResourceApplier.DarkSource, UriKind.Absolute),
            });
            resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/ECL;component/Themes/Theme.xaml", UriKind.Absolute),
            });

            var applier = new WpfThemeResourceApplier(resources);
            applier.Apply(ThemeVariant.Dark);
            var brush = resources["BackgroundBrush"] as SolidColorBrush;
            var darkResource = resources["BackgroundColor"] is Color darkValue ? darkValue : default;
            var darkColor = brush?.Color ?? default;

            applier.Apply(ThemeVariant.Light);
            var lightResource = resources["BackgroundColor"] is Color lightValue ? lightValue : default;
            var lightColor = brush?.Color ?? default;
            var sameBrush = brush is not null && ReferenceEquals(brush, resources["BackgroundBrush"]);

            // 恢复调色板，避免影响其它测试类（共享 Application 的画刷已冻结，不受影响）。
            applier.Apply(ThemeVariant.Dark);
            return (HasBrush: brush is not null, IsFrozen: brush?.IsFrozen ?? true, darkResource, darkColor, lightResource, lightColor, sameBrush);
        });

        Assert.True(result.HasBrush);
        Assert.False(result.IsFrozen, "主题画刷不应被冻结，否则切换后无法更新。");
        Assert.NotEqual(result.darkResource, result.lightResource);
        Assert.NotEqual(result.darkColor, result.lightColor);
        Assert.Equal(Color.FromRgb(0xF5, 0xF4, 0xF8), result.lightColor);
        Assert.True(result.sameBrush);
    }

    [Fact]
    public void TextAndIconColorsMeetContrastTargetsInBothThemes()
    {
        string[] surfaces =
        [
            "BackgroundColor", "SidebarColor", "SurfaceColor", "SurfaceAltColor",
            "InputColor", "SurfaceHoverColor", "SurfacePressedColor",
        ];
        var pairs = new List<(string Text, string Surface)>();
        foreach (var text in new[] { "TextPrimaryColor", "TextSecondaryColor", "TextMutedColor", "AccentColor" })
        {
            foreach (var surface in surfaces)
            {
                pairs.Add((text, surface));
            }
        }

        pairs.AddRange(
        [
            ("AccentTextColor", "AccentColor"),
            ("AccentTextColor", "AccentHoverColor"),
            ("AccentTextColor", "AccentPressedColor"),
            ("OnStatusTextColor", "SuccessColor"),
            ("OnStatusTextColor", "WarningColor"),
            ("OnStatusTextColor", "DangerColor"),
            ("OnStatusTextColor", "ModUnknownColor"),
            ("OnStatusTextColor", "SuccessHoverColor"),
            ("OnStatusTextColor", "SuccessPressedColor"),
            ("DangerColor", "DangerHoverColor"),
            ("DangerColor", "DangerPressedColor"),
            ("OnSecondaryContainerColor", "SecondaryContainerColor"),
            ("OnLightTextColor", "StatusCircleFillColor"),
        ]);
        foreach (var status in new[] { "DangerColor", "WarningColor", "SuccessColor", "ModUnknownColor" })
        {
            foreach (var surface in new[] { "SurfaceColor", "SurfaceAltColor", "BackgroundColor", "InputColor" })
            {
                pairs.Add((status, surface));
            }
        }

        foreach (var loader in new[]
                 {
                     "LoaderForgeColor", "LoaderNeoForgeColor", "LoaderFabricColor",
                     "LoaderCleanroomColor", "LoaderUnknownColor",
                 })
        {
            foreach (var surface in new[] { "SurfaceColor", "SurfaceAltColor", "BackgroundColor" })
            {
                pairs.Add((loader, surface));
            }
        }

        foreach (var text in new[] { "TextPrimaryColor", "TextSecondaryColor" })
        {
            foreach (var surface in new[] { "WarningSoftColor", "DangerSoftColor", "AccentSoftColor" })
            {
                pairs.Add((text, surface));
            }
        }

        foreach (var path in new[]
                 {
                     "src/ECL.App/Themes/ThemeColors.Dark.xaml",
                     "src/ECL.App/Themes/ThemeColors.Light.xaml",
                 })
        {
            var colors = ReadThemeColors(path);
            foreach (var (text, surface) in pairs)
            {
                var ratio = ContrastRatio(colors[text], colors[surface]);
                Assert.True(
                    ratio >= 4.5,
                    $"{path}: {text} on {surface} = {ratio:F2}:1，低于 4.5:1");
            }
        }
    }

    [Fact]
    public void ControlBoundariesMeetNonTextContrastTargetsInBothThemes()
    {
        string[] surfaces =
        [
            "BackgroundColor", "SidebarColor", "SurfaceColor", "SurfaceAltColor",
            "InputColor", "SurfaceHoverColor", "SurfacePressedColor",
        ];

        foreach (var path in new[]
                 {
                     "src/ECL.App/Themes/ThemeColors.Dark.xaml",
                     "src/ECL.App/Themes/ThemeColors.Light.xaml",
                 })
        {
            var colors = ReadThemeColors(path);
            foreach (var token in new[]
                     {
                         "ControlBorderColor", "ControlBorderHoverColor",
                         "ScrollThumbColor", "ScrollThumbHoverColor",
                     })
            {
                foreach (var surface in surfaces)
                {
                    var ratio = ContrastRatio(colors[token], colors[surface]);
                    Assert.True(
                        ratio >= 3.0,
                        $"{path}: {token} on {surface} = {ratio:F2}:1，低于 3:1");
                }
            }
        }
    }

    [Fact]
    public void SharedThemeDefinesModernControlTemplatesWithoutSynthesizedSemiBoldOrMicroFonts()
    {
        var theme = ReadSource("src/ECL.App/Themes/Theme.xaml");
        Assert.Contains("TargetType=\"ProgressBar\"", theme, StringComparison.Ordinal);
        Assert.Contains("TargetType=\"Slider\"", theme, StringComparison.Ordinal);
        Assert.Contains("TargetType=\"Expander\"", theme, StringComparison.Ordinal);
        Assert.Contains("TargetType=\"TreeView\"", theme, StringComparison.Ordinal);
        Assert.Contains("TargetType=\"TreeViewItem\"", theme, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"SuccessButtonTemplate\"", theme, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"ToolbarDangerButton\"", theme, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"UiMonoFontFamily\"", theme, StringComparison.Ordinal);
        Assert.Contains("MdStateHoverOpacity", theme, StringComparison.Ordinal);
        Assert.Contains("MdStateDisabledOpacity", theme, StringComparison.Ordinal);
        Assert.Contains("MdFocusRingThickness", theme, StringComparison.Ordinal);

        foreach (var dir in new[] { "src/ECL.App", "src/ECL.Installer", "src/ECL.Uninstaller" })
        {
            var rootDir = new DirectoryInfo(Path.GetDirectoryName(ReadSourceFile("src/ECL.App/App.xaml"))!).Parent!;
            var fullDir = Path.Combine(rootDir.Parent!.FullName, dir.Replace('/', Path.DirectorySeparatorChar));
            foreach (var xaml in Directory.EnumerateFiles(fullDir, "*.xaml", SearchOption.AllDirectories))
            {
                if (xaml.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    xaml.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var text = File.ReadAllText(xaml);
                Assert.DoesNotContain("FontWeight=\"SemiBold\"", text, StringComparison.Ordinal);
                Assert.DoesNotMatch("Property=\"FontSize\"\\s+Value=\"(9|10)\"", text);
            }
        }

        var uninstallerMain = ReadSource("src/ECL.Uninstaller/MainWindow.xaml");
        Assert.DoesNotMatch("\\{StaticResource Md[A-Za-z0-9]+Brush\\}", uninstallerMain);

        var integrityCode = ReadSource("src/ECL.Installer/IntegrityWindow.xaml.cs");
        Assert.DoesNotContain("Brushes.LightGreen", integrityCode, StringComparison.Ordinal);
        Assert.DoesNotContain("Brushes.OrangeRed", integrityCode, StringComparison.Ordinal);
        Assert.DoesNotContain("Color.FromRgb", integrityCode, StringComparison.Ordinal);

        var recipeView = ReadSource("src/ECL.App/Views/RecipeExplorerView.xaml");
        var tokens = ReadSource("src/ECL.App/Themes/Material3Tokens.xaml");
        Assert.Contains("MdSecondaryContainerBrush", recipeView, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"MdSecondaryContainerBrush\"", tokens, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"MdOnSecondaryContainerBrush\"", tokens, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"MdProgressTrackBrush\"", tokens, StringComparison.Ordinal);
    }

    [Fact]
    public void CoreThemeControlTemplatesApplyAndMeasureWithoutTypeMismatch()
    {
        var tokensDoc = XDocument.Load(ReadSourceFile("src/ECL.App/Themes/Material3Tokens.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var tokenElements = tokensDoc.Root!.Elements()
            .Where(el => el.Attribute(x + "Key") is not null)
            .ToDictionary(el => el.Attribute(x + "Key")!.Value, el => el.Name.LocalName, StringComparer.Ordinal);

        Assert.Equal("Thickness", tokenElements["MdFocusRingThickness"]);
        Assert.Equal("Double", tokenElements["MdFocusRingStrokeWidth"]);

        var doubleKeys = tokenElements
            .Where(kv => kv.Value == "Double")
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
        var thicknessKeys = tokenElements
            .Where(kv => kv.Value == "Thickness")
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);

        var borderDynamicRegex = new Regex(
            "(?:BorderThickness\\s*=\\s*\"\\{DynamicResource\\s+([^}\\s]+)\\}\"|Property\\s*=\\s*\"BorderThickness\"\\s+Value\\s*=\\s*\"\\{DynamicResource\\s+([^}\\s]+)\\}\")",
            RegexOptions.Compiled);
        var strokeDynamicRegex = new Regex(
            "(?:StrokeThickness\\s*=\\s*\"\\{DynamicResource\\s+([^}\\s]+)\\}\"|Property\\s*=\\s*\"StrokeThickness\"\\s+Value\\s*=\\s*\"\\{DynamicResource\\s+([^}\\s]+)\\}\")",
            RegexOptions.Compiled);

        var solutionRoot = new DirectoryInfo(Path.GetDirectoryName(ReadSourceFile("src/ECL.App/App.xaml"))!).Parent!.Parent!;
        foreach (var dir in new[] { "src/ECL.App", "src/ECL.Installer", "src/ECL.Uninstaller" })
        {
            var fullDir = Path.Combine(solutionRoot.FullName, dir.Replace('/', Path.DirectorySeparatorChar));
            foreach (var xaml in Directory.EnumerateFiles(fullDir, "*.xaml", SearchOption.AllDirectories))
            {
                if (xaml.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    xaml.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var text = File.ReadAllText(xaml);
                foreach (Match match in borderDynamicRegex.Matches(text))
                {
                    var key = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                    Assert.False(doubleKeys.Contains(key), $"{xaml}: BorderThickness 引用了 Double 令牌 '{key}'");
                }

                foreach (Match match in strokeDynamicRegex.Matches(text))
                {
                    var key = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                    Assert.False(thicknessKeys.Contains(key), $"{xaml}: StrokeThickness 引用了 Thickness 令牌 '{key}'");
                }
            }
        }

        using var ui = new UiThread();
        ui.Invoke(() =>
        {
            TestApplication.Ensure();
            var host = new Grid();
            foreach (var uri in new[]
            {
                "pack://application:,,,/ECL;component/Themes/ThemeColors.Dark.xaml",
                "pack://application:,,,/ECL;component/Themes/Theme.xaml",
                "pack://application:,,,/ECL;component/Themes/Material3Tokens.xaml",
            })
            {
                host.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri(uri, UriKind.Absolute),
                });
            }

            Assert.IsType<Thickness>(host.FindResource("MdFocusRingThickness"));
            Assert.IsType<double>(host.FindResource("MdFocusRingStrokeWidth"));

            var panel = new StackPanel();
            host.Children.Add(panel);

            panel.Children.Add(new Button { Content = "Default" });
            foreach (var styleKey in new[]
            {
                "PrimaryButton",
                "TonalButton",
                "GhostButton",
                "DangerButton",
                "SuccessButton",
                "ToolbarButton",
                "ToolbarDangerButton",
                "ResourceRowButton",
                "RailToolButton",
                "TabCloseButton",
            })
            {
                var button = new Button
                {
                    Content = styleKey,
                    Style = (Style)host.FindResource(styleKey),
                };
                panel.Children.Add(button);
            }

            panel.Children.Add(new TextBox { Text = "Sample" });
            panel.Children.Add(new PasswordBox());
            panel.Children.Add(new ComboBox { Items = { "A", "B" }, SelectedIndex = 0 });
            panel.Children.Add(new CheckBox { Content = "Check", IsChecked = true });
            panel.Children.Add(new RadioButton { Content = "Radio", IsChecked = true });
            panel.Children.Add(new ToggleButton { Content = "Toggle", IsChecked = true });

            var tabControl = new TabControl();
            tabControl.Items.Add(new TabItem { Header = "Tab 1", Content = new TextBlock { Text = "Body" } });
            panel.Children.Add(tabControl);

            var listBox = new ListBox();
            listBox.Items.Add(new ListBoxItem { Content = "Item 1" });
            panel.Children.Add(listBox);

            panel.Children.Add(new ProgressBar { Value = 50, Maximum = 100 });
            panel.Children.Add(new Slider { Value = 50, Maximum = 100 });
            panel.Children.Add(new Expander { Header = "Expander", IsExpanded = true, Content = new TextBlock { Text = "Inner" } });

            host.Measure(new Size(480, 1200));
            host.Arrange(new Rect(0, 0, 480, 1200));
            host.UpdateLayout();

            foreach (var child in panel.Children.OfType<Control>())
            {
                child.ApplyTemplate();
                child.Measure(new Size(480, 1200));
                child.Arrange(new Rect(0, 0, 480, 1200));
            }
        });
    }

    private static double ContrastRatio(string foreground, string background)
    {
        var first = Luminance(foreground);
        var second = Luminance(background);
        var high = Math.Max(first, second);
        var low = Math.Min(first, second);
        return (high + 0.05) / (low + 0.05);
    }

    private static double Luminance(string hex)
    {
        var value = hex.TrimStart('#');
        if (value.Length == 8)
        {
            value = value[2..];
        }

        var red = Convert.ToInt32(value[..2], 16) / 255.0;
        var green = Convert.ToInt32(value.Substring(2, 2), 16) / 255.0;
        var blue = Convert.ToInt32(value.Substring(4, 2), 16) / 255.0;

        static double Channel(double component) =>
            component <= 0.03928 ? component / 12.92 : Math.Pow((component + 0.055) / 1.055, 2.4);

        return 0.2126 * Channel(red) + 0.7152 * Channel(green) + 0.0722 * Channel(blue);
    }

    private static Dictionary<string, string> ReadThemeColors(string relativePath)
    {
        var document = XDocument.Load(ReadSourceFile(relativePath));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return document.Root!.Elements()
            .Where(element => element.Name.LocalName == "Color")
            .Select(element => new
            {
                Key = element.Attribute(x + "Key")?.Value,
                Value = element.Value.Trim(),
            })
            .Where(item => item.Key is not null)
            .ToDictionary(item => item.Key!, item => item.Value, StringComparer.Ordinal);
    }

    private static string ReadThemeMarker(string relativePath)
    {
        var document = XDocument.Load(ReadSourceFile(relativePath));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return document.Root!.Elements()
            .Single(element => element.Attribute(x + "Key")?.Value == "ThemeVariantMarker")
            .Value;
    }

    private static Dictionary<string, string> ReadThemeKeys(string relativePath)
    {
        var document = XDocument.Load(ReadSourceFile(relativePath));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return document.Root!.Elements()
            .Select(element => new
            {
                Key = element.Attribute(x + "Key")?.Value,
                Element = element.Name.LocalName,
            })
            .Where(item => item.Key is not null)
            .ToDictionary(item => item.Key!, item => item.Element, StringComparer.Ordinal);
    }

    private static string ReadSource(string relativePath) => File.ReadAllText(ReadSourceFile(relativePath));

    private static string ReadSourceFile(string relativePath)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ECL.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var path = Path.Combine(root!.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"找不到源文件：{path}");
        return path;
    }

    private sealed class FakeThemeApplier : IThemeResourceApplier
    {
        public ThemeVariant? AppliedVariant { get; private set; }

        public List<ThemeVariant> Applied { get; } = [];

        public void Apply(ThemeVariant variant)
        {
            AppliedVariant = variant;
            Applied.Add(variant);
        }
    }

    private sealed class FakeSystemThemeSource : ISystemThemeSource
    {
        public bool? IsLightTheme { get; set; }

        public event EventHandler? Changed;

        public void Set(bool? isLightTheme)
        {
            IsLightTheme = isLightTheme;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
