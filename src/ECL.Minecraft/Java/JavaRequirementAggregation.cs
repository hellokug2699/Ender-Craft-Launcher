// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.RegularExpressions;
using Ecl.Java;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Loaders;
using Ecl.Minecraft.Versions;

namespace Ecl.Minecraft.Java;

/// <summary>
/// 把 Minecraft、Loader、启动主类强证据、Mod、JVM 参数与实例约束合并成有效 Java 要求。
/// 每条要求保留来源与精确上下界，彻底避免出现 1.8.0–∞ 宽泛区间导致 1.12.2 Forge 误用 Java 17 启动崩溃。
/// </summary>
public static partial class JavaRequirementAggregation
{
    public static EffectiveJavaRequirements Resolve(
        GameInstance instance,
        MinecraftVersion? version,
        IEnumerable<JavaRequirementSource>? additionalSources = null,
        string? extraJvmArguments = null)
    {
        var sources = new List<JavaRequirementSource>();
        var gameVersion = instance.GameVersion;
        var inferred = JavaRequirements.TryInferMinimumMajor(gameVersion);
        var effectiveVersion = version;
        IReadOnlyList<int>? prismCompatibleMajors = null;
        var usesLwjgl3ify = false;

        if (!string.IsNullOrWhiteSpace(instance.PrismInstanceRoot))
        {
            var prism = PrismInstanceParser.TryParseDirectory(instance.PrismInstanceRoot);
            if (prism.IsSuccess)
            {
                effectiveVersion ??= prism.Value!.ResolvedVersion;
                prismCompatibleMajors = prism.Value!.CompatibleJavaMajors;
                usesLwjgl3ify = prism.Value.UsesLwjgl3ify;
            }
        }

        var loader = string.IsNullOrWhiteSpace(instance.Loader)
            ? LoaderKinds.Vanilla
            : instance.Loader.Trim().ToLowerInvariant();
        var isVanilla = string.Equals(loader, LoaderKinds.Vanilla, StringComparison.OrdinalIgnoreCase);
        var mainClass = effectiveVersion?.MainClass ?? string.Empty;
        var isCleanroom = string.Equals(loader, LoaderKinds.Cleanroom, StringComparison.OrdinalIgnoreCase) ||
                          mainClass.Contains("cleanroommc", StringComparison.OrdinalIgnoreCase);
        var isRetroFutura = usesLwjgl3ify ||
                            mainClass.Contains("retrofuturabootstrap", StringComparison.OrdinalIgnoreCase);
        var isLegacyLaunchWrapper = string.Equals(
            mainClass,
            "net.minecraft.launchwrapper.Launch",
            StringComparison.OrdinalIgnoreCase);

        var declared = effectiveVersion?.JavaVersion?.MajorVersion ?? 0;
        var component = effectiveVersion?.JavaVersion?.Component;

        // 1. 强证据现代运行时桥接（Prism LWJGL3ify / Cleanroom）：显式解除老版本 Java 8 上限。
        if (prismCompatibleMajors is { Count: > 0 })
        {
            var minMajor = prismCompatibleMajors.Min();
            var maxMajor = prismCompatibleMajors.Max();
            var preferred = prismCompatibleMajors.Contains(21) ? 21 : minMajor;
            sources.Add(new JavaRequirementSource(
                JavaRequirementKind.Loader,
                isRetroFutura ? "prism:lwjgl3ify" : $"prism:{instance.Id}",
                JavaRequirementEvidence.DeclaredByVersionMetadata,
                isRetroFutura
                    ? $"LWJGL3ify / Prism 补丁声明兼容 Java {minMajor}–{maxMajor}"
                    : $"Prism 补丁声明兼容 Java {minMajor}–{maxMajor}",
                MinimumMajor: minMajor,
                MaximumMajor: maxMajor,
                Component: component ?? (isRetroFutura ? "lwjgl3ify" : "prism"),
                PreferredMajor: preferred));
        }
        else if (isRetroFutura)
        {
            sources.Add(new JavaRequirementSource(
                JavaRequirementKind.Loader,
                "bridge:lwjgl3ify",
                JavaRequirementEvidence.LoaderMetadata,
                "RetroFuturaBootstrap / LWJGL3ify 要求 Java 17–25",
                MinimumMajor: 17,
                MaximumMajor: 25,
                Component: component ?? "lwjgl3ify",
                PreferredMajor: 21));
        }
        else if (isCleanroom)
        {
            var minCleanroom = Math.Max(21, declared);
            sources.Add(new JavaRequirementSource(
                JavaRequirementKind.Loader,
                $"loader:cleanroom:{instance.LoaderVersion ?? gameVersion}",
                JavaRequirementEvidence.LoaderMetadata,
                $"Cleanroom 加载器要求 Java {minCleanroom}–25",
                MinimumMajor: minCleanroom,
                MaximumMajor: 25,
                Component: component ?? "cleanroom",
                PreferredMajor: minCleanroom >= 24 ? 25 : 21));
        }
        else
        {
            var bounds = ResolveClosedVersionBounds(gameVersion, loader, isLegacyLaunchWrapper, declared, inferred);
            if (declared > 0)
            {
                if (!isVanilla && inferred is { } baseMajor && declared > baseMajor)
                {
                    sources.Add(new JavaRequirementSource(
                        JavaRequirementKind.Minecraft,
                        $"minecraft:{gameVersion}",
                        JavaRequirementEvidence.InferredFromGameVersion,
                        $"Minecraft {gameVersion} 的基础要求",
                        MinimumMajor: baseMajor));
                    sources.Add(new JavaRequirementSource(
                        JavaRequirementKind.Loader,
                        $"loader:{instance.Loader}:{instance.LoaderVersion ?? effectiveVersion?.Id ?? gameVersion}",
                        JavaRequirementEvidence.LoaderMetadata,
                        $"{instance.Loader} 元数据声明的运行时要求",
                        MinimumMajor: declared,
                        MaximumMajor: bounds.MaximumMajor,
                        Component: component,
                        PreferredMajor: bounds.PreferredMajor));
                }
                else
                {
                    sources.Add(new JavaRequirementSource(
                        isVanilla ? JavaRequirementKind.Minecraft : JavaRequirementKind.Loader,
                        isVanilla
                            ? $"minecraft:{effectiveVersion?.Id ?? gameVersion}"
                            : $"loader:{instance.Loader}:{instance.LoaderVersion ?? effectiveVersion?.Id ?? gameVersion}",
                        JavaRequirementEvidence.DeclaredByVersionMetadata,
                        $"{(isVanilla ? "Minecraft" : instance.Loader)} 版本元数据声明的 Java 要求",
                        MinimumMajor: declared,
                        MaximumMajor: bounds.MaximumMajor,
                        Component: component,
                        PreferredMajor: bounds.PreferredMajor));
                }
            }
            else if (inferred is { } inferredMajor)
            {
                sources.Add(new JavaRequirementSource(
                    JavaRequirementKind.Minecraft,
                    $"minecraft:{gameVersion}",
                    JavaRequirementEvidence.InferredFromGameVersion,
                    $"根据 Minecraft {gameVersion}（{loader}）推断的 Java 要求",
                    MinimumMajor: inferredMajor,
                    MaximumMajor: bounds.MaximumMajor,
                    Component: component,
                    PreferredMajor: bounds.PreferredMajor));
            }
            else
            {
                sources.Add(new JavaRequirementSource(
                    JavaRequirementKind.Unknown,
                    $"minecraft:{gameVersion}",
                    JavaRequirementEvidence.Unknown,
                    $"无法从版本元数据或版本号确定 Minecraft {gameVersion} 的 Java 要求"));
            }

            // 强证据：经典 LaunchWrapper（1.7.10–1.12.2 传统 Forge/LiteLoader）内部强转 URLClassLoader，在 Java 9+ 必然崩溃。
            if (isLegacyLaunchWrapper && declared <= 8)
            {
                sources.Add(new JavaRequirementSource(
                    JavaRequirementKind.Loader,
                    "mainclass:launchwrapper",
                    JavaRequirementEvidence.LoaderMetadata,
                    "LaunchWrapper 主类依赖 JDK 8 URLClassLoader，不兼容 Java 9+",
                    MinimumMajor: 8,
                    MaximumMajor: 8,
                    PreferredMajor: 8));
            }
        }

        // 2. 结合实例自带的 JVM 参数检查版本敏感标志（如 -XX:+UseCompactObjectHeaders 需要 Java 24+）。
        if (!string.IsNullOrWhiteSpace(extraJvmArguments))
        {
            var jvmCompat = JvmArgumentCompatibilityInspector.Analyze(extraJvmArguments);
            if (jvmCompat.MinimumJavaMajor is { } jvmMin)
            {
                sources.Add(new JavaRequirementSource(
                    JavaRequirementKind.Instance,
                    "instance:jvm-args",
                    JavaRequirementEvidence.ExplicitInstanceConstraint,
                    jvmCompat.Reason ?? $"实例 JVM 参数需要 Java {jvmMin}+",
                    MinimumMajor: jvmMin,
                    PreferredMajor: jvmMin >= 24 ? 25 : jvmMin));
            }

            if (jvmCompat.MaximumJavaMajor is { } jvmMax)
            {
                sources.Add(new JavaRequirementSource(
                    JavaRequirementKind.Instance,
                    "instance:jvm-args-max",
                    JavaRequirementEvidence.ExplicitInstanceConstraint,
                    jvmCompat.Reason ?? $"实例 JVM 参数最高支持 Java {jvmMax}",
                    MaximumMajor: jvmMax));
            }
        }

        if (additionalSources is not null)
        {
            sources.AddRange(additionalSources.Where(source => source is not null));
        }

        return EffectiveJavaRequirements.Merge(sources);
    }

    /// <summary>
    /// 按 Minecraft 版本与加载器推导紧致闭区间上限与首选主版本，避免 1.12.2 Forge 等老生态放行 Java 17/21。
    /// 若版本元数据已显式抬高主版本（declared > inferred），则不施加低于 declared 的上限。
    /// </summary>
    internal static (int? MaximumMajor, int? PreferredMajor) ResolveClosedVersionBounds(
        string gameVersion,
        string loader,
        bool isLegacyLaunchWrapper,
        int declaredMajor,
        int? inferredMajor)
    {
        if (isLegacyLaunchWrapper && declaredMajor <= 8)
        {
            return (8, 8);
        }

        if (declaredMajor > 0 && inferredMajor is { } inferred && declaredMajor > inferred)
        {
            // 版本元数据明确抬高了要求（如自定义桥接），不施加旧版上限。
            return (null, declaredMajor);
        }

        var match = LegacyVersionRegex().Match(gameVersion ?? string.Empty);
        if (!match.Success)
        {
            return declaredMajor > 0 ? (null, declaredMajor) : (null, inferredMajor);
        }

        var minor = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var patch = match.Groups[2].Success
            ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)
            : 0;
        var isForge = string.Equals(loader, LoaderKinds.Forge, StringComparison.OrdinalIgnoreCase);

        if (minor <= 12)
        {
            // 1.7.10–1.12.2 传统原版/Forge/LiteLoader：严格锁定 Java 8，杜绝 Java 17/21 崩溃。
            return (8, 8);
        }

        if (minor <= 16)
        {
            // 1.13–1.16.5 Forge（早期 ModLauncher + Nashorn）在 Java 17 易崩溃；原版/Fabric 最高允许至 17 但优先 8。
            return isForge ? (11, 8) : (17, 8);
        }

        if (minor == 17)
        {
            return (17, 17);
        }

        if (minor < 20 || (minor == 20 && patch < 5))
        {
            // 1.18–1.20.4：优先 Java 17，兼容到 Java 21（1.20.1 现代 Forge 47.2+ 与 Fabric 均支持 Java 21），
            // 同时截断 Java 22+/25+ 防止移除 API 或老 ASM 崩溃。
            return (21, 17);
        }

        // 1.20.5–1.21.x：要求 Java 21+，自动发现时首选 Java 21 LTS。
        return (null, 21);
    }

    [GeneratedRegex(@"^1\.(\d+)(?:\.(\d+))?")]
    private static partial Regex LegacyVersionRegex();
}

