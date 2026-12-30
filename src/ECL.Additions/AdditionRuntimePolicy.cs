// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.Additions;

/// <summary>ADR 0055 §8 的混合 Runtime 模式。默认使用 Dedicated；Shared/Service 由宿主策略决定。</summary>
public enum AdditionRuntimeMode
{
    Dedicated,
    Shared,
    Service,
}

/// <summary>Addition 运行时的宿主侧需求描述；由清单/宿主策略生成，Addition 不能自行提升隔离等级。</summary>
public sealed record AdditionRuntimeRequirements(
    AdditionId Id,
    ReleaseVersion MinCoreApi,
    ReleaseVersion MaxCoreApi,
    AdditionRuntimeMode PreferredMode = AdditionRuntimeMode.Dedicated,
    bool RequiresUi = false,
    bool ProvidesBackgroundService = false,
    int MaxConcurrentWorkspaces = 1);

/// <summary>宿主对运行时的最终规划；RuntimeKey 相同表示可复用同一进程边界。</summary>
public sealed record AdditionRuntimePlan(
    AdditionRuntimeMode Mode,
    string RuntimeKey,
    string Isolation,
    bool SharedAcrossWorkspaces,
    bool RequiresCapabilityReview,
    string Reason);

/// <summary>
/// Runtime 隔离策略的基础评估器（ADR 0055 §8）：校验 Core API 兼容性、确认各模式前置条件，
/// 并给出可扩展的 Runtime 规划。Shared 仅允许同一 Addition 的多个兼容工作区共享进程；
/// Service 必须有后台服务角色、无工作区 UI，并接受额外能力审查；不满足时显式失败，不静默降级。
/// </summary>
public static class AdditionRuntimePolicyEvaluator
{
    public static Result<AdditionRuntimePlan> Evaluate(
        AdditionRuntimeRequirements requirements,
        ReleaseVersion hostCoreApiVersion)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(hostCoreApiVersion);

        if (requirements.MaxConcurrentWorkspaces < 1)
        {
            return Result<AdditionRuntimePlan>.Fail("additions.runtime_policy_invalid", "并发工作区上限必须为正整数。");
        }

        if (hostCoreApiVersion.CompareTo(requirements.MinCoreApi) < 0 ||
            hostCoreApiVersion.CompareTo(requirements.MaxCoreApi) > 0)
        {
            return Result<AdditionRuntimePlan>.Fail(
                "additions.incompatible_core_api",
                $"当前 Core API {hostCoreApiVersion} 不在扩展声明的 {requirements.MinCoreApi}–{requirements.MaxCoreApi} 范围内。");
        }

        switch (requirements.PreferredMode)
        {
            case AdditionRuntimeMode.Shared:
                return Result<AdditionRuntimePlan>.Ok(new AdditionRuntimePlan(
                    AdditionRuntimeMode.Shared,
                    $"shared:{requirements.Id.Value}",
                    "shared-process-per-addition+ipc",
                    true,
                    false,
                    "同一扩展的兼容工作区共享独立进程；崩溃影响该进程内全部工作区。"));

            case AdditionRuntimeMode.Service:
                if (!requirements.ProvidesBackgroundService || requirements.RequiresUi)
                {
                    return Result<AdditionRuntimePlan>.Fail(
                        "additions.runtime_service_invalid",
                        "Service Runtime 必须提供后台服务且不直接承载工作区 UI。");
                }

                return Result<AdditionRuntimePlan>.Ok(new AdditionRuntimePlan(
                    AdditionRuntimeMode.Service,
                    $"service:{requirements.Id.Value}",
                    "dedicated-service-process+ipc",
                    false,
                    true,
                    "跨工作区共享后台服务使用独立进程；需要独立身份、能力最小化审查与健康/配额策略。"));

            default:
                if (requirements.RequiresUi && requirements.ProvidesBackgroundService)
                {
                    return Result<AdditionRuntimePlan>.Fail(
                        "additions.runtime_mode_review_required",
                        "同时承载 UI 与后台服务的扩展需要评审 Runtime 拆分方案，不能默认按 Dedicated 运行。");
                }

                return Result<AdditionRuntimePlan>.Ok(new AdditionRuntimePlan(
                    AdditionRuntimeMode.Dedicated,
                    $"dedicated:{requirements.Id.Value}",
                    "dedicated-process-per-addition+ipc",
                    false,
                    false,
                    "默认使用独立宿主进程与认证 IPC，故障不影响其他扩展开销边界。"));
        }
    }
}
