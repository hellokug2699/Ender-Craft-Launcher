// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Text.Json;
using Ecl.Core;

namespace Ecl.Minecraft.Content;

/// <summary>整合包原地增量升级的差异计划：保留用户自加模组与全部存档，只更新整合包清单托管项。</summary>
public sealed record ModpackInPlaceUpdatePlan(
    string NewPackName,
    string? NewPackVersion,
    IReadOnlyList<string> AddedManagedFiles,
    IReadOnlyList<string> RemovedManagedFiles,
    IReadOnlyList<string> UpdatedOverrideFiles,
    IReadOnlyList<string> PreservedUserMods);

/// <summary>
/// 整合包原地增量升级器（In-place Modpack Update）：
/// 通过对比实例内保存的托管清单（<c>.ecl-modpack-manifest.json</c>）与新版 <c>.mrpack</c> / CurseForge <c>.zip</c>，
/// 精确识别新增/移除的整合包模组与配置覆写，严格保留玩家自己额外安装的模组及全部世界存档（<c>saves/</c>）。
/// </summary>
public static class ModpackInPlaceUpdater
{
    public const string ManagedManifestFileName = ".ecl-modpack-manifest.json";

    public static Result<ModpackInPlaceUpdatePlan> BuildPlan(
        string instanceGameDirectory,
        string newArchivePath)
    {
        if (string.IsNullOrWhiteSpace(instanceGameDirectory) || !Directory.Exists(instanceGameDirectory))
        {
            return Result<ModpackInPlaceUpdatePlan>.Fail("modpack.update.instance_missing", "目标实例游戏目录不存在。");
        }

        if (string.IsNullOrWhiteSpace(newArchivePath) || !File.Exists(newArchivePath))
        {
            return Result<ModpackInPlaceUpdatePlan>.Fail("modpack.update.archive_missing", "新版整合包归档不存在。");
        }

        var inspection = ModpackArchiveInspector.Read(newArchivePath);
        if (!inspection.IsSuccess)
        {
            return Result<ModpackInPlaceUpdatePlan>.Fail(inspection.Error!);
        }

        var previousManaged = ReadPreviousManagedModFiles(instanceGameDirectory);
        var (newManagedMods, overrideFiles) = ReadArchiveEntries(newArchivePath);

        var added = newManagedMods
            .Where(file => !previousManaged.Contains(file))
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var removed = previousManaged
            .Where(file => !newManagedMods.Contains(file))
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var preservedUserMods = new List<string>();
        var modsDir = Path.Combine(instanceGameDirectory, "mods");
        if (Directory.Exists(modsDir))
        {
            foreach (var file in Directory.EnumerateFiles(modsDir, "*.jar"))
            {
                var name = Path.GetFileName(file);
                if (!previousManaged.Contains(name) && !newManagedMods.Contains(name))
                {
                    preservedUserMods.Add(name);
                }
            }
        }

        return Result<ModpackInPlaceUpdatePlan>.Ok(new ModpackInPlaceUpdatePlan(
            inspection.Value!.Name ?? Path.GetFileNameWithoutExtension(newArchivePath),
            inspection.Value.PackVersion,
            added,
            removed,
            overrideFiles,
            preservedUserMods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToArray()));
    }

    public static Result<int> RecordInitialManifest(
        string instanceGameDirectory,
        string archivePath,
        string? packName = null,
        string? packVersion = null)
    {
        if (string.IsNullOrWhiteSpace(instanceGameDirectory) || !Directory.Exists(instanceGameDirectory))
        {
            return Result<int>.Fail("modpack.update.instance_missing", "目标实例游戏目录不存在。");
        }

        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            return Result<int>.Fail("modpack.update.archive_missing", "整合包归档不存在。");
        }

        var (managedMods, _) = ReadArchiveEntries(archivePath);
        var manifestPath = Path.Combine(instanceGameDirectory, ManagedManifestFileName);
        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(new
            {
                packName = string.IsNullOrWhiteSpace(packName) ? Path.GetFileNameWithoutExtension(archivePath) : packName,
                packVersion,
                updatedAtUtc = DateTimeOffset.UtcNow,
                managedMods = managedMods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToArray(),
            }));

        return Result<int>.Ok(managedMods.Count);
    }

    public static Result<int> ApplyOverridesAndRecordManifest(
        string instanceGameDirectory,
        string newArchivePath,
        ModpackInPlaceUpdatePlan plan)
    {
        if (!Directory.Exists(instanceGameDirectory) || !File.Exists(newArchivePath))
        {
            return Result<int>.Fail("modpack.update.invalid_paths", "目录或新版整合包归档不存在。");
        }

        var modsDir = Path.Combine(instanceGameDirectory, "mods");
        var removedCount = 0;
        if (Directory.Exists(modsDir))
        {
            foreach (var obsolete in plan.RemovedManagedFiles)
            {
                var candidate = Path.Combine(modsDir, Path.GetFileName(obsolete));
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                    removedCount++;
                }
            }
        }

        var appliedOverrides = 0;
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(instanceGameDirectory));
        using (var archive = ZipFile.OpenRead(newArchivePath))
        {
            foreach (var entry in archive.Entries)
            {
                var normalized = entry.FullName.Replace('\\', '/');
                if (normalized.EndsWith('/') || !normalized.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relative = normalized["overrides/".Length..];
                if (string.IsNullOrWhiteSpace(relative) ||
                    relative.StartsWith("saves/", StringComparison.OrdinalIgnoreCase) ||
                    relative.Contains("..", StringComparison.Ordinal))
                {
                    continue;
                }

                var destination = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!destination.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                entry.ExtractToFile(destination, overwrite: true);
                appliedOverrides++;
            }
        }

        var (newManagedMods, _) = ReadArchiveEntries(newArchivePath);
        var manifestPath = Path.Combine(instanceGameDirectory, ManagedManifestFileName);
        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(new
            {
                packName = plan.NewPackName,
                packVersion = plan.NewPackVersion,
                updatedAtUtc = DateTimeOffset.UtcNow,
                managedMods = newManagedMods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToArray(),
            }));

        return Result<int>.Ok(removedCount + appliedOverrides);
    }

    private static HashSet<string> ReadPreviousManagedModFiles(string instanceGameDirectory)
    {
        var manifestPath = Path.Combine(instanceGameDirectory, ManagedManifestFileName);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(manifestPath))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.TryGetProperty("managedMods", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        result.Add(item.GetString()!);
                    }
                }
            }
        }
        catch (Exception)
        {
        }

        return result;
    }

    private static (HashSet<string> ManagedMods, List<string> Overrides) ReadArchiveEntries(string archivePath)
    {
        var managedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overrides = new List<string>();
        using var archive = ZipFile.OpenRead(archivePath);

        var mrIndex = archive.GetEntry("modrinth.index.json");
        if (mrIndex is not null)
        {
            using var stream = mrIndex.Open();
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var fileEl in filesEl.EnumerateArray())
                {
                    if (fileEl.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String)
                    {
                        var rel = pathEl.GetString()!.Replace('\\', '/');
                        if (rel.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                        {
                            managedMods.Add(Path.GetFileName(rel));
                        }
                    }
                }
            }
        }

        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.EndsWith('/'))
            {
                continue;
            }

            if (normalized.StartsWith("overrides/mods/", StringComparison.OrdinalIgnoreCase))
            {
                managedMods.Add(Path.GetFileName(normalized));
            }

            if (normalized.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase) &&
                !normalized.StartsWith("overrides/saves/", StringComparison.OrdinalIgnoreCase))
            {
                overrides.Add(normalized["overrides/".Length..]);
            }
        }

        return (managedMods, overrides);
    }
}
