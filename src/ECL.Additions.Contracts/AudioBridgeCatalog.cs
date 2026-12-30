// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ecl.Additions;

/// <summary>
/// 随 <c>ecl.music-player</c> 提供的单个 Audio Bridge Agent (ABA) 目标构件元数据（ADR 0067）。
/// 每个变体对应明确的目标 Java 字节码版本、Minecraft 版本范围、加载器支持与真实 SHA-256 摘要。
/// </summary>
public sealed record AudioBridgeVariant(
    string VariantId,
    string DisplayName,
    string Version,
    string RelativePath,
    string Sha256,
    long SizeBytes,
    int BytecodeJavaMajor,
    int MinJavaMajor,
    int MaxJavaMajor,
    string MinecraftRange,
    IReadOnlyList<string> SupportedLoaders,
    string VolumeApiFamily,
    bool JpmsModuleSupport,
    string Notes);

/// <summary>ABA 目录索引文件（<c>agent/aba-catalog.json</c>）。</summary>
public sealed record AudioBridgeCatalogDocument(
    int SchemaVersion,
    string AgentVersion,
    IReadOnlyList<AudioBridgeVariant> Variants);

/// <summary>按 Minecraft 版本与加载器生成的适配器配置档案。</summary>
public sealed record AudioBridgeAdapterProfile(
    string ProfileId,
    string MappingNamespace,
    string VolumeApiKind,
    string ClassLoaderStrategy);

/// <summary>单个 ABA 变体针对目标实例的评估候选项。</summary>
public sealed record AudioBridgeVariantCandidate(
    AudioBridgeVariant Variant,
    bool IsRecommended,
    bool IsJavaCompatible,
    bool IsLoaderSupported,
    int MatchScore,
    string Reason);

/// <summary>ECL 根据实例 Minecraft 版本、加载器与 Java 运行时自动给出的 ABA 推荐结果。</summary>
public sealed record AudioBridgeRecommendation(
    string GameVersion,
    string Loader,
    string? LoaderVersion,
    int? ExpectedJavaMajor,
    int? EffectiveJavaMajor,
    AudioBridgeVariant? RecommendedVariant,
    AudioBridgeAdapterProfile AdapterProfile,
    string CompatibilityLevel,
    string Reason,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<AudioBridgeVariantCandidate> Candidates);

/// <summary>
/// 跨 Minecraft 版本、加载器（Vanilla / Fabric / Forge / NeoForge / Cleanroom）与 Java 运行时
/// （Java 8 / 17 / 21 / 25 / 26）的 ABA 自动推荐与兼容性决策引擎。
/// </summary>
public static partial class AudioBridgeRecommendationEngine
{
    public const string CatalogRelativePath = "agent/aba-catalog.json";
    public const string LegacyJava8VariantId = "aba-legacy-java8";
    public const string ModernJava17VariantId = "aba-modern-java17";
    public const string ModernJava21VariantId = "aba-modern-java21";
    public const string NextJava25VariantId = "aba-next-java25";
    public const string UniversalMultiReleaseVariantId = "aba-universal-mr";

    /// <summary>
    /// 与随仓库构建的多版本 ABA 构件一致的内置目录基线；用于扩展尚未安装前在安装向导/推荐卡片中展示预览。
    /// 真实配置与注入时仍以安装目录内经校验的 <c>agent/aba-catalog.json</c> 与文件 SHA-256 为唯一权威。
    /// </summary>
    public static IReadOnlyList<AudioBridgeVariant> BuiltInVariants { get; } =
    [
        new AudioBridgeVariant(
            LegacyJava8VariantId,
            "Audio Bridge Agent (Java 8 · 经典版 1.7.10–1.16.5)",
            "0.2.0",
            "agent/ecl-audio-bridge-agent-java8.jar",
            "c244082eff3a8be5f7d67fd27a6d668c100b0c1a16d8de6a554419662fa20aa0",
            14984,
            8,
            8,
            26,
            "1.7.10–1.16.5",
            ["vanilla", "forge", "fabric"],
            "legacy-float",
            false,
            "原生 Java 8 字节码（classfile v52），适配 Minecraft 1.7.10–1.16.5（Vanilla / Forge LaunchWrapper & ModLauncher / Fabric 1.14–1.16.5）的 GameSettings/Options float 音量接口。"),
        new AudioBridgeVariant(
            ModernJava17VariantId,
            "Audio Bridge Agent (Java 17 · 过渡与现代版 1.17–1.20.4)",
            "0.2.0",
            "agent/ecl-audio-bridge-agent-java17.jar",
            "1eab0840eb731a97bbcd5571c291b13625d1c7f06bb353b8dbfadf27be49205c",
            15871,
            17,
            17,
            26,
            "1.17–1.20.4",
            ["vanilla", "fabric", "forge", "neoforge"],
            "hybrid-1.17-1.20",
            true,
            "原生 Java 17 字节码（classfile v61）+ JPMS redefineModule，同时兼容 1.17–1.18.2 float 接口与 1.19–1.20.4 OptionInstance<Double>（Fabric Intermediary / Forge SRG / NeoForge Mojang）。"),
        new AudioBridgeVariant(
            ModernJava21VariantId,
            "Audio Bridge Agent (Java 21 · 现代版 1.20.5–1.21.x & Cleanroom)",
            "0.2.0",
            "agent/ecl-audio-bridge-agent-java21.jar",
            "de83b6e4c703b69d839d7608616748933b92bfe7485553eb4109ba4cc051c802",
            15898,
            21,
            21,
            26,
            "1.20.5–1.21.11 / Cleanroom 1.12.2",
            ["vanilla", "fabric", "forge", "neoforge", "cleanroom"],
            "option-instance-double-and-cleanroom",
            true,
            "原生 Java 21 字节码（classfile v65）+ JPMS redefineModule，适配 Minecraft 1.20.5–1.21.x（Vanilla / Fabric / Forge / NeoForge）及运行在 Java 21+ 的 Cleanroom 1.12.2。"),
        new AudioBridgeVariant(
            NextJava25VariantId,
            "Audio Bridge Agent (Java 25 · 新一代非混淆版 26.1+)",
            "0.2.0",
            "agent/ecl-audio-bridge-agent-java25.jar",
            "5434d89681ceae770bcc0d1eecca555772ed2d1d579f393be4cbf69392bc15d7",
            15988,
            25,
            25,
            26,
            "26.1+",
            ["vanilla", "fabric", "neoforge", "forge"],
            "unobfuscated-26+",
            true,
            "原生 Java 25 字节码（classfile v69）+ JPMS redefineModule，针对 Minecraft 26.1+（Java 25+ 官方非混淆 Mojang 映射）的 OptionInstance<Double> 与 SoundManager 音量接口优化。"),
        new AudioBridgeVariant(
            UniversalMultiReleaseVariantId,
            "Audio Bridge Agent (Universal Multi-Release · Java 8–26 兜底版)",
            "0.2.0",
            "agent/ecl-audio-bridge-agent.jar",
            "0dd7a7ee288d4f364dfc3f2d694c574c44a6c608c192b8e8da8f6d253b22b342",
            16780,
            8,
            8,
            26,
            "1.7.10–26.1+ (Fallback)",
            ["vanilla", "forge", "fabric", "neoforge", "cleanroom"],
            "universal-multi-release",
            true,
            "Java 8 基线 + META-INF/versions/17 Multi-Release JAR，用于未知版本或自定义 Java 运行时的兼容兜底。"),
    ];

    public static IReadOnlyList<AudioBridgeVariant> LoadCatalogOrDefault(string? catalogFilePath)
    {
        if (string.IsNullOrWhiteSpace(catalogFilePath) || !File.Exists(catalogFilePath))
        {
            return BuiltInVariants;
        }

        try
        {
            var json = File.ReadAllText(catalogFilePath);
            var doc = JsonSerializer.Deserialize<AudioBridgeCatalogDocument>(json, AdditionRuntimeProtocol.JsonOptions);
            return doc?.Variants is { Count: > 0 } ? doc.Variants : BuiltInVariants;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return BuiltInVariants;
        }
    }

    /// <summary>按 Minecraft 版本与加载器推断预期的最低 Java 主版本。</summary>
    public static int? InferExpectedJavaMajor(string? gameVersion, string? loader)
    {
        var normalizedLoader = NormalizeLoader(loader);
        if (normalizedLoader == "cleanroom")
        {
            // Cleanroom 将 Minecraft 1.12.2 迁移到现代 Java 21+ 运行时。
            return 21;
        }

        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return null;
        }

        var trimmed = gameVersion.Trim();
        var legacy = LegacyVersionRegex().Match(trimmed);
        if (legacy.Success)
        {
            var minor = int.Parse(legacy.Groups[1].Value, CultureInfo.InvariantCulture);
            var patch = legacy.Groups[2].Success
                ? int.Parse(legacy.Groups[2].Value, CultureInfo.InvariantCulture)
                : 0;

            if (minor < 17)
            {
                return 8;
            }

            if (minor < 20 || (minor == 20 && patch < 5))
            {
                return 17;
            }

            return 21;
        }

        var snapshot = SnapshotVersionRegex().Match(trimmed);
        if (snapshot.Success && int.TryParse(snapshot.Groups[1].Value, CultureInfo.InvariantCulture, out var year))
        {
            return year >= 26 ? 25 : year >= 24 ? 21 : year >= 17 ? 17 : 8;
        }

        var yearBased = YearVersionRegex().Match(trimmed);
        if (yearBased.Success && int.TryParse(yearBased.Groups[1].Value, CultureInfo.InvariantCulture, out var major))
        {
            return major >= 26 ? 25 : 21;
        }

        return null;
    }

    /// <summary>解析目标实例对应的映射命名空间、音量 API 形态与 ClassLoader 发现策略。</summary>
    public static AudioBridgeAdapterProfile ResolveAdapterProfile(string? gameVersion, string? loader)
    {
        var normalizedLoader = NormalizeLoader(loader);
        var era = ClassifyMinecraftEra(gameVersion, normalizedLoader);

        if (normalizedLoader == "cleanroom")
        {
            return new AudioBridgeAdapterProfile(
                "cleanroom-1.12-java21",
                "Forge 1.12.2 SRG + MCP",
                "LegacyFloat (GameSettings.setSoundLevel / func_186716_a)",
                "Cleanroom LaunchClassLoader (Instrumentation + JPMS)");
        }

        return era switch
        {
            MinecraftEra.Unobfuscated26Plus => new AudioBridgeAdapterProfile(
                $"unobfuscated-26+-{normalizedLoader}",
                "Official Unobfuscated Mojang (26.1+)",
                "OptionInstance<Double> + SoundManager.updateSourceVolume",
                normalizedLoader == "fabric"
                    ? "KnotClassLoader (Instrumentation + JPMS)"
                    : normalizedLoader is "forge" or "neoforge"
                        ? "ModuleClassLoader / TransformingClassLoader (Instrumentation + JPMS)"
                        : "AppClassLoader (JPMS)"),

            MinecraftEra.Modern1205To121 => new AudioBridgeAdapterProfile(
                $"modern-1.20.5-1.21-{normalizedLoader}",
                normalizedLoader switch
                {
                    "fabric" => "Fabric Intermediary (class_310 / method_45578)",
                    "neoforge" => "Official Mojang (NeoForge Runtime)",
                    "forge" => "Modern SRG + Mojang (Forge ModLauncher)",
                    _ => "Mojang / Runtime Reflection",
                },
                "OptionInstance<Double> + SoundManager.updateSourceVolume",
                normalizedLoader switch
                {
                    "fabric" => "KnotClassLoader (Instrumentation + JPMS)",
                    "neoforge" or "forge" => "ModuleClassLoader / TransformingClassLoader (Instrumentation + JPMS)",
                    _ => "AppClassLoader (JPMS)",
                }),

            MinecraftEra.Hybrid117To1204 => new AudioBridgeAdapterProfile(
                $"hybrid-1.17-1.20-{normalizedLoader}",
                normalizedLoader switch
                {
                    "fabric" => "Fabric Intermediary (method_1632 / method_45578)",
                    "neoforge" => "Official Mojang + Modern SRG",
                    "forge" => "Modern SRG (m_92158_ / m_231859_) + Mojang",
                    _ => "Mojang / Runtime Reflection",
                },
                "1.17–1.18 Float + 1.19–1.20.4 OptionInstance<Double>",
                normalizedLoader switch
                {
                    "fabric" => "KnotClassLoader (Instrumentation + JPMS)",
                    "neoforge" or "forge" => "ModLauncher / TransformingClassLoader (Instrumentation + JPMS)",
                    _ => "AppClassLoader (JPMS)",
                }),

            MinecraftEra.LegacyUpTo1165 => new AudioBridgeAdapterProfile(
                $"legacy-float-{normalizedLoader}",
                normalizedLoader switch
                {
                    "fabric" => "Fabric Intermediary (class_310 / method_1632)",
                    "forge" => "MCP + Legacy SRG (func_151439_a / func_186716_a)",
                    _ => "Legacy GameSettings / Options",
                },
                "LegacyFloat (GameSettings / Options.setSoundLevel / setSoundSourceVolume)",
                normalizedLoader switch
                {
                    "fabric" => "KnotClassLoader (Instrumentation)",
                    "forge" => "LaunchWrapper / ModLauncher ClassLoader (Instrumentation)",
                    _ => "AppClassLoader",
                }),

            _ => new AudioBridgeAdapterProfile(
                $"universal-auto-{normalizedLoader}",
                "Auto-Detect (Mojang / Intermediary / SRG / MCP)",
                "OptionInstance<Double> + LegacyFloat Auto-Fallback",
                "Instrumentation.getAllLoadedClasses() + JPMS"),
        };
    }

    /// <summary>
    /// 根据 Minecraft 版本、加载器与（可选）检测到的实际 Java 版本自动推荐最匹配的 ABA 变体。
    /// 绝不推荐字节码主版本高于目标实例实际运行 Java 的变体，避免触发 UnsupportedClassVersionError。
    /// </summary>
    public static AudioBridgeRecommendation Recommend(
        string? gameVersion,
        string? loader,
        string? loaderVersion = null,
        int? detectedJavaMajor = null,
        IReadOnlyList<AudioBridgeVariant>? catalog = null)
    {
        var variants = catalog is { Count: > 0 } ? catalog : BuiltInVariants;
        var displayVersion = string.IsNullOrWhiteSpace(gameVersion) ? "unknown" : gameVersion.Trim();
        var normalizedLoader = NormalizeLoader(loader);
        var expectedJava = InferExpectedJavaMajor(gameVersion, normalizedLoader);
        var effectiveJava = detectedJavaMajor is > 0 ? detectedJavaMajor : expectedJava;
        var profile = ResolveAdapterProfile(gameVersion, normalizedLoader);
        var era = ClassifyMinecraftEra(gameVersion, normalizedLoader);

        var optimalVariantId = era switch
        {
            MinecraftEra.Unobfuscated26Plus => NextJava25VariantId,
            MinecraftEra.Modern1205To121 => ModernJava21VariantId,
            MinecraftEra.Cleanroom112 => ModernJava21VariantId,
            MinecraftEra.Hybrid117To1204 => ModernJava17VariantId,
            MinecraftEra.LegacyUpTo1165 => LegacyJava8VariantId,
            _ => effectiveJava switch
            {
                >= 25 => NextJava25VariantId,
                >= 21 => ModernJava21VariantId,
                >= 17 => ModernJava17VariantId,
                >= 8 => LegacyJava8VariantId,
                _ => UniversalMultiReleaseVariantId,
            },
        };

        var warnings = new List<string>();
        if (normalizedLoader == "cleanroom")
        {
            warnings.Add("Cleanroom 1.12.2 运行在 Java 21+ 上，但使用 1.12.2 Forge SRG 音频接口；已自动匹配 Java 21 变体 + Cleanroom 适配档案。");
        }
        else if (normalizedLoader == "vanilla" && era != MinecraftEra.Unobfuscated26Plus && era != MinecraftEra.Unknown)
        {
            warnings.Add("26.1 之前的原版（Vanilla）客户端存在混淆符号，若实机无法可靠定位 MUSIC 音量入口，Agent 将按 ADR 0067 §4/§7 安全降级为纯本地播放，不阻塞游戏启动。");
        }

        if (detectedJavaMajor is > 0 && expectedJava is > 0 && detectedJavaMajor.Value < expectedJava.Value)
        {
            warnings.Add($"检测到实例当前配置的 Java {detectedJavaMajor.Value} 低于 Minecraft {displayVersion}（{normalizedLoader}）通常所需的 Java {expectedJava.Value}，已自动降级推荐兼容字节码的 ABA 变体以避免 UnsupportedClassVersionError。");
        }

        var scored = new List<AudioBridgeVariantCandidate>(variants.Count);
        foreach (var variant in variants)
        {
            var javaCompatible = effectiveJava is null ||
                                 (effectiveJava.Value >= variant.MinJavaMajor && effectiveJava.Value <= variant.MaxJavaMajor);
            var loaderSupported = variant.SupportedLoaders.Any(l =>
                string.Equals(l, normalizedLoader, StringComparison.OrdinalIgnoreCase));

            var score = 0;
            string reason;
            if (!javaCompatible)
            {
                score = -100;
                reason = $"需要 Java {variant.MinJavaMajor}+（当前目标运行时为 Java {effectiveJava}），字节码不兼容。";
            }
            else if (string.Equals(variant.VariantId, optimalVariantId, StringComparison.OrdinalIgnoreCase) && loaderSupported)
            {
                score = 100;
                reason = $"与 Minecraft {displayVersion} + {FormatLoaderName(normalizedLoader)}（Java {effectiveJava ?? variant.BytecodeJavaMajor}）精准匹配。";
            }
            else if (string.Equals(variant.VariantId, UniversalMultiReleaseVariantId, StringComparison.OrdinalIgnoreCase))
            {
                score = era == MinecraftEra.Unknown ? 90 : 70;
                reason = "Universal Multi-Release（Java 8 基线 + Java 17+ JPMS），可作为跨版本兜底方案。";
            }
            else if (loaderSupported)
            {
                // 低于最佳目标但字节码向前兼容（例如 Java 17 变体运行在 Java 21 上）
                score = 50 + variant.BytecodeJavaMajor;
                reason = $"兼容当前 Java {effectiveJava ?? variant.BytecodeJavaMajor} 与 {FormatLoaderName(normalizedLoader)}，但非该版本的首选目标。";
            }
            else
            {
                score = 20;
                reason = $"未针对 {FormatLoaderName(normalizedLoader)} 专门优化。";
            }

            scored.Add(new AudioBridgeVariantCandidate(
                variant,
                IsRecommended: false,
                IsJavaCompatible: javaCompatible,
                IsLoaderSupported: loaderSupported,
                MatchScore: score,
                Reason: reason));
        }

        var ordered = scored
            .OrderByDescending(c => c.MatchScore)
            .ThenByDescending(c => c.Variant.BytecodeJavaMajor)
            .ToList();

        var best = ordered.FirstOrDefault(c => c.IsJavaCompatible);
        var finalCandidates = ordered
            .Select(c => best is not null && string.Equals(c.Variant.VariantId, best.Variant.VariantId, StringComparison.Ordinal)
                ? c with { IsRecommended = true }
                : c)
            .ToArray();

        string compatibilityLevel;
        string summaryReason;
        if (best is null)
        {
            compatibilityLevel = "IncompatibleJava";
            summaryReason = $"当前目标 Java {effectiveJava} 低于所有 ABA 构件的最低要求（Java 8+），将仅使用本地音乐播放。";
        }
        else if (era == MinecraftEra.Unknown)
        {
            compatibilityLevel = "UnknownVersionFallback";
            summaryReason = $"无法从版本号「{displayVersion}」精确推断 Minecraft 世代，已推荐 {best.Variant.DisplayName} 并启用自动探测适配档案。";
        }
        else if (string.Equals(best.Variant.VariantId, optimalVariantId, StringComparison.OrdinalIgnoreCase))
        {
            compatibilityLevel = "Recommended";
            summaryReason = $"检测到 Minecraft {displayVersion} + {FormatLoaderName(normalizedLoader)}（目标 Java {effectiveJava ?? best.Variant.BytecodeJavaMajor}），自动推荐 {best.Variant.DisplayName}（{profile.MappingNamespace} · {profile.VolumeApiKind}）。";
        }
        else
        {
            compatibilityLevel = "JavaTooOldForOptimal";
            summaryReason = $"因当前 Java {effectiveJava} 无法加载首选变体 {optimalVariantId}，已自动回退推荐 {best.Variant.DisplayName} 以保障游戏正常启动。";
        }

        return new AudioBridgeRecommendation(
            displayVersion,
            normalizedLoader,
            loaderVersion,
            expectedJava,
            effectiveJava,
            best?.Variant,
            profile,
            compatibilityLevel,
            summaryReason,
            warnings,
            finalCandidates);
    }

    public static string NormalizeLoader(string? loader)
    {
        var raw = loader?.Trim().ToLowerInvariant() ?? string.Empty;
        return raw switch
        {
            "" or "vanilla" => "vanilla",
            "fabric" => "fabric",
            "quilt" => "fabric",
            "forge" => "forge",
            "neoforge" => "neoforge",
            "cleanroom" => "cleanroom",
            _ => raw,
        };
    }

    public static string FormatLoaderName(string normalizedLoader) => normalizedLoader switch
    {
        "vanilla" => "Vanilla",
        "fabric" => "Fabric",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "cleanroom" => "Cleanroom",
        _ => normalizedLoader,
    };

    private static MinecraftEra ClassifyMinecraftEra(string? gameVersion, string normalizedLoader)
    {
        if (normalizedLoader == "cleanroom")
        {
            return MinecraftEra.Cleanroom112;
        }

        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return MinecraftEra.Unknown;
        }

        var trimmed = gameVersion.Trim();
        var legacy = LegacyVersionRegex().Match(trimmed);
        if (legacy.Success)
        {
            var minor = int.Parse(legacy.Groups[1].Value, CultureInfo.InvariantCulture);
            var patch = legacy.Groups[2].Success
                ? int.Parse(legacy.Groups[2].Value, CultureInfo.InvariantCulture)
                : 0;

            if (minor < 17)
            {
                return MinecraftEra.LegacyUpTo1165;
            }

            if (minor < 20 || (minor == 20 && patch < 5))
            {
                return MinecraftEra.Hybrid117To1204;
            }

            return MinecraftEra.Modern1205To121;
        }

        var snapshot = SnapshotVersionRegex().Match(trimmed);
        if (snapshot.Success && int.TryParse(snapshot.Groups[1].Value, CultureInfo.InvariantCulture, out var year))
        {
            return year >= 26
                ? MinecraftEra.Unobfuscated26Plus
                : year >= 24
                    ? MinecraftEra.Modern1205To121
                    : year >= 17
                        ? MinecraftEra.Hybrid117To1204
                        : MinecraftEra.LegacyUpTo1165;
        }

        var yearBased = YearVersionRegex().Match(trimmed);
        if (yearBased.Success && int.TryParse(yearBased.Groups[1].Value, CultureInfo.InvariantCulture, out var major))
        {
            return major >= 26 ? MinecraftEra.Unobfuscated26Plus : MinecraftEra.Modern1205To121;
        }

        return MinecraftEra.Unknown;
    }

    private enum MinecraftEra
    {
        Unknown,
        LegacyUpTo1165,
        Hybrid117To1204,
        Modern1205To121,
        Cleanroom112,
        Unobfuscated26Plus,
    }

    [GeneratedRegex(@"^1\.(\d+)(?:\.(\d+))?")]
    private static partial Regex LegacyVersionRegex();

    [GeneratedRegex(@"^(\d+)\.(\d+)")]
    private static partial Regex YearVersionRegex();

    [GeneratedRegex(@"^(\d{2})w\d{2}[a-z]$", RegexOptions.IgnoreCase)]
    private static partial Regex SnapshotVersionRegex();
}
