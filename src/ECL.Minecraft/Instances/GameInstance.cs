// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Minecraft.Instances;

public sealed record GameInstance
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string GameVersion { get; init; }

    /// <summary>实际使用的版本目录名。整合包/加载器会生成带后缀的版本 ID。</summary>
    public required string VersionId { get; init; }

    public string Loader { get; init; } = "vanilla";

    public string? LoaderVersion { get; init; }

    /// <summary>Fabric 实例必装 Fabric API 的版本号。</summary>
    public string? FabricApiVersion { get; init; }

    /// <summary>用户显式选择的 OptiFine 版本键（type:patch）；为空表示不安装。Forge 与 Cleanroom 可用。</summary>
    public string? OptiFineVersion { get; init; }

    /// <summary>
    /// 版本隔离。ECL 自建实例始终使用独立的 <c>minecraft</c> 游戏目录；
    /// 导入的既有安装沿用其原始目录，此时该值反映原目录是否按版本隔离。
    /// </summary>
    public bool VersionIsolation { get; init; } = InstanceIsolation.Enabled;

    /// <summary>
    /// 外部游戏目录（绝对路径）。为空表示使用 ECL 自建的 <c>instances/&lt;id&gt;/minecraft</c>。
    /// 导入既有安装时指向原目录，ECL 不复制、不改写其中的文件。
    /// </summary>
    public string? GameDirectory { get; init; }

    /// <summary>
    /// 记录所属的受管理根 ID（F-02/F-03）。为空表示主工作区；
    /// 跨受管理根移动后指向目标根的稳定 ID。旧记录无需迁移。
    /// </summary>
    public string? SourceRootId { get; init; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? LastPlayedAt { get; init; }

    /// <summary>累计游玩时长（秒）；导入 Prism/MultiMC 实例时自动继承 <c>totalTimePlayed</c>。</summary>
    public long TotalPlayTimeSeconds { get; init; }

    /// <summary>累计启动次数。</summary>
    public int LaunchCount { get; init; }

    /// <summary>自定义实例分组名（例如“重型科技”“原版生电”）；为空表示未分组。</summary>
    public string? GroupName { get; init; }

    /// <summary>自定义实例图标本地路径（例如 Prism 实例附带的 <c>gtnh_icon.png</c>）。</summary>
    public string? IconPath { get; init; }

    /// <summary>若该实例来自 Prism / MultiMC 布局（含 GTNH LWJGL3ify），指向包含 <c>mmc-pack.json</c> 与 <c>patches/</c> 的根目录。</summary>
    public string? PrismInstanceRoot { get; init; }

    /// <summary>启动前自定义 Hook 命令（在启动游戏进程前执行）。</summary>
    public string? PreLaunchCommand { get; init; }

    /// <summary>游戏退出后自定义 Hook 命令。</summary>
    public string? PostExitCommand { get; init; }

    /// <summary>自定义游戏窗口标题（用于多开区分）。</summary>
    public string? CustomWindowTitle { get; init; }

    /// <summary>实例级自定义环境变量（如强制独显或代理覆盖）。</summary>
    public Dictionary<string, string>? CustomEnvironmentVariables { get; init; }

    public string? Notes { get; init; }
}

/// <summary>实例隔离策略。版本隔离是启动器行为，不暴露为用户可关闭的选项。</summary>
public static class InstanceIsolation
{
    public const bool Enabled = true;
}
