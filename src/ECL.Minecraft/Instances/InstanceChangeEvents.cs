// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Minecraft.Instances;

/// <summary>
/// 轻量进程内实例变更通知：用于在游戏进程退出累计游玩时长或修改启动钩子后，
/// 让列表页与已打开的实例工作区实时刷新快照。
/// </summary>
public static class InstanceChangeEvents
{
    public static event EventHandler<string>? InstanceUpdated;

    public static void NotifyUpdated(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        InstanceUpdated?.Invoke(null, instanceId);
    }
}
