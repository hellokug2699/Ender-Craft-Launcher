// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using Ecl.App.Services.Downloads;
using Ecl.Core;
using Ecl.Deployment;
using Ecl.Download;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.App.Services.Updates;

/// <summary>应用内更新执行阶段。</summary>
public enum AppUpdateStage
{
    Idle,
    Downloading,
    Verifying,
    Installing,
    PendingRestart,
    Failed,
}

/// <summary>应用内更新进度报告。</summary>
public sealed record AppUpdateProgress(AppUpdateStage Stage, double? Percentage, string Message);

/// <summary>一次应用内下载与安装的结果。</summary>
public sealed record AppUpdateResult(
    bool Success,
    bool RestartRequired,
    string? InstalledVersion,
    string? TargetExecutable,
    string? ErrorCode,
    string? Message);

/// <summary>
/// ECL 应用内更新服务：基于签名频道清单，通过 <see cref="UpdateClient"/> 下载并校验发布包，
/// 再由 <see cref="UpdateInstaller"/> 旁路解压校验并原子切换 <c>current.json</c>，支持重启应用新版本。
/// </summary>
public interface IAppUpdateService
{
    Task<AppUpdateResult> DownloadAndApplyAsync(
        UpdateCheckReport report,
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default);

    bool RestartToApply(AppUpdateResult result);

    bool CanRollback(out string? previousVersion)
    {
        previousVersion = null;
        return false;
    }

    Task<AppUpdateResult> RollbackAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new AppUpdateResult(
            false,
            false,
            null,
            null,
            "update.rollback_unsupported",
            "当前服务不支持应用内回滚。"));
}

public sealed class AppUpdateService : IAppUpdateService
{
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

    private readonly IHttpClientProvider _http;
    private readonly UpdateCheckEnvironment _environment;
    private readonly ILogger<AppUpdateService> _logger;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly Ecl.App.Services.Downloads.IDownloadTaskManager? _downloadTasks;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AppUpdateService(
        IHttpClientProvider http,
        UpdateCheckEnvironment? environment = null,
        ILogger<AppUpdateService>? logger = null,
        ILoggerFactory? loggerFactory = null,
        Ecl.App.Services.Downloads.IDownloadTaskManager? downloadTasks = null)
    {
        ArgumentNullException.ThrowIfNull(http);

        _http = http;
        _environment = environment ?? UpdateCheckEnvironment.FromProcess();
        _logger = logger ?? NullLogger<AppUpdateService>.Instance;
        _loggerFactory = loggerFactory;
        _downloadTasks = downloadTasks;
    }

    public async Task<AppUpdateResult> DownloadAndApplyAsync(
        UpdateCheckReport report,
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (report.Outcome != UpdateCheckOutcome.UpdateAvailable ||
            report.Manifest is not { } manifest ||
            report.PackageUri is not { } packageUri)
        {
            return new AppUpdateResult(
                false,
                false,
                null,
                null,
                "update.no_package_metadata",
                "当前更新报告不包含可下载的签名发布包信息，请先重新检查更新。");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var layoutRoot = ResolveInstallRoot(_environment.BaseDirectory);
        var layout = new UpdateLayout(layoutRoot);
        var downloadsDir = Path.Combine(layout.StagingDirectory, "downloads");
        var packagePath = Path.Combine(downloadsDir, $"ECL-{manifest.Version}-{Guid.NewGuid():N}.zip");
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var taskItem = _downloadTasks?.RegisterContentTask(
            $"ECL {manifest.Version}",
            manifest.Version.ToString(),
            "应用内更新",
            linkedCts);
        var effectiveToken = linkedCts.Token;

        try
        {
            var updaterVersion = ReleaseVersion.TryParse(BuildInfo.Version, out var parsedBuild)
                ? parsedBuild
                : ReleaseVersion.Parse("0.1.0");
            var compatibility = UpdateCompatibility.EnsureCompatible(manifest, updaterVersion);
            if (!compatibility.IsSuccess)
            {
                taskItem?.MarkFailed(compatibility.Error!.Message);
                return Fail(progress, compatibility.Error!.Code, compatibility.Error.Message);
            }

            var trust = await UpdateTrustStore
                .FromFileAsync(_environment.ResolveTrustFile(), effectiveToken)
                .ConfigureAwait(false);
            if (!trust.IsSuccess)
            {
                taskItem?.MarkFailed(trust.Error!.Message);
                return Fail(progress, trust.Error!.Code, trust.Error.Message);
            }

            progress?.Report(new AppUpdateProgress(
                AppUpdateStage.Downloading,
                0,
                $"正在下载 ECL {manifest.Version} 更新包…"));

            using var http = _http.CreateUpdateClient();
            http.Timeout = DownloadTimeout;
            var client = new UpdateClient(http, new UpdateSignatureVerifier(trust.Value!));
            IProgress<UpdateDownloadProgress>? downloadProgress = progress is null && taskItem is null
                ? null
                : new Progress<UpdateDownloadProgress>(dl =>
                {
                    var message = dl.TotalBytes > 0
                        ? $"正在下载 ECL {manifest.Version}：{FormatBytes(dl.BytesDownloaded)} / {FormatBytes(dl.TotalBytes)}（{FormatSpeed(dl.BytesPerSecond)}）"
                        : $"正在下载 ECL {manifest.Version}：{FormatBytes(dl.BytesDownloaded)}（{FormatSpeed(dl.BytesPerSecond)}）";
                    progress?.Report(new AppUpdateProgress(AppUpdateStage.Downloading, dl.Percentage, message));
                    taskItem?.UpdateProgress(
                        dl.Percentage ?? 0,
                        dl.Percentage is null,
                        dl.Percentage is { } pct ? $"{pct:0}%" : string.Empty,
                        message);
                });

            var download = await client
                .DownloadPackageAsync(manifest, packageUri, packagePath, effectiveToken, downloadProgress)
                .ConfigureAwait(false);
            if (!download.IsSuccess)
            {
                taskItem?.MarkFailed(download.Error!.Message);
                return Fail(progress, download.Error!.Code, download.Error.Message);
            }

            progress?.Report(new AppUpdateProgress(
                AppUpdateStage.Verifying,
                null,
                $"正在校验 ECL {manifest.Version} 文件完整性并准备新版本目录…"));
            taskItem?.UpdateProgress(100, true, string.Empty, $"正在校验 ECL {manifest.Version} 完整性…");

            using var updateLock = UpdateLock.TryAcquire(layout.InstallRoot);
            if (updateLock is null)
            {
                taskItem?.MarkFailed("另一个更新或安装进程正在运行，请稍后重试。");
                return Fail(progress, "update.locked", "另一个更新或安装进程正在运行，请稍后重试。");
            }

            progress?.Report(new AppUpdateProgress(
                AppUpdateStage.Installing,
                null,
                $"正在写入 ECL {manifest.Version} 并切换当前版本指针…"));

            var installer = new UpdateInstaller(layout, _loggerFactory?.CreateLogger<UpdateInstaller>());
            var applied = await installer
                .ApplyAsync(manifest, packagePath, effectiveToken)
                .ConfigureAwait(false);
            if (!applied.IsSuccess)
            {
                taskItem?.MarkFailed(applied.Error!.Message);
                return Fail(progress, applied.Error!.Code, applied.Error.Message);
            }

            var versionDirectory = layout.GetVersionDirectory(applied.Value!.ParsedVersion ?? manifest.Version);
            await PersistProvenanceAsync(versionDirectory, report.ManifestBytes, report.SignatureBytes, effectiveToken)
                .ConfigureAwait(false);

            // 立即为新版本生成恢复缓存（失败不阻断升级），保证安全自检与离线修复立即可用。
            if (report.ManifestBytes is { Length: > 0 } && report.SignatureBytes is { Length: > 0 })
            {
                try
                {
                    var cache = new RecoveryCache(Path.Combine(layout.InstallRoot, "recovery"));
                    var captured = await cache
                        .CaptureAsync(layout.InstallRoot, applied.Value!, effectiveToken)
                        .ConfigureAwait(false);
                    if (captured.IsSuccess)
                    {
                        _logger.LogInformation("已为新版本 {Version} 生成本地恢复缓存（{Count} 个文件）。", manifest.Version, captured.Value!.FileCount);
                    }
                    else
                    {
                        _logger.LogDebug("跳过新版本恢复缓存：{Code} {Message}", captured.Error!.Code, captured.Error.Message);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(exception, "生成新版本恢复缓存失败，不影响更新结果。");
                }
            }

            // 保留当前新版本 + 上一个可回滚版本（共 2 个），自动回收更早的旧版本与恢复缓存。
            installer.CleanupOldVersions(maxRetainedVersions: 2);

            var targetExecutable = ResolveRestartExecutable(layout, applied.Value!);
            RefreshOsEntries(layout.InstallRoot, manifest.Version.ToString(), targetExecutable);

            progress?.Report(new AppUpdateProgress(
                AppUpdateStage.PendingRestart,
                100,
                $"ECL {manifest.Version} 已准备就绪，重启后生效。"));
            taskItem?.MarkSucceeded($"ECL {manifest.Version} 已准备就绪，重启后生效。");

            _logger.LogInformation("应用内更新 {Version} 已完成安装准备，等待重启生效。", manifest.Version);
            return new AppUpdateResult(
                true,
                true,
                manifest.Version.ToString(),
                targetExecutable,
                null,
                $"ECL {manifest.Version} 已准备就绪，重启 ECL 后即可切换到新版本。");
        }
        catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
        {
            taskItem?.MarkCancelled($"已取消下载 ECL {manifest.Version} 更新包。");
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return Fail(progress, "update.cancelled", "已取消本次更新下载。");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            _logger.LogWarning(exception, "应用内更新 {Version} 失败。", manifest.Version);
            taskItem?.MarkFailed(exception.Message);
            return Fail(progress, "update.apply_failed", exception.Message);
        }
        finally
        {
            TryDeleteFile(packagePath);
            _gate.Release();
        }
    }

    public bool CanRollback(out string? previousVersion)
    {
        previousVersion = null;
        try
        {
            var layout = new UpdateLayout(ResolveInstallRoot(_environment.BaseDirectory));
            if (!File.Exists(layout.CurrentFile))
            {
                return false;
            }

            var current = layout.ReadCurrentAsync().GetAwaiter().GetResult();
            if (!current.IsSuccess || !ReleaseVersion.TryParse(current.Value?.PreviousVersion, out var previous))
            {
                return false;
            }

            var previousDir = layout.GetVersionDirectory(previous);
            if (!Directory.Exists(previousDir))
            {
                return false;
            }

            previousVersion = previous.ToString();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<AppUpdateResult> RollbackAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var layout = new UpdateLayout(ResolveInstallRoot(_environment.BaseDirectory));
            using var updateLock = UpdateLock.TryAcquire(layout.InstallRoot);
            if (updateLock is null)
            {
                return new AppUpdateResult(
                    false,
                    false,
                    null,
                    null,
                    "update.locked",
                    "另一个更新或安装进程正在运行，请稍后重试。");
            }

            var installer = new UpdateInstaller(layout, _loggerFactory?.CreateLogger<UpdateInstaller>());
            var rolled = await installer.RollbackAsync(cancellationToken).ConfigureAwait(false);
            if (!rolled.IsSuccess)
            {
                return new AppUpdateResult(
                    false,
                    false,
                    null,
                    null,
                    rolled.Error!.Code,
                    rolled.Error.Message);
            }

            var targetExecutable = ResolveRestartExecutable(layout, rolled.Value!);
            RefreshOsEntries(layout.InstallRoot, rolled.Value!.Version, targetExecutable);
            _logger.LogInformation("应用内回滚已完成，重启后切回 ECL {Version}。", rolled.Value!.Version);
            return new AppUpdateResult(
                true,
                true,
                rolled.Value!.Version,
                targetExecutable,
                null,
                $"已准备回滚至 ECL {rolled.Value!.Version}，重启 ECL 后生效。");
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool RestartToApply(AppUpdateResult result)
    {
        if (!result.Success || string.IsNullOrWhiteSpace(result.TargetExecutable) || !File.Exists(result.TargetExecutable))
        {
            return false;
        }

        try
        {
            var workingDir = Path.GetDirectoryName(result.TargetExecutable) ?? _environment.BaseDirectory;
            var startInfo = new ProcessStartInfo(result.TargetExecutable)
            {
                WorkingDirectory = workingDir,
                UseShellExecute = true,
            };
            startInfo.ArgumentList.Add("--wait-pid");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Process.Start(startInfo);

            if (Application.Current is { } app)
            {
                app.Dispatcher.BeginInvoke(() => app.Shutdown());
            }

            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(exception, "重启以应用更新失败：{Executable}", result.TargetExecutable);
            return false;
        }
    }

    /// <summary>
    /// 识别标准部署目录布局：当运行在 <c>&lt;root&gt;/versions/&lt;ver&gt;/</c> 下时返回 <c>&lt;root&gt;</c>，
    /// 否则直接使用基目录。
    /// </summary>
    internal static string ResolveInstallRoot(string baseDirectory) =>
        UpdateLayout.ResolveInstallRoot(baseDirectory);

    private static async Task PersistProvenanceAsync(
        string versionDirectory,
        byte[]? manifestBytes,
        byte[]? signatureBytes,
        CancellationToken cancellationToken)
    {
        if (manifestBytes is not { Length: > 0 } || signatureBytes is not { Length: > 0 })
        {
            return;
        }

        await WriteAtomicBytesAsync(
            Path.Combine(versionDirectory, SelfIntegrityVerifier.ManifestFileName),
            manifestBytes,
            cancellationToken).ConfigureAwait(false);
        await WriteAtomicBytesAsync(
            Path.Combine(versionDirectory, SelfIntegrityVerifier.SignatureFileName),
            signatureBytes,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteAtomicBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private static void RefreshOsEntries(string installRoot, string version, string? targetExecutable)
    {
        if (string.IsNullOrWhiteSpace(targetExecutable) || !File.Exists(targetExecutable))
        {
            return;
        }

        // 刷新桌面与开始菜单已有快捷方式、开机自启项以及卸载图标，确保重启及后续启动直达目标版本 ECL.exe。
        ShortcutService.RefreshExistingShortcuts(targetExecutable);
        try
        {
            var registration = new UninstallRegistration();
            if (registration.IsRegistered())
            {
                registration.Register(installRoot, version, targetExecutable);
            }

            var runStore = new Ecl.Deployment.Startup.HkcuRunKeyStore();
            if (runStore.TryRead(Ecl.Deployment.Startup.RunKeyNames.ValueName, out var existingRun, out _) &&
                !string.IsNullOrWhiteSpace(existingRun))
            {
                runStore.TryWrite(
                    Ecl.Deployment.Startup.RunKeyNames.ValueName,
                    $"\"{targetExecutable}\" {Ecl.Deployment.Startup.AutoStartRegistration.AutoStartArgument}",
                    out _);
            }
        }
        catch (Exception)
        {
            // 注册表刷新失败不影响更新完成。
        }
    }

    private static string? ResolveRestartExecutable(UpdateLayout layout, CurrentVersion current)
    {
        // 直接重启到新版本的 ECL.exe，不再绕道独立 Bootstrapper，避免启动慢与黑框问题。
        if (current.ParsedVersion is { } version && !string.IsNullOrWhiteSpace(current.Executable))
        {
            var versionExe = Path.Combine(
                layout.GetVersionDirectory(version),
                current.Executable.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(versionExe))
            {
                return versionExe;
            }
        }

        var bootstrapper = Path.Combine(layout.InstallRoot, "ECL.Bootstrapper.exe");
        return File.Exists(bootstrapper) ? bootstrapper : null;
    }

    private static AppUpdateResult Fail(IProgress<AppUpdateProgress>? progress, string code, string message)
    {
        progress?.Report(new AppUpdateProgress(AppUpdateStage.Failed, null, message));
        return new AppUpdateResult(false, false, null, null, code, message);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    private static string FormatBytes(long bytes)
    {
        const double Mb = 1024.0 * 1024.0;
        const double Kb = 1024.0;
        if (bytes >= Mb)
        {
            return $"{bytes / Mb:F1} MB";
        }

        if (bytes >= Kb)
        {
            return $"{bytes / Kb:F0} KB";
        }

        return $"{bytes} B";
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        const double Mb = 1024.0 * 1024.0;
        const double Kb = 1024.0;
        if (bytesPerSecond >= Mb)
        {
            return $"{bytesPerSecond / Mb:F1} MB/s";
        }

        if (bytesPerSecond >= Kb)
        {
            return $"{bytesPerSecond / Kb:F0} KB/s";
        }

        return $"{Math.Max(0, bytesPerSecond):F0} B/s";
    }
}
