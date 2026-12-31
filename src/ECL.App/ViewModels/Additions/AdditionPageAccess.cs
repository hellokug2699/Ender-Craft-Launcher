// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;

namespace Ecl.App.ViewModels;

/// <summary>支持按实例 ID 预选目标实例的工具页契约（供实例工作区与主页快捷入口复用）。</summary>
public interface IInstanceScopedToolPage
{
    void FocusInstance(string instanceId);
}

/// <summary>扩展功能页统一的安装状态读取，隔离状态损坏异常处理。</summary>
internal static class AdditionPageAccess
{
    public static async Task<Result<AdditionFeatureState>> GetStateAsync(
        IAdditionFeatureService additions,
        AdditionId id)
    {
        try
        {
            return await additions.GetStateAsync(id).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Result<AdditionFeatureState>.Fail("additions.state_unreadable", exception.Message);
        }
    }

    public static async Task<Result<IReadOnlyList<InstanceChoice>>> LoadInstancesAsync(IInstanceService instances)
    {
        try
        {
            var list = await instances.GetInstancesAsync().ConfigureAwait(true);
            return Result<IReadOnlyList<InstanceChoice>>.Ok(
                list.Select(instance => new InstanceChoice(instance.Id, $"{instance.Name} · {instance.GameVersion}")).ToArray());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<IReadOnlyList<InstanceChoice>>.Fail("instances.read_failed", exception.Message);
        }
    }
}
