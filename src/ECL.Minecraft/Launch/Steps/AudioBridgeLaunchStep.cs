// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Extensions.Logging;

namespace Ecl.Minecraft.Launch.Steps;

/// <summary>
/// 在启动已由用户显式授权并配置 Audio Bridge 的实例时，注入经完整性与 Java 版本双重校验的
/// <c>-javaagent:</c> 参数（ADR 0067 §3–§7）。
/// 未配置、未注册服务或 Java 字节码不兼容时一律安全跳过或降级，绝不阻塞普通 Minecraft 启动。
/// </summary>
internal sealed class AudioBridgeLaunchStep(
    ILogger<AudioBridgeLaunchStep> logger,
    IAudioBridgeLaunchArgumentProvider? provider = null) : ILaunchStep
{
    public string Id => "audio-bridge";

    public int Order => 390;

    public Task<LaunchStepResult> ExecuteAsync(LaunchContext context, CancellationToken cancellationToken = default)
    {
        if (provider is null)
        {
            return Task.FromResult(new LaunchStepResult(Id, LaunchStepStatus.Skipped, "未启用 Minecraft Audio Bridge。"));
        }

        var launchJavaMajor = context.Java?.Version?.Major;
        var resolution = provider.ResolveForLaunch(
            context.Instance.Id,
            context.Instance.GameVersion,
            context.Instance.Loader,
            launchJavaMajor);

        if (!resolution.ShouldInject || string.IsNullOrWhiteSpace(resolution.JvmArgument))
        {
            if (!string.IsNullOrWhiteSpace(resolution.WarningMessage))
            {
                logger.LogWarning(
                    "实例 {InstanceId} 跳过 Audio Bridge 注入：{Warning}",
                    context.Instance.Id,
                    resolution.WarningMessage);
                return Task.FromResult(new LaunchStepResult(Id, LaunchStepStatus.Warning, resolution.WarningMessage));
            }

            return Task.FromResult(new LaunchStepResult(Id, LaunchStepStatus.Skipped, "当前实例未配置 Audio Bridge。"));
        }

        context.ExtraJavaAgentArguments.Add(resolution.JvmArgument);
        logger.LogInformation(
            "已为实例 {InstanceId} 注入 Audio Bridge Agent 变体 {VariantId}（档案 {Profile}，Java {JavaMajor}）。",
            context.Instance.Id,
            resolution.VariantId ?? "unknown",
            resolution.AdapterProfile ?? "auto",
            launchJavaMajor);

        if (!string.IsNullOrWhiteSpace(resolution.WarningMessage))
        {
            return Task.FromResult(new LaunchStepResult(Id, LaunchStepStatus.Warning, resolution.WarningMessage));
        }

        return Task.FromResult(new LaunchStepResult(
            Id,
            LaunchStepStatus.Success,
            $"已注入 Audio Bridge Agent（{resolution.VariantId ?? "universal"} · {resolution.AdapterProfile ?? "auto"}）。"));
    }
}
