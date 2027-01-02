// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Ecl.Additions;
using Ecl.Core;

namespace Ecl.App.Services;

/// <summary>
/// 正式安装版首次启动时的一次性旧数据迁移：
/// 将旧版本遗留在 <c>%LOCALAPPDATA%\EnderCraftLauncher\</c> 中的配置、账户、认证注入器与已安装扩展（Additions）
/// 安全复制到 <c>&lt;InstallRoot&gt;\data</c> 与 <c>&lt;InstallRoot&gt;\additions</c>，
/// 并自动修正 <c>installed.json</c> 中每条扩展记录的绝对路径，确保老用户无感平滑升级。
/// 不搬运缓存、临时文件与用户 Minecraft 实例目录；单次执行后写入标记文件，不会重复触发。
/// </summary>
public static class InstallDataMigration
{
    public const string MarkerFileName = ".legacy-migrated";

    private static readonly string[] MigratedDataSubdirectories =
    [
        "config",
        "accounts",
        "injector",
    ];

    private static readonly HashSet<string> SkippedAdditionSubdirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "tmp",
        ".staging",
        ".trash",
    };

    public static bool MigrateLegacyIfNeeded(IAppPaths paths, string? legacyRootOverride = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (string.IsNullOrWhiteSpace(paths.InstallRoot))
        {
            return false;
        }

        var markerPath = Path.Combine(paths.Root, MarkerFileName);
        if (File.Exists(markerPath))
        {
            return false;
        }

        var legacyRoot = string.IsNullOrWhiteSpace(legacyRootOverride)
            ? AppPaths.GetLegacyLocalAppDataRoot()
            : Path.GetFullPath(legacyRootOverride);

        var normalizedTargetRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Root));
        var normalizedLegacyRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(legacyRoot));
        if (!Directory.Exists(normalizedLegacyRoot) ||
            string.Equals(normalizedTargetRoot, normalizedLegacyRoot, StringComparison.OrdinalIgnoreCase))
        {
            TryWriteMarker(markerPath);
            return false;
        }

        var migratedAnything = false;

        try
        {
            var hasExistingConfig = File.Exists(paths.GlobalSettingsFile) || File.Exists(paths.AccountsFile);
            if (!hasExistingConfig)
            {
                foreach (var subDir in MigratedDataSubdirectories)
                {
                    var sourceDir = Path.Combine(normalizedLegacyRoot, subDir);
                    var targetDir = Path.Combine(normalizedTargetRoot, subDir);
                    if (Directory.Exists(sourceDir) && CopyDirectoryIfMissing(sourceDir, targetDir))
                    {
                        migratedAnything = true;
                    }
                }
            }

            var legacyAdditionsRoot = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(normalizedLegacyRoot, "additions")));
            var targetAdditionsRoot = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(paths.AdditionsDirectory));
            var legacyInstalledJson = Path.Combine(legacyAdditionsRoot, "installed.json");
            var targetInstalledJson = Path.Combine(targetAdditionsRoot, "installed.json");

            if (!string.Equals(legacyAdditionsRoot, targetAdditionsRoot, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(legacyInstalledJson) &&
                !File.Exists(targetInstalledJson))
            {
                if (CopyDirectoryIfMissing(legacyAdditionsRoot, targetAdditionsRoot, SkippedAdditionSubdirectories))
                {
                    RewriteInstalledPaths(targetInstalledJson, legacyAdditionsRoot, targetAdditionsRoot);
                    migratedAnything = true;
                }
            }

            TryWriteMarker(markerPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 迁移失败不应阻断启动器正常运行。
        }

        return migratedAnything;
    }

    private static void RewriteInstalledPaths(
        string installedJsonPath,
        string legacyAdditionsRoot,
        string targetAdditionsRoot)
    {
        var store = new AdditionStateStore(installedJsonPath);
        var load = store.Load();
        if (load.IsCorrupt || load.Document.Additions.Count == 0)
        {
            return;
        }

        var legacyPrefix = legacyAdditionsRoot + Path.DirectorySeparatorChar;
        var changed = false;
        for (var index = 0; index < load.Document.Additions.Count; index++)
        {
            var record = load.Document.Additions[index];
            if (string.IsNullOrWhiteSpace(record.Directory))
            {
                continue;
            }

            var fullRecordDir = Path.GetFullPath(record.Directory);
            if (!fullRecordDir.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relative = Path.GetRelativePath(legacyAdditionsRoot, fullRecordDir);
            var rewritten = Path.GetFullPath(Path.Combine(targetAdditionsRoot, relative));
            load.Document.Additions[index] = record with { Directory = rewritten };
            changed = true;
        }

        if (changed)
        {
            store.Save(load.Document);
        }
    }

    private static bool CopyDirectoryIfMissing(
        string sourceDir,
        string targetDir,
        HashSet<string>? skipTopLevelDirectories = null)
    {
        if (!Directory.Exists(sourceDir) || IsReparsePoint(sourceDir))
        {
            return false;
        }

        var copiedAny = false;
        Directory.CreateDirectory(targetDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            if (IsReparsePoint(file))
            {
                continue;
            }

            var destination = Path.Combine(targetDir, Path.GetFileName(file));
            if (File.Exists(destination))
            {
                continue;
            }

            File.Copy(file, destination, overwrite: false);
            copiedAny = true;
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var name = Path.GetFileName(subDir);
            if (skipTopLevelDirectories is not null && skipTopLevelDirectories.Contains(name))
            {
                continue;
            }

            if (CopyDirectoryIfMissing(subDir, Path.Combine(targetDir, name)))
            {
                copiedAny = true;
            }
        }

        return copiedAny;
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void TryWriteMarker(string markerPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(markerPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(markerPath, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
