// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Core.Graphics;

/// <summary>ECL 3D 预览与光影预览支持的图形后端类型。</summary>
public enum GraphicsBackendKind
{
    Auto = 0,
    Vulkan = 1,
    OpenGL = 2,
    WpfSoftwareFallback = 3,
}

/// <summary>图形渲染工作负载类型：决定默认首选引擎策略。</summary>
public enum GraphicsWorkloadKind
{
    /// <summary>通用 3D 预览（投影、资源包、皮肤模型）：Vulkan 1.2+ 优先，其次 OpenGL 3.3+。</summary>
    General3D = 0,

    /// <summary>光影预览（Shader Studio）：原生 GLSL 兼容优先 OpenGL 3.3+/4.x，Vulkan 可选。</summary>
    ShaderPreview = 1,
}

public sealed record GraphicsAdapterInfo(
    string DeviceName,
    string VendorName,
    uint VendorId,
    string DeviceType,
    string ApiVersion,
    string? DriverVersion = null);

public sealed record GraphicsBackendCapability(
    GraphicsBackendKind Backend,
    bool Available,
    bool MeetsMinimumRequirement,
    string VersionString,
    int MajorVersion,
    int MinorVersion,
    string AdapterName,
    string VendorName,
    bool IsDiscreteGpu,
    string? DisabledReason,
    IReadOnlyList<GraphicsAdapterInfo> Adapters);

public sealed record GraphicsProbeReport(
    DateTimeOffset ProbedAtUtc,
    string OsPlatform,
    GraphicsBackendCapability Vulkan,
    GraphicsBackendCapability OpenGL);

public sealed record GraphicsBackendSelection(
    GraphicsWorkloadKind Workload,
    GraphicsBackendKind RequestedPreference,
    GraphicsBackendKind ActiveBackend,
    GraphicsBackendKind DefaultBackend,
    bool VulkanSelectable,
    string? VulkanUnavailableReason,
    bool OpenGlSelectable,
    string? OpenGlUnavailableReason,
    string ActiveAdapterName,
    string SummaryNote);
