// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.RegularExpressions;

namespace Ecl.Minecraft.Diagnostics;

public enum CrashFixActionKind
{
    None,
    IncreaseMemory,
    SwitchJava,
    OpenModsBisect,
    InstallMissingDependency,
    CheckGraphicsDriver,
}

/// <summary>一条可执行的崩溃修复建议，供崩溃弹卡直接渲染为“一键修复”按钮。</summary>
public sealed record CrashFixSuggestion(
    CrashFixActionKind Kind,
    string ButtonLabel,
    string Detail,
    string? TargetValue = null);

/// <summary>崩溃自动诊断结果：用人话概括根因并附带可执行修复动作。</summary>
public sealed record CrashAutoDiagnosisResult(
    string Category,
    string Headline,
    string Explanation,
    IReadOnlyList<CrashFixSuggestion> Suggestions,
    string? EvidenceLine = null);

/// <summary>
/// 崩溃自动诊断引擎：分析退出码与日志/崩溃报告文本，识别 OOM、Java 版本不匹配、Mixin 冲突、
/// 缺少前置模组与显卡/LWJGL 崩溃，输出带一键修复建议的诊断卡片数据。
/// </summary>
public static partial class CrashAutoDiagnosis
{
    public static CrashAutoDiagnosisResult Analyze(
        int exitCode,
        string? logText,
        int currentMemoryMb = 4096)
    {
        var text = logText ?? string.Empty;

        // 1. OutOfMemoryError / 堆内存不足
        if (text.Contains("java.lang.OutOfMemoryError", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("GC overhead limit exceeded", StringComparison.OrdinalIgnoreCase))
        {
            var suggestedMb = Math.Clamp(Math.Max(currentMemoryMb + 2048, currentMemoryMb * 3 / 2), 4096, 16384);
            var evidence = FindFirstLine(text, "OutOfMemoryError", "GC overhead limit");
            return new CrashAutoDiagnosisResult(
                "memory",
                "游戏内存不足（OutOfMemoryError）",
                $"JVM 堆内存（当前 {currentMemoryMb} MB）在加载模组或区块时耗尽，导致进程强制退出。",
                [
                    new CrashFixSuggestion(
                        CrashFixActionKind.IncreaseMemory,
                        $"一键将内存提升至 {suggestedMb} MB",
                        "调高当前实例的最大堆内存（-Xmx）后重试启动。",
                        suggestedMb.ToString(CultureInfo.InvariantCulture)),
                ],
                evidence);
        }

        // 2. Java 版本过高（传统 1.7.10–1.12.2 Forge / LaunchWrapper 在 Java 9+ 上强转 URLClassLoader 或缺失 javax.xml.bind）
        if ((text.Contains("ClassCastException", StringComparison.OrdinalIgnoreCase) &&
             text.Contains("AppClassLoader", StringComparison.OrdinalIgnoreCase) &&
             text.Contains("URLClassLoader", StringComparison.OrdinalIgnoreCase)) ||
            (text.Contains("NoClassDefFoundError", StringComparison.OrdinalIgnoreCase) &&
             text.Contains("javax/xml/bind", StringComparison.OrdinalIgnoreCase)) ||
            (text.Contains("InaccessibleObjectException", StringComparison.OrdinalIgnoreCase) &&
             text.Contains("launchwrapper", StringComparison.OrdinalIgnoreCase)))
        {
            var evidence = FindFirstLine(text, "URLClassLoader", "javax/xml/bind", "InaccessibleObjectException");
            return new CrashAutoDiagnosisResult(
                "java",
                "Java 版本过高（传统 1.7.10–1.12.2 Forge 需使用 Java 8）",
                "传统 LaunchWrapper / Forge 依赖 Java 8 的 URLClassLoader 与旧标准库，在 Java 9+ 上无法启动。请切换回 Java 8，或在 1.12.2 上改用 Cleanroom。",
                [
                    new CrashFixSuggestion(
                        CrashFixActionKind.SwitchJava,
                        "切换到 Java 8 运行时",
                        "打开实例 Java 设置并选择 64 位 Java 8（JDK 8）。",
                        "8"),
                ],
                evidence);
        }

        // 2b. JVM 参数与当前 Java 主版本不匹配（如 JDK 24+ CompactObjectHeaders / 已移除的 CMS GC）
        if (text.Contains("Unrecognized VM option 'UseCompactObjectHeaders'", StringComparison.OrdinalIgnoreCase))
        {
            var evidence = FindFirstLine(text, "UseCompactObjectHeaders");
            return new CrashAutoDiagnosisResult(
                "java",
                "当前 Java 不支持 -XX:+UseCompactObjectHeaders（需要 Java 24+）",
                "实例 JVM 参数包含 JDK 24+ 专属参数 -XX:+UseCompactObjectHeaders，请升级到 Java 24/25 或移除该参数。",
                [
                    new CrashFixSuggestion(
                        CrashFixActionKind.SwitchJava,
                        "切换到 Java 24/25 运行时",
                        "打开实例 Java 设置并选择 64 位 Java 24/25，或移除该实验性参数。",
                        "24"),
                ],
                evidence);
        }

        if (text.Contains("Unrecognized VM option 'CMSIncrementalMode'", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Unrecognized VM option 'UseConcMarkSweepGC'", StringComparison.OrdinalIgnoreCase))
        {
            var evidence = FindFirstLine(text, "CMSIncrementalMode", "UseConcMarkSweepGC");
            return new CrashAutoDiagnosisResult(
                "java",
                "当前 Java 已移除旧版 CMS 垃圾回收参数",
                "CMS GC（-XX:+UseConcMarkSweepGC / -XX:+CMSIncrementalMode）已在 Java 14+ 中移除。请改用 G1GC/ZGC 或切换回 Java 8。",
                [
                    new CrashFixSuggestion(
                        CrashFixActionKind.SwitchJava,
                        "切换到 Java 8 运行时",
                        "打开实例 Java 设置并选择 Java 8，或将 JVM 预设改为 G1GC。",
                        "8"),
                ],
                evidence);
        }

        // 2c. Java 字节码版本不兼容（UnsupportedClassVersionError）
        var classVerMatch = ClassFileVersionRegex().Match(text);
        if (classVerMatch.Success ||
            text.Contains("UnsupportedClassVersionError", StringComparison.OrdinalIgnoreCase))
        {
            var requiredJava = classVerMatch.Success &&
                               int.TryParse(classVerMatch.Groups[1].Value, out var classMajor) &&
                               classMajor >= 52
                ? classMajor - 44
                : 21;
            var evidence = FindFirstLine(text, "UnsupportedClassVersionError", "class file version");
            return new CrashAutoDiagnosisResult(
                "java",
                $"Java 版本过低（需要 Java {requiredJava}+）",
                $"游戏或某个模组使用了 Java {requiredJava}（class version {requiredJava + 44}）编译，当前 Java 运行时无法加载。",
                [
                    new CrashFixSuggestion(
                        CrashFixActionKind.SwitchJava,
                        $"切换到兼容的 Java {requiredJava}+",
                        "打开 Java 设置并选择更高版本的 64 位 JDK。",
                        requiredJava.ToString(CultureInfo.InvariantCulture)),
                ],
                evidence);
        }

        // 3. 缺少必需前置模组
        var missingDepMatch = MissingModRegex().Match(text);
        if (missingDepMatch.Success ||
            text.Contains("MissingModsException", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("ModResolutionException", StringComparison.OrdinalIgnoreCase))
        {
            var missingId = missingDepMatch.Success ? missingDepMatch.Groups[1].Value.Trim() : null;
            var evidence = FindFirstLine(text, "MissingModsException", "ModResolutionException", "requires", "missing");
            return new CrashAutoDiagnosisResult(
                "dependency",
                string.IsNullOrWhiteSpace(missingId) ? "缺少必需前置模组" : $"缺少前置模组：{missingId}",
                "某个已启用模组依赖的前置库或模组未安装或版本不匹配。",
                [
                    new CrashFixSuggestion(
                        CrashFixActionKind.InstallMissingDependency,
                        string.IsNullOrWhiteSpace(missingId) ? "前往模组页检查缺失依赖" : $"搜索并安装前置：{missingId}",
                        "在下载中心或模组管理页补齐缺失的前置模组。",
                        missingId),
                ],
                evidence);
        }

        // 4. Mixin 注入冲突
        if (text.Contains("MixinApplyError", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("MixinTransformerError", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("InvalidInjectionException", StringComparison.OrdinalIgnoreCase))
        {
            var mixinModMatch = MixinSourceRegex().Match(text);
            var suspectMod = mixinModMatch.Success ? mixinModMatch.Groups[1].Value.Trim() : null;
            var evidence = FindFirstLine(text, "MixinApplyError", "MixinTransformerError", "InvalidInjectionException");
            return new CrashAutoDiagnosisResult(
                "mixin",
                string.IsNullOrWhiteSpace(suspectMod) ? "模组 Mixin 注入冲突" : $"模组 Mixin 冲突（疑似：{suspectMod}）",
                "两个或多个模组修改了相同的 Minecraft 字节码位置，或模组版本与当前加载器/游戏版本不兼容。",
                [
                    new CrashFixSuggestion(
                        CrashFixActionKind.OpenModsBisect,
                        "启动模组二分排错向导",
                        "使用模组页的二分排错向导快速定位冲突模组，或尝试禁用疑似模组。",
                        suspectMod),
                ],
                evidence);
        }

        // 5. 显卡驱动 / OpenGL / LWJGL 原生崩溃
        if (text.Contains("EXCEPTION_ACCESS_VIOLATION", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("nvoglv64", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("atio6axx", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("GLFW error", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Pixel format not accelerated", StringComparison.OrdinalIgnoreCase))
        {
            var evidence = FindFirstLine(text, "EXCEPTION_ACCESS_VIOLATION", "GLFW error", "nvoglv64", "atio6axx", "Pixel format");
            return new CrashAutoDiagnosisResult(
                "graphics",
                "显卡驱动或 OpenGL/LWJGL 原生崩溃",
                "游戏在调用显卡驱动或窗口图形上下文时发生原生崩溃，常见于驱动过旧、光影不兼容或核显切换异常。",
                [
                    new CrashFixSuggestion(
                        CrashFixActionKind.CheckGraphicsDriver,
                        "检查显卡驱动与光影设置",
                        "建议更新独立显卡驱动，或在实例设置中暂时关闭光影包/高性能渲染模组后重试。"),
                ],
                evidence);
        }

        // 6. 通用非零退出兜底
        return new CrashAutoDiagnosisResult(
            "general",
            $"游戏异常退出（退出码 {exitCode}）",
            "未命中常见单因规则；建议查看本次日志会话的完整堆栈，或使用模组二分排错向导排查近期新增模组。",
            [
                new CrashFixSuggestion(
                    CrashFixActionKind.OpenModsBisect,
                    "打开模组二分排错向导",
                    "如果刚增删了模组，可使用二分排错快速定位问题模组。"),
            ],
            FindFirstLine(text, "Exception", "Error", "FATAL"));
    }

    private static string? FindFirstLine(string text, params string[] keywords)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            foreach (var keyword in keywords)
            {
                if (line.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    var trimmed = line.Trim();
                    return trimmed.Length > 220 ? trimmed[..220] + "…" : trimmed;
                }
            }
        }

        return null;
    }

    [GeneratedRegex(@"class file version (\d+)(?:\.\d+)?", RegexOptions.IgnoreCase)]
    private static partial Regex ClassFileVersionRegex();

    [GeneratedRegex(@"(?:requires|missing(?:\s+mod)?|depends on)\s+['""]?([a-z0-9_.-]{2,48})['""]?", RegexOptions.IgnoreCase)]
    private static partial Regex MissingModRegex();

    [GeneratedRegex(@"from mod ([a-z0-9_.-]{2,48})|Mixin config ([a-z0-9_.-]+\.mixins\.json)", RegexOptions.IgnoreCase)]
    private static partial Regex MixinSourceRegex();
}
