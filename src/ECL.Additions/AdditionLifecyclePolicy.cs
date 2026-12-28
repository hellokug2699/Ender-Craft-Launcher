// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core;

namespace Ecl.Additions;

/// <summary>目录条目在安装/展示阶段的生命周期判定。</summary>
public enum AdditionLifecycleDisposition
{
    Allowed,
    DeprecatedWarning,
    BlockedWithdrawn,
}

public sealed record AdditionLifecycleDecision(
    AdditionLifecycleDisposition Disposition,
    bool CanInstall,
    string? Message)
{
    public bool IsBlocked => !CanInstall;
}

/// <summary>
/// ADR 0054 生命周期治理的宿主基本策略：撤回条目一律不可安装；弃用条目可安装但必须附带弃用说明；
/// 其余可分发状态按目录条目的 Withdrawn 标志放行。策略集中在此，便于后续接入审核/自动审计流程。
/// </summary>
public static class AdditionLifecyclePolicy
{
    public static AdditionLifecycleDecision Evaluate(AdditionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Evaluate(entry.Id, entry.Withdrawn, deprecationReason: null);
    }

    public static AdditionLifecycleDecision Evaluate(
        AdditionId id,
        bool withdrawn,
        string? deprecationReason)
    {
        if (withdrawn)
        {
            return new AdditionLifecycleDecision(
                AdditionLifecycleDisposition.BlockedWithdrawn,
                false,
                $"扩展 {id.Value} 已撤回，不再提供安装。");
        }

        if (!string.IsNullOrWhiteSpace(deprecationReason))
        {
            return new AdditionLifecycleDecision(
                AdditionLifecycleDisposition.DeprecatedWarning,
                true,
                $"扩展 {id.Value} 已弃用：{deprecationReason.Trim()}");
        }

        return new AdditionLifecycleDecision(AdditionLifecycleDisposition.Allowed, true, null);
    }
}
