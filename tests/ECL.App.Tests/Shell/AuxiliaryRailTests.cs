// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using Ecl.App.Shell;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.Configuration.Settings;
using Ecl.Core.Localization;
using Xunit;

namespace Ecl.App.Tests.Shell;

/// <summary>
/// Right Auxiliary Rail 的最小契约（ADR 0056）：
/// 默认折叠、默认 Inspector；两种模式共用同一展开状态与同一工具登记结果；
/// 工具入口只委派给 Shell 的中央工作区启动器；展开状态与模式作为 Shell 偏好持久化；
/// 窄窗口只隐藏面板，不改写用户偏好。
/// </summary>
public sealed class AuxiliaryRailTests
{
    [Fact]
    public void StartsCollapsedInInspectorMode()
    {
        var host = new Host();

        Assert.False(host.Rail.IsExpanded);
        Assert.Equal(AuxiliaryRailMode.Inspector, host.Rail.Mode);
        Assert.False(host.Rail.IsPanelVisible);
        Assert.False(host.Rail.IsInspectorSelected);
        Assert.False(host.Rail.IsToolsSelected);
    }

    [Fact]
    public void RestoresPersistedExpansionAndMode()
    {
        var host = new Host(configure: settings =>
        {
            settings.Values[LauncherKeys.AuxiliaryRailExpanded] = "true";
            settings.Values[LauncherKeys.AuxiliaryRailMode] = "tools";
        });

        Assert.True(host.Rail.IsExpanded);
        Assert.Equal(AuxiliaryRailMode.Tools, host.Rail.Mode);
        Assert.True(host.Rail.IsPanelVisible);
        Assert.True(host.Rail.IsToolsPanelVisible);
        Assert.True(host.Rail.IsToolsSelected);
    }

    [Fact]
    public void UnknownPersistedModeFallsBackToInspector()
    {
        var host = new Host(configure: settings =>
        {
            settings.Values[LauncherKeys.AuxiliaryRailExpanded] = "true";
            settings.Values[LauncherKeys.AuxiliaryRailMode] = "something-else";
        });

        Assert.Equal(AuxiliaryRailMode.Inspector, host.Rail.Mode);
        Assert.True(host.Rail.IsInspectorSelected);
    }

    [Fact]
    public void SelectingAModeExpandsTheRailAndPersistsBothValues()
    {
        var host = new Host();

        host.Rail.IsToolsSelected = true;

        Assert.True(host.Rail.IsExpanded);
        Assert.Equal(AuxiliaryRailMode.Tools, host.Rail.Mode);
        Assert.True(host.Rail.IsToolsPanelVisible);
        Assert.False(host.Rail.IsInspectorPanelVisible);
        Assert.Equal("true", host.Settings.Values[LauncherKeys.AuxiliaryRailExpanded]);
        Assert.Equal("tools", host.Settings.Values[LauncherKeys.AuxiliaryRailMode]);
    }

    [Fact]
    public void SwitchingModesKeepsTheRailExpanded()
    {
        var host = new Host();
        host.Rail.IsInspectorSelected = true;

        host.Rail.IsToolsSelected = true;

        Assert.True(host.Rail.IsExpanded);
        Assert.True(host.Rail.IsToolsPanelVisible);
        Assert.Equal("tools", host.Settings.Values[LauncherKeys.AuxiliaryRailMode]);
    }

    [Fact]
    public void DeselectingTheCurrentModeThroughTheRadioBindingDoesNotCollapse()
    {
        var host = new Host();
        host.Rail.IsInspectorSelected = true;

        host.Rail.IsInspectorSelected = false;
        host.Rail.IsToolsSelected = false;

        Assert.True(host.Rail.IsExpanded);
        Assert.Equal(AuxiliaryRailMode.Inspector, host.Rail.Mode);
    }

    [Fact]
    public void ToggleCollapsesAndReexpandsWithTheSameMode()
    {
        var host = new Host();
        host.Rail.IsToolsSelected = true;

        host.Rail.ToggleCommand.Execute(null);

        Assert.False(host.Rail.IsExpanded);
        Assert.Equal(AuxiliaryRailMode.Tools, host.Rail.Mode);
        Assert.Equal("false", host.Settings.Values[LauncherKeys.AuxiliaryRailExpanded]);

        host.Rail.ToggleCommand.Execute(null);

        Assert.True(host.Rail.IsExpanded);
        Assert.True(host.Rail.IsToolsPanelVisible);
        Assert.Equal("true", host.Settings.Values[LauncherKeys.AuxiliaryRailExpanded]);
    }

    [Fact]
    public void NarrowWindowHidesThePanelWithoutLosingThePreference()
    {
        var host = new Host();
        host.Rail.IsInspectorSelected = true;
        Assert.True(host.Rail.IsInspectorPanelVisible);

        host.Rail.SetNarrowWindow(true);

        Assert.True(host.Rail.IsExpanded);
        Assert.False(host.Rail.IsPanelVisible);
        Assert.False(host.Rail.IsInspectorPanelVisible);
        Assert.Equal("true", host.Settings.Values[LauncherKeys.AuxiliaryRailExpanded]);

        host.Rail.SetNarrowWindow(false);

        Assert.True(host.Rail.IsInspectorPanelVisible);
    }

    [Fact]
    public void RailReusesTheToolsCenterRegistry()
    {
        var host = new Host([SampleTool("engine-tools"), SampleTool("diagnostics")]);

        Assert.Same(host.Tools.Tools, host.Rail.Tools);
        Assert.Equal(
            ["engine-tools", "diagnostics"],
            host.Rail.Tools.Select(tool => tool.Key));
    }

    [Fact]
    public async Task OpeningAToolDelegatesToTheShellWorkspaceOpener()
    {
        var host = new Host();
        var tool = host.Rail.Tools[0];
        ToolsCenterTool? opened = null;
        host.Rail.OpenToolInWorkspace = candidate =>
        {
            opened = candidate;
            return Task.CompletedTask;
        };

        await host.Rail.OpenToolCommand.ExecuteAsync(tool);

        Assert.Same(tool, opened);
    }

    [Fact]
    public void FullToolsCenterUsesTheShellProvidedEntry()
    {
        var host = new Host();
        var invoked = 0;
        host.Rail.OpenToolsCenter = () => invoked++;

        host.Rail.OpenFullToolsCenterCommand.Execute(null);

        Assert.Equal(1, invoked);
    }

    [Fact]
    public void MainWindowDefinesOneRightRailWithoutASecondInspectorColumn()
    {
        var xaml = ReadSource("src/ECL.App/Shell/MainWindow.xaml");

        Assert.Equal(1, CountOccurrences(xaml, "<inspector:InspectorView"));
        Assert.Contains("Rail.IsInspectorSelected", xaml, StringComparison.Ordinal);
        Assert.Contains("Rail.IsToolsSelected", xaml, StringComparison.Ordinal);
        Assert.Contains("Rail.IsInspectorPanelVisible", xaml, StringComparison.Ordinal);
        Assert.Contains("Rail.IsToolsPanelVisible", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding Rail.VisibleTools}", xaml, StringComparison.Ordinal);
        Assert.Contains("RailIconWidth", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsInspectorOpen", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<TabControl", xaml, StringComparison.Ordinal);
    }

    private static ToolsCenterTool SampleTool(string key) =>
        new(key, key, "用途", "可用", null, new object());

    private sealed class FakeCatalog(IReadOnlyList<ToolsCenterTool> tools) : IToolsCenterCatalog
    {
        public IReadOnlyList<ToolsCenterTool> GetTools() => tools;
    }

    private sealed class Host
    {
        public Host(
            IReadOnlyList<ToolsCenterTool>? tools = null,
            Action<FakeSettingsService>? configure = null)
        {
            Settings = new FakeSettingsService();
            configure?.Invoke(Settings);
            Tools = new ToolsViewModel(
                new FakeAdditionsService(),
                new FakeCatalog(tools ?? [SampleTool("engine-tools")]),
                new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN")));
            Rail = new AuxiliaryRailViewModel(Settings, Tools);
        }

        public FakeSettingsService Settings { get; }

        public ToolsViewModel Tools { get; }

        public AuxiliaryRailViewModel Rail { get; }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string ReadSource(string relativePath)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ECL.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var path = Path.Combine(root!.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"找不到页面源文件：{path}");
        return File.ReadAllText(path);
    }
}
