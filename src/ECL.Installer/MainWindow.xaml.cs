// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Ecl.Deployment;
using Microsoft.Win32;

namespace Ecl.Installer;

public partial class MainWindow : Window
{
    private readonly InstallerService _installer = new();
    private readonly StringBuilder _liveLog = new();
    private CancellationTokenSource? _cancellation;
    private string? _installRoot;
    private string? _logPath;
    private string? _installedExecutable;
    private string? _expectedCertificateSha256;
    private InstallerIntegrityResult? _integrity;
    private InstallMedia? _media;

    public MainWindow()
    {
        InitializeComponent();
        InstallPathBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Ender Craft Launcher");

        Loaded += async (_, _) =>
        {
            InstallButton.IsEnabled = false;
            var integrityTask = InstallerIntegrity.InspectAsync(AppContext.BaseDirectory, Environment.ProcessPath);
            string? mediaDirectory = null;
            string? extractError = null;

            await Task.Run(() =>
            {
                try
                {
                    mediaDirectory = InstallerBundle.Extract();
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
                {
                    extractError = exception.Message;
                }
            });

            _integrity = await integrityTask;
            ApplyInlineIntegrityInfo(_integrity);

            if (extractError is not null || string.IsNullOrWhiteSpace(mediaDirectory))
            {
                MediaStatusText.Text = $"无法释放安装介质：{extractError ?? "未知错误"}";
                return;
            }

            InspectMedia(mediaDirectory);
        };
    }

    private void ApplyInlineIntegrityInfo(InstallerIntegrityResult integrity)
    {
        LocalHashBox.Text = integrity.LocalSha256;
        IntegrityStatusText.Text = integrity.Message;

        if (integrity.State == InstallerIntegrityState.Mismatch)
        {
            IntegrityExpander.Header = "安装文件 SHA-256 核对 · 摘要不匹配";
            IntegrityExpander.IsExpanded = true;
            IntegrityStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MdErrorBrush");
        }
        else if (integrity.State == InstallerIntegrityState.Confirmed)
        {
            IntegrityExpander.Header = "安装文件 SHA-256 核对 · 本地摘要一致";
            IntegrityStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MdSuccessBrush");
        }
        else
        {
            IntegrityExpander.Header = "安装文件 SHA-256 核对（可选，点击展开）";
            IntegrityStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MdOnSurfaceVariantBrush");
        }
    }

    private void OfficialHash_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_integrity is null)
        {
            return;
        }

        var officialHash = OfficialHashBox.Text.Trim();
        if (officialHash.Length == 0)
        {
            ApplyInlineIntegrityInfo(_integrity);
            return;
        }

        var validFormat = officialHash.Length == 64 && officialHash.All(Uri.IsHexDigit);
        if (!validFormat)
        {
            IntegrityExpander.Header = "安装文件 SHA-256 核对 · 格式无效";
            IntegrityStatusText.Text = "请输入 64 位十六进制 SHA-256 摘要。";
            IntegrityStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MdWarningBrush");
            return;
        }

        if (string.Equals(officialHash, _integrity.LocalSha256, StringComparison.OrdinalIgnoreCase))
        {
            IntegrityExpander.Header = "安装文件 SHA-256 核对 · 核对一致";
            IntegrityStatusText.Text = "官方摘要与本机安装程序 SHA-256 完全一致。";
            IntegrityStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MdSuccessBrush");
        }
        else
        {
            IntegrityExpander.Header = "安装文件 SHA-256 核对 · 摘要不匹配";
            IntegrityStatusText.Text = "摘要不匹配，建议取消安装并重新从官方 Release 下载。";
            IntegrityStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MdErrorBrush");
        }
    }

    private void CopyHashCommand_Click(object sender, RoutedEventArgs e)
    {
        if (_integrity is null)
        {
            return;
        }

        try
        {
            Clipboard.SetText(_integrity.PowerShellCommand);
            IntegrityStatusText.Text = "已复制 PowerShell SHA-256 校验命令到剪贴板。";
        }
        catch (Exception)
        {
            IntegrityStatusText.Text = _integrity.PowerShellCommand;
        }
    }

    private void InspectMedia(string mediaDirectory)
    {
        var result = InstallMedia.Inspect(mediaDirectory);
        if (!result.IsSuccess)
        {
            _media = null;
            InstallButton.IsEnabled = false;
            MediaStatusText.Text = $"安装介质不可用：{result.Error!.Message}";
            CertDetailText.Text = "安装介质不可用，无法读取代码签名证书信息。";
            TrustCertCheck.IsChecked = false;
            TrustCertCheck.IsEnabled = false;
            return;
        }

        _media = result.Value;
        InstallButton.IsEnabled = true;
        MediaStatusText.Text = $"安装介质已就绪：{Path.GetFileName(result.Value!.PackagePath)} · RSA-PSS 清单验签 · 逐文件 SHA-256 校验";
        InspectCodeSigningCertificate(mediaDirectory);
    }

    private void InspectCodeSigningCertificate(string mediaDirectory)
    {
        var inspected = new CodeSigningTrustService(mediaDirectory).Inspect();
        if (!inspected.IsSuccess)
        {
            _expectedCertificateSha256 = null;
            CertDetailText.Text = "安装解包后将自动检查内嵌代码签名证书（若存在且未信任，才触发唯一一次管理员 UAC 确认）。";
            return;
        }

        var info = inspected.Value!;
        _expectedCertificateSha256 = info.Sha256Fingerprint;
        if (info.IsTrusted)
        {
            TrustCertCheck.IsChecked = false;
            TrustCertCheck.IsEnabled = false;
            TrustCertCheck.Content = "✓ ECL 代码签名证书已受本机信任（本次安装无需管理员权限）";
            CertDetailText.Text = $"主题：{info.Subject} · SHA-256：{info.Sha256Fingerprint[..16]}…";
        }
        else
        {
            TrustCertCheck.IsEnabled = true;
            TrustCertCheck.IsChecked = true;
            CertDetailText.Text = $"将导入叶证书至 TrustedPeople · 主题：{info.Subject} · SHA-256：{info.Sha256Fingerprint[..16]}…";
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 ECL 安装目录",
            InitialDirectory = Directory.Exists(InstallPathBox.Text)
                ? InstallPathBox.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        if (dialog.ShowDialog(this) == true)
        {
            InstallPathBox.Text = dialog.FolderName;
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_media is null)
        {
            MessageBox.Show(this, "安装介质不完整，请使用完整的 ECL 安装程序。", "无法安装", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _installRoot = PathBoxValue();
        if (string.IsNullOrWhiteSpace(_installRoot))
        {
            StatusText.Text = "请先选择安装目录。";
            return;
        }

        _cancellation = new CancellationTokenSource();
        _liveLog.Clear();
        LogBox.Text = string.Empty;
        _installedExecutable = null;

        SetInstallingState(isInstalling: true);
        InstallButton.Content = "正在安装…";
        CancelButton.Visibility = Visibility.Visible;
        CancelButton.IsEnabled = true;
        OpenLogButton.Visibility = Visibility.Collapsed;
        LaunchButton.Visibility = Visibility.Collapsed;
        InstallProgress.Visibility = Visibility.Visible;
        InstallProgress.IsIndeterminate = false;
        InstallProgress.Value = 5;
        StatusText.Text = "正在准备安装…";
        LogExpander.IsExpanded = true;
        _logPath = Path.Combine(_installRoot, InstallerService.LogFileName);

        var options = new InstallOptions(
            _installRoot,
            _media,
            CreateDesktopShortcut: DesktopShortcutCheck.IsChecked == true,
            CreateStartMenuShortcut: StartMenuShortcutCheck.IsChecked == true,
            TrustCodeSigningCertificate: TrustCertCheck.IsEnabled && TrustCertCheck.IsChecked == true,
            ExpectedCertificateSha256: _expectedCertificateSha256);

        var progress = new Progress<InstallProgress>(UpdateProgress);
        var logProgress = new Progress<string>(AppendLiveLog);
        var result = await _installer.InstallAsync(options, progress, _cancellation.Token, logProgress);

        CancelButton.Visibility = Visibility.Collapsed;

        if (!result.IsSuccess)
        {
            SetInstallingState(isInstalling: false);
            InstallButton.Content = "重试安装";
            StatusText.Text = result.Error!.Message;
            OpenLogButton.Visibility = _logPath is not null && File.Exists(_logPath) ? Visibility.Visible : Visibility.Collapsed;
            MessageBox.Show(this, result.Error.ToString(), "ECL 安装失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var outcome = result.Value!;
        _installedExecutable = outcome.TargetExecutable;
        _logPath = outcome.LogPath ?? _logPath;

        var summary = $"ECL {outcome.InstalledVersion ?? string.Empty} 安装完成！程序已配置直达主程序启动，无控制台黑框。";
        if (!string.IsNullOrWhiteSpace(outcome.CertificateNote))
        {
            summary += $" {outcome.CertificateNote}";
        }

        StatusText.Text = summary;
        InstallButton.Content = "安装完成";
        InstallButton.IsEnabled = false;
        LaunchButton.Visibility = Visibility.Visible;
        OpenLogButton.Visibility = _logPath is not null && File.Exists(_logPath) ? Visibility.Visible : Visibility.Collapsed;
        InstallProgress.IsIndeterminate = false;
        InstallProgress.Value = 100;
    }

    private void SetInstallingState(bool isInstalling)
    {
        InstallButton.IsEnabled = !isInstalling;
        InstallPathBox.IsEnabled = !isInstalling;
        BrowseButton.IsEnabled = !isInstalling;
        DesktopShortcutCheck.IsEnabled = !isInstalling;
        StartMenuShortcutCheck.IsEnabled = !isInstalling;
        if (isInstalling)
        {
            TrustCertCheck.IsEnabled = false;
        }
        else if (!TrustCertCheck.Content.ToString()!.StartsWith("✓", StringComparison.Ordinal))
        {
            TrustCertCheck.IsEnabled = true;
        }
    }

    private void AppendLiveLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        if (_liveLog.Length > 0)
        {
            _liveLog.AppendLine();
        }

        _liveLog.Append(line);
        LogBox.Text = _liveLog.ToString();
        LogBox.CaretIndex = LogBox.Text.Length;
        LogBox.ScrollToEnd();
    }

    private void UpdateProgress(InstallProgress progress)
    {
        StatusText.Text = progress.Stage switch
        {
            "validating" => "正在校验安装目录与写入权限…",
            "copying" => "正在准备信任库与组件…",
            "verifying" => "正在验证更新清单 RSA-PSS 签名…",
            "installing" => "正在校验安装包哈希、解压并逐文件验证 SHA-256…",
            "upgrading" => "检测到既有安装，正在验证并升级至新版本…",
            "provenance" => "正在保存签名清单与本地恢复材料…",
            "finalizing" => "正在创建快捷方式、安装清单与卸载入口…",
            "certificate" => "正在配置 ECL 代码签名证书信任（唯一一次 UAC 确认）…",
            "completed" => "安装完成。",
            "cancelled" => "安装已取消。",
            "failed" => $"安装失败：{progress.Detail}",
            _ => progress.Detail ?? progress.Stage,
        };

        if (progress.Percent is { } percent)
        {
            InstallProgress.IsIndeterminate = false;
            InstallProgress.Value = percent;
        }
        else
        {
            InstallProgress.IsIndeterminate = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cancellation?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "正在取消安装…";
    }

    private void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_installRoot is null)
        {
            return;
        }

        var executable = ResolveDirectLaunchExecutable(_installRoot, _installedExecutable);
        if (executable is null || !File.Exists(executable))
        {
            StatusText.Text = "未找到 ECL.exe，请检查安装日志。";
            return;
        }

        Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? _installRoot,
        });
        Close();
    }

    private static string? ResolveDirectLaunchExecutable(string installRoot, string? knownExecutable)
    {
        if (!string.IsNullOrWhiteSpace(knownExecutable) && File.Exists(knownExecutable))
        {
            return knownExecutable;
        }

        try
        {
            var layout = new UpdateLayout(installRoot);
            var current = layout.ReadCurrentAsync().GetAwaiter().GetResult();
            if (current.IsSuccess && current.Value?.ParsedVersion is { } version)
            {
                var versionExe = Path.Combine(
                    layout.GetVersionDirectory(version),
                    current.Value.Executable.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(versionExe))
                {
                    return versionExe;
                }
            }
        }
        catch (Exception)
        {
            // 回退检查。
        }

        return null;
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        if (_logPath is null || !File.Exists(_logPath))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(_logPath) { UseShellExecute = true });
    }

    private void OpenNotices_Click(object sender, RoutedEventArgs e)
    {
        new NoticesWindow { Owner = this }.ShowDialog();
    }

    private string PathBoxValue() => InstallPathBox.Text.Trim();

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
}
