// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core.Graphics;
using Xunit;

namespace Ecl.Tests.Graphics;

public sealed class GraphicsBackendTests
{
    [Fact]
    public void ProbeFreshCompletesSafelyOnCurrentHost()
    {
        var report = GraphicsCapabilityProbe.ProbeFresh();

        Assert.False(string.IsNullOrWhiteSpace(report.OsPlatform));
        Assert.Equal(GraphicsBackendKind.Vulkan, report.Vulkan.Backend);
        Assert.Equal(GraphicsBackendKind.OpenGL, report.OpenGL.Backend);
        if (!report.Vulkan.MeetsMinimumRequirement)
        {
            Assert.False(string.IsNullOrWhiteSpace(report.Vulkan.DisabledReason));
        }

        if (!report.OpenGL.MeetsMinimumRequirement)
        {
            Assert.False(string.IsNullOrWhiteSpace(report.OpenGL.DisabledReason));
        }
    }

    [Fact]
    public void SelectorPicksVulkanForGeneral3DAndOpenGlForShaderWhenBothAvailable()
    {
        var report = MakeReport(vkAvailable: true, vkMin: true, glAvailable: true, glMin: true);

        var general = GraphicsBackendSelector.Select(report, GraphicsWorkloadKind.General3D, GraphicsBackendKind.Auto);
        Assert.Equal(GraphicsBackendKind.Vulkan, general.DefaultBackend);
        Assert.Equal(GraphicsBackendKind.Vulkan, general.ActiveBackend);
        Assert.True(general.VulkanSelectable);
        Assert.True(general.OpenGlSelectable);

        var shader = GraphicsBackendSelector.Select(report, GraphicsWorkloadKind.ShaderPreview, GraphicsBackendKind.Auto);
        Assert.Equal(GraphicsBackendKind.OpenGL, shader.DefaultBackend);
        Assert.Equal(GraphicsBackendKind.OpenGL, shader.ActiveBackend);
        Assert.True(shader.VulkanSelectable);
        Assert.True(shader.OpenGlSelectable);

        // 另一引擎可用时允许用户显式切换
        var switched = GraphicsBackendSelector.Select(report, GraphicsWorkloadKind.General3D, GraphicsBackendKind.OpenGL);
        Assert.Equal(GraphicsBackendKind.OpenGL, switched.ActiveBackend);
    }

    [Fact]
    public void SelectorDisablesUnsupportedEngineAndFallsBackSafely()
    {
        // 仅 OpenGL 可用（例如老旧显卡不支持 Vulkan 1.2）
        var glOnly = MakeReport(vkAvailable: false, vkMin: false, glAvailable: true, glMin: true, vkReason: "驱动不支持 Vulkan 1.2");
        var selGl = GraphicsBackendSelector.Select(glOnly, GraphicsWorkloadKind.General3D, GraphicsBackendKind.Vulkan);
        Assert.Equal(GraphicsBackendKind.OpenGL, selGl.DefaultBackend);
        Assert.Equal(GraphicsBackendKind.OpenGL, selGl.ActiveBackend);
        Assert.False(selGl.VulkanSelectable);
        Assert.Contains("Vulkan 1.2", selGl.VulkanUnavailableReason);
        Assert.True(selGl.OpenGlSelectable);

        // 仅 Vulkan 可用（例如 Windows GDI Generic OpenGL 1.1）
        var vkOnly = MakeReport(vkAvailable: true, vkMin: true, glAvailable: true, glMin: false, glReason: "GDI Generic 1.1 不满足 3.3+");
        var selVk = GraphicsBackendSelector.Select(vkOnly, GraphicsWorkloadKind.ShaderPreview, GraphicsBackendKind.OpenGL);
        Assert.Equal(GraphicsBackendKind.Vulkan, selVk.DefaultBackend);
        Assert.Equal(GraphicsBackendKind.Vulkan, selVk.ActiveBackend);
        Assert.True(selVk.VulkanSelectable);
        Assert.False(selVk.OpenGlSelectable);
        Assert.Contains("GDI Generic", selVk.OpenGlUnavailableReason);

        // 均不可用时回退 WPF 3D
        var none = MakeReport(vkAvailable: false, vkMin: false, glAvailable: false, glMin: false);
        var selNone = GraphicsBackendSelector.Select(none, GraphicsWorkloadKind.General3D, GraphicsBackendKind.Auto);
        Assert.Equal(GraphicsBackendKind.WpfSoftwareFallback, selNone.ActiveBackend);
        Assert.False(selNone.VulkanSelectable);
        Assert.False(selNone.OpenGlSelectable);
    }

    private static GraphicsProbeReport MakeReport(
        bool vkAvailable,
        bool vkMin,
        bool glAvailable,
        bool glMin,
        string? vkReason = null,
        string? glReason = null) =>
        new(
            DateTimeOffset.UtcNow,
            "TestOS",
            new GraphicsBackendCapability(
                GraphicsBackendKind.Vulkan,
                vkAvailable,
                vkMin,
                vkMin ? "1.3.280" : "Unavailable",
                vkMin ? 1 : 0,
                vkMin ? 3 : 0,
                vkAvailable ? "NVIDIA GeForce RTX 4060" : "None",
                vkAvailable ? "NVIDIA" : "Unknown",
                vkAvailable,
                vkMin ? null : (vkReason ?? "No Vulkan"),
                []),
            new GraphicsBackendCapability(
                GraphicsBackendKind.OpenGL,
                glAvailable,
                glMin,
                glMin ? "4.6.0" : "1.1.0",
                glMin ? 4 : 1,
                glMin ? 6 : 1,
                glAvailable ? "NVIDIA GeForce RTX 4060" : "None",
                glAvailable ? "NVIDIA" : "Unknown",
                glAvailable,
                glMin ? null : (glReason ?? "No OpenGL 3.3+"),
                []));
}
