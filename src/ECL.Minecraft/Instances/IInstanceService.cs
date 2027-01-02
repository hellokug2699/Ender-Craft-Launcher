// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core;

namespace Ecl.Minecraft.Instances;

public interface IInstanceService
{
    Task<IReadOnlyList<GameInstance>> GetInstancesAsync(CancellationToken cancellationToken = default);

    Task<GameInstance?> GetAsync(string instanceId, CancellationToken cancellationToken = default);

    Task<Result<GameInstance>> CreateAsync(
        string name,
        string gameVersion,
        string loader = "vanilla",
        string? loaderVersion = null,
        string? fabricApiVersion = null,
        string? optiFineVersion = null,
        CancellationToken cancellationToken = default);

    Task<Result<GameInstance>> UpdateConfigurationAsync(
        string instanceId,
        string gameVersion,
        string loader,
        string? loaderVersion = null,
        string? fabricApiVersion = null,
        string? optiFineVersion = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 把实例记录恢复为给定快照（仅用于失败回滚）：稳定 InstanceId 必须与现有记录一致，
    /// 其余字段（含 <see cref="GameInstance.VersionId"/> 与时间戳）按给定记录原样写回，
    /// 不重新推导版本 ID。用户编辑仍走 <see cref="UpdateConfigurationAsync"/>。
    /// </summary>
    Task<Result<GameInstance>> RestoreConfigurationAsync(
        GameInstance restorePoint,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 旧入口：直接移除记录（不写生命周期 journal/隔离区）。仅限同一次创建/导入操作失败时的
    /// 受控回滚与测试；用户删除必须使用 <c>IInstanceDeletionService</c>。
    /// </summary>
    Task<Result> DeleteAsync(string instanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 生成删除预览：列出启动器记录、ECL 托管游戏数据与外部/共享目录，
    /// 并标明哪些路径可以删除。UI 与 CLI 必须先展示该计划。
    /// </summary>
    Task<Result<InstanceDeletionPlan>> GetDeletionPlanAsync(
        string instanceId,
        CancellationToken cancellationToken = default);

    /// <summary>按结构化选项删除实例。外部与共享游戏目录永远不会被递归删除。</summary>
    Task<Result> DeleteAsync(
        string instanceId,
        InstanceDeleteOptions options,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 扫描游戏目录下已有的 <c>versions/&lt;id&gt;/&lt;id&gt;.json</c>，返回可导入的版本候选。
    /// 用于识别其它启动器留下的安装，不复制文件。
    /// </summary>
    Task<IReadOnlyList<DetectedVersion>> ScanVersionsAsync(CancellationToken cancellationToken = default);

    /// <summary>把扫描到的既有版本导入为实例：直接引用原游戏目录。</summary>
    Task<Result<GameInstance>> ImportAsync(
        string versionId,
        string? name = null,
        CancellationToken cancellationToken = default);

    Task TouchLastPlayedAsync(string instanceId, CancellationToken cancellationToken = default);

    /// <summary>更新实例的启动前/退出后 Hook 与自定义环境变量。</summary>
    Task<Result<GameInstance>> UpdateLaunchHooksAsync(
        string instanceId,
        string? preLaunchCommand,
        string? postExitCommand,
        IReadOnlyDictionary<string, string>? customEnvironmentVariables,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<GameInstance>.Fail("instance.hooks_unsupported", "当前服务不支持更新启动钩子。"));

    /// <summary>
    /// 把实例重新关联到新目录，保留 InstanceId。目标目录必须存在，且其中的身份标记（若有）必须属于同一实例；
    /// 不会移动文件或静默接受身份冲突。
    /// </summary>
    /// <summary>受控回滚：删除本次创建/导入失败后留下的实例，不产生用户删除痕迹。</summary>
    Task<Result> RollbackCreatedInstanceAsync(string instanceId, CancellationToken cancellationToken = default) =>
        DeleteAsync(instanceId, cancellationToken);

    Task<Result<GameInstance>> RelocateAsync(
        string instanceId,
        string newGameDirectory,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 克隆为独立实例：复制游戏内容并生成新的 InstanceId，不继承事务锁、会话或活动状态。
    /// </summary>
    Task<Result<GameInstance>> CloneAsync(
        string sourceInstanceId,
        string name,
        CancellationToken cancellationToken = default);
}
