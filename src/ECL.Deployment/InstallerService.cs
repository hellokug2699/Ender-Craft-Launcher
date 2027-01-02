// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Reflection;
using System.Text;
using Ecl.Core;

namespace Ecl.Deployment;

/// <summary>
/// 首次安装/升级的编排层：校验介质与目标目录、验证签名清单与逐文件 SHA-256、
/// 原子切换 <c>current.json</c>、写入恢复缓存、创建直达 <c>ECL.exe</c> 的快捷方式、
/// 可选执行唯一一次管理员 UAC 证书信任，并写入安装清单与卸载入口。
/// 整个过程实时输出部署日志，不再依赖外部控制台黑框进程。
/// </summary>
public sealed class InstallerService
{
    public const string LogFileName = "installer.log";

    private readonly string? _bootstrapperPathOverride;
    private readonly UninstallRegistration? _registration;

    public InstallerService(
        string? bootstrapperPathOverride = null,
        UninstallRegistration? registration = null)
    {
        _bootstrapperPathOverride = bootstrapperPathOverride;
        _registration = registration;
    }

    public async Task<Result<InstallOutcome>> InstallAsync(
        InstallOptions options,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IProgress<string>? log = null)
    {
        if (!Path.IsPathFullyQualified(options.InstallRoot))
        {
            return Result<InstallOutcome>.Fail("installer.target.relative", "安装目录必须是绝对路径。");
        }

        string target;
        try
        {
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.InstallRoot));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Result<InstallOutcome>.Fail("installer.target.invalid", $"安装目录无效：{exception.Message}");
        }

        if (string.Equals(
                target,
                Path.TrimEndingDirectorySeparator(Path.GetPathRoot(target) ?? string.Empty),
                StringComparison.OrdinalIgnoreCase))
        {
            return Result<InstallOutcome>.Fail("installer.target.root", "不能把启动器直接安装到磁盘根目录。");
        }

        var logPath = Path.Combine(target, LogFileName);
        var isUpgrade = File.Exists(Path.Combine(target, "current.json"));

        void WriteLog(string message)
        {
            var line = $"[{DateTimeOffset.Now:HH:mm:ss}] {message}";
            log?.Report(line);
            try
            {
                if (Directory.Exists(target))
                {
                    File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 日志写入失败不应中断安装。
            }
        }

        progress?.Report(new InstallProgress("validating", target, 5));
        try
        {
            Directory.CreateDirectory(target);
            var probe = Path.Combine(target, $".ecl-install-probe-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(probe, "probe", cancellationToken).ConfigureAwait(false);
            File.Delete(probe);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<InstallOutcome>.Fail(
                "installer.target.notWritable",
                $"安装目录不可写：{exception.Message}",
                target);
        }

        WriteLog($"开始{(isUpgrade ? "升级" : "安装")} Ender Craft Launcher，目标目录：{target}");
        WriteLog($"安装介质：{Path.GetFileName(options.Media.PackagePath)}");

        var bootstrapperTarget = Path.Combine(target, "ECL.Bootstrapper.exe");
        var trustTarget = Path.Combine(target, "update-trust.json");

        progress?.Report(new InstallProgress("copying", "正在复制信任库与独立修复组件…", 15));
        try
        {
            File.Copy(options.Media.TrustPath, trustTarget, overwrite: true);
            WriteLog("已写入更新公钥信任库：update-trust.json");
            File.Copy(options.Media.BootstrapperPath, bootstrapperTarget, overwrite: true);
            WriteLog("已部署独立修复组件：ECL.Bootstrapper.exe");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WriteLog($"复制部署组件失败：{exception.Message}");
            return Result<InstallOutcome>.Fail(
                "installer.copy.failed",
                $"复制部署组件失败：{exception.Message}");
        }

        CurrentVersion current;
        if (_bootstrapperPathOverride is not null)
        {
            var external = await DeployViaExternalBootstrapperAsync(
                _bootstrapperPathOverride,
                target,
                trustTarget,
                options,
                isUpgrade,
                progress,
                WriteLog,
                cancellationToken).ConfigureAwait(false);
            if (!external.IsSuccess)
            {
                return Result<InstallOutcome>.Fail(external.Error!);
            }

            current = external.Value!;
        }
        else
        {
            var inProcess = await DeployInProcessAsync(
                target,
                trustTarget,
                options,
                isUpgrade,
                progress,
                WriteLog,
                cancellationToken).ConfigureAwait(false);
            if (!inProcess.IsSuccess)
            {
                return Result<InstallOutcome>.Fail(inProcess.Error!);
            }

            current = inProcess.Value!;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            WriteLog("安装已取消。");
            progress?.Report(new InstallProgress("cancelled", "安装已取消。"));
            return Result<InstallOutcome>.Fail(
                "installer.cancelled",
                "安装已取消。若已开始部署，未完成的 staging 将在下次启动或清理时回收。");
        }

        var layout = new UpdateLayout(target);
        var versionDirectory = layout.GetVersionDirectory(current.ParsedVersion ?? ReleaseVersion.Parse(current.Version));
        var targetExecutable = Path.Combine(
            versionDirectory,
            current.Executable.Replace('/', Path.DirectorySeparatorChar));

        progress?.Report(new InstallProgress("finalizing", "正在部署卸载器、快捷方式与卸载注册信息…", 80));
        try
        {
            File.Copy(
                options.Media.UninstallerPath,
                Path.Combine(target, InstallManifest.UninstallerFileName),
                overwrite: true);
            WriteLog($"已部署独立卸载程序：{InstallManifest.UninstallerFileName}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WriteLog($"部署独立卸载程序失败：{exception.Message}");
            return Result<InstallOutcome>.Fail(
                "installer.uninstaller_copy_failed",
                $"安装已完成，但部署独立卸载器失败：{exception.Message}");
        }

        // ADR 0034：保留已签名的更新清单与签名，作为 ECL 自身完整性与离线恢复的来源依据。
        TryCopyProvenance(options.Media.ManifestPath, Path.Combine(target, SelfIntegrityVerifier.ManifestFileName));
        TryCopyProvenance(options.Media.SignaturePath, Path.Combine(target, SelfIntegrityVerifier.SignatureFileName));
        TryCopyProvenance(options.Media.ManifestPath, Path.Combine(versionDirectory, SelfIntegrityVerifier.ManifestFileName));
        TryCopyProvenance(options.Media.SignaturePath, Path.Combine(versionDirectory, SelfIntegrityVerifier.SignatureFileName));
        WriteLog("已保存签名清单副本，用于自身完整性校验与离线恢复。");

        var createdShortcuts = new List<string>();
        if (options.CreateDesktopShortcut)
        {
            var desktop = ShortcutService.CreateShortcut(
                ShortcutService.GetDesktopShortcutPath(),
                targetExecutable,
                workingDirectory: versionDirectory,
                description: "Ender Craft Launcher",
                iconPath: targetExecutable);
            if (desktop.IsSuccess)
            {
                createdShortcuts.Add(desktop.Value!);
                WriteLog($"已创建桌面快捷方式（直达 ECL.exe）：{desktop.Value}");
            }
            else
            {
                WriteLog($"警告：创建桌面快捷方式失败：{desktop.Error!.Message}");
            }
        }

        if (options.CreateStartMenuShortcut)
        {
            var startMenu = ShortcutService.CreateShortcut(
                ShortcutService.GetStartMenuShortcutPath(),
                targetExecutable,
                workingDirectory: versionDirectory,
                description: "Ender Craft Launcher",
                iconPath: targetExecutable);
            if (startMenu.IsSuccess)
            {
                createdShortcuts.Add(startMenu.Value!);
                WriteLog($"已创建开始菜单快捷方式（直达 ECL.exe）：{startMenu.Value}");
            }
            else
            {
                WriteLog($"警告：创建开始菜单快捷方式失败：{startMenu.Error!.Message}");
            }
        }

        // 升级时即使未勾选新建，也自动刷新已存在的旧快捷方式，使其指向新版本 ECL.exe。
        var refreshed = ShortcutService.RefreshExistingShortcuts(targetExecutable);
        if (refreshed > 0 && createdShortcuts.Count == 0)
        {
            WriteLog($"已刷新 {refreshed} 个既有快捷方式，直接指向 ECL {current.Version}。");
        }

        var manifest = InstallManifestStore.Create(target, current.Version, createdShortcuts);
        var written = await InstallManifestStore.WriteAsync(target, manifest, cancellationToken).ConfigureAwait(false);
        if (!written.IsSuccess)
        {
            WriteLog($"写入安装清单失败：{written.Error!.Message}");
            return Result<InstallOutcome>.Fail(written.Error!.Code, written.Error.Message);
        }

        WriteLog($"已写入安装清单：{InstallManifest.FileName}（记录 {manifest.Files.Count} 个程序文件）");

        var uninstallRegistration = (_registration ?? new UninstallRegistration()).Register(target, current.Version, targetExecutable);
        if (!uninstallRegistration.IsSuccess)
        {
            WriteLog($"写入 Windows 卸载注册信息失败：{uninstallRegistration.Error!.Message}");
            return Result<InstallOutcome>.Fail(
                uninstallRegistration.Error!.Code,
                uninstallRegistration.Error.Message);
        }

        WriteLog("已在 Windows「应用和功能」登记独立卸载入口。");

        var certificateTrusted = false;
        string? certificateNote = null;
        if (options.TrustCodeSigningCertificate)
        {
            progress?.Report(new InstallProgress("certificate", "正在请求唯一一次管理员权限以信任 ECL 代码签名证书…", 92));
            var certDirectory = File.Exists(Path.Combine(versionDirectory, CodeSigningTrustService.TrustFileName))
                ? versionDirectory
                : options.Media.Directory;
            var trustService = new CodeSigningTrustService(certDirectory);
            var inspected = trustService.Inspect();
            if (!inspected.IsSuccess)
            {
                certificateNote = $"跳过证书信任：{inspected.Error!.Message}";
                WriteLog(certificateNote);
            }
            else if (inspected.Value!.IsTrusted)
            {
                certificateTrusted = true;
                certificateNote = "ECL 代码签名证书已受本机信任，无需请求管理员权限。";
                WriteLog(certificateNote);
            }
            else
            {
                var expected = string.IsNullOrWhiteSpace(options.ExpectedCertificateSha256)
                    ? inspected.Value.Sha256Fingerprint
                    : options.ExpectedCertificateSha256;
                WriteLog($"正在导入叶证书到 TrustedPeople（SHA-256：{expected[..16]}…），将弹出唯一一次 Windows UAC 确认。");
                var trustResult = await Task.Run(() => trustService.Trust(expected), cancellationToken).ConfigureAwait(false);
                if (trustResult.IsSuccess)
                {
                    certificateTrusted = true;
                    certificateNote = "ECL 代码签名证书已成功加入本机受信任发布者（TrustedPeople）。";
                    WriteLog(certificateNote);
                }
                else
                {
                    certificateNote = $"未导入证书：{trustResult.Error!.Message}";
                    WriteLog(certificateNote);
                }
            }
        }
        else
        {
            WriteLog("未勾选代码签名证书信任；安装全程以标准用户权限完成，未触发任何 UAC 请求。");
        }

        WriteLog($"安装完成：ECL {current.Version}（主程序：{targetExecutable}）");
        progress?.Report(new InstallProgress("completed", target, 100));
        return Result<InstallOutcome>.Ok(new InstallOutcome(
            0,
            File.Exists(logPath) ? logPath : null,
            current.Version,
            targetExecutable,
            createdShortcuts,
            certificateTrusted,
            certificateNote));
    }

    private static async Task<Result<CurrentVersion>> DeployInProcessAsync(
        string target,
        string trustTarget,
        InstallOptions options,
        bool isUpgrade,
        IProgress<InstallProgress>? progress,
        Action<string> writeLog,
        CancellationToken cancellationToken)
    {
        var layout = new UpdateLayout(target);
        var updateInstaller = new UpdateInstaller(layout);

        using var updateLock = UpdateLock.TryAcquire(target);
        if (updateLock is null)
        {
            const string lockedMsg = "另一个更新或安装进程正在使用该目录，请稍后重试。";
            writeLog(lockedMsg);
            progress?.Report(new InstallProgress("failed", lockedMsg));
            return Result<CurrentVersion>.Fail("installer.deploy.locked", lockedMsg);
        }

        var cleaned = updateInstaller.CleanupStaging();
        if (cleaned > 0)
        {
            writeLog($"部署前已清理 {cleaned} 个未完成的 staging 临时目录。");
        }

        progress?.Report(new InstallProgress("verifying", "正在验证更新清单 RSA-PSS-SHA256 签名…", 25));
        writeLog("正在加载更新公钥信任库并校验清单签名…");

        var trustResult = await UpdateTrustStore.FromFileAsync(trustTarget, cancellationToken).ConfigureAwait(false);
        if (!trustResult.IsSuccess)
        {
            var error = trustResult.Error!;
            writeLog($"信任库校验失败：{error}");
            progress?.Report(new InstallProgress("failed", error.Message));
            return Result<CurrentVersion>.Fail("installer.deploy.failed", error.Message);
        }

        byte[] manifestBytes;
        byte[] signatureBytes;
        try
        {
            manifestBytes = await File.ReadAllBytesAsync(options.Media.ManifestPath, cancellationToken).ConfigureAwait(false);
            signatureBytes = await File.ReadAllBytesAsync(options.Media.SignaturePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            writeLog($"无法读取更新清单或签名：{exception.Message}");
            return Result<CurrentVersion>.Fail("update.manifest_missing", "无法读取更新清单或签名。", exception.Message);
        }

        var verifier = new UpdateSignatureVerifier(trustResult.Value!);
        var verified = verifier.Verify(manifestBytes, signatureBytes);
        if (!verified.IsSuccess)
        {
            var error = verified.Error!;
            writeLog($"签名验证失败：{error}");
            progress?.Report(new InstallProgress("failed", error.Message));
            return Result<CurrentVersion>.Fail("installer.deploy.failed", error.Message);
        }

        var parsed = UpdateManifestParser.Parse(manifestBytes);
        if (!parsed.IsSuccess)
        {
            var error = parsed.Error!;
            writeLog($"清单解析失败：{error}");
            progress?.Report(new InstallProgress("failed", error.Message));
            return Result<CurrentVersion>.Fail("installer.deploy.failed", error.Message);
        }

        var manifest = parsed.Value!;
        writeLog($"清单签名验证通过：ECL {manifest.Version}（{manifest.Files.Count} 个受校验文件）");

        var compatibility = UpdateCompatibility.EnsureCompatible(manifest, GetInstallerVersion());
        if (!compatibility.IsSuccess)
        {
            var error = compatibility.Error!;
            writeLog($"版本兼容性检查未通过：{error}");
            progress?.Report(new InstallProgress("failed", error.Message));
            return Result<CurrentVersion>.Fail("installer.deploy.failed", error.Message);
        }

        progress?.Report(new InstallProgress(
            isUpgrade ? "upgrading" : "installing",
            $"正在校验安装包哈希、解压并逐文件验证 ECL {manifest.Version}…",
            45));
        writeLog($"正在验证安装包 SHA-256 并解压至独立版本目录 versions/{manifest.Version} …");

        var applied = await updateInstaller
            .ApplyAsync(manifest, options.Media.PackagePath, cancellationToken)
            .ConfigureAwait(false);
        if (!applied.IsSuccess)
        {
            var error = applied.Error!;
            writeLog($"部署失败：{error}");
            progress?.Report(new InstallProgress("failed", error.Message));
            return Result<CurrentVersion>.Fail("installer.deploy.failed", error.Message, error.Detail);
        }

        var current = applied.Value!;
        writeLog($"版本目录与全部文件 SHA-256 校验通过，current.json 已原子切换至 {current.Version}。");

        // 先保存 provenance 再抓取本地恢复缓存，确保离线修复能力立即可用。
        var versionDir = layout.GetVersionDirectory(current.ParsedVersion ?? manifest.Version);
        TryCopyProvenance(options.Media.ManifestPath, Path.Combine(versionDir, SelfIntegrityVerifier.ManifestFileName));
        TryCopyProvenance(options.Media.SignaturePath, Path.Combine(versionDir, SelfIntegrityVerifier.SignatureFileName));

        progress?.Report(new InstallProgress("provenance", "正在生成本地离线恢复材料…", 70));
        try
        {
            var cache = new RecoveryCache(Path.Combine(target, "recovery"));
            var captured = await cache.CaptureAsync(target, current, cancellationToken).ConfigureAwait(false);
            writeLog(captured.IsSuccess
                ? $"已生成本地恢复缓存：{current.Version}（{captured.Value!.FileCount} 个文件）"
                : $"跳过恢复缓存：{captured.Error!.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            writeLog($"跳过恢复缓存：{exception.Message}");
        }

        return Result<CurrentVersion>.Ok(current);
    }

    private static async Task<Result<CurrentVersion>> DeployViaExternalBootstrapperAsync(
        string bootstrapper,
        string target,
        string trustTarget,
        InstallOptions options,
        bool isUpgrade,
        IProgress<InstallProgress>? progress,
        Action<string> writeLog,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(bootstrapper)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = target,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
                 {
                     "--install-root", target,
                     "--apply",
                     "--manifest", options.Media.ManifestPath,
                     "--signature", options.Media.SignaturePath,
                     "--package", options.Media.PackagePath,
                     "--trust", trustTarget,
                     "--deploy-only",
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        progress?.Report(new InstallProgress(
            isUpgrade ? "upgrading" : "installing",
            "正在执行外部 Bootstrapper 部署…",
            45));
        writeLog($"正在调用外部部署进程：{bootstrapper}");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return Result<CurrentVersion>.Fail("installer.start.failed", "无法启动 ECL.Bootstrapper.exe。");
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Result<CurrentVersion>.Fail("installer.start.failed", $"无法启动 ECL.Bootstrapper.exe：{exception.Message}");
        }

        using var registration = cancellationToken.Register(() => TryKill(process));

        var stdoutLines = new List<string>();
        var stderrLines = new List<string>();
        var stdoutTask = PumpStreamAsync(process.StandardOutput, line =>
        {
            stdoutLines.Add(line);
            writeLog(line);
        });
        var stderrTask = PumpStreamAsync(process.StandardError, line =>
        {
            stderrLines.Add(line);
            writeLog($"[stderr] {line}");
        });

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

        if (cancellationToken.IsCancellationRequested)
        {
            return Result<CurrentVersion>.Fail("installer.cancelled", "安装已取消。");
        }

        if (process.ExitCode != 0)
        {
            var outcome = new InstallOutcome(process.ExitCode, null);
            var detail = stderrLines.Count > 0 ? string.Join(Environment.NewLine, stderrLines) : string.Join(Environment.NewLine, stdoutLines);
            progress?.Report(new InstallProgress("failed", outcome.DescribeFailure()));
            return Result<CurrentVersion>.Fail(
                "installer.deploy.failed",
                $"{outcome.DescribeFailure()}（退出码 {process.ExitCode}）",
                detail);
        }

        var layout = new UpdateLayout(target);
        var current = await layout.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!current.IsSuccess)
        {
            return Result<CurrentVersion>.Fail(
                "installer.current_unreadable",
                $"安装已完成，但无法读取当前版本：{current.Error!.Message}");
        }

        return current;
    }

    private static async Task PumpStreamAsync(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                onLine(line);
            }
        }
    }

    private static ReleaseVersion GetInstallerVersion()
    {
        var informational = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (informational is not null)
        {
            var plus = informational.IndexOf('+');
            var value = plus >= 0 ? informational[..plus] : informational;
            if (ReleaseVersion.TryParse(value, out var version))
            {
                return version;
            }
        }

        var assemblyVersion = Assembly.GetExecutingAssembly().GetName().Version;
        return assemblyVersion is null
            ? ReleaseVersion.Parse("0.9.5")
            : ReleaseVersion.Parse($"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}");
    }

    private static void TryCopyProvenance(string source, string destination)
    {
        try
        {
            File.Copy(source, destination, overwrite: true);
        }
        catch (Exception)
        {
            // 来源材料缺失不应让已经完成的安装失败；自身完整性会如实报告“签名不可用”。
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 进程已退出或无权终止；取消结果由调用方报告。
        }
    }
}
