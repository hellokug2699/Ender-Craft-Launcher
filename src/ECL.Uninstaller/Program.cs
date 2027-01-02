// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Windows;
using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.Uninstaller;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var silent = args.Any(argument => string.Equals(argument, "--silent", StringComparison.OrdinalIgnoreCase));
        var notices = args.Any(argument => string.Equals(argument, "--notices", StringComparison.OrdinalIgnoreCase));

        var elevation = ProcessElevationGuard.InspectCurrentProcess();
        if (ProcessElevationGuard.GetRejectionMessage(elevation) is { } elevationMessage)
        {
            if (silent || notices)
            {
                Console.Error.WriteLine(elevationMessage);
            }
            else
            {
                MessageBox.Show(
                    elevationMessage,
                    "Ender Craft Launcher 卸载程序",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            return BootstrapperExitCodes.ElevationRefused;
        }

        if (notices)
        {
            Console.Write(EmbeddedNoticeCatalog.ReadAll(
                typeof(Program).Assembly,
                typeof(EmbeddedNoticeCatalog).Assembly));
            return 0;
        }

        var installRoot = ReadValue(args, "--install-root") ?? AppContext.BaseDirectory;
        var dataDir = ReadValue(args, "--data-dir");
        var keepConfig = args.Any(argument => string.Equals(argument, "--keep-config", StringComparison.OrdinalIgnoreCase));

        if (silent)
        {
            return RunSilent(installRoot, dataDir, keepConfig);
        }

        var app = new App();
        app.InitializeComponent();
        SystemThemeHelper.ApplySystemTheme(app.Resources);
        var window = new MainWindow(installRoot, dataDir);
        return app.Run(window);
    }

    private static int RunSilent(string installRoot, string? explicitDataDir, bool keepConfig)
    {
        var manifest = InstallManifestStore.Read(installRoot);
        if (!manifest.IsSuccess || !manifest.Value!.IsValid)
        {
            Console.Error.WriteLine(manifest.IsSuccess
                ? string.Join("；", manifest.Value!.Errors)
                : manifest.Error!.Message);
            return 3;
        }

        if (IsEclRunning())
        {
            Console.Error.WriteLine("检测到 ECL 正在运行，请先退出后重试。");
            return 4;
        }

        using var updateLock = UpdateLock.TryAcquire(installRoot);
        if (updateLock is null)
        {
            Console.Error.WriteLine("另一个更新或安装任务正在使用该目录，请稍后再试。");
            return 4;
        }

        var options = new UninstallOptions
        {
            AppDataRoot = keepConfig ? null : (explicitDataDir ?? AppPaths.GetLegacyLocalAppDataRoot()),
            RemoveEclAppData = !keepConfig,
            RemoveShortcuts = true,
            RemoveAutoStart = true,
        };

        var result = UninstallService.Run(installRoot, options: options);
        foreach (var error in result.Errors)
        {
            Console.WriteLine($"  - {error}");
        }

        return result.Success ? 0 : 5;
    }

    internal static bool IsEclRunning()
    {
        foreach (var name in new[] { "ECL", "ECL.Bootstrapper", "ECL.AdditionHost" })
        {
            try
            {
                if (Process.GetProcessesByName(name).Length > 0)
                {
                    return true;
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // 无法枚举进程时保守继续；文件占用会在删除阶段报告。
            }
        }

        return false;
    }

    internal static void TryTerminateRunningEclProcesses()
    {
        foreach (var name in new[] { "ECL", "ECL.AdditionHost", "ECL.Bootstrapper" })
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: false);
                        }
                    }
                    catch (Exception)
                    {
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }

    internal static void ScheduleSelfDelete(string executable, string installRoot)
    {
        try
        {
            var command = $"ping 127.0.0.1 -n 3 >nul & del /f /q \"{executable}\" & rmdir \"{installRoot}\"";
            Process.Start(new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "/d", "/c", command },
            });
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 无法安排自清理时不阻断退出。
        }
    }

    private static string? ReadValue(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }
}
