// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Deployment.Startup;

namespace Ecl.Deployment;

/// <summary>卸载选项：默认彻底清理 ECL 自身程序、清单、日志、配置与全部已安装扩展，同时严格保留用户 Minecraft 数据。</summary>
public sealed record UninstallOptions
{
    /// <summary>ECL 应用数据目录（例如 %LOCALAPPDATA%\EnderCraftLauncher）；为空时不触碰应用数据目录。</summary>
    public string? AppDataRoot { get; init; }

    /// <summary>是否删除 ECL 自身配置、日志、缓存及全部已安装 Additions；始终保留用户 Minecraft 实例/存档/模组。</summary>
    public bool RemoveEclAppData { get; init; } = true;

    /// <summary>是否清理桌面与开始菜单快捷方式。</summary>
    public bool RemoveShortcuts { get; init; } = true;

    /// <summary>是否清理 Windows 登录自启注册表项。</summary>
    public bool RemoveAutoStart { get; init; } = true;

    /// <summary>是否在卸载时一并移除本机 ECL 代码签名证书信任（需要一次管理员 UAC 确认）。</summary>
    public bool RevokeCodeSigningCertificate { get; init; }
}

public sealed record UninstallResult(
    bool Success,
    bool Partial,
    int DeletedFiles,
    int FailedFiles,
    IReadOnlyList<string> Errors,
    string? UninstallerPath,
    int RemovedShortcuts = 0,
    int RemovedAppDataEntries = 0,
    bool PreservedUserGameDataInAppData = false)
{
    public static UninstallResult Fail(string error) => new(false, false, 0, 0, [error], null);
}

/// <summary>
/// 独立卸载的核心逻辑：
/// 1) 彻底清除安装目录中全部 ECL 程序文件、版本目录、更新清单、日志、恢复缓存与 staging（仅保留卸载器本体供退出后自清理）；
/// 2) 清理快捷方式、Windows 卸载注册表项与开机自启项；
/// 3) 按选项彻底清除 ECL 应用数据目录中的 ECL 配置、日志、缓存、账户配置与全部已安装扩展（Additions），
///    但严格保留任何用户 Minecraft 实例、存档、模组、资源包、光影、截图与外部 .minecraft 工作区。
/// </summary>
public static class UninstallService
{
    private static readonly string[] InstallRootOwnedFiles =
    [
        InstallManifest.FileName,
        "current.json",
        "update-trust.json",
        "update-manifest.json",
        "update-manifest.sig",
        "bootstrapper.log",
        InstallerService.LogFileName,
        "installer-silent.log",
        ".update.lock",
        "ECL.Bootstrapper.exe",
    ];

    private static readonly string[] InstallRootOwnedDirectories =
    [
        "versions",
        "recovery",
        "staging",
        "licenses",
    ];

    /// <summary>ECL 自身拥有的数据子目录（卸载时彻底清理，含 ECL 配置与全部 Additions）。</summary>
    private static readonly string[] AppDataEclOwnedDirectories =
    [
        "additions",
        "config",
        "cache",
        "downloads",
        "logs",
        "injector",
        "accounts",
        "diagnostics",
        "temp",
        "telemetry",
        "sessions",
    ];

    /// <summary>可能包含用户自建或托管的 Java/运行时目录：仅当完全为空时才删除。</summary>
    private static readonly string[] AppDataDeleteOnlyIfEmptyDirectories =
    [
        "Runtimes",
        "java",
    ];

    public static UninstallResult Run(
        string installRoot,
        UninstallRegistration? registration = null,
        UninstallOptions? options = null,
        IProgress<string>? log = null)
    {
        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return UninstallResult.Fail($"安装目录无效：{exception.Message}");
        }

        if (!Directory.Exists(root))
        {
            return UninstallResult.Fail("安装目录不存在。");
        }

        var manifestResult = InstallManifestStore.Read(root);
        if (!manifestResult.IsSuccess)
        {
            return UninstallResult.Fail(manifestResult.Error!.Message);
        }

        var validation = manifestResult.Value!;
        if (!validation.IsValid)
        {
            return UninstallResult.Fail(string.Join("；", validation.Errors));
        }

        log?.Report($"开始卸载 ECL {validation.Manifest.Version}（目录：{root}）");

        // 若用户请求同时移除代码签名证书信任，先在删除 versions/ 前读取证书指纹。
        CodeSigningTrustInfo? certToRevoke = null;
        string? certTrustDir = null;
        if (options?.RevokeCodeSigningCertificate == true)
        {
            var versionDir = Path.Combine(root, "versions", validation.Manifest.Version);
            var candidateDir = File.Exists(Path.Combine(versionDir, CodeSigningTrustService.TrustFileName))
                ? versionDir
                : root;
            var inspected = new CodeSigningTrustService(candidateDir).Inspect();
            if (inspected.IsSuccess && inspected.Value!.IsTrusted)
            {
                certToRevoke = inspected.Value;
                certTrustDir = candidateDir;
            }
        }

        var deleted = 0;
        var failed = 0;
        var errors = new List<string>();
        var uninstaller = InstallManifestStore.ResolveFile(root, validation.Manifest.Uninstaller);

        // 1. 删除安装清单记录的程序文件（跳过卸载器本体，由退出后自清理完成）。
        var files = validation.Manifest.Files
            .OrderByDescending(file => file.Path.Count(character => character == '/'))
            .ThenByDescending(file => file.Path, StringComparer.Ordinal)
            .ToArray();
        foreach (var file in files)
        {
            string path;
            try
            {
                path = InstallManifestStore.ResolveFile(root, file.Path);
            }
            catch (InvalidOperationException exception)
            {
                failed++;
                errors.Add(exception.Message);
                continue;
            }

            if (string.Equals(path, uninstaller, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DeleteSingleFile(path, file.Path, ref deleted, ref failed, errors);
        }

        log?.Report($"已清理清单登记的程序文件（累计删除 {deleted} 个文件）。");

        // 2. 彻底清理安装目录下所有剩余 ECL 产物（清单、日志、更新记录、恢复缓存、staging 与后续升级版本目录）。
        foreach (var relativeDir in InstallRootOwnedDirectories)
        {
            var directoryPath = Path.GetFullPath(Path.Combine(root, relativeDir));
            if (!UpdatePathSafety.IsContainedIn(root, directoryPath) || !Directory.Exists(directoryPath))
            {
                continue;
            }

            DeleteDirectoryTreeSafely(directoryPath, root, uninstaller, ref deleted, ref failed, errors);
            log?.Report($"已清理安装目录子项：{relativeDir}/");
        }

        foreach (var fileName in InstallRootOwnedFiles)
        {
            var path = Path.GetFullPath(Path.Combine(root, fileName));
            if (!UpdatePathSafety.IsContainedIn(root, path) ||
                string.Equals(path, uninstaller, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DeleteSingleFile(path, fileName, ref deleted, ref failed, errors);
        }

        // 删除清单记录的空目录。
        foreach (var directory in validation.Manifest.Directories
                     .OrderByDescending(path => path.Count(character => character == '/'))
                     .ThenByDescending(path => path, StringComparer.Ordinal))
        {
            try
            {
                if (!UpdatePathSafety.TryNormalizeRelativePath(directory, out var relative))
                {
                    continue;
                }

                var path = Path.GetFullPath(Path.Combine(root, relative));
                if (!UpdatePathSafety.IsContainedIn(root, path))
                {
                    continue;
                }

                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                {
                    Directory.Delete(path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // 忽略已删除或非空目录。
            }
        }

        // 3. 撤销代码签名证书（若用户显式勾选）。
        if (certToRevoke is not null && certTrustDir is not null)
        {
            // 若上面已经删除 versions/，跳过；仅当信任文件仍存在或通过 thumbprint 撤销。
            log?.Report("正在请求管理员权限以移除本机 ECL 代码签名证书信任…");
            var revoke = RevokeByThumbprint(certToRevoke.Thumbprint);
            if (!revoke.IsSuccess)
            {
                log?.Report($"未移除证书信任：{revoke.Error!.Message}");
            }
            else
            {
                log?.Report("已从本机受信任发布者移除 ECL 代码签名证书。");
            }
        }

        // 4. 删除快捷方式。
        var removedShortcuts = 0;
        if (options?.RemoveShortcuts == true)
        {
            removedShortcuts = ShortcutService.RemoveShortcuts(validation.Manifest.Shortcuts, log);
        }

        // 5. 注销 Windows「应用和功能」与开机自启项。
        var unregistered = (registration ?? new UninstallRegistration()).Unregister();
        if (!unregistered.IsSuccess)
        {
            failed++;
            errors.Add(unregistered.Error!.Message);
        }
        else
        {
            log?.Report("已注销 Windows 卸载注册表项。");
        }

        if (options?.RemoveAutoStart == true && OperatingSystem.IsWindows())
        {
            var runStore = new HkcuRunKeyStore();
            if (runStore.TryDelete(RunKeyNames.ValueName, out var runError))
            {
                log?.Report("已清理 Windows 开机自启项。");
            }
            else if (!string.IsNullOrWhiteSpace(runError))
            {
                log?.Report($"清理开机自启项失败：{runError}");
            }
        }

        // 6. 清理安装根目录下的 additions/ 与 data/（正式安装版默认目录），以及额外的旧版/自定义应用数据目录，
        //    同时严格保留用户任何 Minecraft 实例与存档。
        var removedAppDataEntries = 0;
        var preservedUserGameData = false;
        if (options is { RemoveEclAppData: true })
        {
            var installAdditionsDir = Path.GetFullPath(Path.Combine(root, "additions"));
            if (UpdatePathSafety.IsContainedIn(root, installAdditionsDir) && Directory.Exists(installAdditionsDir))
            {
                var before = removedAppDataEntries;
                DeleteDirectoryTreeSafely(
                    installAdditionsDir,
                    root,
                    skipFilePath: null,
                    ref removedAppDataEntries,
                    ref failed,
                    errors);
                if (!Directory.Exists(installAdditionsDir) || removedAppDataEntries > before)
                {
                    log?.Report("已清理安装目录扩展文件夹：additions/");
                }
            }

            var cleanedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var installDataDir = Path.GetFullPath(Path.Combine(root, "data"));
            if (UpdatePathSafety.IsContainedIn(root, installDataDir) && Directory.Exists(installDataDir))
            {
                cleanedRoots.Add(Path.TrimEndingDirectorySeparator(installDataDir));
                CleanEclAppData(
                    installDataDir,
                    log,
                    ref removedAppDataEntries,
                    ref failed,
                    errors,
                    out var preservedInInstallData);
                preservedUserGameData |= preservedInInstallData;
            }

            if (!string.IsNullOrWhiteSpace(options.AppDataRoot))
            {
                var normalizedAppData = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.AppDataRoot));
                if (cleanedRoots.Add(normalizedAppData))
                {
                    CleanEclAppData(
                        normalizedAppData,
                        log,
                        ref removedAppDataEntries,
                        ref failed,
                        errors,
                        out var preservedInLegacyData);
                    preservedUserGameData |= preservedInLegacyData;
                }
            }
        }

        // 7. 若安装目录已完全为空则立即移除；若仅余卸载器本体则交由退出后自清理。
        var remainingNonUninstaller = Directory.Exists(root)
            ? Directory.EnumerateFileSystemEntries(root)
                .Where(entry => !string.Equals(Path.GetFullPath(entry), uninstaller, StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToArray()
            : [];

        if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
        {
            try
            {
                Directory.Delete(root);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add($"安装目录未能删除：{exception.Message}");
            }
        }
        else if (remainingNonUninstaller.Length > 0)
        {
            log?.Report($"安装目录中检测到非 ECL 文件，已安全保留：{string.Join("、", remainingNonUninstaller.Take(8))}");
        }

        return new UninstallResult(
            failed == 0,
            failed > 0,
            deleted,
            failed,
            errors,
            uninstaller,
            removedShortcuts,
            removedAppDataEntries,
            preservedUserGameData);
    }

    private static void CleanEclAppData(
        string rawAppDataRoot,
        IProgress<string>? log,
        ref int removedEntries,
        ref int failed,
        List<string> errors,
        out bool preservedUserGameData)
    {
        preservedUserGameData = false;
        string appDataRoot;
        try
        {
            appDataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawAppDataRoot));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        if (!Directory.Exists(appDataRoot))
        {
            return;
        }

        log?.Report($"正在清理 ECL 配置、缓存、日志与全部扩展（Additions）：{appDataRoot}");

        foreach (var subDir in AppDataEclOwnedDirectories)
        {
            var path = Path.GetFullPath(Path.Combine(appDataRoot, subDir));
            if (!UpdatePathSafety.IsContainedIn(appDataRoot, path) || !Directory.Exists(path))
            {
                continue;
            }

            var before = removedEntries;
            DeleteDirectoryTreeSafely(path, appDataRoot, skipFilePath: null, ref removedEntries, ref failed, errors);
            if (!Directory.Exists(path) || removedEntries > before)
            {
                log?.Report($"已清理 ECL 数据目录：{subDir}/");
            }
        }

        // 清理 ECL 数据根目录下的零散状态/配置文件（绝不进入用户游戏子目录）。
        try
        {
            foreach (var file in Directory.EnumerateFiles(appDataRoot, "*", SearchOption.TopDirectoryOnly))
            {
                var ext = Path.GetExtension(file);
                if (!ext.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".log", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".lock", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                DeleteSingleFile(file, Path.GetFileName(file), ref removedEntries, ref failed, errors);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failed++;
            errors.Add($"枚举 ECL 数据目录失败：{exception.Message}");
        }

        // Runtimes / java 目录仅在完全为空时才移除，若有用户安装的 Java 运行时则完整保留。
        foreach (var emptyCandidate in AppDataDeleteOnlyIfEmptyDirectories)
        {
            var path = Path.GetFullPath(Path.Combine(appDataRoot, emptyCandidate));
            if (!UpdatePathSafety.IsContainedIn(appDataRoot, path) || !Directory.Exists(path))
            {
                continue;
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(path).Any())
                {
                    Directory.Delete(path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 保留非空或被占用目录。
            }
        }

        try
        {
            var remaining = Directory.EnumerateFileSystemEntries(appDataRoot).ToArray();
            if (remaining.Length == 0)
            {
                Directory.Delete(appDataRoot);
                log?.Report($"已彻底移除空数据目录：{appDataRoot}");
            }
            else
            {
                preservedUserGameData = true;
                var names = remaining.Select(Path.GetFileName).Where(name => !string.IsNullOrWhiteSpace(name));
                log?.Report($"已保留数据目录中的用户游戏数据：{string.Join("、", names)}");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            preservedUserGameData = true;
        }
    }

    private static void DeleteSingleFile(
        string fullPath,
        string displayName,
        ref int deleted,
        ref int failed,
        List<string> errors)
    {
        if (!File.Exists(fullPath))
        {
            return;
        }

        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                failed++;
                errors.Add($"拒绝删除重解析点：{displayName}");
                return;
            }

            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(fullPath, attributes & ~FileAttributes.ReadOnly);
            }

            File.Delete(fullPath);
            deleted++;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failed++;
            errors.Add($"删除失败：{displayName}（{exception.Message}）");
        }
    }

    private static void DeleteDirectoryTreeSafely(
        string directoryPath,
        string containmentRoot,
        string? skipFilePath,
        ref int deleted,
        ref int failed,
        List<string> errors)
    {
        if (!Directory.Exists(directoryPath) || !UpdatePathSafety.IsContainedIn(containmentRoot, directoryPath))
        {
            return;
        }

        try
        {
            var dirAttrs = File.GetAttributes(directoryPath);
            if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
            {
                failed++;
                errors.Add($"拒绝递归删除重解析点目录：{Path.GetFileName(directoryPath)}");
                return;
            }

            foreach (var subDir in Directory.EnumerateDirectories(directoryPath))
            {
                DeleteDirectoryTreeSafely(subDir, containmentRoot, skipFilePath, ref deleted, ref failed, errors);
            }

            foreach (var file in Directory.EnumerateFiles(directoryPath))
            {
                if (skipFilePath is not null &&
                    string.Equals(Path.GetFullPath(file), skipFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relative = Path.GetRelativePath(containmentRoot, file);
                DeleteSingleFile(file, relative, ref deleted, ref failed, errors);
            }

            if (!Directory.EnumerateFileSystemEntries(directoryPath).Any())
            {
                Directory.Delete(directoryPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failed++;
            errors.Add($"清理目录失败：{Path.GetFileName(directoryPath)}（{exception.Message}）");
        }
    }

    private static Core.Result RevokeByThumbprint(string thumbprint)
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo("certutil.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };
            startInfo.ArgumentList.Add("-delstore");
            startInfo.ArgumentList.Add("TrustedPeople");
            startInfo.ArgumentList.Add(thumbprint);

            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null)
            {
                return Core.Result.Fail("signing.certutil_failed", "无法启动证书移除工具。");
            }

            process.WaitForExit();
            return process.ExitCode == 0
                ? Core.Result.Ok()
                : Core.Result.Fail("signing.certutil_failed", $"证书移除失败（退出码 {process.ExitCode}）。");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Core.Result.Fail("signing.cancelled", "已取消证书移除。");
        }
    }
}
