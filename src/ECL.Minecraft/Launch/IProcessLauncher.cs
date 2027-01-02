// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Minecraft.Launch;

/// <summary>游戏进程退出后的事件快照（用于游玩时长统计、Post-exit Hook 与崩溃自动诊断）。</summary>
public sealed record GameProcessExitInfo(
    string InstanceId,
    int ProcessId,
    int ExitCode,
    TimeSpan Duration,
    string? SessionId);

/// <summary>进程启动附加选项（实例自定义环境变量、退出后 Hook 与退出回调）。</summary>
public sealed record GameProcessLaunchOptions
{
    public IReadOnlyDictionary<string, string>? EnvironmentVariables { get; init; }

    public string? PostExitCommand { get; init; }

    public Action<GameProcessExitInfo>? OnExited { get; init; }
}

public interface IProcessLauncher
{
    /// <summary>
    /// 启动游戏进程。<paramref name="sessionId"/> 非空时，stdout/stderr 写入该会话目录，
    /// 并由进程监视器在退出后完成采集收尾与崩溃证据登记。
    /// </summary>
    int Start(
        LaunchCommand command,
        string workingDirectory,
        bool showConsole,
        string instanceId,
        string? sessionId = null);

    /// <summary>带环境变量、Post-exit Hook 与退出回调的扩展启动入口；未重写时自动回退到基础启动。</summary>
    int Start(
        LaunchCommand command,
        string workingDirectory,
        bool showConsole,
        string instanceId,
        string? sessionId,
        GameProcessLaunchOptions? options) =>
        Start(command, workingDirectory, showConsole, instanceId, sessionId);
}
