// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.Uninstaller;

public partial class MainWindow : Window
{
    private readonly string _installRoot;
    private readonly string _appDataRoot;
    private readonly StringBuilder _logBuilder = new();
    private bool _uninstallCompleted;
    private string? _selfDeleteExecutable;

    public MainWindow(string installRoot, string? explicitAppDataRoot = null)
    {
        InitializeComponent();
        _installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        _appDataRoot = string.IsNullOrWhiteSpace(explicitAppDataRoot)
            ? AppPaths.GetLegacyLocalAppDataRoot()
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(explicitAppDataRoot));

        InstallRootText.Text = $"程序安装目录：{_installRoot}";
        AppDataRootText.Text = string.IsNullOrWhiteSpace(explicitAppDataRoot)
            ? $"ECL 数据与扩展目录：{Path.Combine(_installRoot, "data")} · {Path.Combine(_installRoot, "additions")}"
            : $"ECL 应用数据目录：{_appDataRoot}";

        Loaded += (_, _) => InspectEnvironment();
        Closed += (_, _) =>
        {
            if (_uninstallCompleted && !string.IsNullOrWhiteSpace(_selfDeleteExecutable) && File.Exists(_selfDeleteExecutable))
            {
                Program.ScheduleSelfDelete(_selfDeleteExecutable, _installRoot);
            }
        };
    }

    private void InspectEnvironment()
    {
        var manifest = InstallManifestStore.Read(_installRoot);
        if (!manifest.IsSuccess)
        {
            UninstallButton.IsEnabled = false;
            StatusText.Text = $"无法卸载：{manifest.Error!.Message}";
            AppendLog($"校验失败：{manifest.Error.Message}");
            return;
        }

        var validation = manifest.Value!;
        if (!validation.IsValid)
        {
            UninstallButton.IsEnabled = false;
            StatusText.Text = "安装清单校验未通过，已停止自动删除。";
            foreach (var error in validation.Errors)
            {
                AppendLog($"清单错误：{error}");
            }

            return;
        }

        VersionBadgeText.Text = $"v{validation.Manifest.Version}";
        AppendLog($"已读取安装清单：ECL {validation.Manifest.Version}（登记 {validation.Manifest.Files.Count} 个程序文件）");

        var versionDir = Path.Combine(_installRoot, "versions", validation.Manifest.Version);
        var certDir = File.Exists(Path.Combine(versionDir, CodeSigningTrustService.TrustFileName))
            ? versionDir
            : _installRoot;
        var certInfo = new CodeSigningTrustService(certDir).Inspect();
        if (certInfo.IsSuccess && certInfo.Value!.IsTrusted)
        {
            RevokeCertCheck.Visibility = Visibility.Visible;
        }

        RefreshRunningProcessState();
    }

    private void RefreshRunningProcessState()
    {
        var running = Program.IsEclRunning();
        RunningWarningBanner.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (!_uninstallCompleted)
        {
            UninstallButton.IsEnabled = !running;
            StatusText.Text = running
                ? "请先关闭正在运行的 ECL 进程，然后再开始卸载。"
                : "准备就绪。点击「开始卸载」将彻底清理 ECL 文件、配置与扩展，并保留你的 Minecraft 数据。";
        }
    }

    private void CloseRunning_Click(object sender, RoutedEventArgs e)
    {
        Program.TryTerminateRunningEclProcesses();
        Thread.Sleep(400);
        RefreshRunningProcessState();
        if (!Program.IsEclRunning())
        {
            AppendLog("已结束正在运行的 ECL 进程。");
        }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_uninstallCompleted)
        {
            Close();
            return;
        }

        if (Program.IsEclRunning())
        {
            RefreshRunningProcessState();
            return;
        }

        var confirm = MessageBox.Show(
            this,
            "确定要彻底卸载 Ender Craft Launcher 吗？\n\n将删除全部 ECL 程序文件、安装清单、日志、ECL 配置与全部已安装扩展（Additions）。\n你的 Minecraft 实例、世界存档与模组不会被删除。",
            "确认卸载 ECL",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        UninstallButton.IsEnabled = false;
        UninstallButton.Content = "正在卸载…";
        CancelButton.IsEnabled = false;
        RemoveAppDataCheck.IsEnabled = false;
        RevokeCertCheck.IsEnabled = false;
        UninstallProgress.Visibility = Visibility.Visible;
        UninstallProgress.IsIndeterminate = true;
        StatusText.Text = "正在彻底清理 ECL 文件、配置与扩展…";

        var options = new UninstallOptions
        {
            AppDataRoot = _appDataRoot,
            RemoveEclAppData = RemoveAppDataCheck.IsChecked == true,
            RemoveShortcuts = true,
            RemoveAutoStart = true,
            RevokeCodeSigningCertificate = RevokeCertCheck.Visibility == Visibility.Visible && RevokeCertCheck.IsChecked == true,
        };

        var logProgress = new Progress<string>(AppendLog);
        var result = await Task.Run(() =>
        {
            using var updateLock = UpdateLock.TryAcquire(_installRoot);
            if (updateLock is null)
            {
                return UninstallResult.Fail("另一个更新或安装任务正在使用该目录，请稍后再试。");
            }

            return UninstallService.Run(_installRoot, options: options, log: logProgress);
        });

        UninstallProgress.IsIndeterminate = false;
        UninstallProgress.Value = 100;

        foreach (var error in result.Errors)
        {
            AppendLog($"注意：{error}");
        }

        if (result.Success)
        {
            _uninstallCompleted = true;
            _selfDeleteExecutable = result.UninstallerPath;
            StatusText.Text = $"卸载完成：已清理 {result.DeletedFiles} 个程序文件、{result.RemovedAppDataEntries} 项 ECL 配置/扩展文件与 {result.RemovedShortcuts} 个快捷方式。你的 Minecraft 用户数据已完整保留。";
            AppendLog("卸载已完成。关闭此窗口后将自动移除卸载程序本体与空安装目录。");
            UninstallButton.Content = "完成并关闭";
            UninstallButton.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            StatusText.Text = $"卸载未完全完成（已删除 {result.DeletedFiles} 个，失败 {result.FailedFiles} 个），请查看下方日志。";
            UninstallButton.Content = "重试卸载";
            UninstallButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
            RemoveAppDataCheck.IsEnabled = true;
            RevokeCertCheck.IsEnabled = true;
        }
    }

    private void AppendLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (_logBuilder.Length > 0)
        {
            _logBuilder.AppendLine();
        }

        _logBuilder.Append($"[{DateTimeOffset.Now:HH:mm:ss}] {message}");
        LogBox.Text = _logBuilder.ToString();
        LogBox.CaretIndex = LogBox.Text.Length;
        LogBox.ScrollToEnd();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
