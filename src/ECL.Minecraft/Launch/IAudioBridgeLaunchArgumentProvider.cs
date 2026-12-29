// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Minecraft.Launch;

/// <summary>
/// 启动流水线查询受控 Minecraft Audio Bridge Java Agent 参数的解析结果（ADR 0067）。
/// 只有用户已授权并显式配置的实例才会返回可注入参数；未配置、完整性失败或 Java 字节码不兼容时
/// 一律安全跳过，绝不阻塞普通 Minecraft 启动。
/// </summary>
public sealed record AudioBridgeLaunchResolution(
    bool ShouldInject,
    string? JvmArgument = null,
    string? VariantId = null,
    string? AdapterProfile = null,
    int? MinJavaMajor = null,
    string? WarningMessage = null);

/// <summary>
/// 供 <see cref="Steps.AudioBridgeLaunchStep"/> 在启动已授权实例时查询 Audio Bridge `-javaagent:` 参数的轻量契约。
/// 将接口放在 ECL.Minecraft 中避免对 ECL.Additions 形成反向依赖。
/// </summary>
public interface IAudioBridgeLaunchArgumentProvider
{
    AudioBridgeLaunchResolution ResolveForLaunch(
        string instanceId,
        string gameVersion,
        string loader,
        int? launchJavaMajor);
}
