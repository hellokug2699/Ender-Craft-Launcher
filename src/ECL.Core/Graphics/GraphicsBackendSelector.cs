// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Core.Graphics;

/// <summary>
/// 按实机显卡探测报告与渲染工作负载决定默认图形后端（Vulkan / OpenGL / WPF 3D 回退），
/// 并严格校验另一引擎是否可选及不可选时的明确原因。
/// </summary>
public static class GraphicsBackendSelector
{
    public static GraphicsBackendSelection Select(
        GraphicsProbeReport report,
        GraphicsWorkloadKind workload,
        GraphicsBackendKind preferred = GraphicsBackendKind.Auto)
    {
        ArgumentNullException.ThrowIfNull(report);

        var vkOk = report.Vulkan.Available && report.Vulkan.MeetsMinimumRequirement;
        var glOk = report.OpenGL.Available && report.OpenGL.MeetsMinimumRequirement;

        // 1. 按工作负载与显卡能力确定推荐默认引擎
        GraphicsBackendKind defaultBackend;
        if (workload == GraphicsWorkloadKind.ShaderPreview)
        {
            // 光影包原生为 OpenGL GLSL：优先 OpenGL 3.3+/4.x，其次 Vulkan 1.2+，否则软件回退
            defaultBackend = glOk
                ? GraphicsBackendKind.OpenGL
                : vkOk
                    ? GraphicsBackendKind.Vulkan
                    : GraphicsBackendKind.WpfSoftwareFallback;
        }
        else
        {
            // 通用 3D 预览：现代显卡（尤其 AMD/Intel Windows 驱动）优先 Vulkan 1.2+，其次 OpenGL 3.3+
            defaultBackend = vkOk
                ? GraphicsBackendKind.Vulkan
                : glOk
                    ? GraphicsBackendKind.OpenGL
                    : GraphicsBackendKind.WpfSoftwareFallback;
        }

        // 2. 应用用户偏好（严禁激活不可用的图形后端）
        var active = preferred switch
        {
            GraphicsBackendKind.Vulkan when vkOk => GraphicsBackendKind.Vulkan,
            GraphicsBackendKind.OpenGL when glOk => GraphicsBackendKind.OpenGL,
            GraphicsBackendKind.WpfSoftwareFallback => GraphicsBackendKind.WpfSoftwareFallback,
            _ => defaultBackend,
        };

        var activeAdapter = active switch
        {
            GraphicsBackendKind.Vulkan => $"{report.Vulkan.AdapterName} (Vulkan {report.Vulkan.VersionString})",
            GraphicsBackendKind.OpenGL => $"{report.OpenGL.AdapterName} (OpenGL {report.OpenGL.VersionString})",
            _ => "WPF 3D / 软件回退渲染器",
        };

        string note;
        if (preferred == GraphicsBackendKind.Vulkan && !vkOk)
        {
            note = $"已请求 Vulkan 但当前显卡不支持（{report.Vulkan.DisabledReason ?? "不可用"}），已自动回退至 {FormatName(active)}。";
        }
        else if (preferred == GraphicsBackendKind.OpenGL && !glOk)
        {
            note = $"已请求 OpenGL 但当前显卡不支持（{report.OpenGL.DisabledReason ?? "不可用"}），已自动回退至 {FormatName(active)}。";
        }
        else if (active == GraphicsBackendKind.WpfSoftwareFallback)
        {
            note = "当前环境未检测到满足要求的 Vulkan 1.2+ 或 OpenGL 3.3+ 硬件驱动，已自动使用 WPF 3D 安全回退。";
        }
        else
        {
            var otherAvailable = active == GraphicsBackendKind.Vulkan ? glOk : vkOk;
            var otherName = active == GraphicsBackendKind.Vulkan ? "OpenGL" : "Vulkan";
            note = otherAvailable
                ? $"已按显卡能力默认启用 {FormatName(active)}（{activeAdapter}）；{otherName} 同样可用，可随时切换。"
                : $"已按显卡能力启用 {FormatName(active)}（{activeAdapter}）；{otherName} 因当前显卡/驱动限制不可选。";
        }

        return new GraphicsBackendSelection(
            workload,
            preferred,
            active,
            defaultBackend,
            VulkanSelectable: vkOk,
            VulkanUnavailableReason: vkOk ? null : (report.Vulkan.DisabledReason ?? "当前显卡或驱动不支持 Vulkan 1.2+。"),
            OpenGlSelectable: glOk,
            OpenGlUnavailableReason: glOk ? null : (report.OpenGL.DisabledReason ?? "当前显卡或驱动不支持 OpenGL 3.3+。"),
            ActiveAdapterName: activeAdapter,
            SummaryNote: note);
    }

    public static GraphicsBackendKind ParsePreference(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "vulkan" => GraphicsBackendKind.Vulkan,
            "opengl" or "gl" => GraphicsBackendKind.OpenGL,
            "wpf" or "software" or "fallback" => GraphicsBackendKind.WpfSoftwareFallback,
            _ => GraphicsBackendKind.Auto,
        };

    public static string ToPreferenceKey(GraphicsBackendKind kind) => kind switch
    {
        GraphicsBackendKind.Vulkan => "vulkan",
        GraphicsBackendKind.OpenGL => "opengl",
        GraphicsBackendKind.WpfSoftwareFallback => "wpf",
        _ => "auto",
    };

    private static string FormatName(GraphicsBackendKind kind) => kind switch
    {
        GraphicsBackendKind.Vulkan => "Vulkan",
        GraphicsBackendKind.OpenGL => "OpenGL",
        GraphicsBackendKind.WpfSoftwareFallback => "WPF 3D",
        _ => "Auto",
    };
}
