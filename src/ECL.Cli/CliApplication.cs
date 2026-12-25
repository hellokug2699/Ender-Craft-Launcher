// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Ecl.Auth;
using Ecl.Configuration;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Localization;
using Ecl.Core.Storage;
using Ecl.Core.Storage.Discovery;
using Ecl.Deployment;
using Ecl.Diagnostics;
using Ecl.Download;
using Ecl.Java;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.CurseForge;
using Ecl.Minecraft.Diagnostics;
using Ecl.Minecraft.Engine.Identity;
using Ecl.Minecraft.Engine.Inventory;
using Ecl.Minecraft.Engine.Lifecycle;
using Ecl.Minecraft.Engine.Snapshots;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.Eula;
using Ecl.Minecraft.GitHub;
using Ecl.Minecraft.Install;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Java;
using Ecl.Minecraft.Launch;
using Ecl.Minecraft.Loaders;
using Ecl.Minecraft.Mods;
using Ecl.Minecraft.Network;
using Ecl.Minecraft.Security;
using Ecl.Minecraft.Versions;
using Ecl.Operations;
using Ecl.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Ecl.Cli;

internal sealed class CliApplication
{
    private readonly IServiceProvider _provider;
    private readonly ParsedCommandLine _commandLine;

    public CliApplication(IServiceProvider provider, ParsedCommandLine commandLine)
    {
        _provider = provider;
        _commandLine = commandLine;
    }

    public async Task<int> RunAsync()
    {
        var arguments = _commandLine.Arguments;
        var command = arguments[0].ToLowerInvariant();
        var rest = arguments.Skip(1).ToArray();

        return command switch
        {
            "version" => PrintVersion(),
            "workspace" => await WorkspaceCommandAsync(rest).ConfigureAwait(false),
            "source" => await SourceCommandAsync(rest).ConfigureAwait(false),
            "session" => await SessionCommandAsync(rest).ConfigureAwait(false),
            "instance" => await InstanceCommandAsync(rest).ConfigureAwait(false),
            "install" => await InstallCommandAsync(rest).ConfigureAwait(false),
            "launch" => await LaunchCommandAsync(rest).ConfigureAwait(false),
            "loader" => await LoaderCommandAsync(rest).ConfigureAwait(false),
            "mod" => await ModCommandAsync(rest).ConfigureAwait(false),
            "modpack" => await ModpackCommandAsync(rest).ConfigureAwait(false),
            "content" => await ContentCommandAsync(rest).ConfigureAwait(false),
            "curseforge" => await CurseForgeCommandAsync(rest).ConfigureAwait(false),
            "pack" => await PackCommandAsync(rest).ConfigureAwait(false),
            "crash" => await CrashCommandAsync(rest).ConfigureAwait(false),
            "diagnose" => await DiagnoseCommandAsync(rest).ConfigureAwait(false),
            "diagnostics" => await DiagnosticsCommandAsync(rest).ConfigureAwait(false),
            "engine" => await EngineCommandAsync(rest).ConfigureAwait(false),
            "security" => await SecurityCommandAsync(rest).ConfigureAwait(false),
            "network" => await NetworkCommandAsync(rest).ConfigureAwait(false),
            "github" => await GitHubCommandAsync(rest).ConfigureAwait(false),
            "settings" => SettingsCommand(rest),
            "update" => await UpdateCommandAsync(rest).ConfigureAwait(false),
            "java" => await JavaCommandAsync(rest).ConfigureAwait(false),
            "account" => await AccountCommandAsync(rest).ConfigureAwait(false),
            "authserver" => await AuthServerCommandAsync(rest).ConfigureAwait(false),
            "help" => PrintHelp(),
            _ => UsageError($"未知命令：{command}"),
        };
    }

    private int PrintVersion()
    {
        var paths = _provider.GetRequiredService<IAppPaths>();
        var version = typeof(CliApplication).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

        Console.WriteLine($"Ender Craft Launcher {version}");
        Console.WriteLine($"Runtime : {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"OS      : {RuntimeInformation.OSDescription}");
        Console.WriteLine($"Data    : {paths.Root}");
        Console.WriteLine($"Game    : {paths.GameRoot}");
        Console.WriteLine("License : GPL-3.0-only");
        return 0;
    }

    private async Task<int> InstanceCommandAsync(string[] args)
    {
        if (args.Length == 0 || string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase))
        {
            return await ListInstancesAsync().ConfigureAwait(false);
        }

        var instances = _provider.GetRequiredService<IInstanceService>();
        var subCommand = args[0].ToLowerInvariant();

        switch (subCommand)
        {
            case "create":
                {
                    if (await RequireManagedWorkspaceAsync().ConfigureAwait(false) is { } workspaceError)
                    {
                        return workspaceError;
                    }

                    var name = args.ElementAtOrDefault(1);
                    var version = _commandLine.GetValue("version");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version))
                    {
                        return UsageError("instance create 需要实例名称与 --version <游戏版本>。");
                    }

                    var loader = _commandLine.GetValue("loader") ?? "vanilla";
                    var loaderVersion = _commandLine.GetValue("loader-version");
                    var fabricApiVersion = _commandLine.GetValue("fabric-api-version");
                    var optiFineVersion = _commandLine.GetValue("optifine-version");
                    var catalog = _provider.GetRequiredService<ILoaderCatalog>();

                    if (!LoaderKinds.TryParse(loader, out var loaderKind))
                    {
                        return UsageError($"不支持的加载器：{loader}");
                    }

                    if (loaderKind == LoaderKind.Cleanroom &&
                        !string.Equals(version, "1.12.2", StringComparison.OrdinalIgnoreCase))
                    {
                        return UsageError("Cleanroom 仅支持 Minecraft 1.12.2。");
                    }

                    if (loaderKind != LoaderKind.Vanilla && string.IsNullOrWhiteSpace(loaderVersion))
                    {
                        var versions = loaderKind switch
                        {
                            LoaderKind.Fabric => await catalog.GetFabricLoadersAsync(version).ConfigureAwait(false),
                            LoaderKind.Forge => await catalog.GetForgeVersionsAsync(version).ConfigureAwait(false),
                            LoaderKind.NeoForge => await catalog.GetNeoForgeVersionsAsync(version).ConfigureAwait(false),
                            _ => await catalog.GetCleanroomVersionsAsync(version).ConfigureAwait(false),
                        };

                        if (!versions.IsSuccess)
                        {
                            return WriteError(versions.Error);
                        }

                        loaderVersion = versions.Value!.FirstOrDefault()?.Version;
                        if (string.IsNullOrWhiteSpace(loaderVersion))
                        {
                            return WriteError(new EclError("loader.no_versions", $"没有可用的 {loader} 加载器版本。"));
                        }

                        Console.WriteLine($"未指定加载器版本，使用最新版 {loaderVersion}");
                    }

                    if (loaderKind == LoaderKind.Fabric && string.IsNullOrWhiteSpace(fabricApiVersion))
                    {
                        var apiVersions = await catalog.GetFabricApiVersionsAsync(version).ConfigureAwait(false);
                        if (!apiVersions.IsSuccess)
                        {
                            return WriteError(apiVersions.Error);
                        }

                        fabricApiVersion = apiVersions.Value!.FirstOrDefault()?.Version;
                        if (string.IsNullOrWhiteSpace(fabricApiVersion))
                        {
                            return WriteError(new EclError(
                                "loader.fabric_api_missing",
                                $"游戏版本 {version} 没有可用的 Fabric API。"));
                        }

                        Console.WriteLine($"将自动安装 Fabric API {fabricApiVersion}");
                    }

                    var result = await instances
                        .CreateAsync(name, version, loader, loaderVersion, fabricApiVersion, optiFineVersion)
                        .ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var instance = result.Value!;
                    Console.WriteLine($"已创建实例 {instance.Name}");
                    Console.WriteLine($"  ID      : {instance.Id}");
                    Console.WriteLine($"  Version : {instance.VersionId}");
                    if (!string.IsNullOrWhiteSpace(instance.FabricApiVersion))
                    {
                        Console.WriteLine($"  API     : {instance.FabricApiVersion}");
                    }

                    if (!string.IsNullOrWhiteSpace(instance.OptiFineVersion))
                    {
                        Console.WriteLine($"  OptiFine: {instance.OptiFineVersion}");
                    }

                    return 0;
                }

            case "scan":
                {
                    var detected = await instances.ScanVersionsAsync().ConfigureAwait(false);
                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(detected, EclJson.Indented));
                        return 0;
                    }

                    if (detected.Count == 0)
                    {
                        Console.WriteLine("未在 versions 目录发现可导入的版本。");
                        return 0;
                    }

                    foreach (var version in detected)
                    {
                        var isolation = version.Isolated ? "隔离" : "未隔离";
                        var importedMark = version.AlreadyImported ? "  [已导入]" : string.Empty;
                        var problemMark = version.Problem switch
                        {
                            DetectedVersionProblem.InvalidManifest => "  [无效]",
                            DetectedVersionProblem.IncompleteInheritance => "  [不完整]",
                            _ => string.Empty,
                        };
                        Console.WriteLine($"  {version.VersionId}  ·  {version.Loader}  ·  {isolation}{importedMark}{problemMark}");
                        Console.WriteLine($"      游戏目录：{version.GameDirectory}");
                        if (!string.IsNullOrWhiteSpace(version.ProblemDetail))
                        {
                            Console.WriteLine($"      原因：{version.ProblemDetail}");
                        }
                    }

                    return 0;
                }

            case "import":
                {
                    var versionId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(versionId))
                    {
                        return UsageError("instance import 需要 versions 目录下的版本 ID。");
                    }

                    var imported = await instances
                        .ImportAsync(versionId, _commandLine.GetValue("name"))
                        .ConfigureAwait(false);
                    if (!imported.IsSuccess)
                    {
                        return WriteError(imported.Error);
                    }

                    Console.WriteLine($"已导入实例 {imported.Value!.Name}");
                    Console.WriteLine($"  ID      : {imported.Value.Id}");
                    Console.WriteLine($"  版本    : {imported.Value.VersionId} ({imported.Value.Loader})");
                    Console.WriteLine($"  游戏目录: {imported.Value.GameDirectory}");
                    return 0;
                }

            case "delete":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        return UsageError("instance delete 需要实例 ID。");
                    }

                    var mode = _commandLine.HasFlag("keep-data")
                        ? InstanceDeletionMode.RemoveRecordOnly
                        : InstanceDeletionMode.DeleteManagedData;
                    var deletions = _provider.GetRequiredService<IInstanceDeletionService>();
                    var planResult = await deletions
                        .PlanAsync(instanceId, _commandLine.HasFlag("delete-snapshots"), mode)
                        .ConfigureAwait(false);
                    if (!planResult.IsSuccess)
                    {
                        return WriteError(planResult.Error);
                    }

                    var plan = planResult.Value!;
                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(plan, EclJson.Indented));
                    }
                    else
                    {
                        Console.WriteLine($"实例 {plan.InstanceName}（{plan.InstanceId}）");
                        Console.WriteLine($"  所有权 : {plan.Ownership} · 模式 {plan.Mode}");
                        Console.WriteLine($"  预计   : {plan.EstimatedFiles} 文件 / {FormatBytes(plan.EstimatedBytes)}");
                        Console.WriteLine($"  世界   : {(plan.IncludesWorldSaves ? "包含世界存档" : "不含世界存档")}");
                        Console.WriteLine($"  快照   : {plan.Snapshots.SnapshotCount} 个 / {FormatBytes(plan.Snapshots.TotalBytes)}（{(plan.DeleteSnapshots ? "将删除" : "默认保留")}）");
                        foreach (var entry in plan.Entries.Where(item => item.Exists))
                        {
                            Console.WriteLine($"    [{entry.Role}] {entry.Path} · {(entry.CanDelete ? "删除" : "保留")}");
                        }

                        foreach (var blocker in plan.Blockers)
                        {
                            Console.WriteLine($"  ! {blocker}");
                        }

                        foreach (var warning in plan.Warnings)
                        {
                            Console.WriteLine($"  ? {warning}");
                        }
                    }

                    if (_commandLine.HasFlag("dry-run"))
                    {
                        return 0;
                    }

                    if (!_commandLine.HasFlag("force"))
                    {
                        return UsageError("删除实例需要 --force 确认；使用 --keep-data 可只移除启动器记录。");
                    }

                    if (plan.Blockers.Count > 0)
                    {
                        return WriteError(new EclError(
                            "instance.lifecycle.blocked",
                            "删除计划存在阻断项，未执行。",
                            string.Join("; ", plan.Blockers)));
                    }

                    var result = await deletions.DeleteAsync(plan).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var journal = result.Value!.Journal;
                    Console.WriteLine(journal.State switch
                    {
                        InstanceDeletionState.Purged when plan.Mode == InstanceDeletionMode.RemoveRecordOnly =>
                            $"已移除实例记录 {instanceId}；游戏数据保留。",
                        InstanceDeletionState.Purged =>
                            $"已删除实例 {instanceId}（含 ECL 托管游戏数据）。",
                        _ => $"已隔离实例 {instanceId}，清理未完成：{journal.ErrorCode} {journal.ErrorMessage}",
                    });
                    if (!string.IsNullOrWhiteSpace(result.Value.DetachedGameDataPath))
                    {
                        Console.WriteLine($"  保留的游戏目录：{result.Value.DetachedGameDataPath}");
                    }

                    foreach (var retained in result.Value.RetainedSnapshots)
                    {
                        Console.WriteLine($"  保留快照：{retained}");
                    }

                    return journal.State == InstanceDeletionState.Purged ? 0 : 1;
                }

            case "move":
                return await MoveInstanceAsync(args.ElementAtOrDefault(1)).ConfigureAwait(false);

            case "reconfigure":
                return await ReconfigureInstanceAsync(args.ElementAtOrDefault(1)).ConfigureAwait(false);

            case "lifecycle":
                return await LifecycleCommandAsync(args).ConfigureAwait(false);

            default:
                return UsageError($"未知的 instance 子命令：{subCommand}");
        }
    }

    /// <summary>
    /// F-03 跨受管理根移动：先出计划（含阻断项/空间/快照要求），--dry-run 只显示计划，
    /// 执行必须 --force 确认；目标根必须已登记为受管理根。
    /// </summary>
    private async Task<int> MoveInstanceAsync(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return UsageError("instance move 需要实例 ID。");
        }

        var targetRootId = _commandLine.GetValue("target-root") ?? _commandLine.GetValue("target");
        if (string.IsNullOrWhiteSpace(targetRootId))
        {
            return UsageError("instance move 需要 --target-root <rootId>。");
        }

        var moves = _provider.GetRequiredService<IInstanceMoveService>();
        var planResult = await moves.PlanAsync(instanceId, targetRootId).ConfigureAwait(false);
        if (!planResult.IsSuccess)
        {
            return WriteError(planResult.Error);
        }

        var plan = planResult.Value!;
        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(plan, EclJson.Indented));
        }
        else
        {
            Console.WriteLine($"实例 {plan.InstanceName}（{plan.InstanceId}）");
            Console.WriteLine($"  所有权 : {plan.Ownership}");
            Console.WriteLine($"  源根   : {plan.SourceRootPath}");
            Console.WriteLine($"  目标根 : {plan.TargetRootPath}");
            Console.WriteLine($"  记录   : {plan.SourceRecordDirectory} → {plan.TargetRecordDirectory}");
            Console.WriteLine($"  内容   : {plan.FileCount} 文件 / {FormatBytes(plan.ByteCount)}");
            Console.WriteLine($"  空间   : 可用 {FormatBytes(plan.TargetFreeBytes)}");
            foreach (var blocker in plan.Blockers)
            {
                Console.WriteLine($"  ! {blocker}");
            }

            foreach (var warning in plan.Warnings)
            {
                Console.WriteLine($"  ? {warning}");
            }
        }

        if (_commandLine.HasFlag("dry-run"))
        {
            return 0;
        }

        if (!_commandLine.HasFlag("force"))
        {
            return UsageError("移动实例需要 --force 确认；先用 --dry-run 检查计划。");
        }

        if (plan.Blockers.Count > 0)
        {
            return WriteError(new EclError(
                "instance.lifecycle.blocked",
                "移动计划存在阻断项，未执行。",
                string.Join("; ", plan.Blockers)));
        }

        var result = await moves.ExecuteAsync(plan).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        var move = result.Value!;
        Console.WriteLine($"已把实例 {instanceId} 移动到 {plan.TargetRootPath}");
        Console.WriteLine($"  目标记录：{move.TargetRecordDirectory}");
        Console.WriteLine($"  快照    ：{move.SnapshotId ?? "(未创建)"}");
        Console.WriteLine($"  源退休  ：{move.RetiredSourcePath ?? "(待处理)"}");
        return 0;
    }

    /// <summary>
    /// F-03 重配置：先出计划（目标配置/所有权/阻断项/快照要求），--dry-run 只显示计划，
    /// 执行必须 --force；共享外部实例默认阻断，外部实例需要 --confirm-external。
    /// </summary>
    private async Task<int> ReconfigureInstanceAsync(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return UsageError("instance reconfigure 需要实例 ID。");
        }

        var gameVersion = _commandLine.GetValue("game-version") ?? _commandLine.GetValue("version");
        var loader = _commandLine.GetValue("loader") ?? "vanilla";
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return UsageError("instance reconfigure 需要 --game-version <版本> [--loader vanilla|fabric|forge|neoforge|cleanroom]。");
        }

        var reconfigures = _provider.GetRequiredService<IInstanceReconfigureService>();
        var planResult = await reconfigures.PlanAsync(
            instanceId,
            gameVersion,
            loader,
            _commandLine.GetValue("loader-version"),
            _commandLine.GetValue("fabric-api"),
            _commandLine.GetValue("optifine"),
            _commandLine.HasFlag("confirm-external")).ConfigureAwait(false);
        if (!planResult.IsSuccess)
        {
            return WriteError(planResult.Error);
        }

        var plan = planResult.Value!;
        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(plan, EclJson.Indented));
        }
        else
        {
            Console.WriteLine($"实例 {plan.InstanceName}（{plan.InstanceId}）· {plan.Ownership}");
            Console.WriteLine($"  当前   : {plan.CurrentGameVersion} / {plan.TargetLoader} / {plan.CurrentLoaderVersion ?? "-"}");
            Console.WriteLine($"  目标   : {plan.TargetGameVersion} / {plan.TargetLoader} / {plan.TargetLoaderVersion ?? "-"}（VersionId {plan.TargetVersionId}）");
            Console.WriteLine($"  快照   : {(plan.RequiresSnapshot ? "必须先创建并校验变更前快照" : "不需要")}");
            Console.WriteLine($"  计划   : {plan.PlanId} · {plan.PlanHash}");
            foreach (var evidence in plan.Evidence)
            {
                Console.WriteLine($"  · {evidence}");
            }

            foreach (var blocker in plan.Blockers)
            {
                Console.WriteLine($"  ! {blocker}");
            }

            foreach (var warning in plan.Warnings)
            {
                Console.WriteLine($"  ? {warning}");
            }
        }

        if (_commandLine.HasFlag("dry-run"))
        {
            return 0;
        }

        if (!_commandLine.HasFlag("force"))
        {
            return UsageError("重配置实例需要 --force 确认；先用 --dry-run 检查计划。");
        }

        if (plan.Blockers.Count > 0)
        {
            return WriteError(new EclError(
                "instance.lifecycle.blocked",
                "重配置计划存在阻断项，未执行。",
                string.Join("; ", plan.Blockers)));
        }

        var result = await reconfigures.ExecuteAsync(plan).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        var reconfigured = result.Value!;
        Console.WriteLine($"已完成实例 {instanceId} 的重配置：{reconfigured.Instance.GameVersion} / {reconfigured.Instance.Loader} / {reconfigured.Instance.LoaderVersion ?? "-"}");
        Console.WriteLine($"  快照    : {reconfigured.SnapshotId ?? "(未创建)"}");
        Console.WriteLine($"  计划    : {reconfigured.PlanId}");
        foreach (var item in reconfigured.Verification)
        {
            Console.WriteLine($"  {item}");
        }

        return 0;
    }

    /// <summary>
    /// F-03 生命周期恢复入口：list / inspect / resume / discard / cleanup-source。
    /// 只报告与显式执行，不自动前向完成无法证明一致的状态。
    /// </summary>
    private async Task<int> LifecycleCommandAsync(string[] args)
    {
        var action = args.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "list";
        var recovery = _provider.GetRequiredService<IInstanceLifecycleRecoveryService>();
        switch (action)
        {
            case "list":
            case "inspect":
                {
                    var instanceId = args.ElementAtOrDefault(2);
                    var inspected = await recovery.InspectAsync(instanceId).ConfigureAwait(false);
                    if (!inspected.IsSuccess)
                    {
                        return WriteError(inspected.Error);
                    }

                    var report = inspected.Value!;

                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(report, EclJson.Indented));
                        return 0;
                    }

                    if (report.Entries.Count == 0 && report.InvalidJournals.Count == 0)
                    {
                        Console.WriteLine("没有生命周期 journal。");
                    }

                    foreach (var entry in report.Entries)
                    {
                        var record = entry.Record;
                        Console.WriteLine($"{record.Kind} · {record.State} · {record.InstanceId} · {record.PlanId}");
                        Console.WriteLine($"  动作   : {entry.Action}");
                        Console.WriteLine($"  时间   : {record.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} → {record.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
                        foreach (var note in entry.Notes)
                        {
                            Console.WriteLine($"  · {note}");
                        }
                    }

                    if (report.Orphans.Count > 0)
                    {
                        Console.WriteLine($"生命周期残留（{report.Orphans.Count}）：");
                        foreach (var orphan in report.Orphans)
                        {
                            Console.WriteLine($"  [{orphan.Kind}] {orphan.Path}");
                            Console.WriteLine($"    {orphan.Detail}");
                        }
                    }

                    if (report.InvalidJournals.Count > 0)
                    {
                        Console.WriteLine($"无法解析的 journal（{report.InvalidJournals.Count}）：");
                        foreach (var invalid in report.InvalidJournals)
                        {
                            Console.WriteLine($"  {invalid.Path}");
                            Console.WriteLine($"    {invalid.Detail}");
                        }
                    }

                    Console.WriteLine(
                        $"汇总：需要恢复 {report.NeedsRecoveryCount} · 可继续 {report.ResumableCount} · 可清理退休源 {report.CleanableSourceCount} · 残留 {report.OrphanCount} · 无法解析 {report.InvalidJournalCount}");
                    return report.NeedsRecoveryCount > 0 || report.InvalidJournalCount > 0 ? 1 : 0;
                }

            case "resume":
                {
                    var planId = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(planId))
                    {
                        return UsageError("instance lifecycle resume <planId>");
                    }

                    var resumed = await recovery.ResumeAsync(planId).ConfigureAwait(false);
                    if (!resumed.IsSuccess)
                    {
                        return WriteError(resumed.Error);
                    }

                    Console.WriteLine($"已继续 {resumed.Value!.Kind} 计划 {planId}：{resumed.Value.State}");
                    return 0;
                }

            case "discard":
                {
                    var planId = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(planId))
                    {
                        return UsageError("instance lifecycle discard <planId>");
                    }

                    var discarded = await recovery.DiscardAsync(planId).ConfigureAwait(false);
                    if (!discarded.IsSuccess)
                    {
                        return WriteError(discarded.Error);
                    }

                    Console.WriteLine($"已丢弃 {discarded.Value!.Kind} 计划 {planId}：{discarded.Value.State}");
                    return 0;
                }

            case "cleanup-source":
                {
                    var planId = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(planId))
                    {
                        return UsageError("instance lifecycle cleanup-source <planId>");
                    }

                    var cleaned = await recovery.CleanupSourceAsync(planId).ConfigureAwait(false);
                    if (!cleaned.IsSuccess)
                    {
                        return WriteError(cleaned.Error);
                    }

                    Console.WriteLine($"退休源已清理：{cleaned.Value!.DeletedPath ?? "(无)"}");
                    foreach (var note in cleaned.Value.Notes)
                    {
                        Console.WriteLine($"  · {note}");
                    }

                    return 0;
                }

            default:
                return UsageError("instance lifecycle 支持 list|inspect|resume|discard|cleanup-source。");
        }
    }

    /// <summary>
    /// F-06 内容计划/更新策略/更新检查：只生成只读计划与事实，不自动下载或替换内容。
    /// </summary>
    private async Task<int> ContentCommandAsync(string[] args)
    {
        var action = args.ElementAtOrDefault(0)?.ToLowerInvariant();
        switch (action)
        {
            case "plan":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    var projectId = _commandLine.GetValue("project");
                    if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(projectId))
                    {
                        return UsageError("content plan <实例ID> --project <项目ID> [--source modrinth|curseforge] [--version <版本ID>] [--kind mod|resourcepack|shaderpack] [--json]");
                    }

                    if (!TryParseContentSource(_commandLine.GetValue("source"), out var planSource))
                    {
                        return UsageError("--source 只支持 modrinth 或 curseforge。");
                    }

                    if (!TryParseContentKind(_commandLine.GetValue("kind"), out var planKind))
                    {
                        return UsageError("--kind 只支持 mod、resourcepack 或 shaderpack。");
                    }

                    var planner = _provider.GetRequiredService<IContentInstallPlanner>();
                    var planned = await planner.PlanAsync(
                        instanceId,
                        new ContentInstallPlanRequest(
                            planSource,
                            projectId,
                            _commandLine.GetValue("version"),
                            Kind: planKind)).ConfigureAwait(false);
                    if (!planned.IsSuccess)
                    {
                        return WriteError(planned.Error);
                    }

                    var plan = planned.Value!;
                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(plan, EclJson.Indented));
                        return plan.IsInstallable ? 0 : 1;
                    }

                    Console.WriteLine($"计划 {plan.PlanId} · 实例 {plan.InstanceId} · MC {plan.GameVersion} / {plan.Loader}");
                    Console.WriteLine($"  节点   : {plan.Nodes.Count} · 可安装文件 {plan.Files.Count} · {FormatBytes(plan.TotalBytes)}");
                    foreach (var node in plan.Nodes)
                    {
                        Console.WriteLine($"  [{node.Status}] {node.Key} · {node.FileName ?? node.ProjectName ?? "-"}{(node.Required ? " · 必需" : " · 可选")}");
                        if (!string.IsNullOrWhiteSpace(node.Reason))
                        {
                            Console.WriteLine($"      {node.Reason}");
                        }
                    }

                    foreach (var edge in plan.Edges)
                    {
                        Console.WriteLine($"  依赖 : {edge.FromKey} → {edge.ToKey}{(edge.Required ? string.Empty : "（可选）")}");
                    }

                    foreach (var blocker in plan.Blockers)
                    {
                        Console.WriteLine($"  ! {blocker}");
                    }

                    foreach (var warning in plan.Warnings)
                    {
                        Console.WriteLine($"  ? {warning}");
                    }

                    return plan.IsInstallable ? 0 : 1;
                }

            case "install":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    var projectId = _commandLine.GetValue("project");
                    if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(projectId))
                    {
                        return UsageError("content install <实例ID> --project <项目ID> [--source modrinth|curseforge] [--version <版本ID>] [--kind mod|resourcepack|shaderpack]");
                    }

                    if (!TryParseContentSource(_commandLine.GetValue("source"), out var installSource))
                    {
                        return UsageError("--source 只支持 modrinth 或 curseforge。");
                    }

                    if (!TryParseContentKind(_commandLine.GetValue("kind"), out var installKind))
                    {
                        return UsageError("--kind 只支持 mod、resourcepack 或 shaderpack。");
                    }

                    // F-06 S4：CLI 也走“计划 → 唯一执行器”，不直接拼下载地址或选版本。
                    var planner = _provider.GetRequiredService<IContentInstallPlanner>();
                    var planned = await planner.PlanAsync(
                        instanceId,
                        new ContentInstallPlanRequest(
                            installSource,
                            projectId,
                            _commandLine.GetValue("version"),
                            Kind: installKind)).ConfigureAwait(false);
                    if (!planned.IsSuccess)
                    {
                        return WriteError(planned.Error);
                    }

                    var plan = planned.Value!;
                    if (!plan.IsInstallable)
                    {
                        Console.WriteLine($"计划 {plan.PlanId} 存在阻断项，未执行任何写入。");
                        foreach (var blocker in plan.Blockers)
                        {
                            Console.WriteLine($"  ! {blocker}");
                        }

                        foreach (var warning in plan.Warnings)
                        {
                            Console.WriteLine($"  ? {warning}");
                        }

                        return 1;
                    }

                    var executed = await _provider.GetRequiredService<IContentPlanExecutor>()
                        .ExecuteAsync(plan).ConfigureAwait(false);
                    if (!executed.IsSuccess)
                    {
                        return WriteError(executed.Error);
                    }

                    Console.WriteLine(
                        $"已按计划 {plan.PlanId} 把 {plan.Kind} 安装到实例 {instanceId}：{string.Join(", ", executed.Value!.InstalledFiles)}");
                    foreach (var warning in executed.Value.Warnings)
                    {
                        Console.WriteLine($"  ? {warning}");
                    }

                    return 0;
                }

            case "updates":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        return UsageError("content updates <实例ID> [--json]");
                    }

                    var updates = _provider.GetRequiredService<IContentUpdateService>();
                    var checkedResult = await updates.CheckAsync(instanceId).ConfigureAwait(false);
                    if (!checkedResult.IsSuccess)
                    {
                        return WriteError(checkedResult.Error);
                    }

                    var check = checkedResult.Value!;
                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(check, EclJson.Indented));
                        return 0;
                    }

                    Console.WriteLine($"实例 {check.InstanceId} · 策略 {check.Policy} · 可更新 {check.AvailableCount}");
                    foreach (var candidate in check.Candidates)
                    {
                        Console.WriteLine(
                            $"  {candidate.Installed.FileName} → {candidate.LatestFileName ?? candidate.LatestVersionId}{(candidate.Allowed ? " · 允许" : " · 不可执行")}（{candidate.Reason}）");
                    }

                    foreach (var skipped in check.Skipped)
                    {
                        Console.WriteLine($"  ? {skipped}");
                    }

                    foreach (var warning in check.Warnings)
                    {
                        Console.WriteLine($"  ? {warning}");
                    }

                    return 0;
                }

            case "policy":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    var value = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        return UsageError("content policy <实例ID> [allow|notify|block]");
                    }

                    var policies = _provider.GetRequiredService<IInstanceContentUpdatePolicyService>();
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        var current = await policies.GetAsync(instanceId).ConfigureAwait(false);
                        if (!current.IsSuccess)
                        {
                            return WriteError(current.Error);
                        }

                        Console.WriteLine($"{InstanceContentUpdatePolicyService.ToRaw(current.Value)}");
                        return 0;
                    }

                    if (!InstanceContentUpdatePolicyService.TryParse(value, out var policy))
                    {
                        return UsageError("更新策略只支持 allow、notify、block。");
                    }

                    var written = await policies.SetAsync(instanceId, policy).ConfigureAwait(false);
                    if (!written.IsSuccess)
                    {
                        return WriteError(written.Error);
                    }

                    Console.WriteLine($"已设置实例 {instanceId} 的更新策略为 {InstanceContentUpdatePolicyService.ToRaw(policy)}。");
                    return 0;
                }

            case "update":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        return UsageError("content update <实例ID> [--project <项目ID[,项目ID]>] [--apply] [--json]");
                    }

                    var selection = ParseContentUpdateSelection(_commandLine.GetValue("project"));
                    if (!selection.IsSuccess)
                    {
                        return UsageError(selection.Error!.Message);
                    }

                    var batch = _provider.GetRequiredService<IContentBatchUpdateService>();
                    var planned = await batch.PlanAsync(instanceId, selection.Value).ConfigureAwait(false);
                    if (!planned.IsSuccess)
                    {
                        return WriteError(planned.Error);
                    }

                    var batchPlan = planned.Value!;
                    if (!_commandLine.HasFlag("apply"))
                    {
                        if (_commandLine.HasFlag("json"))
                        {
                            Console.WriteLine(JsonSerializer.Serialize(batchPlan, EclJson.Indented));
                            return 0;
                        }

                        PrintContentBatchPlan(batchPlan);
                        Console.WriteLine("这是只读计划：未下载、未写入。使用 --apply 执行。");
                        return 0;
                    }

                    var appliedResult = await batch.ApplyAsync(batchPlan).ConfigureAwait(false);
                    if (!appliedResult.IsSuccess)
                    {
                        return WriteError(appliedResult.Error);
                    }

                    var applied = appliedResult.Value!;
                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(applied, EclJson.Indented));
                        return applied.AllSucceeded ? 0 : 1;
                    }

                    PrintContentBatchResult(applied);
                    return applied.AllSucceeded ? 0 : 1;
                }

            default:
                return UsageError("content 支持 plan|install <实例ID> --project <项目ID> [--source modrinth|curseforge] [--version <版本ID>]、updates <实例ID>、update <实例ID> [--project <项目ID[,项目ID]>] [--apply]、policy <实例ID> [allow|notify|block]。");
        }
    }

    private static bool TryParseContentSource(string? value, out ContentSourceKind source)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "":
            case "modrinth":
                source = ContentSourceKind.Modrinth;
                return true;
            case "curseforge":
            case "cf":
                source = ContentSourceKind.CurseForge;
                return true;
            default:
                source = ContentSourceKind.Modrinth;
                return false;
        }
    }

    private static bool TryParseContentKind(string? value, out ContentKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "":
            case "mod":
                kind = ContentKind.Mod;
                return true;
            case "resourcepack":
            case "resource-pack":
                kind = ContentKind.ResourcePack;
                return true;
            case "shaderpack":
            case "shader":
                kind = ContentKind.ShaderPack;
                return true;
            default:
                kind = ContentKind.Mod;
                return false;
        }
    }

    /// <summary>F-06 S5：批量选择只接受稳定项目 ID（逗号/分号/空格分隔），不接受文件名。</summary>
    private static Result<ContentBatchUpdateSelection> ParseContentUpdateSelection(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Result<ContentBatchUpdateSelection>.Ok(new ContentBatchUpdateSelection());
        }

        var ids = value
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return Result<ContentBatchUpdateSelection>.Ok(new ContentBatchUpdateSelection());
        }

        var invalid = ids.FirstOrDefault(id => !id.All(char.IsAsciiDigit));
        return invalid is null
            ? Result<ContentBatchUpdateSelection>.Ok(new ContentBatchUpdateSelection(ids))
            : Result<ContentBatchUpdateSelection>.Fail(
                "content.batch.invalid_project",
                $"--project 只接受数字项目 ID：{invalid}");
    }

    private static void PrintContentBatchPlan(ContentBatchUpdatePlan plan)
    {
        Console.WriteLine(
            $"批量更新计划 · 实例 {plan.InstanceId} · 策略 {plan.Policy} · 候选 {plan.Items.Count} · 可执行 {plan.ReadyCount}");
        foreach (var item in plan.Items)
        {
            Console.WriteLine(
                $"  [{item.Status}] {item.FileName} → {item.LatestFileName ?? item.LatestVersionId ?? "-"}（{item.Reason ?? "-"}）");
            if (!string.IsNullOrWhiteSpace(item.ErrorCode))
            {
                Console.WriteLine($"      ! {item.ErrorCode}: {item.ErrorMessage}");
            }

            foreach (var warning in item.Warnings)
            {
                Console.WriteLine($"      ? {warning}");
            }
        }

        foreach (var skipped in plan.Skipped)
        {
            Console.WriteLine($"  ? {skipped}");
        }

        foreach (var warning in plan.Warnings)
        {
            Console.WriteLine($"  ? {warning}");
        }

        if (!plan.PolicyAllowsUpdate)
        {
            Console.WriteLine($"实例策略为 {plan.Policy}：批量更新不可执行。");
        }
    }

    private static void PrintContentBatchResult(ContentBatchUpdateResult result)
    {
        Console.WriteLine(
            $"批量更新完成 · 策略 {result.Policy} · 更新 {result.UpdatedCount} · 失败 {result.FailedCount} · 阻断 {result.BlockedCount} · 未尝试 {result.NotAttemptedCount}{(result.Canceled ? " · 已取消" : string.Empty)}");
        foreach (var item in result.Items)
        {
            var files = item.InstalledFiles.Count == 0
                ? string.Empty
                : $" · 写入 {string.Join(", ", item.InstalledFiles)}";
            var removed = item.RemovedFiles.Count == 0
                ? string.Empty
                : $" · 删除 {string.Join(", ", item.RemovedFiles)}";
            Console.WriteLine($"  [{item.Status}] {item.FileName}（{item.Reason ?? "-"}）{files}{removed}");
            if (!string.IsNullOrWhiteSpace(item.ErrorCode))
            {
                Console.WriteLine($"      ! {item.ErrorCode}: {item.ErrorMessage}");
            }

            foreach (var warning in item.Warnings)
            {
                Console.WriteLine($"      ? {warning}");
            }
        }

        foreach (var warning in result.Warnings)
        {
            Console.WriteLine($"  ? {warning}");
        }
    }

    /// <summary>F-02 来源命令：登记/扫描/目录/重新定位/解绑/导入。</summary>
    private async Task<int> SourceCommandAsync(string[] args)
    {
        var workspace = _provider.GetRequiredService<IWorkspaceService>();
        var discovery = _provider.GetRequiredService<IInstanceDiscoveryService>();
        var subCommand = args.ElementAtOrDefault(0)?.ToLowerInvariant();
        switch (subCommand)
        {
            case "list":
                {
                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(workspace.Roots, EclJson.Indented));
                        return 0;
                    }

                    if (workspace.Roots.Count == 0)
                    {
                        Console.WriteLine("尚未登记任何实例来源。");
                        return 0;
                    }

                    foreach (var root in workspace.Roots)
                    {
                        var primary = string.Equals(root.Id, workspace.Primary?.Id, StringComparison.Ordinal)
                            ? " [主工作区]"
                            : string.Empty;
                        Console.WriteLine($"{root.Name}（{root.Id}）· {root.Kind} · {root.Status}{primary}");
                        Console.WriteLine($"  路径   : {root.Path}");
                        Console.WriteLine($"  结构   : {root.Structure ?? "未知"} · 扫描 {(root.LastScannedAtUtc is { } time ? time.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "从未")}");
                        if (!string.IsNullOrWhiteSpace(root.LastScanErrorCode))
                        {
                            Console.WriteLine($"  最近错误: {root.LastScanErrorCode} {root.LastScanError}");
                        }
                    }

                    return 0;
                }

            case "add":
                {
                    var path = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        return UsageError("source add 需要一个已存在的目录路径。");
                    }

                    Result<WorkspaceRegistrationResult> result;
                    if (_commandLine.HasFlag("managed"))
                    {
                        var added = await workspace.AddManagedRootAsync(path).ConfigureAwait(false);
                        result = added.IsSuccess
                            ? Result<WorkspaceRegistrationResult>.Ok(new WorkspaceRegistrationResult(
                                added.Value!,
                                workspace.Check(path, WorkspaceCheckMode.RequireExisting),
                                Created: true))
                            : Result<WorkspaceRegistrationResult>.Fail(added.Error!);
                    }
                    else
                    {
                        result = await workspace.RegisterExternalDetailedAsync(path).ConfigureAwait(false);
                    }

                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var registration = result.Value!;
                    Console.WriteLine($"已登记来源 {registration.Root.Name}（{registration.Root.Id}）");
                    Console.WriteLine($"  路径   : {registration.Root.Path}");
                    Console.WriteLine($"  类型   : {registration.Root.Kind} · 仅登记引用，未写入来源目录");
                    foreach (var warning in registration.Check.WarningCodes)
                    {
                        Console.WriteLine($"  ? {warning}");
                    }

                    return 0;
                }

            case "validate":
                {
                    var rootId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(rootId))
                    {
                        return UsageError("source validate 需要来源 ID。");
                    }

                    var check = await workspace.ValidateRootAsync(rootId).ConfigureAwait(false);
                    if (!check.IsSuccess)
                    {
                        return WriteError(check.Error);
                    }

                    Console.WriteLine($"来源 {rootId}：{check.Value!.Status} · {check.Value.ProblemCode ?? "可用"}");
                    return check.Value.IsUsable ? 0 : 1;
                }

            case "relocate":
                {
                    var rootId = args.ElementAtOrDefault(1);
                    var newPath = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(rootId) || string.IsNullOrWhiteSpace(newPath))
                    {
                        return UsageError("source relocate 需要 <来源 ID> <新路径>。");
                    }

                    var relocated = await workspace.RelocateRootAsync(rootId, newPath).ConfigureAwait(false);
                    if (!relocated.IsSuccess)
                    {
                        return WriteError(relocated.Error);
                    }

                    Console.WriteLine($"已重新定位来源 {rootId} → {relocated.Value!.Path}（未移动文件）");
                    return 0;
                }

            case "remove":
                {
                    var rootId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(rootId))
                    {
                        return UsageError("source remove 需要来源 ID。");
                    }

                    var forget = _commandLine.HasFlag("forget");
                    var removed = await workspace
                        .RemoveRootAsync(rootId, forget ? RootRemovalMode.Forget : RootRemovalMode.Unbind)
                        .ConfigureAwait(false);
                    if (!removed.IsSuccess)
                    {
                        return WriteError(removed.Error);
                    }

                    if (forget)
                    {
                        var entries = await discovery.ForgetRootEntriesAsync(rootId).ConfigureAwait(false);
                        if (entries.IsSuccess)
                        {
                            Console.WriteLine($"已移除来源发现条目：{entries.Value} 条。");
                        }
                    }

                    Console.WriteLine("已解除来源登记；未删除磁盘文件或已导入实例记录。");
                    return 0;
                }

            case "scan":
                {
                    var rootId = args.ElementAtOrDefault(1);
                    var rootIds = string.IsNullOrWhiteSpace(rootId) ? null : new[] { rootId };
                    var request = new DiscoveryScanRequest
                    {
                        RootIds = rootIds,
                        MaxEntriesPerRoot = TryParseInt(_commandLine.GetValue("max-entries")),
                        PerRootTimeout = TryParseInt(_commandLine.GetValue("timeout")) is { } seconds
                            ? TimeSpan.FromSeconds(seconds)
                            : null,
                    };
                    var report = await discovery.ScanAsync(request).ConfigureAwait(false);
                    if (!report.IsSuccess)
                    {
                        return WriteError(report.Error);
                    }

                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(report.Value, EclJson.Indented));
                        return report.Value!.IsComplete ? 0 : 1;
                    }

                    foreach (var root in report.Value!.Roots)
                    {
                        Console.WriteLine($"{root.RootId}：{root.Structure} · {root.EntriesFound} 条目 · {(root.IsComplete ? "完整" : "不完整")} · {root.Duration.TotalMilliseconds:0}ms");
                        if (root.SkippedByLimit > 0 || root.TimedOut || root.Cancelled)
                        {
                            Console.WriteLine($"  截断={root.SkippedByLimit} 超时={root.TimedOut} 取消={root.Cancelled}");
                        }

                        foreach (var error in root.Errors)
                        {
                            Console.WriteLine($"  ! {error.Code} {error.Detail}");
                        }
                    }

                    return report.Value.IsComplete ? 0 : 1;
                }

            case "catalog":
                {
                    var catalog = await discovery.GetCatalogAsync(_commandLine.HasFlag("all")).ConfigureAwait(false);
                    if (!catalog.IsSuccess)
                    {
                        return WriteError(catalog.Error);
                    }

                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(catalog.Value, EclJson.Indented));
                        return 0;
                    }

                    if (catalog.Value!.Entries.Count == 0)
                    {
                        Console.WriteLine("发现目录为空；先运行 source scan。");
                        return 0;
                    }

                    foreach (var entry in catalog.Value.Entries)
                    {
                        var imported = entry.ImportedInstanceId is null ? string.Empty : $" · 已导入 {entry.ImportedInstanceId}";
                        Console.WriteLine($"{entry.DisplayName}（{entry.DiscoveryId}）· {entry.Kind} · {entry.Status}{imported}");
                        Console.WriteLine($"  目录   : {entry.GameDirectory}");
                        Console.WriteLine($"  版本   : {entry.GameVersion ?? "未知"} · {entry.Loader}");
                        if (!string.IsNullOrWhiteSpace(entry.ProblemCode))
                        {
                            Console.WriteLine($"  问题   : {entry.ProblemCode} {entry.ProblemDetail}");
                        }
                    }

                    return 0;
                }

            case "import":
                {
                    var discoveryId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(discoveryId))
                    {
                        return UsageError("source import 需要发现条目 ID。");
                    }

                    var imported = await _provider.GetRequiredService<IExternalInstanceImportService>()
                        .ImportAsync(discoveryId, new ExternalImportOptions { DisplayName = _commandLine.GetValue("name") })
                        .ConfigureAwait(false);
                    if (!imported.IsSuccess)
                    {
                        return WriteError(imported.Error);
                    }

                    Console.WriteLine($"已导入实例 {imported.Value!.Name}（{imported.Value.Id}）");
                    Console.WriteLine($"  游戏目录: {imported.Value.GameDirectory}");
                    Console.WriteLine("  外部目录未复制、未移动、未写入。");
                    return 0;
                }

            case "forget-entry":
                {
                    var discoveryId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(discoveryId))
                    {
                        return UsageError("source forget-entry 需要发现条目 ID。");
                    }

                    var forgotten = await discovery.ForgetEntryAsync(discoveryId).ConfigureAwait(false);
                    return forgotten.IsSuccess ? 0 : WriteError(forgotten.Error);
                }

            case "resolve-duplicate":
                {
                    var discoveryId = args.ElementAtOrDefault(1);
                    var resolution = args.ElementAtOrDefault(2)?.ToLowerInvariant() switch
                    {
                        "keep-separate" => DuplicateResolution.KeepSeparate,
                        "use-representative" => DuplicateResolution.UseRepresentative,
                        "forget-duplicate" => DuplicateResolution.ForgetDuplicate,
                        _ => (DuplicateResolution?)null,
                    };
                    if (string.IsNullOrWhiteSpace(discoveryId) || resolution is null)
                    {
                        return UsageError("source resolve-duplicate 需要 <条目 ID> keep-separate|use-representative|forget-duplicate。");
                    }

                    var resolved = await discovery.ResolveDuplicateAsync(discoveryId, resolution.Value).ConfigureAwait(false);
                    return resolved.IsSuccess ? 0 : WriteError(resolved.Error);
                }

            default:
                return UsageError("未知的 source 子命令：list|add|validate|relocate|remove|scan|catalog|import|forget-entry|resolve-duplicate");
        }
    }

    private static int? TryParseInt(string? value) =>
        int.TryParse(value, out var parsed) ? parsed : null;

    private async Task<int> ListInstancesAsync()
    {
        var instances = await _provider.GetRequiredService<IInstanceService>()
            .GetInstancesAsync()
            .ConfigureAwait(false);

        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(instances, EclJson.Indented));
            return 0;
        }

        if (instances.Count == 0)
        {
            Console.WriteLine("暂无实例。使用 instance create 创建。");
            return 0;
        }

        foreach (var instance in instances)
        {
            var lastPlayed = instance.LastPlayedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "从未启动";
            Console.WriteLine($"{instance.Id}");
            Console.WriteLine($"  {instance.Name} · {instance.VersionId} · {instance.Loader} · {lastPlayed}");
        }

        return 0;
    }

    private static void PrintDeletionPlan(InstanceDeletionPlan plan, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(plan, EclJson.Indented));
            return;
        }

        Console.WriteLine($"实例：{plan.InstanceName}（{plan.InstanceId}）");
        Console.WriteLine($"  启动器记录：{plan.RecordDirectory}");
        if (plan.Find(InstanceDeletionEntryKind.ManagedGameData) is { } managed)
        {
            Console.WriteLine($"  ECL 托管游戏目录：{managed.Path}（{(managed.Exists ? "存在" : "不存在")}）");
            Console.WriteLine("  默认删除托管数据；--keep-data 只移除记录并保留游戏数据。");
        }
        else if (plan.Find(InstanceDeletionEntryKind.ExternalGameData) is { } external)
        {
            Console.WriteLine($"  外部游戏目录：{external.Path}（只引用，不会删除）");
            if (plan.IsShared)
            {
                Console.WriteLine(
                    $"  共享引用：{string.Join("、", plan.SharedWith.Select(reference => $"{reference.Name}（{reference.Id}）"))}");
            }
        }
    }

    private async Task<int> LoaderCommandAsync(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase))
        {
            return UsageError("loader 支持 list。");
        }

        var gameVersion = _commandLine.GetValue("version");
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return UsageError("loader list 需要 --version <游戏版本>。");
        }

        gameVersion = gameVersion.Trim();
        var type = (_commandLine.GetValue("type") ?? "fabric").ToLowerInvariant();
        var catalog = _provider.GetRequiredService<ILoaderCatalog>();
        var json = _commandLine.HasFlag("json");

        switch (type)
        {
            case "fabric":
            case "forge":
            case "neoforge":
            case "cleanroom":
                {
                    var result = type switch
                    {
                        "fabric" => await catalog.GetFabricLoadersAsync(gameVersion).ConfigureAwait(false),
                        "forge" => await catalog.GetForgeVersionsAsync(gameVersion).ConfigureAwait(false),
                        "neoforge" => await catalog.GetNeoForgeVersionsAsync(gameVersion).ConfigureAwait(false),
                        _ => await catalog.GetCleanroomVersionsAsync(gameVersion).ConfigureAwait(false),
                    };

                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    if (json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(
                            result.Value!.Select(item => new
                            {
                                type,
                                gameVersion,
                                version = item.Version,
                                item.Stable,
                                releasedAt = item.ReleasedAt,
                            }),
                            EclJson.Indented));
                        return 0;
                    }

                    Console.WriteLine($"{type} 加载器版本（Minecraft {gameVersion}）：");
                    foreach (var item in result.Value!)
                    {
                        var stable = item.Stable ? "稳定" : "测试";
                        Console.WriteLine($"  {item.Version} · {FormatReleasedAt(item.ReleasedAt)} · {stable}");
                    }

                    if (result.Value!.Count == 0)
                    {
                        Console.WriteLine("  没有可用版本。");
                    }

                    return 0;
                }

            case "fabric-api":
                {
                    var result = await catalog.GetFabricApiVersionsAsync(gameVersion).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    if (json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(
                            result.Value!.Select(item => new
                            {
                                type,
                                gameVersion,
                                version = item.Version,
                                releasedAt = item.ReleasedAt,
                                item.FileName,
                                url = item.DownloadUrl,
                            }),
                            EclJson.Indented));
                        return 0;
                    }

                    Console.WriteLine($"Fabric API 版本（Minecraft {gameVersion}）：");
                    foreach (var item in result.Value!)
                    {
                        Console.WriteLine($"  {item.Version} · {FormatReleasedAt(item.ReleasedAt)} · {item.FileName}");
                    }

                    if (result.Value!.Count == 0)
                    {
                        Console.WriteLine("  没有可用版本。");
                    }

                    return 0;
                }

            case "optifine":
                {
                    var result = await catalog.GetOptiFineVersionsAsync(gameVersion).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    if (json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(
                            result.Value!.Select(item => new
                            {
                                type,
                                gameVersion,
                                version = item.Key,
                                releasedAt = item.ReleasedAt,
                                item.FileName,
                            }),
                            EclJson.Indented));
                        return 0;
                    }

                    Console.WriteLine($"OptiFine 版本（Minecraft {gameVersion}）：");
                    foreach (var item in result.Value!)
                    {
                        Console.WriteLine($"  {item.Key} · {FormatReleasedAt(item.ReleasedAt)} · {item.FileName}");
                    }

                    if (result.Value!.Count == 0)
                    {
                        Console.WriteLine("  没有可用版本。");
                    }

                    return 0;
                }

            default:
                return UsageError("--type 支持 fabric、forge、neoforge、cleanroom、fabric-api、optifine。");
        }
    }

    private static string FormatReleasedAt(DateTimeOffset? releasedAt) =>
        releasedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "更新时间未知";

    private async Task<int> InstallCommandAsync(string[] args)
    {
        var instanceId = args.ElementAtOrDefault(0);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return UsageError("install 需要实例 ID。");
        }

        if (await RequireManagedWorkspaceAsync().ConfigureAwait(false) is { } workspaceError)
        {
            return workspaceError;
        }

        var installService = _provider.GetRequiredService<IVersionInstallService>();
        var localizer = _provider.GetRequiredService<ILocalizer>();

        using var operations = TrackOperations();
        var result = await installService.InstallAsync(instanceId).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        var report = result.Value!;
        Console.WriteLine(localizer.Get("cli.install.success"));
        Console.WriteLine($"  Version   : {report.VersionId}");
        Console.WriteLine($"  Downloaded: {report.DownloadedFiles}");
        Console.WriteLine($"  Skipped   : {report.SkippedFiles}");
        Console.WriteLine($"  Bytes     : {report.Bytes}");
        Console.WriteLine($"  Duration  : {report.Duration.TotalSeconds:F1}s");
        if (report.Components is { Count: > 0 })
        {
            Console.WriteLine($"  Components: {string.Join(", ", report.Components)}");
        }

        return 0;
    }

    private async Task<int> LaunchCommandAsync(string[] args)
    {
        var instanceId = args.ElementAtOrDefault(0);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return UsageError("launch 需要实例 ID。");
        }

        if (await RequireManagedWorkspaceAsync().ConfigureAwait(false) is { } launchWorkspaceError)
        {
            return launchWorkspaceError;
        }

        var dryRun = _commandLine.HasFlag("dry-run");
        var localizer = _provider.GetRequiredService<ILocalizer>();

        if (!dryRun)
        {
            var eula = _provider.GetRequiredService<IEulaService>();
            if (!eula.HasAccepted)
            {
                if (!_commandLine.HasFlag("accept-eula"))
                {
                    Console.Error.WriteLine(localizer.Get("eula.prompt"));
                    return WriteError(new EclError("eula.required", localizer.Get("eula.cliRequired")));
                }

                Console.WriteLine(localizer.Get("eula.prompt"));
                var accepted = eula.Accept();
                if (!accepted.IsSuccess)
                {
                    return WriteError(accepted.Error);
                }

                Console.WriteLine(localizer.Get("eula.multiplayerNotice"));
                Console.WriteLine(localizer.Get("eula.accepted"));
            }
        }

        var launchService = _provider.GetRequiredService<ILaunchService>();
        var report = await launchService
            .LaunchAsync(
                instanceId,
                dryRun,
                _commandLine.HasFlag("accept-java-risk"),
                _commandLine.HasFlag("accept-security-risk"))
            .ConfigureAwait(false);

        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(report, EclJson.Indented));
            return report.Success ? 0 : 1;
        }

        PrintReport(report);
        return report.Success ? 0 : 1;
    }

    private void PrintReport(LaunchReport report)
    {
        var localizer = _provider.GetRequiredService<ILocalizer>();
        Console.WriteLine(report.Success
            ? localizer.Get("cli.launch.success")
            : localizer.Get("cli.launch.failed"));
        Console.WriteLine($"  DryRun  : {report.DryRun}");
        Console.WriteLine($"  Duration: {report.Duration.TotalMilliseconds:F0} ms");

        foreach (var step in report.Steps)
        {
            var status = localizer.Get($"launch.status.{step.Status.ToString().ToLowerInvariant()}");
            var title = localizer.Get(step.TitleKey);
            Console.WriteLine($"  [{status}] {title}：{step.Message} ({step.Duration.TotalMilliseconds:F0} ms)");
        }

        if (!string.IsNullOrWhiteSpace(report.CommandLine))
        {
            Console.WriteLine();
            Console.WriteLine("命令：");
            Console.WriteLine(SecretRedaction.CommandLine(report.CommandLine));
        }

        if (report.JavaPlan is { } java)
        {
            Console.WriteLine();
            Console.WriteLine(localizer.Get("cli.launch.javaTitle"));
            Console.WriteLine($"  {localizer.Get("cli.launch.javaPath")}: {java.ExecutablePath ?? "-"}");
            Console.WriteLine(
                $"  {localizer.Get("cli.launch.javaVersion")}: {java.Version ?? "-"} ({java.Architecture ?? "-"})");
            Console.WriteLine(
                $"  {localizer.Get("cli.launch.javaRequirement")}: {java.RequirementSummary ?? "-"}");
            Console.WriteLine(
                $"  {localizer.Get("cli.launch.javaReason")}: {java.SelectionReason} / {java.CompatibilityStatus}");
            if (java.IsExplicitOverride)
            {
                Console.WriteLine($"  {localizer.Get("cli.launch.javaPinned")}: true");
            }

            foreach (var candidate in java.EvaluatedCandidates.Where(candidate =>
                         !string.Equals(candidate.Status, "Selected", StringComparison.Ordinal)))
            {
                Console.WriteLine(
                    $"  {localizer.Get("cli.launch.javaRejected")}: {candidate.ExecutablePath} " +
                    $"[{candidate.Status}] {candidate.Detail}");
            }
        }
    }

    private int SettingsCommand(string[] args)
    {
        if (args.Length == 0 || string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase))
        {
            return ListSettings();
        }

        var settings = _provider.GetRequiredService<ISettingsService>();
        var localizer = _provider.GetRequiredService<ILocalizer>();
        var instanceId = _commandLine.GetValue("instance");

        if (instanceId is not null && _provider.GetRequiredService<IInstanceService>().GetAsync(instanceId).GetAwaiter().GetResult() is null)
        {
            return WriteError(new EclError("instance.not_found", $"实例不存在：{instanceId}"));
        }

        var subCommand = args[0].ToLowerInvariant();
        switch (subCommand)
        {
            case "get":
                {
                    var key = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        return UsageError("settings get 需要配置键。");
                    }

                    var value = settings.GetRawString(key, instanceId);
                    var source = settings.GetSource(key, instanceId);
                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            key,
                            value,
                            source = source.ToString().ToLowerInvariant(),
                            instanceId,
                        }, EclJson.Indented));
                        return 0;
                    }

                    Console.WriteLine($"{value}");
                    Console.WriteLine($"source: {localizer.Get($"settings.source.{source.ToString().ToLowerInvariant()}")}");
                    return 0;
                }

            case "set":
                {
                    var key = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(key) || args.Length < 3)
                    {
                        return UsageError("settings set 需要配置键与值。");
                    }

                    var value = args[2];
                    if (!settings.TrySetRaw(key, value, instanceId, out var error))
                    {
                        return WriteError(new EclError("settings.invalid", error ?? "配置值无效。"));
                    }

                    Console.WriteLine($"已设置 {key} = {value}");
                    return 0;
                }

            case "clear":
                {
                    var key = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        return UsageError("settings clear 需要配置键。");
                    }

                    if (!settings.TryClear(key, instanceId, out var error))
                    {
                        return WriteError(new EclError("settings.clear_failed", error ?? "清除失败。"));
                    }

                    Console.WriteLine($"已清除 {key}");
                    return 0;
                }

            default:
                return UsageError($"未知的 settings 子命令：{subCommand}");
        }
    }

    private int ListSettings()
    {
        var settings = _provider.GetRequiredService<ISettingsService>();
        var localizer = _provider.GetRequiredService<ILocalizer>();
        var instanceId = _commandLine.GetValue("instance");
        var scope = instanceId is null ? OptionScope.Global : OptionScope.Instance;
        var definitions = settings.GetDefinitions(scope)
            .Where(definition => !definition.IsHidden)
            .ToArray();

        if (_commandLine.HasFlag("json"))
        {
            var items = definitions.Select(definition => new
            {
                key = definition.Key,
                scope = definition.Scope.ToString().ToLowerInvariant(),
                value = settings.GetRawString(definition.Key, instanceId),
                source = settings.GetSource(definition.Key, instanceId).ToString().ToLowerInvariant(),
                requiresRestart = definition.RequiresRestart,
                kind = definition.Kind.ToString().ToLowerInvariant(),
            });

            Console.WriteLine(JsonSerializer.Serialize(items, EclJson.Indented));
            return 0;
        }

        if (definitions.Length == 0)
        {
            Console.WriteLine("当前作用域没有配置项。");
            return 0;
        }

        foreach (var definition in definitions)
        {
            var value = settings.GetRawString(definition.Key, instanceId);
            var source = settings.GetSource(definition.Key, instanceId);
            var sourceText = localizer.Get($"settings.source.{source.ToString().ToLowerInvariant()}");
            var restart = definition.RequiresRestart ? " [restart]" : string.Empty;
            Console.WriteLine($"{definition.Key} = {value}  [{sourceText}]{restart}");
        }

        return 0;
    }

    private async Task<int> UpdateCommandAsync(string[] args)
    {
        if (args.Length > 1 ||
            (args.Length == 1 && !string.Equals(args[0], "check", StringComparison.OrdinalIgnoreCase)))
        {
            return UsageError("update 支持 check。");
        }

        var settings = _provider.GetRequiredService<ISettingsService>();
        if (!settings.Get<bool>("launcher.checkUpdates"))
        {
            Console.WriteLine("更新检查已关闭（launcher.checkUpdates=false）。");
            return 0;
        }

        var channelValue = settings.Get<string>("launcher.updateChannel");
        var channel = UpdateChannels.TryParse(channelValue, out var parsedChannel)
            ? parsedChannel
            : UpdateChannel.Stable;

        var feedValue = _commandLine.GetValue("feed");
        if (string.IsNullOrWhiteSpace(feedValue))
        {
            feedValue = Environment.GetEnvironmentVariable("ECL_UPDATE_FEED");
        }

        if (string.IsNullOrWhiteSpace(feedValue))
        {
            feedValue = UpdateFeed.OfficialBaseAddress;
        }

        if (!Uri.TryCreate(feedValue, UriKind.Absolute, out var feed) ||
            feed.Scheme != Uri.UriSchemeHttps)
        {
            return WriteError(new EclError("update.insecure_feed", "更新源必须是 HTTPS 地址。"));
        }

        var trustPath = _commandLine.GetValue("trust") ??
                        Path.Combine(AppContext.BaseDirectory, "update-trust.json");
        var trust = await UpdateTrustStore.FromFileAsync(trustPath).ConfigureAwait(false);
        if (!trust.IsSuccess)
        {
            return WriteError(trust.Error);
        }

        using var http = _provider.GetRequiredService<IHttpClientProvider>().CreateUpdateClient();
        http.Timeout = TimeSpan.FromSeconds(30);
        var client = new UpdateClient(http, new UpdateSignatureVerifier(trust.Value!));
        var check = await client.CheckAsync(feed, channel).ConfigureAwait(false);
        if (!check.IsSuccess)
        {
            return WriteError(check.Error);
        }

        var manifest = check.Value!.Manifest;
        var current = await GetCurrentDeploymentVersionAsync().ConfigureAwait(false);
        var available = current is null || manifest.Version.CompareTo(current) > 0;
        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                channel = channel.ToApiValue(),
                current = current?.ToString(),
                available,
                version = manifest.Version.ToString(),
                package = manifest.Package.FileName,
                packageSize = manifest.Package.Size,
                manifest = check.Value.ManifestUri.ToString(),
            }, EclJson.Indented));
            return 0;
        }

        Console.WriteLine($"通道：{channel.ToApiValue()}");
        Console.WriteLine($"当前版本：{current?.ToString() ?? "未知"}");
        if (available)
        {
            Console.WriteLine($"发现新版本：{manifest.Version}");
            Console.WriteLine($"更新包：{UpdateFeed.GetPackageUri(check.Value.ManifestUri, manifest.Package)}");
            Console.WriteLine($"大小：{manifest.Package.Size} 字节");
        }
        else
        {
            Console.WriteLine("当前已是最新版本。");
        }

        return 0;
    }

    private async Task<ReleaseVersion?> GetCurrentDeploymentVersionAsync()
    {
        var installRoot = _commandLine.GetValue("install-root");
        if (!string.IsNullOrWhiteSpace(installRoot))
        {
            var current = await new UpdateLayout(installRoot).ReadCurrentAsync().ConfigureAwait(false);
            if (current.IsSuccess)
            {
                return current.Value!.ParsedVersion;
            }
        }

        var version = typeof(CliApplication).Assembly.GetName().Version;
        return version is null
            ? null
            : ReleaseVersion.Parse($"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}");
    }

    private async Task<int> JavaCommandAsync(string[] args)
    {
        if (args.Length == 0 || string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase))
        {
            return await ListJavaAsync().ConfigureAwait(false);
        }

        if (string.Equals(args[0], "install", StringComparison.OrdinalIgnoreCase))
        {
            return await InstallJavaAsync(args).ConfigureAwait(false);
        }

        if (string.Equals(args[0], "why", StringComparison.OrdinalIgnoreCase))
        {
            return await ExplainJavaAsync(args).ConfigureAwait(false);
        }

        return UsageError("java 支持 list、install 与 why。");
    }

    /// <summary>
    /// “Why this Java?”：展示有效要求、选择原因、固定/自动模式与被拒候选。
    /// 与 WPF 实例详情使用同一个 Core 选择结果，避免两套规则。
    /// </summary>
    private async Task<int> ExplainJavaAsync(string[] args)
    {
        var instanceId = args.ElementAtOrDefault(1);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return UsageError("java why 需要实例 ID。");
        }

        var instance = await _provider.GetRequiredService<IInstanceService>()
            .GetAsync(instanceId)
            .ConfigureAwait(false);
        if (instance is null)
        {
            return WriteError(new EclError("instance.not_found", $"实例不存在：{instanceId}"));
        }

        var version = await _provider.GetRequiredService<IVersionResolver>()
            .ResolveAsync(instance.VersionId)
            .ConfigureAwait(false);
        var selection = await _provider.GetRequiredService<IJavaSelectionService>()
            .ResolveAsync(instance, version.IsSuccess ? version.Value : null)
            .ConfigureAwait(false);
        var decision = selection.Decision;

        if (_commandLine.HasFlag("json"))
        {
            WriteJson(new
            {
                instance = new { instance.Id, instance.Name, instance.GameVersion },
                selection,
                decision,
                plan = selection.Plan,
            });
            return 0;
        }

        Console.WriteLine($"实例      : {instance.Name} ({instance.Id})");
        Console.WriteLine($"游戏版本  : {instance.GameVersion}");
        Console.WriteLine($"要求      : {selection.Requirement?.Describe() ?? decision?.Requirements?.Describe() ?? "未知"}");
        if (decision?.Requirements is { } requirements)
        {
            Console.WriteLine($"要求来源  : {requirements.Explain()}");
        }

        var runtime = selection.Runtime ?? decision?.Runtime;
        if (runtime is null)
        {
            Console.WriteLine("结果      : 没有可用的兼容 Java");
        }
        else
        {
            Console.WriteLine($"结果      : {runtime.Version?.Raw ?? "未知版本"} · {runtime.Vendor ?? "未知厂商"} · {runtime.ArchitectureLabel}");
            Console.WriteLine($"路径      : {runtime.ExecutablePath}");
        }

        Console.WriteLine($"选择方式  : {(selection.IsExplicitOverride ? "实例固定（不会被静默替换）" : "按全局优先级自动选择")}");
        Console.WriteLine($"选择原因  : {decision?.Explanation ?? selection.Plan?.SelectionReason ?? "未知"}");
        Console.WriteLine($"兼容状态  : {selection.Plan?.CompatibilityStatus ?? decision?.Reason.ToString() ?? "未知"}");
        if (decision?.RequiresRiskAcknowledgement == true)
        {
            Console.WriteLine($"风险确认  : 需要（{decision.RiskIdentity ?? "未知身份"}）");
        }

        if (selection.IsBlocked || decision?.IsBlocked == true)
        {
            Console.WriteLine($"已阻止    : {selection.BlockReason ?? decision?.Failure.ToString()}");
        }

        var rejected = decision?.RejectedCandidates ?? [];
        if (rejected.Count > 0)
        {
            Console.WriteLine("未选候选  :");
            foreach (var candidate in rejected)
            {
                Console.WriteLine(
                    $"  - {candidate.Runtime.Version?.Raw ?? "未知版本"} · {candidate.Runtime.ExecutablePath}");
                Console.WriteLine($"    {candidate.Status}: {candidate.Detail}");
            }
        }

        if (selection.Warnings.Count > 0)
        {
            Console.WriteLine("警告      :");
            foreach (var warning in selection.Warnings)
            {
                Console.WriteLine($"  ! {warning}");
            }
        }

        return selection.IsBlocked ? 1 : 0;
    }

    private async Task<int> ListJavaAsync()
    {
        var locator = _provider.GetRequiredService<IJavaLocator>();
        var runtimes = await locator.FindAllAsync().ConfigureAwait(false);
        var settings = _provider.GetRequiredService<ISettingsService>();
        var localizer = _provider.GetRequiredService<ILocalizer>();
        var configured = JavaSearchPath.Split(settings.Get<string>("java.defaultPath"));
        var explicitPriority = JavaSearchPath.Split(settings.Get<string>(JavaPriorityOrdering.SettingsKey));
        var priorityPaths = explicitPriority
            .Select(path => locator.FromPath(path))
            .Where(runtime => runtime is not null)
            .Select(runtime => runtime!)
            .ToArray();
        var candidates = priorityPaths
            .Concat(configured
                .Select(path => locator.FromPath(path))
                .Where(runtime => runtime is not null)
                .Select(runtime => runtime!)
                .Concat(runtimes))
            .GroupBy(runtime => runtime.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        var priority = JavaPriorityOrdering.Order(
            candidates,
            JavaPriorityOrdering.SelectSeed(explicitPriority, configured));

        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(priority.Runtimes, EclJson.Indented));
            return 0;
        }

        if (priority.Runtimes.Count == 0)
        {
            Console.WriteLine("未发现 Java 运行时。使用 java install <实例ID> 自动下载。");
            return 0;
        }

        for (var index = 0; index < priority.Runtimes.Count; index++)
        {
            var runtime = priority.Runtimes[index];
            var tag = index < priority.ConfiguredCount
                ? $" [{localizer.Get("java.manager.priorityTag")}]"
                : string.Empty;
            var support = runtime.IsKnown32Bit
                ? $" · {localizer.Get("java.manager.unsupported32")}"
                : runtime.ResolvedBitness == JavaBitness.Unknown
                    ? $" · {localizer.Get("java.manager.unknownArch")}"
                    : string.Empty;
            Console.WriteLine(
                $"{runtime.Version?.Raw ?? "未知版本"} · {runtime.Vendor ?? "未知厂商"} · " +
                $"{runtime.ArchitectureLabel}{support}{tag}");
            Console.WriteLine($"  home: {runtime.HomePath}");
            Console.WriteLine($"  exe : {runtime.ExecutablePath}");
        }

        return 0;
    }

    private async Task<int> InstallJavaAsync(string[] args)
    {
        var instanceId = args.ElementAtOrDefault(1);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return UsageError("java install 需要实例 ID。");
        }

        var instance = await _provider.GetRequiredService<IInstanceService>()
            .GetAsync(instanceId)
            .ConfigureAwait(false);

        if (instance is null)
        {
            return WriteError(new EclError("instance.not_found", $"实例不存在：{instanceId}"));
        }

        var version = await _provider.GetRequiredService<IVersionResolver>()
            .ResolveAsync(instance.VersionId)
            .ConfigureAwait(false);

        var localizer = _provider.GetRequiredService<ILocalizer>();
        if (!version.IsSuccess)
        {
            // 新建 Forge/Cleanroom 实例时版本 JSON 可能尚未写入；仍可按 GameVersion 推断 Java 要求。
            Console.WriteLine(localizer.Get("instances.java.usingGameVersion", instance.GameVersion));
        }

        var requirements = await _provider.GetRequiredService<IJavaSelectionService>()
            .ResolveRequirementsAsync(instance, version.IsSuccess ? version.Value : null)
            .ConfigureAwait(false);
        if (requirements.HasConflicts)
        {
            return WriteError(new EclError("java.requirements_conflict", requirements.Explain()));
        }

        if (requirements.IsUnknown)
        {
            Console.WriteLine(localizer.Get("instances.java.unknownRequirement", instance.GameVersion));
        }

        var requirement = requirements.ToRequirement();

        using var operations = TrackOperations();
        var result = await _provider.GetRequiredService<IJavaInstallService>()
            .EnsureAsync(requirement)
            .ConfigureAwait(false);

        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        var runtime = result.Value!;
        Console.WriteLine(localizer.Get("cli.java.success"));
        Console.WriteLine($"  Version: {runtime.Version?.Raw ?? "未知"}");
        Console.WriteLine($"  Home   : {runtime.HomePath}");
        Console.WriteLine($"  Exe    : {runtime.ExecutablePath}");
        return 0;
    }

    private async Task<int> AccountCommandAsync(string[] args)
    {
        if (args.Length == 0 || string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase))
        {
            return await ListAccountsAsync().ConfigureAwait(false);
        }

        var accounts = _provider.GetRequiredService<IAccountService>();
        var subCommand = args[0].ToLowerInvariant();

        switch (subCommand)
        {
            case "add-offline":
                {
                    var name = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        return UsageError("account add-offline 需要用户名。");
                    }

                    var result = await accounts.AddOfflineAsync(name, _commandLine.HasFlag("default")).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine($"已添加离线账户 {result.Value!.Name} ({result.Value.Uuid})");
                    return 0;
                }

            case "login-thirdparty":
                {
                    var servers = _provider.GetRequiredService<IAuthServerService>();
                    var serverArg = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(serverArg))
                    {
                        return UsageError("account login-thirdparty 需要认证服务器 ID 或地址。");
                    }

                    var username = _commandLine.GetValue("username");
                    if (string.IsNullOrWhiteSpace(username))
                    {
                        return UsageError("account login-thirdparty 需要 --username。");
                    }

                    var server = await servers.ResolveAsync(serverArg).ConfigureAwait(false);
                    if (!server.IsSuccess)
                    {
                        return WriteError(server.Error);
                    }

                    // 密码只用于本次认证：不回显、不写入日志、不持久化。
                    var password = ReadPassword(
                        $"请输入 {username} 在 {server.Value!.Name} 的密码（不会回显，也不会保存）：");
                    if (string.IsNullOrEmpty(password))
                    {
                        return WriteError(new EclError(
                            "auth.thirdparty_credentials_required",
                            "密码不能为空。"));
                    }

                    var signedIn = await accounts
                        .SignInThirdPartyAsync(
                            server.Value.Id,
                            username,
                            password,
                            _commandLine.HasFlag("default"))
                        .ConfigureAwait(false);
                    if (!signedIn.IsSuccess)
                    {
                        return WriteError(signedIn.Error);
                    }

                    Console.WriteLine($"第三方登录成功：{signedIn.Value!.Name}");
                    Console.WriteLine($"  UUID   : {signedIn.Value.Uuid}");
                    Console.WriteLine($"  服务器 : {server.Value.Name} ({server.Value.Id})");
                    return 0;
                }

            case "login-microsoft":
                {
                    var sessions = _provider.GetRequiredService<IMicrosoftLoginSessionService>();
                    var clientId = MicrosoftClientIdentity.DefaultClientId;

                    // 仅供实机验证的诊断入口：必须由用户主动触发，不会在启动时自动登录。
                    Console.WriteLine($"Microsoft Client ID: {clientId}");
                    Console.WriteLine("按回车后 ECL 将打开系统默认浏览器；请在浏览器中自行完成 Microsoft 登录（按 Ctrl+C 可取消）。");
                    Console.ReadLine();

                    var started = sessions.BeginSignIn(
                        new MicrosoftAuthenticationOptions { ClientId = clientId },
                        OpenBrowserAsync);
                    if (!started.IsSuccess)
                    {
                        return WriteError(started.Error);
                    }

                    using var session = started.Value!;
                    ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
                    {
                        // 第一次 Ctrl+C 只取消登录并保留进程；若会话已结束仍未退出，则交回默认的强制退出行为。
                        eventArgs.Cancel = session.Terminate(MicrosoftLoginStopReason.UserCancelled);
                    };
                    Console.CancelKeyPress += cancelHandler;

                    MicrosoftLoginOutcome outcome;
                    try
                    {
                        outcome = await session.Completion.ConfigureAwait(false);
                    }
                    finally
                    {
                        Console.CancelKeyPress -= cancelHandler;
                    }

                    if (!session.TryCommit() || outcome.Account is null)
                    {
                        return WriteError(MapMicrosoftLoginFailure(outcome));
                    }

                    var added = await accounts
                        .AddAsync(outcome.Account, _commandLine.HasFlag("default"))
                        .ConfigureAwait(false);
                    if (!added.IsSuccess)
                    {
                        return WriteError(added.Error);
                    }

                    Console.WriteLine($"Microsoft 账户登录成功：{added.Value!.Name}");
                    Console.WriteLine($"  Minecraft UUID: {added.Value.Uuid}");
                    Console.WriteLine($"  ECL 账户 ID   : {added.Value.Id}");
                    return 0;
                }

            case "refresh":
                {
                    var clientId = MicrosoftClientIdentity.DefaultClientId;

                    var accountId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(accountId))
                    {
                        var defaultAccount = await accounts.GetDefaultAccountAsync().ConfigureAwait(false);
                        if (defaultAccount is null)
                        {
                            return WriteError(new EclError("account.not_found", "没有可刷新的默认账户。"));
                        }

                        accountId = defaultAccount.Id;
                    }

                    Console.WriteLine($"静默刷新账户 {accountId}（不会打开浏览器）…");
                    var refreshed = await accounts
                        .RefreshAsync(accountId, new MicrosoftAuthenticationOptions { ClientId = clientId })
                        .ConfigureAwait(false);
                    if (!refreshed.IsSuccess)
                    {
                        return WriteError(refreshed.Error);
                    }

                    Console.WriteLine($"刷新成功：{refreshed.Value!.Name}");
                    if (refreshed.Value.MinecraftTokenExpiresAt is { } expiresAt)
                    {
                        Console.WriteLine($"  Minecraft token 有效期至：{expiresAt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}");
                    }

                    return 0;
                }

            case "remove":
                {
                    var accountId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(accountId))
                    {
                        return UsageError("account remove 需要账户 ID。");
                    }

                    var result = await accounts.RemoveAsync(accountId).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine($"已删除账户 {accountId}");
                    return 0;
                }

            case "default":
                {
                    var accountId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(accountId))
                    {
                        return UsageError("account default 需要账户 ID。");
                    }

                    var result = await accounts.SetDefaultAsync(accountId).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine($"已将 {accountId} 设为默认账户");
                    return 0;
                }

            default:
                return UsageError($"未知的 account 子命令：{subCommand}");
        }
    }

    private async Task<int> ListAccountsAsync()
    {
        var accounts = _provider.GetRequiredService<IAccountService>();
        var servers = _provider.GetRequiredService<IAuthServerService>();
        var list = await accounts.GetAccountsAsync().ConfigureAwait(false);
        var defaultAccount = await accounts.GetDefaultAccountAsync().ConfigureAwait(false);
        var serverById = (await servers.GetServersAsync().ConfigureAwait(false))
            .ToDictionary(server => server.Id, StringComparer.Ordinal);

        string DescribeServer(Account account) =>
            account.AuthServerId is { Length: > 0 } id
                ? serverById.TryGetValue(id, out var server) ? server.Name : id
                : string.Empty;

        if (_commandLine.HasFlag("json"))
        {
            var items = list.Select(account => new
            {
                account.Id,
                type = account.Type.ToString().ToLowerInvariant(),
                account.Name,
                account.Uuid,
                account.AuthServerId,
                authServer = DescribeServer(account),
                isDefault = account.Id == defaultAccount?.Id,
            });
            Console.WriteLine(JsonSerializer.Serialize(items, EclJson.Indented));
            return 0;
        }

        if (list.Count == 0)
        {
            Console.WriteLine("暂无账户。使用 account add-offline 添加。");
            return 0;
        }

        foreach (var account in list)
        {
            var marker = account.Id == defaultAccount?.Id ? "*" : " ";
            var server = DescribeServer(account);
            var suffix = server.Length > 0 ? $"  @{server}" : string.Empty;
            Console.WriteLine($"{marker} {account.Id}  {account.Name}  {account.Type}  {account.Uuid}{suffix}");
        }

        return 0;
    }

    private async Task<int> AuthServerCommandAsync(string[] args)
    {
        var servers = _provider.GetRequiredService<IAuthServerService>();

        if (args.Length == 0 || string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase))
        {
            var list = await servers.GetServersAsync().ConfigureAwait(false);
            if (_commandLine.HasFlag("json"))
            {
                Console.WriteLine(JsonSerializer.Serialize(list, EclJson.Indented));
                return 0;
            }

            if (list.Count == 0)
            {
                Console.WriteLine("暂无认证服务器。使用 authserver add <地址> 添加。");
                return 0;
            }

            foreach (var server in list)
            {
                Console.WriteLine($"{server.Id}  {server.Name}  {server.Url}");
            }

            return 0;
        }

        switch (args[0].ToLowerInvariant())
        {
            case "add":
                {
                    var url = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        return UsageError("authserver add 需要认证服务器 API 根地址。");
                    }

                    var registerUrl = _commandLine.GetValue("register");
                    var added = await servers.AddAsync(url, registerUrl).ConfigureAwait(false);
                    if (!added.IsSuccess)
                    {
                        return WriteError(added.Error);
                    }

                    Console.WriteLine($"已添加认证服务器 {added.Value!.Name}");
                    Console.WriteLine($"  ID  : {added.Value.Id}");
                    Console.WriteLine($"  API : {added.Value.Url}");
                    if (!string.IsNullOrWhiteSpace(added.Value.RegisterUrl))
                    {
                        Console.WriteLine($"  注册: {added.Value.RegisterUrl}");
                    }

                    return 0;
                }

            case "update":
                {
                    var id = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        return UsageError("authserver update 需要认证服务器 ID。");
                    }

                    var url = _commandLine.GetValue("url");
                    var registerUrl = _commandLine.GetValue("register");
                    var updated = await servers.UpdateAsync(id, url, registerUrl).ConfigureAwait(false);
                    if (!updated.IsSuccess)
                    {
                        return WriteError(updated.Error);
                    }

                    Console.WriteLine($"已更新认证服务器 {updated.Value!.Name}");
                    Console.WriteLine($"  API : {updated.Value.Url}");
                    Console.WriteLine($"  注册: {updated.Value.RegisterUrl ?? "(未设置)"}");
                    return 0;
                }

            case "remove":
                {
                    var id = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        return UsageError("authserver remove 需要认证服务器 ID。");
                    }

                    var removed = await servers.RemoveAsync(id).ConfigureAwait(false);
                    if (!removed.IsSuccess)
                    {
                        return WriteError(removed.Error);
                    }

                    Console.WriteLine($"已删除认证服务器 {id}");
                    return 0;
                }

            default:
                return UsageError($"未知的 authserver 子命令：{args[0]}");
        }
    }

    private async Task<int> ModCommandAsync(string[] args)
    {
        if (args.Length == 0)
        {
            return UsageError("mod 支持 list、check、enable、disable、enable-all、disable-all、import、delete。");
        }

        var subCommand = args[0].ToLowerInvariant();
        var instanceId = args.ElementAtOrDefault(1);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return UsageError($"mod {subCommand} 需要实例 ID。");
        }

        var service = _provider.GetRequiredService<IModService>();
        var localizer = _provider.GetRequiredService<ILocalizer>();

        switch (subCommand)
        {
            case "list":
                {
                    var result = await service.ScanAsync(instanceId).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var report = result.Value!;
                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(report, EclJson.Indented));
                        return 0;
                    }

                    Console.WriteLine(
                        $"实例 {instanceId}：{report.EnabledCount} 启用 / {report.DisabledCount} 禁用 / {report.IssueCount} 个问题");
                    foreach (var mod in report.Mods)
                    {
                        var name = mod.Metadata?.Name ?? mod.FileName;
                        var id = mod.Metadata?.ModId ?? "?";
                        var version = mod.Metadata?.Version ?? "?";
                        Console.WriteLine($"  [{(mod.Enabled ? "启用" : "禁用")}] {name} ({id} {version})");
                        Console.WriteLine($"         file: {mod.FileName}");
                        foreach (var issue in mod.Issues)
                        {
                            Console.WriteLine($"         ! {DescribeModIssue(issue, localizer)}");
                        }
                    }

                    return 0;
                }

            case "check":
                {
                    var result = await service.ScanAsync(instanceId).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var report = result.Value!;
                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(report, EclJson.Indented));
                        return report.IssueCount == 0 ? 0 : 1;
                    }

                    if (report.IssueCount == 0)
                    {
                        Console.WriteLine("未发现 Mod 依赖、冲突或重复问题。");
                        return 0;
                    }

                    foreach (var issue in report.Issues)
                    {
                        Console.WriteLine($"{issue.FileName}: {DescribeModIssue(issue, localizer)}");
                    }

                    return 1;
                }

            case "enable":
            case "disable":
                {
                    var fileName = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        return UsageError($"mod {subCommand} 需要 Mod 文件名。");
                    }

                    var result = await service
                        .SetEnabledAsync(instanceId, fileName, subCommand == "enable")
                        .ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine($"已{(subCommand == "enable" ? "启用" : "禁用")} {fileName}");
                    return 0;
                }

            case "enable-all":
            case "disable-all":
                {
                    var result = await service
                        .SetAllEnabledAsync(instanceId, subCommand == "enable-all")
                        .ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var batch = result.Value!;
                    Console.WriteLine($"已处理 {batch.Succeeded} 个 Mod。");
                    foreach (var error in batch.Errors)
                    {
                        Console.WriteLine($"  ! {error}");
                    }

                    return batch.Errors.Count == 0 ? 0 : 1;
                }

            case "import":
                {
                    var paths = args.Skip(2).ToArray();
                    if (paths.Length == 0)
                    {
                        return UsageError("mod import 需要至少一个 .jar 文件。");
                    }

                    var result = await service.ImportAsync(instanceId, paths).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var batch = result.Value!;
                    Console.WriteLine($"已导入 {batch.Succeeded} 个 Mod。");
                    foreach (var error in batch.Errors)
                    {
                        Console.WriteLine($"  ! {error}");
                    }

                    return batch.Errors.Count == 0 ? 0 : 1;
                }

            case "delete":
                {
                    var fileName = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        return UsageError("mod delete 需要 Mod 文件名。");
                    }

                    var result = await service.DeleteAsync(instanceId, fileName).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine($"已删除 {fileName}");
                    return 0;
                }

            default:
                return UsageError($"不支持的 mod 子命令：{subCommand}");
        }
    }

    private async Task<int> ModpackCommandAsync(string[] args)
    {
        if (args.Length < 3)
        {
            return UsageError("modpack 支持 import <实例ID> <整合包> 与 export <实例ID> <输出路径>。");
        }

        var subCommand = args[0].ToLowerInvariant();
        var instanceId = args[1];
        var path = args[2];
        var service = _provider.GetRequiredService<IModpackService>();

        if (subCommand == "import")
        {
            if (await RequireManagedWorkspaceAsync().ConfigureAwait(false) is { } workspaceError)
            {
                return workspaceError;
            }

            using var operations = TrackOperations();
            var result = await service.ImportAsync(instanceId, path).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return WriteError(result.Error);
            }

            var report = result.Value!;
            Console.WriteLine($"已导入整合包 {report.Name} {report.Version}");
            Console.WriteLine($"  Downloaded: {report.DownloadedFiles}");
            Console.WriteLine($"  Skipped   : {report.SkippedFiles}");
            Console.WriteLine($"  Overrides : {report.OverrideFiles}");
            foreach (var warning in report.Warnings)
            {
                Console.WriteLine($"  ! {warning}");
            }

            return 0;
        }

        if (subCommand == "export")
        {
            var result = await service.ExportAsync(instanceId, path).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return WriteError(result.Error);
            }

            Console.WriteLine($"已导出整合包到 {result.Value!.OutputPath}（{result.Value.Files} 个文件）");
            return 0;
        }

        return UsageError($"不支持的 modpack 子命令：{subCommand}");
    }

    private async Task<int> CurseForgeCommandAsync(string[] args)
    {
        var subCommand = args.Length == 0 ? "status" : args[0].ToLowerInvariant();
        var service = _provider.GetRequiredService<ICurseForgeService>();

        switch (subCommand)
        {
            case "status":
                return await CurseForgeStatusAsync(service).ConfigureAwait(false);
            case "search":
                return await CurseForgeSearchAsync(service, args).ConfigureAwait(false);
            case "files":
                return await CurseForgeFilesAsync(args).ConfigureAwait(false);
            case "install":
                return await CurseForgeInstallAsync(service, args).ConfigureAwait(false);
            default:
                return UsageError($"不支持的 curseforge 子命令：{subCommand}");
        }
    }

    private async Task<int> CurseForgeStatusAsync(ICurseForgeService service)
    {
        var status = service.Status;
        var endpoint = CurseForgeClient.BaseAddress + CurseForgeClient.ApiVersionPath;
        var checkResult = (Result<CurseForgeSearchResult>?)null;
        if (_commandLine.HasFlag("check"))
        {
            checkResult = await service
                .SearchAsync(new CurseForgeSearchQuery { PageSize = 1 })
                .ConfigureAwait(false);
        }

        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                configured = status.IsConfigured,
                source = status.Source.ToString().ToLowerInvariant(),
                endpoint,
                checkedApi = checkResult.HasValue,
                checkSucceeded = checkResult?.IsSuccess,
                checkError = checkResult?.Error?.Message,
            }, EclJson.Indented));
            return checkResult is not { } check || check.IsSuccess ? 0 : 1;
        }

        Console.WriteLine("CurseForge API：通过 ECL 代理访问");
        Console.WriteLine($"  端点：{endpoint}");
        if (checkResult is null)
        {
            return 0;
        }

        if (!checkResult.Value.IsSuccess)
        {
            return WriteError(checkResult.Value.Error);
        }

        Console.WriteLine("  API 连通性：正常");
        return 0;
    }

    private async Task<int> CurseForgeSearchAsync(ICurseForgeService service, string[] args)
    {
        if (!TryGetCurseForgeLoader(out var loader))
        {
            return UsageError("--loader 支持 fabric、forge、neoforge、quilt 或 any。");
        }

        var query = args.ElementAtOrDefault(1) ?? string.Empty;
        var gameVersion = _commandLine.GetValue("game-version") ?? _commandLine.GetValue("version");
        var pageSize = Math.Clamp(GetIntOption("page-size", 20), 1, 50);
        var index = Math.Max(0, GetIntOption("index", 0));

        var result = await service.SearchAsync(
                new CurseForgeSearchQuery
                {
                    SearchFilter = query,
                    GameVersion = gameVersion,
                    Loader = loader,
                    Index = index,
                    PageSize = pageSize,
                })
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        var search = result.Value!;
        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                totalCount = search.TotalCount,
                index = search.Index,
                pageSize = search.PageSize,
                mods = search.Mods.Select(mod => new
                {
                    mod.Id,
                    mod.Slug,
                    mod.Name,
                    mod.Summary,
                    mod.DownloadCount,
                    mod.DateModified,
                    mod.WebsiteUrl,
                }),
            }, EclJson.Indented));
            return 0;
        }

        Console.WriteLine($"CurseForge 搜索结果：{search.TotalCount} 个（显示 {search.Mods.Count} 个）");
        foreach (var mod in search.Mods)
        {
            Console.WriteLine($"  {mod.Id}  {mod.Slug}  {mod.Name}");
            Console.WriteLine($"        下载 {mod.DownloadCount:N0} · {FormatReleasedAt(mod.DateModified)}");
        }

        if (search.Mods.Count == 0)
        {
            Console.WriteLine("  没有匹配的 Mod。");
        }

        return 0;
    }

    private async Task<int> CurseForgeFilesAsync(string[] args)
    {
        var reference = args.ElementAtOrDefault(1);
        if (string.IsNullOrWhiteSpace(reference))
        {
            return UsageError("curseforge files 需要项目 ID 或 slug。");
        }

        if (!TryGetCurseForgeLoader(out var loader))
        {
            return UsageError("--loader 支持 fabric、forge、neoforge、quilt 或 any。");
        }

        var client = _provider.GetRequiredService<ICurseForgeClient>();
        var modResult = await ResolveCurseForgeModAsync(client, reference).ConfigureAwait(false);
        if (!modResult.IsSuccess)
        {
            return WriteError(modResult.Error);
        }

        var gameVersion = _commandLine.GetValue("game-version") ?? _commandLine.GetValue("version");
        var pageSize = Math.Clamp(GetIntOption("page-size", 20), 1, 50);
        var filesResult = await client
            .GetFilesForModAsync(modResult.Value!.Id, gameVersion, loader, pageSize)
            .ConfigureAwait(false);
        if (!filesResult.IsSuccess)
        {
            return WriteError(filesResult.Error);
        }

        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(filesResult.Value, EclJson.Indented));
            return 0;
        }

        Console.WriteLine($"{modResult.Value!.Name} 的文件：");
        foreach (var file in filesResult.Value!)
        {
            Console.WriteLine($"  {file.Id}  {file.FileName}");
            Console.WriteLine(
                $"        {FormatCurseForgeReleaseType(file.ReleaseType)} · {FormatReleasedAt(file.FileDate)} · {file.FileLength / 1024} KB");
            Console.WriteLine($"        {string.Join(", ", file.GameVersions)}");
        }

        return 0;
    }

    private async Task<int> CurseForgeInstallAsync(ICurseForgeService service, string[] args)
    {
        var instanceId = args.ElementAtOrDefault(1);
        var reference = args.ElementAtOrDefault(2);
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(reference))
        {
            return UsageError("curseforge install 需要实例 ID 与项目 ID/slug/链接。");
        }

        int? fileId = int.TryParse(_commandLine.GetValue("file-id"), out var parsedFileId) && parsedFileId > 0
            ? parsedFileId
            : null;

        using var operations = TrackOperations();
        var result = await service
            .InstallAsync(
                instanceId,
                reference,
                fileId,
                includeDependencies: !_commandLine.HasFlag("no-dependencies"))
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        var report = result.Value!;
        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(report, EclJson.Indented));
            return 0;
        }

        Console.WriteLine($"已安装 {report.ModName}（项目 {report.ProjectId}，文件 {report.FileId}）");
        foreach (var file in report.InstalledFiles)
        {
            Console.WriteLine($"  + {file}");
        }

        foreach (var warning in report.Warnings)
        {
            Console.WriteLine($"  ! {warning}");
        }

        return 0;
    }

    private static async Task<Result<CurseForgeMod>> ResolveCurseForgeModAsync(
        ICurseForgeClient client,
        string reference)
    {
        if (int.TryParse(reference, out var modId) && modId > 0)
        {
            return await client.GetModAsync(modId).ConfigureAwait(false);
        }

        var bySlug = await client.FindModBySlugAsync(reference).ConfigureAwait(false);
        if (!bySlug.IsSuccess)
        {
            return Result<CurseForgeMod>.Fail(bySlug.Error!);
        }

        return bySlug.Value is null
            ? Result<CurseForgeMod>.Fail("curseforge.mod_not_found", $"没有找到 CurseForge 项目：{reference}")
            : Result<CurseForgeMod>.Ok(bySlug.Value);
    }

    private bool TryGetCurseForgeLoader(out CurseForgeModLoader? loader)
    {
        loader = null;
        var text = _commandLine.GetValue("loader");
        if (string.IsNullOrWhiteSpace(text) || string.Equals(text, "any", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!CurseForgeLoaders.TryParse(text, out var parsed))
        {
            return false;
        }

        loader = parsed;
        return true;
    }

    private int GetIntOption(string name, int fallback) =>
        int.TryParse(_commandLine.GetValue(name), out var value) ? value : fallback;

    private static string FormatCurseForgeReleaseType(int releaseType) => releaseType switch
    {
        1 => "Release",
        2 => "Beta",
        3 => "Alpha",
        _ => "Unknown",
    };

    private async Task<int> PackCommandAsync(string[] args)
    {
        if (args.Length < 2)
        {
            return UsageError("pack 支持 list、enable、disable、import、delete。");
        }

        var subCommand = args[0].ToLowerInvariant();
        var instanceId = args[1];
        var kind = ParseContentPackKind(_commandLine.GetValue("type"));
        var service = _provider.GetRequiredService<IContentPackService>();

        if (subCommand == "list")
        {
            var result = await service.ListAsync(instanceId, kind).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return WriteError(result.Error);
            }

            var list = result.Value!;
            if (_commandLine.HasFlag("json"))
            {
                Console.WriteLine(JsonSerializer.Serialize(list, EclJson.Indented));
                return 0;
            }

            if (list.Packs.Count == 0)
            {
                Console.WriteLine("没有找到资源包/光影包。");
            }
            else
            {
                Console.WriteLine($"{list.EnabledCount} 启用 / {list.Packs.Count} 个");
                foreach (var entry in list.Packs)
                {
                    Console.WriteLine(
                        $"  [{(entry.Enabled ? "启用" : "禁用")}] {entry.FileName}" +
                        (entry.Incompatible ? "（已确认不兼容）" : string.Empty));
                    Console.WriteLine($"         name: {entry.Name}");
                    if (entry.PackFormat is not null)
                    {
                        Console.WriteLine($"         pack format: {entry.PackFormat}");
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(list.Warning))
            {
                Console.WriteLine($"! {list.Warning}");
            }

            foreach (var entry in list.MissingEntries)
            {
                Console.WriteLine($"! 已启用但文件缺失：{entry}");
            }

            foreach (var entry in list.UnmanagedEntries)
            {
                Console.WriteLine($"! options.txt 中的未识别条目：{entry}");
            }

            foreach (var entry in list.DuplicateEntries)
            {
                Console.WriteLine($"! options.txt 中的重复条目：{entry}");
            }

            return 0;
        }

        if (subCommand is "enable" or "disable")
        {
            var fileName = args.ElementAtOrDefault(2);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return UsageError($"pack {subCommand} 需要文件名。");
            }

            var enabled = subCommand == "enable";
            var result = await service
                .SetEnabledAsync(instanceId, kind, fileName, enabled)
                .ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return WriteError(result.Error);
            }

            Console.WriteLine($"已{(enabled ? "启用" : "禁用")} {fileName}");
            return 0;
        }

        if (subCommand == "import")
        {
            var source = args.ElementAtOrDefault(2);
            if (string.IsNullOrWhiteSpace(source))
            {
                return UsageError("pack import 需要 .zip 文件。");
            }

            var result = await service.ImportAsync(instanceId, kind, source).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return WriteError(result.Error);
            }

            Console.WriteLine($"已导入 {result.Value!.FileName}");
            return 0;
        }

        if (subCommand == "delete")
        {
            var fileName = args.ElementAtOrDefault(2);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return UsageError("pack delete 需要文件名。");
            }

            var result = await service.DeleteAsync(instanceId, kind, fileName).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return WriteError(result.Error);
            }

            Console.WriteLine($"已删除 {fileName}");
            return 0;
        }

        return UsageError($"不支持的 pack 子命令：{subCommand}");
    }

    private async Task<int> EngineCommandAsync(string[] args)
    {
        if (args.Length == 0)
        {
            return UsageError("engine 支持 inventory、snapshot、verify、transactions、clone、relocate。");
        }

        var sub = args[0].ToLowerInvariant();
        switch (sub)
        {
            case "inventory":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        return UsageError("engine inventory <实例ID> [--no-deep] [--no-icons] [--json]");
                    }

                    var options = new InventoryScanOptions(
                        IncludeIcons: !_commandLine.HasFlag("no-icons"),
                        IncludeDeepAnalysis: !_commandLine.HasFlag("no-deep"));
                    var result = await _provider.GetRequiredService<IInstanceInventoryService>()
                        .ScanAsync(instanceId, options)
                        .ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(result.Value, EclJson.Indented));
                        return 0;
                    }

                    var inventory = result.Value!;
                    Console.WriteLine($"实例 {inventory.InstanceId} · Minecraft {inventory.MinecraftVersion} · {inventory.Loader}");
                    Console.WriteLine(
                        $"文件 {inventory.Totals.Files} · 目录 {inventory.Totals.Directories} · 大小 {FormatBytes(inventory.Totals.TotalBytes)} · 扫描 {inventory.ScannedAt:O}");
                    Console.WriteLine(
                        $"模组 {inventory.Totals.Mods}（启用 {inventory.Totals.EnabledMods}） · 资源包 {inventory.Totals.ResourcePacks} · 光影 {inventory.Totals.ShaderPacks} · 世界 {inventory.Totals.Worlds} · 崩溃报告 {inventory.Totals.CrashReports}");
                    foreach (var resource in inventory.Resources)
                    {
                        var icon = string.IsNullOrWhiteSpace(resource.IconCachePath) ? string.Empty : " [icon]";
                        var deps = resource.Dependencies.Count(item => item.State == DependencyState.Missing);
                        var depText = deps > 0 ? $" · 缺依赖 {deps}" : string.Empty;
                        Console.WriteLine(
                            $"  [{resource.Kind}] {resource.RelativePath}{icon} · {resource.Enablement} · MC {resource.MinecraftCompatibility} / Loader {resource.LoaderCompatibility}{depText}");
                    }

                    foreach (var warning in inventory.Warnings)
                    {
                        Console.WriteLine($"  ! {warning}");
                    }

                    return 0;
                }

            case "snapshot":
                {
                    var action = args.ElementAtOrDefault(1)?.ToLowerInvariant();
                    var instanceId = args.ElementAtOrDefault(2);
                    if (action is "groups" or "prune")
                    {
                        var maintenance = _provider.GetRequiredService<ISnapshotMaintenanceService>();
                        if (action == "groups")
                        {
                            var groups = await maintenance.ListGroupsAsync().ConfigureAwait(false);
                            if (!groups.IsSuccess)
                            {
                                return WriteError(groups.Error);
                            }

                            if (_commandLine.HasFlag("json"))
                            {
                                Console.WriteLine(JsonSerializer.Serialize(groups.Value, EclJson.Indented));
                                return 0;
                            }

                            if (groups.Value!.Count == 0)
                            {
                                Console.WriteLine("没有快照组。");
                                return 0;
                            }

                            foreach (var group in groups.Value)
                            {
                                Console.WriteLine(
                                    $"  {group.InstanceId} · {group.InstanceName ?? "(实例已删除)"} · {group.SnapshotCount} 个快照 · {FormatBytes(group.TotalBytes)}{(group.Orphaned ? " · 孤儿组" : string.Empty)}");
                            }

                            return 0;
                        }

                        var graceMinutes = int.TryParse(_commandLine.GetValue("grace-minutes"), out var minutes)
                            ? Math.Max(0, minutes)
                            : 60;
                        var pruned = await maintenance.PruneOrphansAsync(new SnapshotPruneOptions(
                                GracePeriod: TimeSpan.FromMinutes(graceMinutes),
                                DryRun: _commandLine.HasFlag("dry-run")))
                            .ConfigureAwait(false);
                        if (!pruned.IsSuccess)
                        {
                            return WriteError(pruned.Error);
                        }

                        var result = pruned.Value!;
                        Console.WriteLine(
                            $"{(result.DeletedObjects == 0 ? "没有可回收对象" : $"回收 {result.DeletedObjects} 个对象")} · {FormatBytes(result.FreedBytes)}{(result.RetainedObjects > 0 ? $" · 保留 {result.RetainedObjects}" : string.Empty)}");
                        foreach (var note in result.Notes)
                        {
                            Console.WriteLine($"  ! {note}");
                        }

                        return 0;
                    }

                    if (string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(instanceId))
                    {
                        return UsageError("engine snapshot <list|create|verify|restore|delete|diff|groups|prune> <实例ID> [快照ID] [--scope full|environment|world] [--world <名称>]");
                    }

                    var snapshots = _provider.GetRequiredService<IInstanceSnapshotService>();
                    switch (action)
                    {
                        case "list":
                            {
                                var list = await snapshots.ListAsync(instanceId).ConfigureAwait(false);
                                if (!list.IsSuccess)
                                {
                                    return WriteError(list.Error);
                                }

                                if (_commandLine.HasFlag("json"))
                                {
                                    Console.WriteLine(JsonSerializer.Serialize(list.Value, EclJson.Indented));
                                    return 0;
                                }

                                if (list.Value!.Count == 0)
                                {
                                    Console.WriteLine("没有用户快照。");
                                    return 0;
                                }

                                foreach (var snapshot in list.Value)
                                {
                                    Console.WriteLine(
                                        $"  {snapshot.SnapshotId} · {snapshot.Scope} · {snapshot.Status} · {snapshot.FileCount} 文件 · {FormatBytes(snapshot.TotalBytes)} · {snapshot.CreatedAt:O}");
                                }

                                return 0;
                            }

                        case "create":
                            {
                                var scope = (_commandLine.GetValue("scope") ?? "full").ToLowerInvariant() switch
                                {
                                    "environment" => SnapshotScope.Environment,
                                    "world" => SnapshotScope.World,
                                    _ => SnapshotScope.Full,
                                };
                                var created = await snapshots.CreateAsync(
                                        instanceId,
                                        new SnapshotCreateOptions(
                                            scope,
                                            _commandLine.GetValue("world"),
                                            AllowRunningWorld: _commandLine.HasFlag("allow-running"),
                                            AllowRunningInstance: _commandLine.HasFlag("allow-running")))
                                    .ConfigureAwait(false);
                                if (!created.IsSuccess)
                                {
                                    return WriteError(created.Error);
                                }

                                Console.WriteLine(
                                    $"已创建快照 {created.Value!.SnapshotId}（{created.Value.Status}，{created.Value.FileCount} 文件，{FormatBytes(created.Value.TotalBytes)}）。");
                                if (created.Value.Status != SnapshotStatus.Complete)
                                {
                                    Console.WriteLine("快照不完整，不会被用于恢复。");
                                }

                                return 0;
                            }

                        case "verify":
                            {
                                var snapshotId = args.ElementAtOrDefault(3);
                                if (string.IsNullOrWhiteSpace(snapshotId))
                                {
                                    return UsageError("engine snapshot verify <实例ID> <快照ID>");
                                }

                                var verification = await snapshots.VerifyAsync(instanceId, snapshotId).ConfigureAwait(false);
                                if (!verification.IsSuccess)
                                {
                                    return WriteError(verification.Error);
                                }

                                if (_commandLine.HasFlag("json"))
                                {
                                    Console.WriteLine(JsonSerializer.Serialize(verification.Value, EclJson.Indented));
                                    return 0;
                                }

                                Console.WriteLine(
                                    verification.Value!.IsValid
                                        ? $"快照 {snapshotId} 完整，已验证 {verification.Value.VerifiedObjects} 个对象。"
                                        : $"快照 {snapshotId} 不可用：缺失 {verification.Value.MissingObjects}，损坏 {verification.Value.CorruptObjects}。");
                                foreach (var problem in verification.Value.Problems)
                                {
                                    Console.WriteLine($"  ! {problem}");
                                }

                                return verification.Value.IsValid ? 0 : 1;
                            }

                        case "restore":
                            {
                                var snapshotId = args.ElementAtOrDefault(3);
                                if (string.IsNullOrWhiteSpace(snapshotId))
                                {
                                    return UsageError(
                                        "engine snapshot restore <实例ID> <快照ID> [--keep-extra] [--no-safety] [--allow-running] [--allow-external] [--allow-shared]");
                                }

                                var preview = await snapshots.PreviewRestoreAsync(instanceId, snapshotId)
                                    .ConfigureAwait(false);
                                if (!preview.IsSuccess)
                                {
                                    return WriteError(preview.Error);
                                }

                                var plan = preview.Value!;
                                Console.WriteLine(
                                    $"预览：写入 {plan.FilesToWrite}，跳过 {plan.FilesToSkip}，删除 {plan.FilesToDelete}，所有权 {plan.Ownership}，空间 {FormatBytes(plan.RequiredBytes)}。");
                                foreach (var blocker in plan.Blockers)
                                {
                                    Console.WriteLine($"  ! {blocker}");
                                }

                                foreach (var warning in plan.Warnings)
                                {
                                    Console.WriteLine($"  ? {warning}");
                                }

                                var restored = await snapshots.RestoreAsync(
                                        instanceId,
                                        snapshotId,
                                        new SnapshotRestoreOptions(
                                            DeleteExtraFiles: !_commandLine.HasFlag("keep-extra"),
                                            CreateSafetySnapshot: !_commandLine.HasFlag("no-safety"),
                                            AllowRunningInstance: _commandLine.HasFlag("allow-running"),
                                            AllowExternalWrite: _commandLine.HasFlag("allow-external"),
                                            AllowSharedTarget: _commandLine.HasFlag("allow-shared"),
                                            PreviewHash: plan.PlanHash))
                                    .ConfigureAwait(false);
                                if (!restored.IsSuccess)
                                {
                                    return WriteError(restored.Error);
                                }

                                Console.WriteLine(
                                    $"已从快照 {snapshotId} 恢复：写入 {restored.Value!.Written}，跳过 {restored.Value.Unchanged}，删除 {restored.Value.Deleted}；恢复前快照 {restored.Value.SafetySnapshotId ?? "无"}。");
                                foreach (var warning in restored.Value.Warnings)
                                {
                                    Console.WriteLine($"  ! {warning}");
                                }

                                return 0;
                            }

                        case "delete":
                            {
                                var snapshotId = args.ElementAtOrDefault(3);
                                if (string.IsNullOrWhiteSpace(snapshotId))
                                {
                                    return UsageError("engine snapshot delete <实例ID> <快照ID>");
                                }

                                var deleted = await snapshots.DeleteAsync(instanceId, snapshotId).ConfigureAwait(false);
                                if (!deleted.IsSuccess)
                                {
                                    return WriteError(deleted.Error);
                                }

                                Console.WriteLine($"已删除快照 {snapshotId}。");
                                return 0;
                            }

                        case "diff":
                            {
                                var snapshotId = args.ElementAtOrDefault(3);
                                if (string.IsNullOrWhiteSpace(snapshotId))
                                {
                                    return UsageError("engine snapshot diff <实例ID> <快照ID>");
                                }

                                var diff = await snapshots.DiffAsync(instanceId, snapshotId).ConfigureAwait(false);
                                if (!diff.IsSuccess)
                                {
                                    return WriteError(diff.Error);
                                }

                                if (_commandLine.HasFlag("json"))
                                {
                                    Console.WriteLine(JsonSerializer.Serialize(diff.Value, EclJson.Indented));
                                    return 0;
                                }

                                var summary = diff.Value!;
                                Console.WriteLine(
                                    $"新增 {summary.Added} · 删除 {summary.Removed} · 修改 {summary.Modified} · 未变 {summary.Unchanged} · 未知 {summary.Unknown}");
                                foreach (var entry in summary.Entries.Take(100))
                                {
                                    Console.WriteLine($"  {entry.Status} {entry.RelativePath}");
                                }

                                return 0;
                            }

                        default:
                            return UsageError("未知的 snapshot 操作。");
                    }
                }

            case "verify":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        return UsageError("engine verify <实例ID>");
                    }

                    var result = await _provider.GetRequiredService<InstanceIdentityService>()
                        .VerifyAsync(instanceId)
                        .ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine(
                        $"{result.Value!.Status} · {result.Value.Confidence} · {result.Value.Message}");
                    return result.Value.Status == InstanceRegistrationStatus.Conflict ? 1 : 0;
                }

            case "transactions":
                {
                    var action = args.ElementAtOrDefault(1);
                    var service = _provider.GetRequiredService<IInstanceTransactionService>();
                    if (string.Equals(action, "recover-all", StringComparison.OrdinalIgnoreCase))
                    {
                        var sweep = await service.RecoverPendingAsync().ConfigureAwait(false);
                        if (!sweep.IsSuccess)
                        {
                            return WriteError(sweep.Error);
                        }

                        if (_commandLine.HasFlag("json"))
                        {
                            Console.WriteLine(JsonSerializer.Serialize(sweep.Value, EclJson.Indented));
                            return 0;
                        }

                        var report = sweep.Value!;
                        Console.WriteLine(
                            $"扫描 {report.Scanned} · 已回滚 {report.RolledBack} · 需要恢复 {report.NeedsRecovery} · 跳过 {report.Skipped}");
                        foreach (var problem in report.Problems)
                        {
                            Console.WriteLine($"  ! {problem}");
                        }

                        return report.NeedsRecovery > 0 ? 1 : 0;
                    }

                    if (string.Equals(action, "recover", StringComparison.OrdinalIgnoreCase))
                    {
                        var recoverInstanceId = args.ElementAtOrDefault(2);
                        if (string.IsNullOrWhiteSpace(recoverInstanceId))
                        {
                            return UsageError(
                                "engine transactions recover <实例ID> [事务ID] [--accept-current|--mark-rolled-back] [--json]");
                        }

                        var resolution = _commandLine.HasFlag("accept-current")
                            ? RecoveryResolution.AcceptCurrent
                            : _commandLine.HasFlag("mark-rolled-back")
                                ? RecoveryResolution.MarkRolledBack
                                : RecoveryResolution.Auto;
                        var transactionId = args.ElementAtOrDefault(3);
                        if (string.IsNullOrWhiteSpace(transactionId))
                        {
                            var pending = await service
                                .ListAsync(recoverInstanceId, new InstanceTransactionListFilter(IncludeTerminal: false))
                                .ConfigureAwait(false);
                            if (!pending.IsSuccess)
                            {
                                return WriteError(pending.Error);
                            }

                            if (pending.Value!.Count == 0)
                            {
                                Console.WriteLine("该实例没有未完成事务。");
                                return 0;
                            }

                            var failures = 0;
                            foreach (var record in pending.Value)
                            {
                                var recovered = await service
                                    .RecoverAsync(recoverInstanceId, record.TransactionId, resolution)
                                    .ConfigureAwait(false);
                                if (!recovered.IsSuccess)
                                {
                                    failures++;
                                    Console.Error.WriteLine($"{record.TransactionId}: {recovered.Error!.Code} {recovered.Error.Message}");
                                    continue;
                                }

                                Console.WriteLine(
                                    $"  {record.TransactionId} → {recovered.Value!.State}{(recovered.Value.ErrorCode is null ? string.Empty : $" · {recovered.Value.ErrorCode}")}");
                            }

                            return failures > 0 ? 1 : 0;
                        }

                        var single = await service
                            .RecoverAsync(recoverInstanceId, transactionId, resolution)
                            .ConfigureAwait(false);
                        if (!single.IsSuccess)
                        {
                            return WriteError(single.Error);
                        }

                        if (_commandLine.HasFlag("json"))
                        {
                            Console.WriteLine(JsonSerializer.Serialize(single.Value, EclJson.Indented));
                            return 0;
                        }

                        Console.WriteLine(
                            $"  {single.Value!.TransactionId} → {single.Value.State}{(single.Value.ErrorCode is null ? string.Empty : $" · {single.Value.ErrorCode}")}");
                        return single.Value.State == InstanceTransactionState.NeedsRecovery ? 1 : 0;
                    }

                    var instanceId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        return UsageError(
                            "engine transactions <实例ID> [--json] | recover <实例ID> [事务ID] | recover-all");
                    }

                    var result = await service.ListAsync(instanceId).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(result.Value, EclJson.Indented));
                        return 0;
                    }

                    foreach (var record in result.Value!)
                    {
                        Console.WriteLine(
                            $"  {record.TransactionId} · {record.State} · v{record.SchemaVersion} · {record.Reason} · {record.UpdatedAt:O}{(record.ErrorCode is null ? string.Empty : $" · {record.ErrorCode}")}{(record.ErrorMessage is null ? string.Empty : $" · {record.ErrorMessage}")}");
                    }

                    return 0;
                }

            case "clone":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    var name = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(name))
                    {
                        return UsageError("engine clone <源实例ID> <新名称>");
                    }

                    var result = await _provider.GetRequiredService<IInstanceService>()
                        .CloneAsync(instanceId, name)
                        .ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine($"已克隆为 {result.Value!.Name}（{result.Value.Id}）。");
                    return 0;
                }

            case "relocate":
                {
                    var instanceId = args.ElementAtOrDefault(1);
                    var path = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(path))
                    {
                        return UsageError("engine relocate <实例ID> <新游戏目录> [--allow-missing-content]");
                    }

                    var relocations = _provider.GetRequiredService<IInstanceRelocationService>();
                    var plan = await relocations
                        .PlanAsync(instanceId, path, _commandLine.HasFlag("allow-missing-content"))
                        .ConfigureAwait(false);
                    if (!plan.IsSuccess)
                    {
                        return WriteError(plan.Error);
                    }

                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(plan.Value, EclJson.Indented));
                    }
                    else
                    {
                        Console.WriteLine(
                            $"重定位 {plan.Value!.InstanceId}：{plan.Value.SourceDirectory} → {plan.Value.TargetDirectory}");
                        Console.WriteLine(
                            $"  文件 : 源 {plan.Value.SourceFiles} / 目标 {plan.Value.TargetFiles}");
                        foreach (var evidence in plan.Value.Evidence)
                        {
                            Console.WriteLine($"  · {evidence}");
                        }

                        foreach (var blocker in plan.Value.Blockers)
                        {
                            Console.WriteLine($"  ! {blocker}");
                        }

                        foreach (var warning in plan.Value.Warnings)
                        {
                            Console.WriteLine($"  ? {warning}");
                        }
                    }

                    if (plan.Value!.Blockers.Count > 0)
                    {
                        return WriteError(new EclError(
                            "instance.lifecycle.blocked",
                            "重定位计划存在阻断项，未执行。",
                            string.Join("; ", plan.Value.Blockers)));
                    }

                    var result = await relocations.ExecuteAsync(plan.Value).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine($"实例 {instanceId} 已重新关联到 {result.Value!.TargetDirectory}。");
                    return 0;
                }

            default:
                return UsageError("未知的 engine 子命令。");
        }
    }

    private async Task<int> SecurityCommandAsync(string[] args)
    {
        if (args.Length < 2)
        {
            return UsageError("security 支持 scan、status、quarantine、restore、list <实例ID>。");
        }

        var action = args[0].ToLowerInvariant();
        var instanceId = args[1];
        var security = _provider.GetRequiredService<IThreatProtectionService>();
        switch (action)
        {
            case "scan":
                {
                    var result = await security.ScanAsync(
                            instanceId,
                            new SecurityScanOptions(
                                IncludeDeepArchiveAnalysis: !_commandLine.HasFlag("shallow")))
                        .ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(result.Value, EclJson.Indented));
                        return 0;
                    }

                    var report = result.Value!;
                    Console.WriteLine(
                        $"扫描 {report.FilesScanned} 文件 / {report.ArchivesScanned} 归档 · 结论 {report.OverallLevel} · 完整 {report.IsComplete}");
                    foreach (var finding in report.Findings)
                    {
                        Console.WriteLine($"  {finding.Level} · {finding.RelativePath} · {finding.Recommendation}");
                        foreach (var evidence in finding.Evidence)
                        {
                            Console.WriteLine($"      - [{evidence.RuleId}] {evidence.Summary}");
                        }
                    }

                    foreach (var warning in report.Warnings)
                    {
                        Console.WriteLine($"  ! {warning}");
                    }

                    return report.Findings.Count == 0 ? 0 : 2;
                }

            case "status":
                {
                    var latest = await security.GetLatestScanAsync(instanceId).ConfigureAwait(false);
                    var decision = await security.EvaluateLaunchAsync(instanceId).ConfigureAwait(false);
                    if (!latest.IsSuccess || !decision.IsSuccess)
                    {
                        return WriteError(latest.Error ?? decision.Error);
                    }

                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(
                            new { scan = latest.Value, launch = decision.Value },
                            EclJson.Indented));
                        return 0;
                    }

                    if (latest.Value is null)
                    {
                        Console.WriteLine("尚无安全扫描记录；启动不会被阻断，但覆盖范围未知。");
                        return 0;
                    }

                    Console.WriteLine(
                        $"最近扫描 {latest.Value.ScannedAt:O} · 结论 {latest.Value.OverallLevel} · 可直接启动：{decision.Value!.Allowed}");
                    Console.WriteLine(decision.Value.Message);
                    return decision.Value.Allowed ? 0 : 1;
                }

            case "quarantine":
                {
                    var relativePath = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(relativePath))
                    {
                        return UsageError("security quarantine <实例ID> <实例内相对路径>");
                    }

                    var result = await security.QuarantineAsync(instanceId, relativePath).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine($"已隔离到 {result.Value!.QuarantineId}；可随时恢复。");
                    return 0;
                }

            case "restore":
                {
                    var quarantineId = args.ElementAtOrDefault(2);
                    if (string.IsNullOrWhiteSpace(quarantineId))
                    {
                        return UsageError("security restore <实例ID> <隔离ID>");
                    }

                    var result = await security.RestoreQuarantineAsync(instanceId, quarantineId).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine("已恢复隔离文件。");
                    return 0;
                }

            case "list":
                {
                    var result = await security.ListQuarantineAsync(instanceId).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    if (_commandLine.HasFlag("json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(result.Value, EclJson.Indented));
                        return 0;
                    }

                    foreach (var record in result.Value!)
                    {
                        Console.WriteLine(
                            $"  {record.QuarantineId} · {record.OriginalRelativePath} · {record.Level} · {FormatBytes(record.Size)}");
                    }

                    return 0;
                }

            default:
                return UsageError("未知的 security 子命令。");
        }
    }

    private async Task<int> NetworkCommandAsync(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "diag", StringComparison.OrdinalIgnoreCase))
        {
            return UsageError("network diag [目标ID...] [--proxy <URL>] [--json]");
        }

        var targetIds = args
            .Skip(1)
            .Where(item => !item.StartsWith("--", StringComparison.Ordinal))
            .ToArray();
        NetworkPath path = NetworkPath.Direct;
        if (_commandLine.GetValue("proxy") is { Length: > 0 } proxyText)
        {
            if (!Uri.TryCreate(proxyText, UriKind.Absolute, out var proxyUri) ||
                proxyUri.Scheme is not ("http" or "https"))
            {
                return UsageError("--proxy 必须是 http/https URL。");
            }

            path = new NetworkPath("proxy", proxyUri);
        }

        var result = await _provider.GetRequiredService<INetworkDiagnosticsService>()
            .RunAsync(targetIds.Length == 0 ? null : targetIds, path)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(result.Value, EclJson.Indented));
            return 0;
        }

        foreach (var target in result.Value!.Results)
        {
            Console.WriteLine($"{target.DisplayName} · {target.Path.DisplayName} · {target.Summary}");
            foreach (var stage in target.Stages)
            {
                var time = stage.Milliseconds is null ? string.Empty : $" {stage.Milliseconds:F0}ms";
                Console.WriteLine($"  {stage.Stage,-4} {stage.Status}{time}{(stage.Detail is null ? string.Empty : $" · {stage.Detail}")}");
            }
        }

        return 0;
    }

    private Task<int> GitHubCommandAsync(string[] args)
    {
        if (args.Length == 0)
        {
            return Task.FromResult(UsageError("github 支持 resolve <引用> [--base <文件路径>]、releases、issues。"));
        }

        var sub = args[0].ToLowerInvariant();
        if (sub == "resolve")
        {
            var reference = args.ElementAtOrDefault(1);
            if (string.IsNullOrWhiteSpace(reference))
            {
                return Task.FromResult(UsageError("github resolve <引用> [--base <文件路径>]"));
            }

            GitHubResourceRef? context = null;
            if (_commandLine.GetValue("base") is { Length: > 0 } basePath)
            {
                context = new GitHubResourceRef(
                    GitHubResourceKind.File,
                    GitHubRepositoryPolicy.Target.Owner,
                    GitHubRepositoryPolicy.Target.Name,
                    string.Empty,
                    basePath.Replace('\\', '/').TrimStart('/'));
            }

            if (!GitHubRepositoryPolicy.TryParse(reference, context, out var resource, out var error))
            {
                Console.WriteLine($"拒绝解析：{error}");
                return Task.FromResult(1);
            }

            if (_commandLine.HasFlag("json"))
            {
                Console.WriteLine(JsonSerializer.Serialize(resource, EclJson.Indented));
            }
            else
            {
                Console.WriteLine($"{resource.Kind} · {resource.NativeRoute}");
            }

            return Task.FromResult(0);
        }

        return Task.FromResult(UsageError("github 支持 resolve、releases、issues。"));
    }

    private async Task<int> CrashCommandAsync(string[] args)
    {
        var instanceId = args.ElementAtOrDefault(0);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return UsageError("crash 需要实例 ID。");
        }

        var result = await _provider.GetRequiredService<ICrashReportService>()
            .AnalyzeLatestAsync(instanceId)
            .ConfigureAwait(false);

        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        if (result.Value is null)
        {
            Console.WriteLine("未找到崩溃报告或 latest.log 中的异常。");
            return 0;
        }

        var analysis = result.Value;
        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(analysis, EclJson.Indented));
            return 0;
        }

        var localizer = _provider.GetRequiredService<ILocalizer>();
        Console.WriteLine(analysis.Summary);
        if (!string.IsNullOrWhiteSpace(analysis.SourcePath))
        {
            Console.WriteLine($"Source: {analysis.SourcePath}");
        }

        if (analysis.Suspects.Count > 0)
        {
            // 启发式嫌疑排序不是结论：不打印数值分数，避免用户把 score 当成置信度。
            Console.WriteLine(localizer.Get("diagnostics.cli.suspectRanking"));
        }

        foreach (var suspect in analysis.Suspects)
        {
            Console.WriteLine($"  ? {suspect.Name ?? suspect.ModId} ({suspect.ModId})");
            foreach (var evidence in suspect.Evidence)
            {
                Console.WriteLine($"    {evidence}");
            }
        }

        return 0;
    }

    private async Task<int> DiagnoseCommandAsync(string[] args)
    {
        var localizer = _provider.GetRequiredService<ILocalizer>();
        var instanceId = args.ElementAtOrDefault(0);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return UsageError(localizer.Get("diagnostics.cli.usage"));
        }

        var service = _provider.GetRequiredService<IDiagnosticAnalysisService>();
        if (_commandLine.HasFlag("history"))
        {
            var history = await service.LoadHistoryAsync(instanceId).ConfigureAwait(false);
            if (!history.IsSuccess)
            {
                return WriteError(history.Error);
            }

            if (_commandLine.HasFlag("json"))
            {
                Console.WriteLine(JsonSerializer.Serialize(history.Value, EclJson.Indented));
                return 0;
            }

            return PrintDiagnosticHistory(history.Value!, localizer);
        }

        var options = new DiagnosticAnalysisOptions
        {
            SessionId = _commandLine.GetValue("session"),
            KnowledgeBasePath = _commandLine.GetValue("knowledge"),
            SaveHistory = !_commandLine.HasFlag("no-save"),
            IncludeWorldEvents = _commandLine.HasFlag("world"),
        };

        var result = await service.AnalyzeAsync(instanceId, options).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        var report = result.Value!;
        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(report, EclJson.Indented));
            return 0;
        }

        PrintDiagnosticReport(report, localizer);
        return 0;
    }

    private static int PrintDiagnosticHistory(
        IReadOnlyList<DiagnosticReport> reports,
        ILocalizer localizer)
    {
        if (reports.Count == 0)
        {
            Console.WriteLine(localizer.Get("diagnostics.cli.historyEmpty"));
            return 0;
        }

        Console.WriteLine(localizer.Get("diagnostics.cli.historyTitle", reports.Count));
        foreach (var report in reports)
        {
            var knowledge = report.KnowledgeVersion ?? localizer.Get("diagnostics.cli.noKnowledgeShort");
            Console.WriteLine(localizer.Get(
                "diagnostics.cli.historyEntry",
                report.GeneratedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", localizer.Culture),
                report.Findings.Count,
                ConfidenceText(report.OverallConfidence, localizer),
                knowledge));
        }

        return 0;
    }

    private static void PrintDiagnosticReport(DiagnosticReport report, ILocalizer localizer)
    {
        Console.WriteLine(localizer.Get(
            "diagnostics.cli.report",
            report.ReportId,
            report.GeneratedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", localizer.Culture)));

        if (report.Environment is not null)
        {
            Console.WriteLine(localizer.Get("diagnostics.cli.environment", report.Environment.Summary));
        }

        Console.WriteLine(localizer.Get(
            "diagnostics.cli.session",
            report.SessionId ?? localizer.Get("diagnostics.noSession")));
        Console.WriteLine(report.KnowledgeBase is null
            ? localizer.Get("diagnostics.cli.noKnowledge")
            : localizer.Get("diagnostics.cli.knowledge", report.KnowledgeVersion ?? "?"));

        Console.WriteLine(localizer.Get(
            "diagnostics.cli.findings",
            report.Findings.Count,
            ConfidenceText(report.OverallConfidence, localizer)));

        if (report.Findings.Count == 0)
        {
            Console.WriteLine(localizer.Get("diagnostics.findings.empty"));
        }

        foreach (var finding in report.Findings)
        {
            Console.WriteLine($"- {finding.Title}");
            Console.WriteLine(localizer.Get(
                "diagnostics.cli.findingMeta",
                SeverityText(finding.Severity, localizer),
                ConfidenceText(finding.Confidence, localizer),
                finding.Category,
                finding.Evidence.Count));

            foreach (var evidence in finding.Evidence)
            {
                Console.WriteLine("  " + localizer.Get(
                    "diagnostics.evidence.line",
                    evidence.File,
                    evidence.Line,
                    evidence.Excerpt));
            }

            if (!string.IsNullOrWhiteSpace(finding.Explanation))
            {
                Console.WriteLine("  " + localizer.Get("diagnostics.cli.explanation", finding.Explanation));
            }

            if (finding.SuggestedActions.Count > 0)
            {
                Console.WriteLine("  " + localizer.Get("diagnostics.cli.actions"));
                foreach (var action in finding.SuggestedActions)
                {
                    Console.WriteLine($"    · {action}");
                }
            }

            if (finding.Hypotheses.Count > 0)
            {
                Console.WriteLine("  " + localizer.Get("diagnostics.cli.hypotheses"));
                foreach (var hypothesis in finding.Hypotheses)
                {
                    Console.WriteLine(
                        $"    · {hypothesis.Statement}（{ConfidenceText(hypothesis.Confidence, localizer)}）");
                }
            }

            var missingEvidence = finding.Hypotheses
                .SelectMany(hypothesis => hypothesis.MissingEvidence)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (missingEvidence.Length > 0)
            {
                Console.WriteLine("  " + localizer.Get("diagnostics.cli.missingEvidence"));
                foreach (var missing in missingEvidence)
                {
                    Console.WriteLine($"    · {missing}");
                }
            }
        }

        if (report.WorldTargets.Count > 0)
        {
            Console.WriteLine(localizer.Get("diagnostics.cli.worldTargets", report.WorldTargets.Count));
            foreach (var target in report.WorldTargets)
            {
                var note = target.SupportsMapHighlight
                    ? localizer.Get("diagnostics.worldTarget.mapAllowed")
                    : localizer.Get("diagnostics.worldTarget.mapBlocked");
                Console.WriteLine(localizer.Get(
                    "diagnostics.cli.worldTargetLine",
                    target.Describe(),
                    note));
            }
        }

        if (report.Warnings.Count > 0)
        {
            Console.WriteLine(localizer.Get("diagnostics.cli.warnings"));
            foreach (var warning in report.Warnings)
            {
                Console.WriteLine($"  · {warning}");
            }
        }

        if (report.InputIssues.Count > 0)
        {
            Console.WriteLine(localizer.Get("diagnostics.cli.inputIssues"));
            foreach (var issue in report.InputIssues)
            {
                Console.WriteLine($"  [{issue.Code}] {issue.File}: {issue.Message}");
            }
        }
    }

    private static string ConfidenceText(DiagnosticConfidence confidence, ILocalizer localizer) => confidence switch
    {
        DiagnosticConfidence.DirectEvidence => localizer.Get("diagnostics.confidence.directEvidence"),
        DiagnosticConfidence.HighlyLikely => localizer.Get("diagnostics.confidence.highlyLikely"),
        _ => localizer.Get("diagnostics.confidence.undetermined"),
    };

    private static string SeverityText(DiagnosticSeverity severity, ILocalizer localizer) => severity switch
    {
        DiagnosticSeverity.Critical => localizer.Get("diagnostics.severity.critical"),
        DiagnosticSeverity.Error => localizer.Get("diagnostics.severity.error"),
        DiagnosticSeverity.Warning => localizer.Get("diagnostics.severity.warning"),
        _ => localizer.Get("diagnostics.severity.info"),
    };

    private async Task<int> DiagnosticsCommandAsync(string[] args)
    {
        if (args.Length < 2 || !string.Equals(args[0], "export", StringComparison.OrdinalIgnoreCase))
        {
            return UsageError("diagnostics 支持 export <实例ID> [--output <路径>]。");
        }

        var instanceId = args[1];
        var output = _commandLine.GetValue("output");
        var result = await _provider.GetRequiredService<IDiagnosticPackageService>()
            .ExportAsync(instanceId, output)
            .ConfigureAwait(false);

        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        if (_commandLine.HasFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(result.Value, EclJson.Indented));
            return 0;
        }

        Console.WriteLine($"已导出诊断包：{result.Value!.OutputPath}");
        Console.WriteLine($"  Entries: {result.Value.Entries}");
        Console.WriteLine($"  Bytes  : {result.Value.Bytes}");
        return 0;
    }

    private static ContentPackKind ParseContentPackKind(string? value) =>
        string.Equals(value, "shader", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "shaders", StringComparison.OrdinalIgnoreCase)
            ? ContentPackKind.ShaderPack
            : ContentPackKind.ResourcePack;

    private static string DescribeModIssue(ModIssue issue, ILocalizer localizer) => issue.Kind switch
    {
        ModIssueKind.DuplicateModId => localizer.Get(
            "mod.issue.duplicate",
            issue.ModId ?? "?",
            issue.RelatedModId ?? "?"),
        ModIssueKind.MissingDependency => localizer.Get(
            "mod.issue.missingDependency",
            issue.ModId ?? "?",
            issue.RelatedModId ?? "?"),
        ModIssueKind.DisabledDependency => localizer.Get(
            "mod.issue.disabledDependency",
            issue.ModId ?? "?",
            issue.RelatedModId ?? "?"),
        ModIssueKind.Conflict => localizer.Get(
            "mod.issue.conflict",
            issue.ModId ?? "?",
            issue.RelatedModId ?? "?"),
        ModIssueKind.LoaderMismatch => localizer.Get(
            "mod.issue.loaderMismatch",
            issue.ModId ?? "?",
            issue.Detail ?? "?"),
        ModIssueKind.InvalidMetadata => localizer.Get(
            "mod.issue.invalidMetadata",
            issue.FileName,
            issue.Detail ?? "?"),
        _ => issue.Kind.ToString(),
    };

    private int PrintHelp()
    {
        Console.WriteLine(Program.HelpText);
        return 0;
    }

    private static Task OpenBrowserAsync(Uri uri)
    {
        Console.WriteLine($"正在打开系统浏览器：{uri.GetLeftPart(UriPartial.Path)}");
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    /// <summary>
    /// 读取密码：交互式终端下不回显；输入被重定向时按一行读取。
    /// 密码只用于本次认证调用，不会写入日志或磁盘。
    /// </summary>
    private static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected)
        {
            var piped = Console.ReadLine();
            Console.WriteLine();
            return piped ?? string.Empty;
        }

        var buffer = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return buffer.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length > 0)
                {
                    buffer.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                buffer.Append(key.KeyChar);
            }
        }
    }

    /// <summary>
    /// 工作区命令：选择、校验、建议、旧布局沿用。所有会写入工作区的命令都必须先确认
    /// 工作区（ADR 0018），避免在用户不知情时把实例写进数据目录。
    /// </summary>
    private async Task<int> WorkspaceCommandAsync(string[] args)
    {
        var workspace = _provider.GetRequiredService<IWorkspaceService>();
        var paths = _provider.GetRequiredService<IAppPaths>();
        var json = _commandLine.HasFlag("json");
        var subCommand = args.Length == 0 ? "status" : args[0].ToLowerInvariant();

        switch (subCommand)
        {
            case "status":
                {
                    var primary = workspace.Primary;
                    WorkspacePathCheck? check = null;
                    if (primary is not null)
                    {
                        var validation = await workspace.ValidatePrimaryAsync().ConfigureAwait(false);
                        check = validation.Value;
                    }

                    if (json)
                    {
                        WriteJson(new
                        {
                            configured = workspace.IsConfigured,
                            primary,
                            check,
                            roots = workspace.Roots,
                            storage = workspace.GetStorageLayout(),
                        });
                        return 0;
                    }

                    Console.WriteLine($"已配置      : {(workspace.IsConfigured ? "是" : "否")}");
                    Console.WriteLine($"工作区      : {primary?.Path ?? "（未设置）"}");
                    if (check is not null)
                    {
                        Console.WriteLine($"状态        : {check.Status}");
                        if (check.FreeBytes is { } free)
                        {
                            Console.WriteLine($"可用空间    : {FormatBytes(free)}");
                        }

                        if (check.ProblemMessage is not null)
                        {
                            Console.WriteLine($"问题        : {check.ProblemMessage}");
                        }

                        foreach (var warning in check.WarningCodes)
                        {
                            Console.WriteLine($"警告        : {warning}");
                        }
                    }

                    Console.WriteLine($"数据目录    : {paths.Root}");
                    Console.WriteLine($"运行时目录  : {paths.RuntimesDirectory}");
                    Console.WriteLine($"已登记根目录: {workspace.Roots.Count}");
                    return 0;
                }

            case "set":
                {
                    var path = args.ElementAtOrDefault(1) ?? _commandLine.GetValue("path");
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        return UsageError("workspace set 需要目标目录。");
                    }

                    var result = await workspace.InitializeAsync(path).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var root = result.Value!;
                    var check = workspace.Check(root.Path, createIfMissing: false);
                    if (json)
                    {
                        WriteJson(new { workspace = root, check });
                        return 0;
                    }

                    Console.WriteLine($"已设置 Minecraft 工作区：{root.Path}");
                    Console.WriteLine("之后创建实例、安装游戏与下载内容都会写入该目录。");
                    PrintWarnings(check);
                    return 0;
                }

            case "validate":
                {
                    var result = await workspace.ValidatePrimaryAsync().ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var check = result.Value!;
                    if (json)
                    {
                        WriteJson(check);
                        return check.IsUsable ? 0 : 1;
                    }

                    Console.WriteLine($"路径  : {check.Path}");
                    Console.WriteLine($"状态  : {check.Status}");
                    Console.WriteLine($"可用  : {(check.IsUsable ? "是" : "否")}");
                    if (check.ProblemMessage is not null)
                    {
                        Console.WriteLine($"问题  : {check.ProblemMessage}");
                    }

                    PrintWarnings(check);
                    return check.IsUsable ? 0 : 1;
                }

            case "suggest":
                {
                    var suggestions = workspace.Suggest();
                    if (json)
                    {
                        WriteJson(suggestions);
                        return 0;
                    }

                    if (suggestions.Count == 0)
                    {
                        Console.WriteLine("没有可自动推荐的目录，请显式指定工作区路径。");
                        return 0;
                    }

                    foreach (var suggestion in suggestions)
                    {
                        Console.WriteLine($"{(suggestion.IsRecommended ? "*" : " ")} {suggestion.Path}  ({suggestion.ReasonCode})");
                    }

                    return 0;
                }

            case "adopt-legacy":
                {
                    var result = await workspace.AdoptLegacyAsync().ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    Console.WriteLine($"已继续使用旧版数据目录：{result.Value!.Path}");
                    Console.WriteLine("该位置位于启动器数据目录中，建议稍后迁移到用户可见的数据盘。");
                    return 0;
                }

            case "skip":
                {
                    await workspace.SkipOnboardingAsync().ConfigureAwait(false);
                    Console.WriteLine("已跳过工作区配置。创建实例或下载前仍会要求确认工作区。");
                    return 0;
                }

            case "migrate":
                return await WorkspaceMigrateCommandAsync(workspace).ConfigureAwait(false);

            case "roots":
                {
                    if (json)
                    {
                        WriteJson(workspace.Roots);
                        return 0;
                    }

                    foreach (var root in workspace.Roots)
                    {
                        Console.WriteLine($"{root.Id}  {root.Kind,-8}  {root.Status,-10}  {root.Path}");
                    }

                    return 0;
                }

            default:
                return UsageError("workspace 支持 status、set、validate、suggest、adopt-legacy、skip、roots。");
        }
    }

    /// <summary>
    /// 工作区迁移：默认只显示计划；--apply 执行复制→校验→切换。--resume/--discard 处理中断。
    /// 源目录始终保留，ECL 不会自动删除。
    /// </summary>
    private async Task<int> WorkspaceMigrateCommandAsync(IWorkspaceService workspace)
    {
        var migration = _provider.GetRequiredService<IWorkspaceMigrationService>();
        var json = _commandLine.HasFlag("json");

        if (_commandLine.HasFlag("resume"))
        {
            var resumed = await migration.ResumeAsync().ConfigureAwait(false);
            if (!resumed.IsSuccess)
            {
                return WriteError(resumed.Error);
            }

            return PrintMigration(resumed.Value!, json);
        }

        if (_commandLine.HasFlag("discard"))
        {
            var discarded = await migration.DiscardAsync().ConfigureAwait(false);
            if (!discarded.IsSuccess)
            {
                return WriteError(discarded.Error);
            }

            Console.WriteLine("已清理迁移 staging；源工作区未受影响。");
            return 0;
        }

        if (_commandLine.HasFlag("status"))
        {
            if (migration.Current is null)
            {
                Console.WriteLine("没有迁移记录。");
                return 0;
            }

            return PrintMigration(migration.Current, json);
        }

        var target = _commandLine.GetValue("to");
        if (string.IsNullOrWhiteSpace(target))
        {
            return UsageError("workspace migrate 需要 --to <目录>，或使用 --resume / --discard / --status。");
        }

        var planResult = await migration.PlanAsync(target).ConfigureAwait(false);
        if (!planResult.IsSuccess)
        {
            return WriteError(planResult.Error);
        }

        var plan = planResult.Value!;
        if (!_commandLine.HasFlag("apply"))
        {
            if (json)
            {
                WriteJson(plan);
                return plan.CanProceed ? 0 : 1;
            }

            Console.WriteLine($"源工作区 : {plan.SourcePath}");
            Console.WriteLine($"目标位置 : {plan.TargetPath}");
            Console.WriteLine($"实例数量 : {plan.InstanceCount}");
            Console.WriteLine($"文件数量 : {plan.TotalFiles}");
            Console.WriteLine($"数据大小 : {FormatBytes(plan.TotalBytes)}");
            if (plan.FreeBytes is { } free)
            {
                Console.WriteLine($"目标可用 : {FormatBytes(free)}");
            }

            foreach (var problem in plan.Problems)
            {
                Console.WriteLine($"阻塞     : {problem}");
            }

            foreach (var warning in plan.Warnings)
            {
                Console.WriteLine($"警告     : {_provider.GetRequiredService<ILocalizer>().Get(warning)}");
            }

            Console.WriteLine(plan.CanProceed
                ? "计划可执行。加 --apply 开始迁移（复制→校验→切换，源目录保留）。"
                : "当前条件不满足，未执行迁移。");
            return plan.CanProceed ? 0 : 1;
        }

        if (!plan.CanProceed)
        {
            return WriteError(new EclError(
                "workspace.migration.blocked",
                plan.Problems.FirstOrDefault() ?? "迁移条件不满足。"));
        }

        var started = await migration.StartAsync(target).ConfigureAwait(false);
        if (!started.IsSuccess)
        {
            return WriteError(started.Error);
        }

        return PrintMigration(started.Value!, json);
    }

    private int PrintMigration(WorkspaceMigrationRecord record, bool json)
    {
        if (json)
        {
            WriteJson(record);
            return record.State == WorkspaceMigrationState.Completed ? 0 : 1;
        }

        Console.WriteLine($"迁移状态 : {record.State}");
        Console.WriteLine($"源工作区 : {record.SourcePath}");
        Console.WriteLine($"目标位置 : {record.TargetPath}");
        Console.WriteLine($"文件数量 : {record.CopiedFiles}/{record.TotalFiles}");
        if (record.ErrorMessage is not null)
        {
            Console.WriteLine($"错误     : {record.ErrorMessage}");
        }

        if (record.State == WorkspaceMigrationState.Completed)
        {
            Console.WriteLine("迁移完成；源目录仍保留，可在确认后自行清理。");
            return 0;
        }

        Console.WriteLine("迁移未完成。可运行 workspace migrate --resume 或 --discard。");
        return 1;
    }

    /// <summary>
    /// 会话命令：查看、导出与恢复。会话按进程启动划分，不等同于实例或 latest.log。
    /// </summary>
    private async Task<int> SessionCommandAsync(string[] args)
    {
        var sessions = _provider.GetRequiredService<IGameSessionService>();
        var exporter = _provider.GetRequiredService<ISessionExportService>();
        var json = _commandLine.HasFlag("json");
        var subCommand = args.Length == 0 ? "list" : args[0].ToLowerInvariant();

        switch (subCommand)
        {
            case "list":
                {
                    var list = sessions.List();
                    if (json)
                    {
                        WriteJson(list.Select(session => new
                        {
                            sessionId = session.SessionId,
                            state = session.Manifest.State.ToString(),
                            instanceId = session.Manifest.InstanceId,
                            instanceName = session.Manifest.InstanceName,
                            createdAtUtc = session.Manifest.CreatedAtUtc,
                            processId = session.Manifest.ProcessId,
                            logIsolation = session.Manifest.LogIsolation,
                        }));
                        return 0;
                    }

                    if (list.Count == 0)
                    {
                        Console.WriteLine("没有游戏日志会话。");
                        return 0;
                    }

                    foreach (var session in list)
                    {
                        Console.WriteLine(
                            $"{session.SessionId}  {session.Manifest.State,-20} {session.Manifest.InstanceName ?? "-"}  " +
                            $"{session.Manifest.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                    }

                    return 0;
                }

            case "show":
                {
                    var sessionId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(sessionId))
                    {
                        return UsageError("session show 需要会话 ID。");
                    }

                    var session = sessions.Get(sessionId);
                    if (session is null)
                    {
                        return WriteError(new EclError("session.not_found", $"会话不存在：{sessionId}"));
                    }

                    var events = SessionJournal.ReadAll(session.JournalPath, out var torn);
                    if (json)
                    {
                        WriteJson(new { session = session.Manifest, events, torn });
                        return 0;
                    }

                    Console.WriteLine($"会话      : {session.SessionId}");
                    Console.WriteLine($"实例      : {session.Manifest.InstanceName ?? "-"} ({session.Manifest.InstanceId ?? "-"})");
                    Console.WriteLine($"状态      : {session.Manifest.State}");
                    Console.WriteLine($"创建      : {session.Manifest.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                    Console.WriteLine($"进程      : {session.Manifest.ProcessId?.ToString() ?? "未知"}");
                    Console.WriteLine($"日志隔离  : {session.Manifest.LogIsolation}");
                    // F-09 S3/S9：采集方式与字节计量——控制台模式或丢弃字节都不能显示成完整采集。
                    Console.WriteLine(
                        $"采集方式  : {session.Manifest.CaptureMode}" +
                        (session.Manifest.CaptureAccountedAtUtc is null
                            ? "（尚未记录计量）"
                            : $" · 写入 {session.Manifest.CaptureWrittenBytes} 字节 · 丢弃 {session.Manifest.CaptureDroppedBytes} 字节"));
                    Console.WriteLine($"证据      : {session.Manifest.Artifacts.Count} 项");
                    foreach (var artifact in session.Manifest.Artifacts)
                    {
                        Console.WriteLine($"  - {artifact.Kind} [{artifact.Ownership}] {artifact.Warning}");
                    }

                    foreach (var warning in session.Manifest.Warnings)
                    {
                        Console.WriteLine($"警告      : {warning}");
                    }

                    if (torn)
                    {
                        Console.WriteLine("注意      : journal 最后一条记录不完整，已忽略。");
                    }

                    if (events.Count > 0)
                    {
                        Console.WriteLine($"事件      : {events.Count} 条，最后 {events[^1].Type}");
                    }

                    return 0;
                }

            case "export":
                {
                    var sessionId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(sessionId))
                    {
                        return UsageError("session export 需要会话 ID。");
                    }

                    using var operations = TrackOperations();
                    var result = await exporter
                        .ExportAsync(sessionId, _commandLine.GetValue("output"))
                        .ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return WriteError(result.Error);
                    }

                    var report = result.Value!;
                    if (json)
                    {
                        WriteJson(report);
                        return 0;
                    }

                    Console.WriteLine($"已导出会话 {sessionId}：{report.OutputPath}（{report.Bytes} 字节）");
                    if (report.Missing.Count > 0)
                    {
                        Console.WriteLine("缺失或无法关联：");
                        foreach (var missing in report.Missing)
                        {
                            Console.WriteLine($"  - {missing}");
                        }
                    }

                    return 0;
                }

            case "prune":
                {
                    if (!int.TryParse(_commandLine.GetValue("older-than-days"), out var days) || days <= 0)
                    {
                        return UsageError("session prune 需要 --older-than-days <正整数>。");
                    }

                    var retention = _provider.GetRequiredService<ISessionRetentionService>();
                    var plan = retention.Plan(TimeSpan.FromDays(days));
                    if (json)
                    {
                        WriteJson(plan);
                        return 0;
                    }

                    Console.WriteLine($"可清理会话：{plan.SessionIds.Count}，约 {plan.Bytes} 字节");
                    foreach (var id in plan.SessionIds)
                    {
                        Console.WriteLine($"  - {id}");
                    }

                    foreach (var reason in plan.ProtectedReasons)
                    {
                        Console.WriteLine($"  ! {reason}");
                    }

                    if (!_commandLine.HasFlag("apply"))
                    {
                        Console.WriteLine("加 --apply 才会真正删除；运行中或状态未知的会话不会被清理。");
                        return 0;
                    }

                    var pruned = retention.Apply(plan);
                    return pruned.IsSuccess ? 0 : WriteError(pruned.Error);
                }

            case "stages":
                {
                    var sessionId = args.ElementAtOrDefault(1);
                    if (string.IsNullOrWhiteSpace(sessionId))
                    {
                        return UsageError("session stages 需要会话 ID。");
                    }

                    var session = sessions.Get(sessionId);
                    if (session is null)
                    {
                        return WriteError(new EclError("session.not_found", $"会话不存在：{sessionId}"));
                    }

                    // F-09 S2：阶段时间线只读自会话 journal；缺失阶段不推断为成功。
                    var stages = sessions.ReadEvents(sessionId)
                        .Where(entry => !string.IsNullOrWhiteSpace(entry.StepId))
                        .ToArray();
                    if (json)
                    {
                        WriteJson(new
                        {
                            session = session.Manifest,
                            stages = stages.Select(entry => new
                            {
                                entry.Sequence,
                                entry.TimestampUtc,
                                entry.StepId,
                                entry.Phase,
                                entry.Index,
                                entry.Total,
                                entry.Status,
                                entry.DurationMs,
                                entry.Detail,
                            }),
                        });
                        return 0;
                    }

                    if (stages.Length == 0)
                    {
                        Console.WriteLine($"会话 {sessionId} 没有启动阶段记录。");
                        return 0;
                    }

                    Console.WriteLine($"会话 {sessionId} · {session.Manifest.State} · 启动阶段：");
                    foreach (var stage in stages)
                    {
                        var position = $"[{(stage.Index ?? 0) + 1}/{(stage.Total ?? 0)}]";
                        if (string.Equals(stage.Phase, LaunchStageEvent.PhaseStarted, StringComparison.Ordinal))
                        {
                            Console.WriteLine($"{position} {stage.StepId} …");
                            continue;
                        }

                        var duration = stage.DurationMs is { } milliseconds ? $" {milliseconds} ms" : string.Empty;
                        var message = string.IsNullOrWhiteSpace(stage.Detail) ? string.Empty : $"  {stage.Detail}";
                        Console.WriteLine($"{position} {stage.StepId} {stage.Status}{duration}{message}");
                    }

                    return 0;
                }

            case "recover":
                {
                    var report = sessions.Recover();
                    if (json)
                    {
                        WriteJson(report);
                        return 0;
                    }

                    Console.WriteLine($"扫描 {report.Scanned}，中断 {report.Interrupted}，重连 {report.Reattached}，未知 {report.Unknown}。");
                    foreach (var warning in report.Warnings)
                    {
                        Console.WriteLine($"  ! {warning}");
                    }

                    return 0;
                }

            default:
                return UsageError("session 支持 list、show、stages、export、recover 与 prune。");
        }
    }

    /// <summary>会写入工作区的命令必须先通过该检查；未配置时给出可执行的第一步。</summary>
    private async Task<int?> RequireManagedWorkspaceAsync()
    {
        var workspace = _provider.GetRequiredService<IWorkspaceService>();
        if (!workspace.IsConfigured)
        {
            Console.Error.WriteLine("[workspace.not_configured] 尚未确认 Minecraft 工作区。");
            Console.Error.WriteLine("请先运行：ecl workspace set <目录>");
            return 1;
        }

        var result = await workspace.ValidatePrimaryAsync().ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return WriteError(result.Error);
        }

        var check = result.Value!;
        if (!check.IsUsable)
        {
            Console.Error.WriteLine($"[{check.ProblemCode ?? "workspace.unavailable"}] {check.ProblemMessage}");
            Console.Error.WriteLine("请运行 ecl workspace set <目录> 重新定位工作区。");
            return 1;
        }

        return null;
    }

    private static void WriteJson<T>(T value) =>
        Console.WriteLine(JsonSerializer.Serialize(value, EclJson.Indented));

    private static void PrintWarnings(WorkspacePathCheck check)
    {
        foreach (var warning in check.WarningCodes)
        {
            Console.WriteLine($"警告：{warning}");
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024 * 1024):F1} GB",
        >= 1024L * 1024 => $"{bytes / (1024d * 1024):F1} MB",
        _ => $"{bytes} B",
    };

    private int UsageError(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine();
        Console.Error.WriteLine(Program.HelpText);
        return 2;
    }

    /// <summary>
    /// 把登录会话的停止原因翻译成稳定错误码与中文文案。命令行与 GUI 使用同一份原因语义，
    /// 但 CLI 不依赖本地化资源，避免在无界面环境读取界面语言配置。
    /// </summary>
    private static EclError MapMicrosoftLoginFailure(MicrosoftLoginOutcome outcome) => outcome.StopReason switch
    {
        MicrosoftLoginStopReason.UserCancelled => new EclError("auth.login_cancelled", "已取消 Microsoft 登录。"),
        MicrosoftLoginStopReason.TimedOut => new EclError("auth.login_timeout", "等待浏览器回调超时（5 分钟），未收到授权码。"),
        MicrosoftLoginStopReason.StateMismatch => new EclError(
            "auth.state_mismatch",
            "Microsoft 登录状态校验失败，已放弃本次登录。"),
        MicrosoftLoginStopReason.CallbackRejected => new EclError(
            "auth.microsoft_denied",
            "Microsoft 未授权本次登录。"),
        MicrosoftLoginStopReason.TokenExchangeFailed => new EclError(
            "auth.login_token_failed",
            "Microsoft 登录未能换取有效凭据。",
            outcome.Error?.Code),
        MicrosoftLoginStopReason.ListenerUnavailable => new EclError(
            "auth.callback_listener_unavailable",
            "无法启动本机登录回调监听（端口被占用或缺少权限）。"),
        MicrosoftLoginStopReason.ProtocolViolation => new EclError(
            "auth.login_protocol_violation",
            "Microsoft 登录回调无效，已放弃本次登录。"),
        _ => new EclError("auth.login_terminated", "Microsoft 登录已终止，未添加账户。"),
    };

    private int WriteError(EclError? error, int exitCode = 1)
    {
        var localizer = _provider.GetService<ILocalizer>();
        var message = localizer is null
            ? error?.Message ?? "未知错误"
            : UserFacingErrorText.Format(localizer, error, "未知错误");
        Console.Error.WriteLine($"[{error?.Code ?? "error"}] {message}");
        if (!string.IsNullOrWhiteSpace(error?.Detail))
        {
            Console.Error.WriteLine(error.Detail);
        }

        return exitCode;
    }

    /// <summary>
    /// 订阅任务中心，让安装、整合包、Java 与 CurseForge 等长任务输出统一的
    /// 阶段、百分比、速度与失败归因；进度写标准错误，避免污染 <c>--json</c>。
    /// </summary>
    private CliOperationReporter TrackOperations() =>
        new(_provider.GetRequiredService<IOperationStore>(), _provider.GetRequiredService<ILocalizer>());
}
