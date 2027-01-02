// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Performance;
using Ecl.Sessions;
using Microsoft.Extensions.Logging;

namespace Ecl.Minecraft.Launch.Steps;

internal sealed class StartGameStep(
    IProcessLauncher processLauncher,
    IGameSessionService sessions,
    IPerformanceMonitorService performanceMonitor,
    ILocalizer localizer,
    ILogger<StartGameStep> logger,
    IInstanceStore? instanceStore = null) : ILaunchStep
{
    public string Id => "start";

    public int Order => 500;

    public Task<LaunchStepResult> ExecuteAsync(LaunchContext context, CancellationToken cancellationToken = default)
    {
        if (context.DryRun)
        {
            return Task.FromResult(new LaunchStepResult(
                Id,
                LaunchStepStatus.Skipped,
                localizer.Get("launch.start.dryRun")));
        }

        if (context.Command is null)
        {
            return Task.FromResult(new LaunchStepResult(
                Id,
                LaunchStepStatus.Failed,
                localizer.Get("launch.start.noCommand")));
        }

        var showConsole = context.Settings.Get<bool>("game.showConsole");
        string? sessionId = null;

        try
        {
            // F-09 S1：会话在流水线开始时已创建；这里复用它并补齐 Java 信息。
            // 仅当没有预先创建的会话（例如旧调用方直接执行本步骤）时才新建。
            var session = context.SessionId is { } existing ? sessions.Get(existing) : null;
            if (session is null)
            {
                // ADR 0015：进程启动之前先持久化会话，保证异常退出后仍可追溯。
                session = sessions.Create(new SessionCreateRequest
                {
                    InstanceId = context.Instance.Id,
                    InstanceName = context.Instance.Name,
                    GameDirectory = context.GameDirectory,
                    JavaPath = context.JavaPlan?.ExecutablePath ?? context.JavaExecutable,
                    JavaVersion = context.JavaPlan?.Version,
                    MinecraftVersion = context.Instance.GameVersion,
                    Loader = context.Instance.Loader,
                    LogIsolation = showConsole ? "unavailable" : "pending",
                });
            }
            else
            {
                sessions.SetLaunchJava(
                    session.SessionId,
                    context.JavaPlan?.ExecutablePath ?? context.JavaExecutable,
                    context.JavaPlan?.Version);
            }

            sessionId = session.SessionId;
            context.SessionId = sessionId;

            var isolation = Log4jIsolation.Prepare(context.Command!, session.DirectoryPath);
            if (isolation.IsSuccess)
            {
                var plan = isolation.Value!;
                if (plan.ConfigPath is not null && context.Command is not null)
                {
                    context.Command = context.Command with { Arguments = plan.Arguments };
                }

                sessions.SetLogIsolation(sessionId, plan.Mode, plan.Fingerprint, plan.Warning);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "创建游戏日志会话失败。");
            return Task.FromResult(new LaunchStepResult(
                Id,
                LaunchStepStatus.Failed,
                $"无法创建日志会话：{exception.Message}"));
        }

        try
        {
            // 启动前自定义 Hook（如同步配置、挂载工具）
            if (!string.IsNullOrWhiteSpace(context.Instance.PreLaunchCommand))
            {
                TryRunPreLaunchHook(context.Instance.PreLaunchCommand, context.GameDirectory, logger);
            }

            var launchOptions = new GameProcessLaunchOptions
            {
                EnvironmentVariables = context.Instance.CustomEnvironmentVariables,
                PostExitCommand = context.Instance.PostExitCommand,
                OnExited = exitInfo => _ = RecordPlayTimeAsync(instanceStore, exitInfo, logger),
            };

            var processId = processLauncher.Start(
                context.Command!,
                context.GameDirectory,
                showConsole,
                context.Instance.Id,
                sessionId,
                launchOptions);
            context.ProcessId = processId;

            try
            {
                // ADR 0041：进程启动后开始低开销健康监控；监控失败不得影响游戏进程。
                performanceMonitor.Start(context.Instance.Id, processId, context.GameDirectory);
            }
            catch (Exception monitorException) when (monitorException is not OutOfMemoryException)
            {
                logger.LogWarning(monitorException, "实例 {InstanceId} 性能监控启动失败；游戏进程继续运行。", context.Instance.Id);
            }

            return Task.FromResult(new LaunchStepResult(
                Id,
                LaunchStepStatus.Success,
                localizer.Get("launch.start.started", processId)));
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "启动实例 {InstanceId} 的进程失败。", context.Instance.Id);
            if (sessionId is not null)
            {
                sessions.MarkState(sessionId, GameSessionState.Interrupted, exception.Message);
            }

            return Task.FromResult(new LaunchStepResult(
                Id,
                LaunchStepStatus.Failed,
                localizer.Get("launch.start.failed", exception.Message)));
        }
    }

    private static void TryRunPreLaunchHook(string command, string workingDirectory, ILogger logger)
    {
        try
        {
            var startInfo = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("cmd.exe")
                {
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    ArgumentList = { "/d", "/c", command },
                }
                : new ProcessStartInfo("/bin/sh")
                {
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    ArgumentList = { "-c", command },
                };
            using var hook = Process.Start(startInfo);
            hook?.WaitForExit(15_000);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "执行实例启动前 Hook 失败：{Command}", command);
        }
    }

    private static async Task RecordPlayTimeAsync(
        IInstanceStore? store,
        GameProcessExitInfo exitInfo,
        ILogger logger)
    {
        if (store is null)
        {
            return;
        }

        try
        {
            var current = await store.GetAsync(exitInfo.InstanceId).ConfigureAwait(false);
            if (current is null)
            {
                return;
            }

            var addedSeconds = Math.Max(0, (long)Math.Round(exitInfo.Duration.TotalSeconds));
            var updated = current with
            {
                LastPlayedAt = DateTimeOffset.UtcNow,
                TotalPlayTimeSeconds = current.TotalPlayTimeSeconds + addedSeconds,
                LaunchCount = current.LaunchCount + 1,
            };
            await store.SaveAsync(updated).ConfigureAwait(false);
            InstanceChangeEvents.NotifyUpdated(exitInfo.InstanceId);
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "写入实例游玩时长失败：{InstanceId}", exitInfo.InstanceId);
        }
    }
}
