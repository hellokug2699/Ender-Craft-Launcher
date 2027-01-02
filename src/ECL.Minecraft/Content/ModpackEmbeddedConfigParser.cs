// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ecl.Configuration.Settings;
using Ecl.Minecraft.Launch;

namespace Ecl.Minecraft.Content;

/// <summary>JVM 参数的 Java 版本兼容性分析结果。</summary>
public sealed record JvmArgumentCompatibilityResult(
    int? MinimumJavaMajor,
    int? MaximumJavaMajor,
    bool HasExplicitGcFlag,
    IReadOnlyList<string> VersionSensitiveFlags,
    string? Reason);

/// <summary>
/// 检查 JVM 参数中对 Java 版本敏感或与启动器预设冲突的标志（如 JDK 24+ 专属的
/// <c>-XX:+UseCompactObjectHeaders</c>、JDK 21+ 的 <c>-XX:+ZGenerational</c>、已移除的 CMS GC 等）。
/// </summary>
public static class JvmArgumentCompatibilityInspector
{
    public static JvmArgumentCompatibilityResult Analyze(string? rawJvmArguments)
    {
        if (string.IsNullOrWhiteSpace(rawJvmArguments))
        {
            return new JvmArgumentCompatibilityResult(null, null, false, [], null);
        }

        var tokens = CommandLineBuilder.SplitArguments(rawJvmArguments);
        int? minMajor = null;
        int? maxMajor = null;
        var hasGc = false;
        var sensitive = new List<string>();
        var reasons = new List<string>();

        foreach (var token in tokens)
        {
            if (token.Equals("-XX:+UseCompactObjectHeaders", StringComparison.OrdinalIgnoreCase))
            {
                minMajor = Math.Max(minMajor ?? 0, 24);
                sensitive.Add(token);
                reasons.Add($"{token} 需要 Java 24+");
            }
            else if (token.Equals("-XX:+ZGenerational", StringComparison.OrdinalIgnoreCase))
            {
                minMajor = Math.Max(minMajor ?? 0, 21);
                hasGc = true;
                sensitive.Add(token);
                reasons.Add($"{token} 需要 Java 21+");
            }
            else if (token.Equals("-XX:+UseConcMarkSweepGC", StringComparison.OrdinalIgnoreCase))
            {
                maxMajor = maxMajor is null ? 13 : Math.Min(maxMajor.Value, 13);
                hasGc = true;
                sensitive.Add(token);
                reasons.Add($"{token} 仅支持 Java 13 及以下");
            }
            else if (token.Equals("-XX:+UseG1GC", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("-XX:+UseZGC", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("-XX:+UseShenandoahGC", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("-XX:+UseParallelGC", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("-XX:+UseSerialGC", StringComparison.OrdinalIgnoreCase))
            {
                hasGc = true;
            }
            else if (token.Equals("--add-opens", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("--add-exports", StringComparison.OrdinalIgnoreCase) ||
                     token.StartsWith("--add-opens=", StringComparison.OrdinalIgnoreCase) ||
                     token.StartsWith("--add-exports=", StringComparison.OrdinalIgnoreCase))
            {
                minMajor = Math.Max(minMajor ?? 0, 9);
            }
        }

        return new JvmArgumentCompatibilityResult(
            minMajor,
            maxMajor,
            hasGc,
            sensitive,
            reasons.Count == 0 ? null : string.Join("；", reasons));
    }

    /// <summary>移除指定 Java 主版本不支持的实验性或跨代 JVM 参数（用于兼容降级模式）。</summary>
    public static string StripIncompatibleFlagsForJavaMajor(string rawJvmArguments, int targetJavaMajor)
    {
        var tokens = CommandLineBuilder.SplitArguments(rawJvmArguments);
        var kept = new List<string>(tokens.Count);
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (targetJavaMajor < 9)
            {
                if (token.StartsWith("--add-opens=", StringComparison.OrdinalIgnoreCase) ||
                    token.StartsWith("--add-exports=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (token.Equals("--add-opens", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("--add-exports", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < tokens.Count)
                    {
                        i++;
                    }

                    continue;
                }
            }

            if (targetJavaMajor < 24 &&
                token.Equals("-XX:+UseCompactObjectHeaders", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (targetJavaMajor < 21 &&
                token.Equals("-XX:+ZGenerational", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (targetJavaMajor >= 14 &&
                token.Equals("-XX:+UseConcMarkSweepGC", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            kept.Add(token);
        }

        return string.Join(' ', kept);
    }
}

/// <summary>整合包内嵌启动配置中的 Java Agent 引用（高风险，须由用户显式确认导入）。</summary>
public sealed record EmbeddedJavaAgentReference(
    string RawArgument,
    string AgentPath,
    bool ExistsInArchiveOverrides);

/// <summary>
/// 整合包随附的启动器配置快照（统一解析 <c>overrides/hmclversion.cfg</c>、<c>mcbbs.packmeta</c>、
/// <c>overrides/PCL/Setup.ini</c> 与 Prism <c>instance.cfg</c>）。
/// 安全参数与高风险项（<c>-javaagent:</c>、Hook 命令）严格分离。
/// </summary>
public sealed record ModpackEmbeddedConfig(
    string SourceFile,
    int? MaxMemoryMb,
    int? WindowWidth,
    int? WindowHeight,
    bool? Fullscreen,
    bool DisableLauncherJvmPresets,
    string SafeJvmArguments,
    string? MinecraftArguments,
    IReadOnlyList<EmbeddedJavaAgentReference> JavaAgents,
    string? PreLaunchCommand,
    string? PostExitCommand,
    string? WrapperCommand,
    JvmArgumentCompatibilityResult JvmCompatibility,
    bool SuggestCleanroomSwitch,
    string? CleanroomSuggestionReason)
{
    public bool HasSafeJvmArguments => !string.IsNullOrWhiteSpace(SafeJvmArguments);

    public bool HasJavaAgents => JavaAgents.Count > 0;

    public bool HasRiskyCommands =>
        !string.IsNullOrWhiteSpace(PreLaunchCommand) ||
        !string.IsNullOrWhiteSpace(PostExitCommand) ||
        !string.IsNullOrWhiteSpace(WrapperCommand);

    /// <summary>组合最终要写入实例 <c>instance.java.extraArguments</c> 的参数字符串。</summary>
    public string BuildEffectiveJvmArguments(bool includeJavaAgents, int? targetJavaMajor = null)
    {
        var parts = new List<string>();
        if (includeJavaAgents)
        {
            parts.AddRange(JavaAgents.Select(agent => agent.RawArgument));
        }

        if (!string.IsNullOrWhiteSpace(SafeJvmArguments))
        {
            parts.Add(SafeJvmArguments);
        }

        var combined = string.Join(' ', parts).Trim();
        return targetJavaMajor is { } major && !string.IsNullOrWhiteSpace(combined)
            ? JvmArgumentCompatibilityInspector.StripIncompatibleFlagsForJavaMajor(combined, major)
            : combined;
    }
}

/// <summary>
/// 零解压内存解析整合包随附的启动配置（HMCL / MCBBS / PCL2 / Prism），
/// 并自动检测 1.12.2 CurseForge 整合包内潜藏的 Cleanroom 特征（如 GreedyCraft2 的 <c>cleanroom-turbo.jar</c>）。
/// </summary>
public static class ModpackEmbeddedConfigParser
{
    public static ModpackEmbeddedConfig? InspectArchive(
        ZipArchive archive,
        string? gameVersion,
        string? declaredLoader)
    {
        ArgumentNullException.ThrowIfNull(archive);

        var overrideFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (normalized.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase) && !normalized.EndsWith('/'))
            {
                overrideFileNames.Add(normalized["overrides/".Length..]);
            }
        }

        ModpackEmbeddedConfig? parsed = null;

        // 1. HMCL overrides/hmclversion.cfg 或顶层 hmclversion.cfg
        var hmclEntry = FindEntry(archive, "overrides/hmclversion.cfg") ?? FindEntry(archive, "hmclversion.cfg");
        if (hmclEntry is not null)
        {
            parsed = ParseHmclVersionCfg(hmclEntry.FullName, ReadEntryText(hmclEntry), overrideFileNames, gameVersion, declaredLoader);
        }

        // 2. MCBBS mcbbs.packmeta
        if (parsed is null)
        {
            var mcbbsEntry = FindEntry(archive, "mcbbs.packmeta");
            if (mcbbsEntry is not null)
            {
                parsed = ParseMcbbsPackMeta(mcbbsEntry.FullName, ReadEntryText(mcbbsEntry), overrideFileNames, gameVersion, declaredLoader);
            }
        }

        // 3. PCL2 overrides/PCL/Setup.ini
        if (parsed is null)
        {
            var pclEntry = FindEntry(archive, "overrides/PCL/Setup.ini") ?? FindEntry(archive, "PCL/Setup.ini");
            if (pclEntry is not null)
            {
                parsed = ParsePclSetupIni(pclEntry.FullName, ReadEntryText(pclEntry), overrideFileNames, gameVersion, declaredLoader);
            }
        }

        // 4. 若没有任何配置文件，但检测到 1.12.2 Forge 包内含 cleanroom-turbo.jar 等 Cleanroom 特征，仍输出建议。
        if (parsed is null)
        {
            var (suggestCleanroom, cleanroomReason) = DetectCleanroomSuggestion(
                gameVersion,
                declaredLoader,
                overrideFileNames,
                rawJvmArgs: null,
                []);
            if (suggestCleanroom)
            {
                return new ModpackEmbeddedConfig(
                    "overrides/",
                    null,
                    null,
                    null,
                    null,
                    false,
                    string.Empty,
                    null,
                    [],
                    null,
                    null,
                    null,
                    new JvmArgumentCompatibilityResult(null, null, false, [], null),
                    true,
                    cleanroomReason);
            }
        }

        return parsed;
    }

    internal static ModpackEmbeddedConfig? ParseHmclVersionCfg(
        string sourceFile,
        string json,
        HashSet<string> overrideFiles,
        string? gameVersion,
        string? declaredLoader)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var rawJavaArgs = GetString(root, "javaArgs");
            var mcArgs = GetString(root, "minecraftArgs");
            var maxMemory = GetInt(root, "maxMemory");
            var autoMemory = GetBool(root, "autoMemory");
            var width = GetInt(root, "width");
            var height = GetInt(root, "height");
            var fullscreen = GetBool(root, "fullscreen");
            var noJvmArgs = GetBool(root, "noJVMArgs") == true;
            var preCmd = GetString(root, "precalledCommand");
            var postCmd = GetString(root, "postExitCommand");
            var wrapper = GetString(root, "wrapper");

            return BuildConfig(
                sourceFile,
                autoMemory == true ? null : (maxMemory is >= 512 ? maxMemory : null),
                width is > 0 ? width : null,
                height is > 0 ? height : null,
                fullscreen,
                noJvmArgs,
                rawJavaArgs,
                mcArgs,
                preCmd,
                postCmd,
                wrapper,
                overrideFiles,
                gameVersion,
                declaredLoader);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ModpackEmbeddedConfig? ParseMcbbsPackMeta(
        string sourceFile,
        string json,
        HashSet<string> overrideFiles,
        string? gameVersion,
        string? declaredLoader)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("launchInfo", out var launchInfo) || launchInfo.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var minMemory = GetInt(launchInfo, "minMemory");
            var javaArgs = ReadStringList(launchInfo, "javaArgument");
            var mcArgs = ReadStringList(launchInfo, "launchArgument");
            return BuildConfig(
                sourceFile,
                minMemory is >= 512 ? minMemory : null,
                null,
                null,
                null,
                noJvmArgs: false,
                string.Join(' ', javaArgs),
                mcArgs.Count == 0 ? null : string.Join(' ', mcArgs),
                null,
                null,
                null,
                overrideFiles,
                gameVersion,
                declaredLoader);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ModpackEmbeddedConfig? ParsePclSetupIni(
        string sourceFile,
        string iniText,
        HashSet<string> overrideFiles,
        string? gameVersion,
        string? declaredLoader)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(iniText);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            var idx = line.IndexOf(':');
            if (idx <= 0)
            {
                idx = line.IndexOf('=');
            }

            if (idx <= 0)
            {
                continue;
            }

            values[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }

        values.TryGetValue("VersionAdvanceJvm", out var jvmArgs);
        values.TryGetValue("VersionAdvanceGame", out var mcArgs);
        int? maxMemory = values.TryGetValue("VersionRamCustom", out var ramRaw) &&
                         double.TryParse(ramRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var ramVal) &&
                         ramVal >= 1
            ? (int)Math.Round(ramVal <= 64 ? ramVal * 1024 : ramVal)
            : null;

        if (string.IsNullOrWhiteSpace(jvmArgs) && string.IsNullOrWhiteSpace(mcArgs) && maxMemory is null)
        {
            return null;
        }

        return BuildConfig(
            sourceFile,
            maxMemory,
            null,
            null,
            null,
            noJvmArgs: false,
            jvmArgs,
            mcArgs,
            null,
            null,
            null,
            overrideFiles,
            gameVersion,
            declaredLoader);
    }

    private static ModpackEmbeddedConfig BuildConfig(
        string sourceFile,
        int? maxMemoryMb,
        int? width,
        int? height,
        bool? fullscreen,
        bool noJvmArgs,
        string? rawJvmArgs,
        string? mcArgs,
        string? preCmd,
        string? postCmd,
        string? wrapper,
        HashSet<string> overrideFiles,
        string? gameVersion,
        string? declaredLoader)
    {
        var tokens = CommandLineBuilder.SplitArguments(rawJvmArgs);
        var safeTokens = new List<string>();
        var agents = new List<EmbeddedJavaAgentReference>();

        foreach (var token in tokens)
        {
            if (token.StartsWith("-javaagent:", StringComparison.OrdinalIgnoreCase))
            {
                var payload = token["-javaagent:".Length..];
                var eqIndex = payload.IndexOf('=');
                var agentPath = eqIndex >= 0 ? payload[..eqIndex] : payload;
                var normalizedPath = agentPath.Replace('\\', '/').TrimStart('.', '/');
                var existsInOverrides = overrideFiles.Contains(normalizedPath);
                agents.Add(new EmbeddedJavaAgentReference(token, agentPath, existsInOverrides));
                continue;
            }

            // 内存参数通过 maxMemory 统一管理，避免重复拼接两个 -Xmx/-Xms。
            if (token.StartsWith("-Xmx", StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith("-Xms", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            safeTokens.Add(token);
        }

        var safeJvm = string.Join(' ', safeTokens);
        var jvmCompat = JvmArgumentCompatibilityInspector.Analyze(safeJvm);
        var disablePresets = noJvmArgs || jvmCompat.HasExplicitGcFlag;

        var (suggestCleanroom, cleanroomReason) = DetectCleanroomSuggestion(
            gameVersion,
            declaredLoader,
            overrideFiles,
            rawJvmArgs,
            agents);

        return new ModpackEmbeddedConfig(
            sourceFile,
            maxMemoryMb,
            width,
            height,
            fullscreen,
            disablePresets,
            safeJvm,
            string.IsNullOrWhiteSpace(mcArgs) ? null : mcArgs.Trim(),
            agents,
            string.IsNullOrWhiteSpace(preCmd) ? null : preCmd.Trim(),
            string.IsNullOrWhiteSpace(postCmd) ? null : postCmd.Trim(),
            string.IsNullOrWhiteSpace(wrapper) ? null : wrapper.Trim(),
            jvmCompat,
            suggestCleanroom,
            cleanroomReason);
    }

    private static (bool Suggest, string? Reason) DetectCleanroomSuggestion(
        string? gameVersion,
        string? declaredLoader,
        HashSet<string> overrideFiles,
        string? rawJvmArgs,
        IReadOnlyList<EmbeddedJavaAgentReference> agents)
    {
        if (!string.Equals(gameVersion?.Trim(), "1.12.2", StringComparison.Ordinal))
        {
            return (false, null);
        }

        if (string.Equals(declaredLoader, "cleanroom", StringComparison.OrdinalIgnoreCase))
        {
            return (false, null);
        }

        var cleanroomSignals = new List<string>();
        if (overrideFiles.Any(f => f.Contains("cleanroom", StringComparison.OrdinalIgnoreCase)))
        {
            cleanroomSignals.Add("overrides 内含 Cleanroom 组件（如 cleanroom-turbo.jar）");
        }

        if (agents.Any(a => a.AgentPath.Contains("cleanroom", StringComparison.OrdinalIgnoreCase)))
        {
            cleanroomSignals.Add("JVM 参数引用了 Cleanroom Java Agent");
        }

        if (!string.IsNullOrWhiteSpace(rawJvmArgs) &&
            (rawJvmArgs.Contains("UseCompactObjectHeaders", StringComparison.OrdinalIgnoreCase) ||
             rawJvmArgs.Contains("ZGenerational", StringComparison.OrdinalIgnoreCase)))
        {
            cleanroomSignals.Add("随包 JVM 参数使用了 Java 21+/24+ 现代虚拟机选项");
        }

        if (cleanroomSignals.Count == 0)
        {
            return (false, null);
        }

        var reason = $"检测到 1.12.2 整合包含有 Cleanroom 特征（{string.Join("、", cleanroomSignals)}）。" +
                     "CurseForge 清单因平台校验限制声明为 Forge，建议直接切换为 Cleanroom 加载器部署。";
        return (true, reason);
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string targetPath) =>
        archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), targetPath, StringComparison.OrdinalIgnoreCase));

    private static string ReadEntryText(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? GetInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.TryGetInt32(out var val)
            ? val
            : null;

    private static bool? GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : null;

    private static List<string> ReadStringList(JsonElement root, string name)
    {
        var list = new List<string>();
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                list.Add(item.GetString()!);
            }
        }

        return list;
    }
}

/// <summary>
/// 将整合包内嵌启动配置安全落盘到指定实例的 <see cref="ISettingsService"/> 作用域。
/// 仅在用户允许时写入安全项，并在用户显式确认时才包含 <c>-javaagent:</c> 参数；
/// 永远不会自动写入外部启动前/退出后命令。
/// </summary>
public static class ModpackEmbeddedConfigApplier
{
    public const int MinAllowedMemoryMb = 1024;
    public const int MaxAllowedMemoryMb = 65536;

    public static void Apply(
        ISettingsService settings,
        string instanceId,
        ModpackEmbeddedConfig? config,
        bool importSafeSettings,
        bool approveJavaAgents,
        int? maxCompatibleJavaMajor = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(instanceId) || config is null || (!importSafeSettings && !approveJavaAgents))
        {
            return;
        }

        if (importSafeSettings)
        {
            if (config.MaxMemoryMb is { } memoryMb)
            {
                var clamped = Math.Clamp(memoryMb, MinAllowedMemoryMb, MaxAllowedMemoryMb);
                settings.TrySetRaw(
                    "instance.java.memoryMb",
                    clamped.ToString(CultureInfo.InvariantCulture),
                    instanceId,
                    out _);
            }

            if (config.DisableLauncherJvmPresets)
            {
                // 写入实例级 "default"（无附加 GC 参数），覆盖全局预设（如 ZGC/Aikar），防止与整合包自带参数冲突。
                settings.TrySetRaw("instance.java.jvmPreset", "default", instanceId, out _);
            }

            if (!string.IsNullOrWhiteSpace(config.MinecraftArguments))
            {
                settings.TrySetRaw(
                    "instance.game.extraArguments",
                    config.MinecraftArguments.Trim(),
                    instanceId,
                    out _);
            }
        }

        var jvmArguments = importSafeSettings
            ? config.BuildEffectiveJvmArguments(includeJavaAgents: approveJavaAgents, targetJavaMajor: maxCompatibleJavaMajor)
            : approveJavaAgents
                ? string.Join(' ', config.JavaAgents.Select(agent => agent.RawArgument)).Trim()
                : string.Empty;

        if (!string.IsNullOrWhiteSpace(jvmArguments))
        {
            settings.TrySetRaw("instance.java.extraArguments", jvmArguments, instanceId, out _);
        }
    }
}
