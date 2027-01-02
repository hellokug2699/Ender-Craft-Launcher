// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.Json;
using Ecl.Core;
using Ecl.Minecraft.Loaders;
using Ecl.Minecraft.Versions;

namespace Ecl.Minecraft.Instances;

/// <summary>
/// Prism Launcher / MultiMC 实例（含 GTNH 2.x Java 17-25 + LWJGL3ify）的完整只读解析结果：
/// 合并 <c>mmc-pack.json</c>、<c>instance.cfg</c> 与 <c>patches/*.json</c>，支持 <c>MMC-hint: local</c> 本地库、
/// <c>+jvmArgs</c>、<c>+tweakers</c> 与 <c>compatibleJavaMajors</c>。
/// </summary>
public sealed record PrismInstanceInfo(
    string InstanceRoot,
    string GameDirectory,
    string DisplayName,
    string GameVersion,
    string Loader,
    string? LoaderVersion,
    bool UsesLwjgl3ify,
    IReadOnlyList<int> CompatibleJavaMajors,
    string? IconPath,
    string? PreferredJavaPath,
    string? ExtraJvmArgs,
    int? MaxMemoryMb,
    long TotalPlayTimeSeconds,
    DateTimeOffset? LastPlayedAt,
    string? Notes,
    IReadOnlyList<string> LocalLibraryPaths,
    IReadOnlyList<string> ExtraPatchJvmArgs,
    IReadOnlyList<string> Tweakers,
    MinecraftVersion ResolvedVersion);

/// <summary>
/// Prism Launcher / MultiMC 实例目录只读解析器（零副作用，不写目标目录）。
/// 典型适用场景：Prism Launcher 实例目录、MultiMC 实例目录、以及放入 PCL/标准目录的 GTNH Java 17-25 (LWJGL3ify) 实例。
/// </summary>
public static class PrismInstanceParser
{
    public const string PackFileName = "mmc-pack.json";
    public const string ConfigFileName = "instance.cfg";

    public static bool IsPrismInstanceDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return false;
        }

        return File.Exists(Path.Combine(directory, PackFileName)) ||
               (File.Exists(Path.Combine(directory, ConfigFileName)) &&
                Directory.Exists(Path.Combine(directory, "patches")));
    }

    public static Result<PrismInstanceInfo> TryParseDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return Result<PrismInstanceInfo>.Fail("prism.directory_missing", "指定的 Prism/MultiMC 实例目录不存在。");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var packPath = Path.Combine(root, PackFileName);
        var configPath = Path.Combine(root, ConfigFileName);
        if (!File.Exists(packPath) && !File.Exists(configPath))
        {
            return Result<PrismInstanceInfo>.Fail(
                "prism.not_prism_instance",
                "目录中缺少 mmc-pack.json 或 instance.cfg，不是有效的 Prism/MultiMC 实例。");
        }

        var cfg = File.Exists(configPath)
            ? ParseInstanceCfg(configPath)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var components = File.Exists(packPath)
            ? ParsePackComponents(packPath)
            : [];

        var patches = LoadPatches(root, components);

        var gameDir = ResolveGameDirectory(root);
        var displayName = cfg.TryGetValue("name", out var cfgName) && !string.IsNullOrWhiteSpace(cfgName)
            ? cfgName.Trim()
            : Path.GetFileName(root);

        var mcComponent = components.FirstOrDefault(c => string.Equals(c.Uid, "net.minecraft", StringComparison.OrdinalIgnoreCase));
        var mcPatch = patches.FirstOrDefault(p => string.Equals(p.Uid, "net.minecraft", StringComparison.OrdinalIgnoreCase));
        var gameVersion = mcComponent?.Version
                          ?? mcPatch?.Version
                          ?? "unknown";

        var (loader, loaderVersion) = DetectLoader(components, patches);
        var usesLwjgl3ify = components.Any(c => c.Uid.Contains("lwjgl3ify", StringComparison.OrdinalIgnoreCase)) ||
                            patches.Any(p => p.Uid.Contains("lwjgl3ify", StringComparison.OrdinalIgnoreCase));

        var compatibleJavaMajors = patches
            .SelectMany(p => p.CompatibleJavaMajors)
            .Distinct()
            .OrderBy(v => v)
            .ToArray();

        if (compatibleJavaMajors.Length == 0 && usesLwjgl3ify)
        {
            compatibleJavaMajors = [17, 21, 23, 24, 25];
        }

        var iconPath = ResolveIconPath(root, cfg.TryGetValue("iconKey", out var iconKey) ? iconKey : null);
        var preferredJava = cfg.TryGetValue("OverrideJavaLocation", out var overrideJava) &&
                            string.Equals(overrideJava, "true", StringComparison.OrdinalIgnoreCase) &&
                            cfg.TryGetValue("JavaPath", out var javaPath) &&
                            !string.IsNullOrWhiteSpace(javaPath) &&
                            File.Exists(javaPath.Trim())
            ? javaPath.Trim()
            : null;

        var extraJvmArgs = cfg.TryGetValue("OverrideJavaArgs", out var overrideArgs) &&
                           string.Equals(overrideArgs, "true", StringComparison.OrdinalIgnoreCase) &&
                           cfg.TryGetValue("JvmArgs", out var jvmArgs) &&
                           !string.IsNullOrWhiteSpace(jvmArgs)
            ? jvmArgs.Trim()
            : null;

        int? maxMemoryMb = cfg.TryGetValue("OverrideMemory", out var overrideMem) &&
                           string.Equals(overrideMem, "true", StringComparison.OrdinalIgnoreCase) &&
                           cfg.TryGetValue("MaxMemAlloc", out var maxMemRaw) &&
                           int.TryParse(maxMemRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMem) &&
                           parsedMem >= 512
            ? parsedMem
            : null;

        long totalPlayTimeSeconds = cfg.TryGetValue("totalTimePlayed", out var playedRaw) &&
                                    long.TryParse(playedRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var playedSecs) &&
                                    playedSecs > 0
            ? playedSecs
            : 0;

        DateTimeOffset? lastPlayedAt = cfg.TryGetValue("lastLaunchTime", out var lastLaunchRaw) &&
                                       long.TryParse(lastLaunchRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lastMs) &&
                                       lastMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(lastMs)
            : null;

        var notes = cfg.TryGetValue("notes", out var rawNotes) && !string.IsNullOrWhiteSpace(rawNotes)
            ? rawNotes.Replace("\\n", Environment.NewLine, StringComparison.Ordinal)
            : null;

        var localLibraries = new List<string>();
        var mergedLibraries = new List<VersionLibrary>();
        var extraPatchJvmArgs = new List<string>();
        var tweakers = new List<string>();

        string? mainClass = null;
        string? minecraftArguments = null;
        VersionAssetIndex? assetIndex = null;
        VersionDownloads? downloads = null;

        // 按 patch 的 order 升序合并，确保 lwjgl3ify / forgepatches / launchargs 与 Prism 语义一致。
        foreach (var patch in patches.OrderBy(p => p.Order).ThenBy(p => p.ComponentIndex))
        {
            if (!string.IsNullOrWhiteSpace(patch.MainClass))
            {
                mainClass = patch.MainClass;
            }

            if (!string.IsNullOrWhiteSpace(patch.MinecraftArguments))
            {
                minecraftArguments = patch.MinecraftArguments;
            }

            if (patch.AssetIndex is not null)
            {
                assetIndex = patch.AssetIndex;
            }

            if (patch.MainJarDownload is not null)
            {
                downloads = new VersionDownloads { Client = patch.MainJarDownload };
            }

            foreach (var arg in patch.ExtraJvmArgs)
            {
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    extraPatchJvmArgs.Add(arg);
                }
            }

            foreach (var tweaker in patch.Tweakers)
            {
                if (!string.IsNullOrWhiteSpace(tweaker) &&
                    !tweakers.Contains(tweaker, StringComparer.Ordinal))
                {
                    tweakers.Add(tweaker);
                }
            }

            foreach (var lib in patch.Libraries)
            {
                if (lib.IsLocalHint)
                {
                    var localJar = ResolveLocalLibraryJar(root, lib.Name);
                    if (localJar is not null && !localLibraries.Contains(localJar, StringComparer.OrdinalIgnoreCase))
                    {
                        localLibraries.Add(localJar);
                    }
                }
                else
                {
                    mergedLibraries.Add(lib.Library);
                }
            }
        }

        // 若本地 libraries/ 下存在补丁声明之外的 jar（部分魔改包直接放于此），也按确定顺序纳入，不重复。
        var declaredJavaMajor = compatibleJavaMajors.Length > 0
            ? compatibleJavaMajors[0]
            : 0;

        var resolvedVersion = new MinecraftVersion
        {
            Id = string.IsNullOrWhiteSpace(gameVersion) || gameVersion == "unknown" ? displayName : gameVersion,
            ClientJarVersionId = gameVersion == "unknown" ? null : gameVersion,
            Type = "release",
            MainClass = mainClass ?? "net.minecraft.client.main.Main",
            Assets = assetIndex?.Id ?? (gameVersion == "unknown" ? "legacy" : gameVersion),
            AssetIndex = assetIndex,
            MinecraftArguments = minecraftArguments,
            Downloads = downloads,
            JavaVersion = declaredJavaMajor > 0
                ? new VersionJavaRequirement
                {
                    MajorVersion = declaredJavaMajor,
                    Component = usesLwjgl3ify ? "lwjgl3ify-java-17-25" : $"prism-java-{declaredJavaMajor}",
                }
                : null,
            Libraries = mergedLibraries,
        };

        return Result<PrismInstanceInfo>.Ok(new PrismInstanceInfo(
            root,
            gameDir,
            displayName,
            gameVersion,
            loader,
            loaderVersion,
            usesLwjgl3ify,
            compatibleJavaMajors,
            iconPath,
            preferredJava,
            extraJvmArgs,
            maxMemoryMb,
            totalPlayTimeSeconds,
            lastPlayedAt,
            notes,
            localLibraries,
            extraPatchJvmArgs,
            tweakers,
            resolvedVersion));
    }

    private static string ResolveGameDirectory(string root)
    {
        var dotMinecraft = Path.Combine(root, ".minecraft");
        if (Directory.Exists(dotMinecraft))
        {
            return dotMinecraft;
        }

        var minecraft = Path.Combine(root, "minecraft");
        if (Directory.Exists(minecraft))
        {
            return minecraft;
        }

        return root;
    }

    private static string? ResolveIconPath(string root, string? iconKey)
    {
        if (!string.IsNullOrWhiteSpace(iconKey))
        {
            var keyed = Path.Combine(root, iconKey.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? iconKey : iconKey + ".png");
            if (File.Exists(keyed))
            {
                return keyed;
            }
        }

        var fallback = Path.Combine(root, "icon.png");
        return File.Exists(fallback) ? fallback : null;
    }

    private static string? ResolveLocalLibraryJar(string root, string mavenCoordinate)
    {
        var librariesDir = Path.Combine(root, "libraries");
        if (!Directory.Exists(librariesDir))
        {
            return null;
        }

        var parts = mavenCoordinate.Split(':');
        if (parts.Length >= 3)
        {
            var artifact = parts[1];
            var version = parts[2];
            var classifier = parts.Length >= 4 ? parts[3] : null;
            var expectedName = string.IsNullOrWhiteSpace(classifier)
                ? $"{artifact}-{version}.jar"
                : $"{artifact}-{version}-{classifier}.jar";
            var direct = Path.Combine(librariesDir, expectedName);
            if (File.Exists(direct))
            {
                return direct;
            }

            // 也支持按标准 Maven 路径放置的本地库。
            var groupPath = parts[0].Replace('.', Path.DirectorySeparatorChar);
            var mavenDirect = Path.Combine(librariesDir, groupPath, artifact, version, expectedName);
            if (File.Exists(mavenDirect))
            {
                return mavenDirect;
            }
        }

        return null;
    }

    private static (string Loader, string? Version) DetectLoader(
        IReadOnlyList<PackComponent> components,
        IReadOnlyList<ParsedPatch> patches)
    {
        IEnumerable<(string Uid, string? Version)> all = components
            .Select(c => (c.Uid, c.Version))
            .Concat(patches.Select(p => (p.Uid, p.Version)));

        foreach (var (uid, version) in all)
        {
            if (uid.Equals("com.cleanroommc.cleanroom", StringComparison.OrdinalIgnoreCase) ||
                uid.Contains("cleanroom", StringComparison.OrdinalIgnoreCase))
            {
                return (LoaderKinds.Cleanroom, version);
            }

            if (uid.Equals("net.neoforged", StringComparison.OrdinalIgnoreCase) ||
                uid.Equals("net.neoforged.neoforge", StringComparison.OrdinalIgnoreCase))
            {
                return (LoaderKinds.NeoForge, version);
            }

            if (uid.Equals("net.fabricmc.fabric-loader", StringComparison.OrdinalIgnoreCase))
            {
                return (LoaderKinds.Fabric, version);
            }

            if (uid.Equals("org.quiltmc.quilt-loader", StringComparison.OrdinalIgnoreCase))
            {
                return (LoaderKinds.Quilt, version);
            }

            if (uid.Equals("net.minecraftforge", StringComparison.OrdinalIgnoreCase))
            {
                return (LoaderKinds.Forge, version);
            }

            if (uid.Equals("com.mumfrey.liteloader", StringComparison.OrdinalIgnoreCase))
            {
                return (LoaderKinds.LiteLoader, version);
            }
        }

        return (LoaderKinds.Vanilla, null);
    }

    private static Dictionary<string, string> ParseInstanceCfg(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';') || line.StartsWith('['))
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var key = line[..separator].Trim();
                var value = line[(separator + 1)..].Trim();
                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                {
                    value = value[1..^1];
                }

                result[key] = value;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return result;
    }

    private static List<PackComponent> ParsePackComponents(string path)
    {
        var list = new List<PackComponent>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("components", out var components) ||
                components.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            var index = 0;
            foreach (var item in components.EnumerateArray())
            {
                var uid = GetString(item, "uid");
                if (string.IsNullOrWhiteSpace(uid))
                {
                    continue;
                }

                var version = GetString(item, "version") ?? GetString(item, "cachedVersion");
                list.Add(new PackComponent(uid, version, index++));
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
        }

        return list;
    }

    private static List<ParsedPatch> LoadPatches(string root, IReadOnlyList<PackComponent> components)
    {
        var patchesDir = Path.Combine(root, "patches");
        if (!Directory.Exists(patchesDir))
        {
            return [];
        }

        var indexByUid = components.ToDictionary(c => c.Uid, c => c.Index, StringComparer.OrdinalIgnoreCase);
        var patches = new List<ParsedPatch>();

        foreach (var file in Directory.EnumerateFiles(patchesDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var el = doc.RootElement;
                var uid = GetString(el, "uid") ?? Path.GetFileNameWithoutExtension(file);
                var version = GetString(el, "version");
                var order = el.TryGetProperty("order", out var orderEl) && orderEl.TryGetInt32(out var parsedOrder)
                    ? parsedOrder
                    : 0;
                var componentIndex = indexByUid.TryGetValue(uid, out var idx) ? idx : 1000;
                var mainClass = GetString(el, "mainClass");
                var mcArgs = GetString(el, "minecraftArguments");

                var jvmArgs = ReadStringArray(el, "+jvmArgs");
                var tweakers = ReadStringArray(el, "+tweakers");
                var javaMajors = new List<int>();
                if (el.TryGetProperty("compatibleJavaMajors", out var majorsEl) && majorsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in majorsEl.EnumerateArray())
                    {
                        if (m.TryGetInt32(out var major) && major > 0)
                        {
                            javaMajors.Add(major);
                        }
                    }
                }

                VersionAssetIndex? assetIndex = null;
                if (el.TryGetProperty("assetIndex", out var assetEl) && assetEl.ValueKind == JsonValueKind.Object)
                {
                    var assetId = GetString(assetEl, "id");
                    if (!string.IsNullOrWhiteSpace(assetId))
                    {
                        assetIndex = new VersionAssetIndex
                        {
                            Id = assetId,
                            Url = GetString(assetEl, "url"),
                            Sha1 = GetString(assetEl, "sha1"),
                            Size = GetInt64(assetEl, "size"),
                            TotalSize = GetInt64(assetEl, "totalSize"),
                        };
                    }
                }

                VersionDownload? mainJarDownload = null;
                if (el.TryGetProperty("mainJar", out var mainJarEl) &&
                    mainJarEl.ValueKind == JsonValueKind.Object &&
                    mainJarEl.TryGetProperty("downloads", out var mjDownloads) &&
                    mjDownloads.TryGetProperty("artifact", out var mjArtifact))
                {
                    mainJarDownload = new VersionDownload
                    {
                        Url = GetString(mjArtifact, "url"),
                        Sha1 = GetString(mjArtifact, "sha1"),
                        Size = GetInt64(mjArtifact, "size"),
                    };
                }

                var libraries = ParsePatchLibraries(el);
                patches.Add(new ParsedPatch(
                    uid,
                    version,
                    order,
                    componentIndex,
                    mainClass,
                    mcArgs,
                    assetIndex,
                    mainJarDownload,
                    jvmArgs,
                    tweakers,
                    javaMajors,
                    libraries));
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
            }
        }

        return patches;
    }

    private static List<ParsedPatchLibrary> ParsePatchLibraries(JsonElement root)
    {
        var list = new List<ParsedPatchLibrary>();
        if (!root.TryGetProperty("libraries", out var librariesEl) || librariesEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var libEl in librariesEl.EnumerateArray())
        {
            var name = GetString(libEl, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var hint = GetString(libEl, "MMC-hint");
            if (string.Equals(hint, "local", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new ParsedPatchLibrary(name, IsLocalHint: true, new VersionLibrary { Name = name }));
                continue;
            }

            try
            {
                var library = JsonSerializer.Deserialize<VersionLibrary>(libEl.GetRawText(), Core.Json.EclJson.Default);
                if (library is not null)
                {
                    list.Add(new ParsedPatchLibrary(name, IsLocalHint: false, library));
                }
            }
            catch (JsonException)
            {
            }
        }

        return list;
    }

    private static List<string> ReadStringArray(JsonElement element, string propertyName)
    {
        var result = new List<string>();
        if (!element.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                result.Add(item.GetString()!);
            }
        }

        return result;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? GetInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var parsed)
            ? parsed
            : null;

    private sealed record PackComponent(string Uid, string? Version, int Index);

    private sealed record ParsedPatchLibrary(string Name, bool IsLocalHint, VersionLibrary Library);

    private sealed record ParsedPatch(
        string Uid,
        string? Version,
        int Order,
        int ComponentIndex,
        string? MainClass,
        string? MinecraftArguments,
        VersionAssetIndex? AssetIndex,
        VersionDownload? MainJarDownload,
        IReadOnlyList<string> ExtraJvmArgs,
        IReadOnlyList<string> Tweakers,
        IReadOnlyList<int> CompatibleJavaMajors,
        IReadOnlyList<ParsedPatchLibrary> Libraries);
}
