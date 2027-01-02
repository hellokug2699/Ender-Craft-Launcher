// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Auth;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Java;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Versions;

namespace Ecl.Minecraft.Launch;

public enum QuickPlayKind
{
    Singleplayer,
    Multiplayer,
}

/// <summary>QuickPlay 直连目标：启动游戏后自动进入指定单人世界或多人服务器。</summary>
public sealed record QuickPlayTarget(QuickPlayKind Kind, string Value);

public sealed class LaunchContext
{
    public required GameInstance Instance { get; init; }

    public required Account Account { get; init; }

    public required IAppPaths Paths { get; init; }

    public required ISettingsService Settings { get; init; }

    public required bool DryRun { get; init; }

    /// <summary>CLI 显式接受 Java 风险；UI 通过持久化确认记录表达同一语义。</summary>
    public bool AcceptJavaRisk { get; init; }

    /// <summary>用户已明确接受当前实例的已知安全风险并选择继续本次启动。</summary>
    public bool AcceptSecurityRisk { get; init; }

    /// <summary>
    /// 交互式风险确认回调（GUI 注入）。为 null 表示本次调用没有交互通道（CLI、自动化、
    /// Dry Run），此时只认显式标志 <see cref="AcceptSecurityRisk"/>，不得静默放行。
    /// </summary>
    public SecurityRiskConsentHandler? ConfirmSecurityRisk { get; init; }

    public JavaRuntime? Java { get; set; }

    public JavaLaunchPlan? JavaPlan { get; set; }

    public MinecraftVersion? Version { get; set; }

    /// <summary>
    /// 本次启动实际使用的库列表。<see cref="Versions.VersionLibraryResolver"/> 已在解析版本时
    /// 按合并型 JSON 的 <c>patches</c> 优先级重排库顺序；这里只做启动期剔除：
    /// Cleanroom 移除 LWJGL 2（必须使用 LWJGL 3 + lwjglxx），并剔除已被替代的同包旧构件
    /// （见 <see cref="LaunchLibraryFilter"/>）。
    /// </summary>
    public IReadOnlyList<VersionLibrary> EffectiveLibraries =>
        Version is null ? [] : LaunchLibraryFilter.Apply(Instance.Loader, Version.Libraries);

    public int MemoryMb { get; set; } = 4096;

    public string JavaExecutable { get; set; } = "java";

    public string? JvmPresetWarning { get; set; }

    /// <summary>
    /// Authlib-Injector 注入参数（仅第三方账户设置），形如
    /// <c>-javaagent:&lt;jar&gt;=&lt;authserver&gt;</c>。
    /// </summary>
    public string? JavaAgentArgument { get; set; }

    /// <summary>
    /// 额外的受控 Java Agent 参数（例如经 ADR 0067 授权并校验的 Minecraft Audio Bridge Agent）；
    /// 与 <see cref="JavaAgentArgument"/> 彼此独立，允许第三方账户与 Audio Bridge 并存。
    /// </summary>
    public List<string> ExtraJavaAgentArguments { get; } = [];

    /// <summary>Prism / MultiMC 实例（含 GTNH LWJGL3ify）解析信息。</summary>
    public PrismInstanceInfo? PrismInfo { get; set; }

    /// <summary>优先排在类路径最前方的本地库（例如 Prism <c>MMC-hint: local</c> 的 <c>lwjgl3ify-forgePatches.jar</c>）。</summary>
    public List<string> ExtraClasspathEntries { get; } = [];

    /// <summary>由 Prism <c>patches/*.json</c> 合并得到的额外 JVM 参数（如 <c>--add-opens</c>）。</summary>
    public List<string> ExtraPrismJvmArguments { get; } = [];

    /// <summary>由 Prism <c>patches/*.json</c> 合并得到的额外 tweaker 类名。</summary>
    public List<string> ExtraTweakers { get; } = [];

    /// <summary>可选 QuickPlay 直连目标（单人世界文件夹名或多人服务器地址）。</summary>
    public QuickPlayTarget? QuickPlay { get; init; }

    public LaunchCommand? Command { get; set; }

    public int? ProcessId { get; set; }

    /// <summary>本次启动的日志会话 ID；为空表示会话创建失败或 Dry Run。</summary>
    public string? SessionId { get; set; }

    public string InstanceDirectory => Paths.GetInstanceDirectory(Instance.Id);

    public string GameDirectory => InstancePaths.GetGameDirectory(Paths, Instance);

    public string NativesDirectory => InstancePaths.GetNativesDirectory(Paths, Instance);

    public string VersionDirectory => Path.Combine(Paths.VersionsDirectory, Instance.VersionId);

    public T? GetInstanceSetting<T>(string key) => Settings.Get<T>(key, Instance.Id);
}

public sealed record LaunchCommand(string Executable, IReadOnlyList<string> Arguments, string Display);
