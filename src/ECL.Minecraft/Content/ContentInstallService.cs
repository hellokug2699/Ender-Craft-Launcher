// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Text.Json;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Download;
using Ecl.Minecraft.CurseForge;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Modrinth;
using Ecl.Minecraft.Mods;
using Ecl.Minecraft.World;
using Ecl.Operations;
using Microsoft.Extensions.Logging;

namespace Ecl.Minecraft.Content;

public interface IContentInstallService
{
    /// <summary>安装到指定实例。整合包会先下载归档再交给整合包导入流程。</summary>
    Task<Result<ContentInstallReport>> InstallAsync(
        string instanceId,
        ContentHit hit,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 安装已解析的依赖文件。不再按 mod id 进行第二次解析，直接使用
    /// <see cref="ResolvedDependency"/> 中的来源、项目、版本与文件信息。
    /// </summary>
    Task<Result<ContentInstallReport>> InstallResolvedAsync(
        string instanceId,
        ResolvedDependency dependency,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>只下载到启动器下载目录，不需要实例。</summary>
    Task<Result<ContentDownloadReport>> DownloadAsync(
        ContentHit hit,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>下载整合包归档并导入到指定实例。</summary>
    Task<Result<ModpackImportResult>> ImportModpackAsync(
        string instanceId,
        ContentHit hit,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>下载整合包，根据包内元数据自动创建实例并导入。</summary>
    Task<Result<ModpackImportResult>> CreateInstanceAndImportModpackAsync(
        ContentHit hit,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按来源上选定的具体版本下载整合包归档并解析清单（`download-instance-versions.md` §5）：
    /// 文件由来源 API 重新解析，不接受页面拼接的下载地址；归档落在启动器下载目录。
    /// 数量、版本、加载器等只返回清单真实声明的内容，不补默认值。
    /// </summary>
    Task<Result<ModpackPreparation>> PrepareModpackAsync(
        ContentHit hit,
        ContentVersion version,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 用已准备的整合包归档创建新实例并导入（统一部署流程）。失败时尝试删除本次新建的实例，
    /// 不把半个实例留在列表里；不写入任何已有实例。
    /// </summary>
    Task<Result<ModpackImportResult>> DeployModpackAsync(
        ModpackDeploymentRequest request,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 把来源上某个具体版本安装到实例对应内容目录（模组 → <c>mods</c>、资源包 → <c>resourcepacks</c>、
    /// 光影包 → <c>shaderpacks</c>）。文件由来源 API 重新解析，不信任页面传入的下载地址；
    /// 整合包必须走实例版本页的整合包模式，数据包必须使用方法
    /// <see cref="InstallVersionToWorldAsync"/> 并给出世界目标，两者在这里拒绝。
    /// </summary>
    Task<Result<ContentInstallReport>> InstallVersionAsync(
        string instanceId,
        ContentHit hit,
        ContentVersion version,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 把来源上某个具体版本安装到指定实例的指定世界（`download-resource-template.md` §5.3/§8.3）：
    /// 文件由来源 API 重新解析，先下载到启动器暂存目录，再经实例事务写入该世界
    /// <c>datapacks</c> 目录。世界目标在写入前由领域重新解析验证，不属于该实例时拒绝。
    /// </summary>
    Task<Result<ContentInstallReport>> InstallVersionToWorldAsync(
        string instanceId,
        DatapackTarget target,
        ContentHit hit,
        ContentVersion version,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);


    /// <summary>
    /// 把某个具体版本下载到用户选择的目录（不写入实例）。目录必须已存在且是完整路径；
    /// 用于“没有选择已有实例”时的下载目标。
    /// </summary>
    Task<Result<ContentDownloadReport>> DownloadVersionAsync(
        ContentHit hit,
        ContentVersion version,
        string directory,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 统一的“下载 / 安装”执行器。CurseForge Mod 复用已有的依赖解析逻辑；
/// Modrinth 文件自行解析版本与必需依赖；整合包统一落盘为归档后再导入。
/// </summary>
public sealed class ContentInstallService(
    IInstanceService instances,
    IModpackService modpacks,
    ICurseForgeClient curseForgeClient,
    ICurseForgeService curseForgeService,
    IModrinthClient modrinth,
    IDownloadService downloads,
    IAppPaths paths,
    ILocalizer localizer,
    ILogger<ContentInstallService> logger,
    IDatapackService datapacks,
    IContentInstallPlanner planner,
    IContentPlanExecutor planExecutor,
    IOperationService? operations = null) : IContentInstallService
{
    private const int MaxDependencyDepth = 4;
    private const int MaxDependencyFiles = 128;
    private const string ModrinthHost = "modrinth.com";

    public async Task<Result<ContentInstallReport>> InstallAsync(
        string instanceId,
        ContentHit hit,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var instance = await instances.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return Result<ContentInstallReport>.Fail("instance.not_found", "实例不存在。");
        }

        // 整合包安装只登记一个任务；嵌套的导入与下载复用同一任务。
        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = hit.Kind == ContentKind.ModPack ? OperationKind.Import : OperationKind.Install,
                Title = hit.Name,
                StageId = "content",
                Source = hit.SourceLabel,
                CanCancel = true,
                CanRetry = true,
            },
            progress,
            MapContentProgress);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = cancellation.Token;
        operation.AttachControl(cancellation, retryToken => InstallAsync(instanceId, hit, progress, retryToken));

        try
        {
            var result = await InstallContentCoreAsync(instance, hit, operation, cancellationToken)
                .ConfigureAwait(false);
            Finish(operation, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            throw;
        }
        catch (Exception exception)
        {
            operation.Fail(OperationErrors.FromException("content.install_failed", exception));
            throw;
        }
    }

    public async Task<Result<ContentInstallReport>> InstallResolvedAsync(
        string instanceId,
        ResolvedDependency dependency,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!dependency.IsResolved ||
            dependency.Source is null ||
            dependency.FileUrl is null ||
            string.IsNullOrWhiteSpace(dependency.FileName))
        {
            return Result<ContentInstallReport>.Fail(
                "dependency.not_resolved",
                $"依赖 {dependency.DisplayName} 尚未解析完成，无法安装。");
        }

        var instance = await instances.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return Result<ContentInstallReport>.Fail("instance.not_found", "实例不存在。");
        }

        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = OperationKind.Install,
                Title = dependency.DisplayName,
                StageId = "dependency",
                Source = dependency.Source == ContentSource.CurseForge ? "CurseForge" : "Modrinth",
                CanCancel = true,
                CanRetry = true,
            },
            progress,
            MapContentProgress);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = cancellation.Token;
        operation.AttachControl(
            cancellation,
            retryToken => InstallResolvedAsync(instanceId, dependency, progress, retryToken));

        try
        {
            // F-06 S4：已解析依赖不再二次解析，直接变成只含一个节点的计划并交给唯一执行器。
            var planned = CreateResolvedPlan(instance, dependency);
            if (!planned.IsSuccess)
            {
                var failed = Result<ContentInstallReport>.Fail(planned.Error!);
                Finish(operation, failed);
                return failed;
            }

            var plan = planned.Value!;
            var executed = await planExecutor
                .ExecuteAsync(plan, operation, cancellationToken)
                .ConfigureAwait(false);
            if (!executed.IsSuccess)
            {
                var failed = Result<ContentInstallReport>.Fail(executed.Error!);
                Finish(operation, failed);
                return failed;
            }

            var files = executed.Value!.InstalledFiles;
            var report = new ContentInstallReport(
                dependency.DisplayName,
                dependency.Source!.Value,
                ContentKind.Mod,
                instance.Id,
                files.FirstOrDefault(),
                files,
                executed.Value.Warnings);
            Finish(operation, Result<ContentInstallReport>.Ok(report));
            return Result<ContentInstallReport>.Ok(report);
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            throw;
        }
        catch (Exception exception)
        {
            operation.Fail(OperationErrors.FromException("dependency.install_failed", exception));
            throw;
        }
    }

    public async Task<Result<ContentInstallReport>> InstallVersionAsync(
        string instanceId,
        ContentHit hit,
        ContentVersion version,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var instance = await instances.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return Result<ContentInstallReport>.Fail("instance.not_found", "实例不存在。");
        }

        if (hit.Kind == ContentKind.ModPack)
        {
            return Result<ContentInstallReport>.Fail(
                "content.modpack_requires_deployment",
                "整合包必须从下载中心的实例版本页部署为新实例，不能安装到已有实例。");
        }

        if (hit.Kind == ContentKind.DataPack)
        {
            return Result<ContentInstallReport>.Fail(
                "content.datapack_requires_world",
                "数据包必须指定目标世界；请使用带世界目标的数据包安装入口。");
        }

        // CurseForge Mod 复用既有安装器：它已经处理必需依赖与安装记录，并自行登记安装任务。
        // 这里不再套第二层任务，避免同一版本出现两条安装记录。
        if (hit.Source == ContentSource.CurseForge && hit.Kind == ContentKind.Mod)
        {
            if (!int.TryParse(version.VersionId, out var fileId) || fileId <= 0)
            {
                return Result<ContentInstallReport>.Fail(
                    "curseforge.invalid_file",
                    "CurseForge 文件 ID 无效。");
            }

            var forwarding = new ForwardingProgress<CurseForgeProgress>(update =>
                progress?.Report(new ContentProgress(update.Stage, update.Message, update.Completed, update.Total)
                {
                    CompletedBytes = update.CompletedBytes,
                    TotalBytes = update.TotalBytes,
                    BytesPerSecond = update.BytesPerSecond,
                    CurrentFile = update.CurrentFile,
                }));
            var result = await curseForgeService
                .InstallAsync(instance.Id, hit.Id, fileId, includeDependencies: true, forwarding, cancellationToken)
                .ConfigureAwait(false);
            return result.IsSuccess
                ? Result<ContentInstallReport>.Ok(new ContentInstallReport(
                    result.Value!.ModName,
                    ContentSource.CurseForge,
                    ContentKind.Mod,
                    instance.Id,
                    result.Value.FileName,
                    result.Value.InstalledFiles,
                    result.Value.Warnings))
                : Result<ContentInstallReport>.Fail(result.Error!);
        }

        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = OperationKind.Install,
                Title = hit.Name,
                StageId = "content",
                Source = hit.SourceLabel,
                CanCancel = true,
                CanRetry = true,
            },
            progress,
            MapContentProgress);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = cancellation.Token;
        operation.AttachControl(
            cancellation,
            retryToken => InstallVersionAsync(instanceId, hit, version, progress, retryToken));

        try
        {
            // F-06 S4：先由统一 Planner 解析出计划，再由唯一执行器落盘；不在安装阶段按项目/版本二次选文件。
            var planned = await planner.PlanAsync(
                    instance.Id,
                    new ContentInstallPlanRequest(
                        ToSourceKind(hit.Source),
                        hit.Id,
                        version.VersionId,
                        IncludeOptionalDependencies: false,
                        IncludeRequiredDependencies: true,
                        Kind: hit.Kind),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!planned.IsSuccess)
            {
                var failed = Result<ContentInstallReport>.Fail(planned.Error!);
                Finish(operation, failed);
                return failed;
            }

            var plan = planned.Value!;
            var executed = await planExecutor
                .ExecuteAsync(plan, operation, cancellationToken)
                .ConfigureAwait(false);
            if (!executed.IsSuccess)
            {
                var failed = Result<ContentInstallReport>.Fail(executed.Error!);
                Finish(operation, failed);
                return failed;
            }

            var installedFiles = executed.Value!.InstalledFiles;
            logger.LogInformation(
                "已把 {Source} {Kind} {Name} 的版本 {Version} 安装到实例 {InstanceId}（计划 {PlanId}）：{Files}",
                hit.Source,
                hit.Kind,
                hit.Name,
                version.VersionId,
                instance.Id,
                plan.PlanId,
                string.Join(", ", installedFiles));

            var report = new ContentInstallReport(
                hit.Name,
                hit.Source,
                hit.Kind,
                instance.Id,
                installedFiles.FirstOrDefault(),
                installedFiles,
                executed.Value.Warnings);
            Finish(operation, Result<ContentInstallReport>.Ok(report));
            return Result<ContentInstallReport>.Ok(report);
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            throw;
        }
        catch (Exception exception)
        {
            operation.Fail(OperationErrors.FromException("content.install_failed", exception));
            throw;
        }
    }

    /// <summary>
    /// 数据包版本 → 指定世界的 <c>datapacks</c>。下载在启动器暂存目录完成，
    /// 写入经 <see cref="IDatapackService.ImportAsync"/> 的实例事务；失败不留下半个文件。
    /// </summary>
    public async Task<Result<ContentInstallReport>> InstallVersionToWorldAsync(
        string instanceId,
        DatapackTarget target,
        ContentHit hit,
        ContentVersion version,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (hit.Kind != ContentKind.DataPack)
        {
            return Result<ContentInstallReport>.Fail(
                "content.datapack_kind_mismatch",
                "只有数据包可以安装到世界。");
        }

        if (!string.Equals(target.InstanceId, instanceId, StringComparison.Ordinal))
        {
            return Result<ContentInstallReport>.Fail(
                "content.datapack_target_instance_mismatch",
                "数据包目标世界不属于当前实例。");
        }

        var instance = await instances.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return Result<ContentInstallReport>.Fail("instance.not_found", "实例不存在。");
        }

        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = OperationKind.Install,
                Title = hit.Name,
                StageId = "content",
                Source = hit.SourceLabel,
                CanCancel = true,
                CanRetry = true,
            },
            progress,
            MapContentProgress);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = cancellation.Token;
        operation.AttachControl(
            cancellation,
            retryToken => InstallVersionToWorldAsync(instanceId, target, hit, version, progress, retryToken));

        var staging = Path.Combine(
            paths.CacheDirectory,
            "content-staging",
            Guid.NewGuid().ToString("N"));
        try
        {
            var resolved = await ResolveVersionFilesAsync(
                    hit,
                    version,
                    instance.GameVersion,
                    loader: null,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!resolved.IsSuccess)
            {
                var failed = Result<ContentInstallReport>.Fail(resolved.Error!);
                Finish(operation, failed);
                return failed;
            }

            var downloadResult = await DownloadFilesAsync(
                    resolved.Value!,
                    staging,
                    operation,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!downloadResult.IsSuccess)
            {
                var failed = Result<ContentInstallReport>.Fail(downloadResult.Error!);
                Finish(operation, failed);
                return failed;
            }

            progress?.Report(new ContentProgress("install", localizer.Get("content.stage.install")));
            var installedFiles = new List<string>();
            foreach (var fileName in downloadResult.Value!)
            {
                var imported = await datapacks
                    .ImportAsync(instanceId, target, Path.Combine(staging, fileName), overwrite: false, cancellationToken)
                    .ConfigureAwait(false);
                if (!imported.IsSuccess)
                {
                    var failed = Result<ContentInstallReport>.Fail(imported.Error!);
                    Finish(operation, failed);
                    return failed;
                }

                installedFiles.Add(imported.Value!.FileName);
            }

            var report = new ContentInstallReport(
                hit.Name,
                hit.Source,
                ContentKind.DataPack,
                instance.Id,
                installedFiles.FirstOrDefault(),
                installedFiles,
                resolved.Value!.Warnings);
            logger.LogInformation(
                "已把 {Source} 数据包 {Name} 的版本 {Version} 安装到实例 {InstanceId} 的世界 {World}：{Files}",
                hit.Source,
                hit.Name,
                version.VersionId,
                instance.Id,
                target.FolderName,
                string.Join(", ", installedFiles));
            Finish(operation, Result<ContentInstallReport>.Ok(report));
            return Result<ContentInstallReport>.Ok(report);
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            throw;
        }
        catch (Exception exception)
        {
            operation.Fail(OperationErrors.FromException("content.install_failed", exception));
            throw;
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    public async Task<Result<ContentDownloadReport>> DownloadVersionAsync(
        ContentHit hit,
        ContentVersion version,
        string directory,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (hit.Kind == ContentKind.ModPack)
        {
            return Result<ContentDownloadReport>.Fail(
                "content.modpack_requires_deployment",
                "整合包必须从下载中心的实例版本页部署为新实例。");
        }

        if (hit.Kind == ContentKind.DataPack)
        {
            return Result<ContentDownloadReport>.Fail(
                "content.datapack_requires_world",
                "数据包必须指定目标世界；请使用带世界目标的数据包安装入口。");
        }

        var target = NormalizeDownloadDirectory(directory);
        if (!target.IsSuccess)
        {
            return Result<ContentDownloadReport>.Fail(target.Error!);
        }

        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = OperationKind.Download,
                Title = hit.Name,
                StageId = "content",
                Source = hit.SourceLabel,
                CanCancel = true,
                CanRetry = true,
            },
            progress,
            MapContentProgress);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = cancellation.Token;
        operation.AttachControl(
            cancellation,
            retryToken => DownloadVersionAsync(hit, version, target.Value!, progress, retryToken));

        try
        {
            // 没有实例时也把 Modrinth 的必需依赖一起取回，避免用户拿到一个缺依赖的 Mod。
            var resolved = await ResolveVersionFilesAsync(hit, version, null, null, cancellationToken)
                .ConfigureAwait(false);
            if (!resolved.IsSuccess)
            {
                var failed = Result<ContentDownloadReport>.Fail(resolved.Error!);
                Finish(operation, failed);
                return failed;
            }

            var downloadResult = await DownloadFilesAsync(
                    resolved.Value!,
                    target.Value!,
                    operation,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!downloadResult.IsSuccess)
            {
                var failed = Result<ContentDownloadReport>.Fail(downloadResult.Error!);
                Finish(operation, failed);
                return failed;
            }

            var primary = resolved.Value!.Files[0];
            var destination = Path.Combine(target.Value!, primary.FileName);
            var report = new ContentDownloadReport(
                hit.Name,
                hit.Kind,
                destination,
                primary.Size ?? (File.Exists(destination) ? new FileInfo(destination).Length : 0));
            Finish(operation, Result<ContentDownloadReport>.Ok(report));
            return Result<ContentDownloadReport>.Ok(report);
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            throw;
        }
        catch (Exception exception)
        {
            operation.Fail(OperationErrors.FromException("content.download_failed", exception));
            throw;
        }
    }

    /// <summary>下载目标必须是已存在的完整目录；不接受相对路径或不存在的目录。</summary>
    private static Result<string> NormalizeDownloadDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
        {
            return Result<string>.Fail("content.invalid_target_directory", "下载目标必须是完整的目录路径。");
        }

        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Result<string>.Fail(
                "content.invalid_target_directory",
                $"下载目标无效：{exception.Message}");
        }

        return Directory.Exists(full)
            ? Result<string>.Ok(full)
            : Result<string>.Fail("content.target_directory_missing", "下载目标目录不存在。");
    }

    /// <summary>
    /// F-06 S4：已解析依赖转成单节点计划。此路径不访问任何来源 API，也不重新选择版本。
    /// </summary>
    private static Result<ContentInstallPlan> CreateResolvedPlan(
        GameInstance instance,
        ResolvedDependency dependency)
    {
        var source = dependency.Source == ContentSource.CurseForge
            ? ContentSourceKind.CurseForge
            : ContentSourceKind.Modrinth;
        var projectKey = dependency.ProjectId ?? dependency.RequestedId;
        var versionKey = dependency.VersionId ?? "latest";
        var key = $"{source.ToString().ToLowerInvariant()}:{projectKey}@{versionKey}";
        var node = new ContentDependencyNode(
            key,
            source,
            dependency.ProjectId ?? projectKey,
            dependency.VersionId,
            ProjectName: dependency.ProjectName,
            VersionNumber: dependency.VersionNumber,
            FileName: dependency.FileName,
            DownloadUrl: dependency.FileUrl!.ToString(),
            Sha1: dependency.Sha1,
            Size: dependency.Size,
            Required: true,
            RequestedBy: null,
            Status: ContentDependencyStatus.Resolved);
        var now = DateTimeOffset.UtcNow;
        return Result<ContentInstallPlan>.Ok(new ContentInstallPlan(
            1,
            $"resolved-{now:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}",
            now,
            now.AddMinutes(30),
            instance.Id,
            instance.GameVersion,
            instance.Loader,
            source,
            ContentKind.Mod,
            key,
            [node],
            [],
            [],
            [],
            []));
    }

    private static ContentSourceKind ToSourceKind(ContentSource source) =>
        source == ContentSource.CurseForge ? ContentSourceKind.CurseForge : ContentSourceKind.Modrinth;

    /// <summary>清理暂存目录；残留不改变已完成的安装结果。</summary>
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 暂存残留无害，主结果已由调用方返回。
        }
    }

    private async Task<Result<ResolvedDownload>> ResolveVersionFilesAsync(
        ContentHit hit,
        ContentVersion version,
        string? gameVersion,
        string? loader,
        CancellationToken cancellationToken)
    {
        var primary = await ResolveVersionFileAsync(hit, version, cancellationToken).ConfigureAwait(false);
        if (!primary.IsSuccess)
        {
            return Result<ResolvedDownload>.Fail(primary.Error!);
        }

        var files = new List<RemoteFile> { primary.Value! };
        var warnings = new List<string>();
        if (hit.Source == ContentSource.Modrinth && hit.Kind == ContentKind.Mod)
        {
            await AddModrinthDependenciesAsync(
                    primary.Value!,
                    gameVersion,
                    loader,
                    files,
                    warnings,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { hit.Id },
                    depth: 0,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return Result<ResolvedDownload>.Ok(new ResolvedDownload(files, warnings));
    }

    /// <summary>
    /// 按版本 ID 重新向来源解析文件。页面只传来源与 ID，下载地址与文件名以来源返回为准，
    /// 不接受 UI 拼接的 URL，也不跨来源、跨项目复用版本。
    /// </summary>
    private async Task<Result<RemoteFile>> ResolveVersionFileAsync(
        ContentHit hit,
        ContentVersion version,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(version.ProjectId, hit.Id, StringComparison.OrdinalIgnoreCase))
        {
            return Result<RemoteFile>.Fail("content.version_project_mismatch", "所选版本不属于当前项目。");
        }

        return hit.Source switch
        {
            ContentSource.Modrinth => await ResolveModrinthVersionFileAsync(hit, version, cancellationToken)
                .ConfigureAwait(false),
            ContentSource.CurseForge => await ResolveCurseForgeVersionFileAsync(hit, version, cancellationToken)
                .ConfigureAwait(false),
            _ => Result<RemoteFile>.Fail("content.invalid_source", "未知的下载来源。"),
        };
    }

    private async Task<Result<RemoteFile>> ResolveModrinthVersionFileAsync(
        ContentHit hit,
        ContentVersion version,
        CancellationToken cancellationToken)
    {
        var result = await modrinth.GetVersionAsync(version.VersionId, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<RemoteFile>.Fail(result.Error!);
        }

        var resolved = result.Value!;
        if (!string.IsNullOrWhiteSpace(resolved.ProjectId) &&
            !string.Equals(resolved.ProjectId, hit.Id, StringComparison.OrdinalIgnoreCase))
        {
            return Result<RemoteFile>.Fail("modrinth.project_mismatch", "所选版本不属于当前项目。");
        }

        return ToRemoteFile(hit, resolved);
    }

    private async Task<Result<RemoteFile>> ResolveCurseForgeVersionFileAsync(
        ContentHit hit,
        ContentVersion version,
        CancellationToken cancellationToken)
    {
        if (!int.TryParse(hit.Id, out var projectId) || projectId <= 0)
        {
            return Result<RemoteFile>.Fail("curseforge.invalid_project", "CurseForge 项目 ID 无效。");
        }

        if (!int.TryParse(version.VersionId, out var fileId) || fileId <= 0)
        {
            return Result<RemoteFile>.Fail("curseforge.invalid_file", "CurseForge 文件 ID 无效。");
        }

        var result = await curseForgeClient.GetFileAsync(projectId, fileId, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<RemoteFile>.Fail(result.Error!);
        }

        var file = result.Value!;
        if (file.ModId != 0 && file.ModId != projectId)
        {
            return Result<RemoteFile>.Fail("curseforge.file_project_mismatch", "所选文件不属于当前项目。");
        }

        var url = file.DownloadUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            var resolved = await curseForgeClient
                .GetDownloadUrlAsync(projectId, fileId, cancellationToken)
                .ConfigureAwait(false);
            url = resolved.IsSuccess ? resolved.Value : null;
        }

        if (!CurseForgeDownloads.TryCreateUri(url, out var uri))
        {
            return Result<RemoteFile>.Fail(
                "curseforge.distribution_restricted",
                $"{hit.Name} 没有可用的 CurseForge CDN 地址；作者可能禁止第三方分发。");
        }

        if (!IsSafeFileName(file.FileName))
        {
            return Result<RemoteFile>.Fail("curseforge.invalid_file_name", "CurseForge 返回了不安全的文件名。");
        }

        return Result<RemoteFile>.Ok(new RemoteFile(
            file.FileName,
            uri,
            file.Sha1,
            file.FileLength > 0 ? file.FileLength : null,
            file.Id.ToString(),
            projectId.ToString()));
    }

    private async Task<Result<ContentInstallReport>> InstallContentCoreAsync(
        GameInstance instance,
        ContentHit hit,
        IProgress<ContentProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (hit.Kind == ContentKind.ModPack)
        {
            var import = await ImportModpackAsync(instance.Id, hit, progress, cancellationToken)
                .ConfigureAwait(false);
            return import.IsSuccess
                ? Result<ContentInstallReport>.Ok(new ContentInstallReport(
                    import.Value!.Name,
                    hit.Source,
                    ContentKind.ModPack,
                    instance.Id,
                    import.Value.ArchivePath,
                    [import.Value.ArchivePath],
                    import.Value.Warnings))
                : Result<ContentInstallReport>.Fail(import.Error!);
        }

        if (hit.Source == ContentSource.CurseForge && hit.Kind == ContentKind.Mod)
        {
            progress?.Report(new ContentProgress("resolve", localizer.Get("content.stage.resolveCurseForge")));
            var forwarding = new ForwardingProgress<CurseForgeProgress>(update =>
                progress?.Report(new ContentProgress(update.Stage, update.Message, update.Completed, update.Total)
                {
                    CompletedBytes = update.CompletedBytes,
                    TotalBytes = update.TotalBytes,
                    BytesPerSecond = update.BytesPerSecond,
                    CurrentFile = update.CurrentFile,
                }));
            var result = await curseForgeService
                .InstallAsync(instance.Id, hit.Id, progress: forwarding, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return result.IsSuccess
                ? Result<ContentInstallReport>.Ok(new ContentInstallReport(
                    result.Value!.ModName,
                    ContentSource.CurseForge,
                    ContentKind.Mod,
                    instance.Id,
                    result.Value.FileName,
                    result.Value.InstalledFiles,
                    result.Value.Warnings))
                : Result<ContentInstallReport>.Fail(result.Error!);
        }

        progress?.Report(new ContentProgress("resolve", localizer.Get("content.stage.resolve")));
        var planned = await planner.PlanAsync(
                instance.Id,
                new ContentInstallPlanRequest(
                    ToSourceKind(hit.Source),
                    hit.Id,
                    Kind: hit.Kind),
                cancellationToken)
            .ConfigureAwait(false);
        if (!planned.IsSuccess)
        {
            return Result<ContentInstallReport>.Fail(planned.Error!);
        }

        var plan = planned.Value!;
        var executed = await planExecutor
            .ExecuteAsync(plan, progress, cancellationToken)
            .ConfigureAwait(false);
        if (!executed.IsSuccess)
        {
            return Result<ContentInstallReport>.Fail(executed.Error!);
        }

        var installedFiles = executed.Value!.InstalledFiles;
        logger.LogInformation(
            "已从 {Source} 安装 {Kind} {Name} 到实例 {InstanceId}（计划 {PlanId}）：{Files}",
            hit.Source,
            hit.Kind,
            hit.Name,
            instance.Id,
            plan.PlanId,
            string.Join(", ", installedFiles));

        return Result<ContentInstallReport>.Ok(new ContentInstallReport(
            hit.Name,
            hit.Source,
            hit.Kind,
            instance.Id,
            installedFiles.FirstOrDefault(),
            installedFiles,
            executed.Value.Warnings));
    }

    public async Task<Result<ContentDownloadReport>> DownloadAsync(
        ContentHit hit,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = OperationKind.Download,
                Title = hit.Name,
                StageId = "content",
                Source = hit.SourceLabel,
                CanCancel = true,
                CanRetry = true,
            },
            progress,
            MapContentProgress);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = cancellation.Token;
        operation.AttachControl(cancellation, retryToken => DownloadAsync(hit, progress, retryToken));

        try
        {
            var result = await DownloadCoreAsync(hit, operation, cancellationToken).ConfigureAwait(false);
            Finish(operation, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            throw;
        }
        catch (Exception exception)
        {
            operation.Fail(OperationErrors.FromException("content.download_failed", exception));
            throw;
        }
    }

    private async Task<Result<ContentDownloadReport>> DownloadCoreAsync(
        ContentHit hit,
        IProgress<ContentProgress>? progress,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveFilesAsync(hit, null, null, cancellationToken).ConfigureAwait(false);
        if (!resolved.IsSuccess)
        {
            return Result<ContentDownloadReport>.Fail(resolved.Error!);
        }

        var primary = resolved.Value!.Files[0];
        var directory = Path.Combine(paths.DownloadsDirectory, ContentKinds.FolderName(hit.Kind));
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, primary.FileName);

        // 无实例下载时也把 Modrinth 的必需依赖一起取回，避免用户拿到一个缺依赖的 Mod。
        var downloadResult = await DownloadFilesAsync(
                resolved.Value,
                directory,
                progress,
                cancellationToken)
            .ConfigureAwait(false);
        if (!downloadResult.IsSuccess)
        {
            return Result<ContentDownloadReport>.Fail(downloadResult.Error!);
        }

        return Result<ContentDownloadReport>.Ok(new ContentDownloadReport(
            hit.Name,
            hit.Kind,
            destination,
            primary.Size ?? (File.Exists(destination) ? new FileInfo(destination).Length : 0)));
    }

    public async Task<Result<ModpackImportResult>> ImportModpackAsync(
        string instanceId,
        ContentHit hit,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var instance = await instances.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return Result<ModpackImportResult>.Fail("instance.not_found", "实例不存在。");
        }

        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = OperationKind.Import,
                Title = hit.Name,
                StageId = "content",
                Source = hit.SourceLabel,
                CanCancel = true,
                CanRetry = true,
            },
            progress,
            MapContentProgress);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = cancellation.Token;
        operation.AttachControl(cancellation, retryToken => ImportModpackAsync(instanceId, hit, progress, retryToken));

        try
        {
            var result = await ImportModpackCoreAsync(instance, hit, operation, cancellationToken)
                .ConfigureAwait(false);
            Finish(operation, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            throw;
        }
        catch (Exception exception)
        {
            operation.Fail(OperationErrors.FromException("modpack.import_failed", exception));
            throw;
        }
    }

    private async Task<Result<ModpackImportResult>> ImportModpackCoreAsync(
        GameInstance instance,
        ContentHit hit,
        IProgress<ContentProgress>? progress,
        CancellationToken cancellationToken)
    {
        var archive = await DownloadModpackArchiveAsync(
                hit,
                instance.GameVersion,
                instance.Loader,
                progress,
                cancellationToken)
            .ConfigureAwait(false);
        if (!archive.IsSuccess)
        {
            return Result<ModpackImportResult>.Fail(archive.Error!);
        }

        return await ImportArchiveAsync(instance, archive.Value!, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<Result<ModpackImportResult>> CreateInstanceAndImportModpackAsync(
        ContentHit hit,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = OperationKind.Import,
                Title = hit.Name,
                StageId = "content",
                Source = hit.SourceLabel,
                CanCancel = true,
                CanRetry = true,
            },
            progress,
            MapContentProgress);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = cancellation.Token;
        operation.AttachControl(
            cancellation,
            retryToken => CreateInstanceAndImportModpackAsync(hit, progress, retryToken));

        try
        {
            var result = await CreateInstanceAndImportModpackCoreAsync(hit, operation, cancellationToken)
                .ConfigureAwait(false);
            Finish(operation, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            throw;
        }
        catch (Exception exception)
        {
            operation.Fail(OperationErrors.FromException("modpack.import_failed", exception));
            throw;
        }
    }

    private async Task<Result<ModpackImportResult>> CreateInstanceAndImportModpackCoreAsync(
        ContentHit hit,
        IProgress<ContentProgress>? progress,
        CancellationToken cancellationToken)
    {
        var archive = await DownloadModpackArchiveAsync(hit, null, null, progress, cancellationToken)
            .ConfigureAwait(false);
        if (!archive.IsSuccess)
        {
            return Result<ModpackImportResult>.Fail(archive.Error!);
        }

        progress?.Report(new ContentProgress("inspect", localizer.Get("content.stage.inspect")));
        var metadata = ModpackArchiveInspector.Read(archive.Value!);
        if (!metadata.IsSuccess)
        {
            return Result<ModpackImportResult>.Fail(metadata.Error!);
        }

        var pack = metadata.Value!;
        if (string.IsNullOrWhiteSpace(pack.GameVersion))
        {
            return Result<ModpackImportResult>.Fail(
                "modpack.game_version_unknown",
                "整合包没有声明 Minecraft 版本，无法自动创建实例；请先创建实例后导入。");
        }

        var name = string.IsNullOrWhiteSpace(pack.Name) ? hit.Name : pack.Name;
        var createResult = await instances
            .CreateAsync(
                TrimName(name),
                pack.GameVersion,
                pack.Loader,
                pack.LoaderVersion,
                fabricApiVersion: null,
                optiFineVersion: null,
                cancellationToken)
            .ConfigureAwait(false);
        if (!createResult.IsSuccess)
        {
            return Result<ModpackImportResult>.Fail(createResult.Error!);
        }

        var createdInstance = createResult.Value!;
        progress?.Report(new ContentProgress("import", localizer.Get("content.stage.import")));

        Result<ModpackImportResult> import;
        try
        {
            import = await ImportArchiveAsync(createdInstance, archive.Value!, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await RollbackCreatedInstanceAsync(createdInstance.Id).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            await RollbackCreatedInstanceAsync(createdInstance.Id).ConfigureAwait(false);
            logger.LogError(exception, "整合包导入抛出异常，已尝试回滚新建实例 {InstanceId}。", createdInstance.Id);
            return Result<ModpackImportResult>.Fail(
                "modpack.import_failed",
                $"导入整合包失败：{exception.Message}");
        }

        if (!import.IsSuccess)
        {
            await RollbackCreatedInstanceAsync(createdInstance.Id).ConfigureAwait(false);
            return import;
        }

        return Result<ModpackImportResult>.Ok(import.Value! with { InstanceId = createdInstance.Id });
    }

    public async Task<Result<ModpackPreparation>> PrepareModpackAsync(
        ContentHit hit,
        ContentVersion version,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (hit.Kind != ContentKind.ModPack)
        {
            return Result<ModpackPreparation>.Fail(
                "content.invalid_kind",
                "只有整合包可以进入实例版本页的整合包模式。");
        }

        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = OperationKind.Download,
                Title = hit.Name,
                StageId = "modpack.prepare",
                Source = hit.SourceLabel,
                CanCancel = false,
                CanRetry = false,
            },
            progress,
            MapContentProgress);

        try
        {
            operation.Report(new ContentProgress("resolve", localizer.Get("content.stage.resolve")));
            var resolved = await ResolveVersionFilesAsync(hit, version, null, null, cancellationToken)
                .ConfigureAwait(false);
            if (!resolved.IsSuccess)
            {
                var failed = Result<ModpackPreparation>.Fail(resolved.Error!);
                Finish(operation, failed);
                return failed;
            }

            var primary = resolved.Value!.Files[0];
            var directory = Path.Combine(paths.DownloadsDirectory, "modpacks");
            var downloaded = await DownloadFilesAsync(
                    new ResolvedDownload([primary], []),
                    directory,
                    operation,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!downloaded.IsSuccess)
            {
                var failed = Result<ModpackPreparation>.Fail(downloaded.Error!);
                Finish(operation, failed);
                return failed;
            }

            var archivePath = Path.Combine(directory, primary.FileName);
            operation.Report(new ContentProgress("inspect", localizer.Get("content.stage.inspect")));
            var metadata = ModpackArchiveInspector.Read(archivePath);
            if (!metadata.IsSuccess)
            {
                var failed = Result<ModpackPreparation>.Fail(metadata.Error!);
                Finish(operation, failed);
                return failed;
            }

            var size = primary.Size is > 0
                ? primary.Size.Value
                : File.Exists(archivePath) ? new FileInfo(archivePath).Length : 0;
            var prepared = Result<ModpackPreparation>.Ok(new ModpackPreparation(archivePath, metadata.Value!, size));
            Finish(operation, prepared);
            return prepared;
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            throw;
        }
        catch (Exception exception)
        {
            operation.Fail(OperationErrors.FromException("modpack.prepare_failed", exception));
            throw;
        }
    }

    public async Task<Result<ModpackImportResult>> DeployModpackAsync(
        ModpackDeploymentRequest request,
        IProgress<ContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var operation = new OperationProgressBridge<ContentProgress>(
            operations,
            new OperationStart
            {
                Kind = OperationKind.Import,
                Title = request.InstanceName,
                StageId = "modpack",
                CanCancel = false,
                CanRetry = false,
            },
            progress,
            MapContentProgress);

        try
        {
            if (!File.Exists(request.ArchivePath))
            {
                var missing = Result<ModpackImportResult>.Fail(
                    "modpack.not_found",
                    $"整合包归档不存在：{request.ArchivePath}");
                Finish(operation, missing);
                return missing;
            }

            operation.Report(new ContentProgress("create", localizer.Get("content.stage.createInstance")));
            var createResult = await instances
                .CreateAsync(
                    TrimName(request.InstanceName),
                    request.GameVersion,
                    request.Loader,
                    request.LoaderVersion,
                    fabricApiVersion: null,
                    optiFineVersion: null,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!createResult.IsSuccess)
            {
                var failed = Result<ModpackImportResult>.Fail(createResult.Error!);
                Finish(operation, failed);
                return failed;
            }

            var instance = createResult.Value!;
            operation.Report(new ContentProgress("import", localizer.Get("content.stage.import")));
            Result<ModpackImportResult> import;
            try
            {
                import = await ImportArchiveAsync(instance, request.ArchivePath, operation, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await RollbackCreatedInstanceAsync(instance.Id).ConfigureAwait(false);
                operation.Cancel();
                throw;
            }

            if (!import.IsSuccess)
            {
                var rollback = await RollbackCreatedInstanceAsync(instance.Id).ConfigureAwait(false);
                var failed = rollback is null
                    ? import
                    : Result<ModpackImportResult>.Fail(
                        import.Error!.Code,
                        import.Error.Message,
                        $"整合包导入失败后无法删除本次新建的实例 {instance.Id}：{rollback}");
                Finish(operation, failed);
                return failed;
            }

            try
            {
                var gameDir = InstancePaths.GetGameDirectory(paths, instance);
                var manifestResult = ModpackInPlaceUpdater.RecordInitialManifest(
                    gameDir,
                    request.ArchivePath,
                    import.Value?.Name,
                    import.Value?.Version);
                if (!manifestResult.IsSuccess)
                {
                    logger.LogWarning(
                        "记录整合包初始托管清单失败（实例 {InstanceId}）：{Error}",
                        instance.Id,
                        manifestResult.Error?.Message);
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "记录整合包初始托管清单时发生异常（实例 {InstanceId}）。", instance.Id);
            }

            Finish(operation, import);
            return import;
        }
        catch (Exception exception)
        {
            if (exception is OperationCanceledException)
            {
                throw;
            }

            operation.Fail(OperationErrors.FromException("modpack.deploy_failed", exception));
            throw;
        }
    }


    /// <summary>
    /// 删除部署失败时本次新建的实例。返回 null 表示回滚成功；否则返回删除失败原因，
    /// 由调用方写入失败详情（不得把未删除的实例描述为已回滚）。
    /// </summary>
    private async Task<string?> RollbackCreatedInstanceAsync(string instanceId)
    {
        try
        {
            var rollback = await instances.RollbackCreatedInstanceAsync(instanceId, CancellationToken.None).ConfigureAwait(false);
            if (rollback.IsSuccess)
            {
                return null;
            }

            logger.LogError(
                "回滚整合包实例 {InstanceId} 失败：{Error}",
                instanceId,
                rollback.Error);
            return rollback.Error?.Message ?? "删除实例失败。";
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "回滚整合包实例 {InstanceId} 时发生异常。", instanceId);
            return exception.Message;
        }
    }

    private async Task<Result<ModpackImportResult>> ImportArchiveAsync(
        GameInstance instance,
        string archivePath,
        IProgress<ContentProgress>? progress,
        CancellationToken cancellationToken)
    {
        var forwarding = new ForwardingProgress<ModpackProgress>(update =>
            progress?.Report(new ContentProgress(update.Stage, update.Message, update.Completed, update.Total)
            {
                CompletedBytes = update.CompletedBytes,
                TotalBytes = update.TotalBytes,
                BytesPerSecond = update.BytesPerSecond,
                CurrentFile = update.CurrentFile,
            }));
        var result = await modpacks
            .ImportAsync(instance.Id, archivePath, forwarding, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<ModpackImportResult>.Fail(result.Error!);
        }

        var report = result.Value!;
        return Result<ModpackImportResult>.Ok(new ModpackImportResult(
            report.Name,
            report.Version,
            report.DownloadedFiles,
            report.SkippedFiles,
            report.OverrideFiles,
            report.Warnings,
            archivePath,
            instance.Id));
    }

    private async Task<Result<string>> DownloadModpackArchiveAsync(
        ContentHit hit,
        string? gameVersion,
        string? loader,
        IProgress<ContentProgress>? progress,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveFilesAsync(hit, gameVersion, loader, cancellationToken).ConfigureAwait(false);
        if (!resolved.IsSuccess)
        {
            return Result<string>.Fail(resolved.Error!);
        }

        var primary = resolved.Value!.Files[0];
        var directory = Path.Combine(paths.DownloadsDirectory, "modpacks");
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, primary.FileName);

        var downloadResult = await DownloadFilesAsync(
                new ResolvedDownload([primary], []),
                directory,
                progress,
                cancellationToken)
            .ConfigureAwait(false);

        return downloadResult.IsSuccess
            ? Result<string>.Ok(destination)
            : Result<string>.Fail(downloadResult.Error!);
    }

    private async Task<Result<ResolvedDownload>> ResolveFilesAsync(
        ContentHit hit,
        string? gameVersion,
        string? loader,
        CancellationToken cancellationToken)
    {
        var primary = hit.Source switch
        {
            ContentSource.Modrinth => await ResolveModrinthAsync(hit, gameVersion, loader, cancellationToken)
                .ConfigureAwait(false),
            ContentSource.CurseForge => await ResolveCurseForgeAsync(hit, gameVersion, loader, cancellationToken)
                .ConfigureAwait(false),
            _ => Result<RemoteFile>.Fail("content.invalid_source", "未知的下载来源。"),
        };
        if (!primary.IsSuccess)
        {
            return Result<ResolvedDownload>.Fail(primary.Error!);
        }

        var files = new List<RemoteFile> { primary.Value! };
        var warnings = new List<string>();

        // Modrinth Mod 的必需依赖按项目递归补齐；CurseForge 交给 CurseForgeService。
        if (hit.Source == ContentSource.Modrinth && hit.Kind == ContentKind.Mod)
        {
            await AddModrinthDependenciesAsync(
                    primary.Value!,
                    gameVersion,
                    loader,
                    files,
                    warnings,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { hit.Id },
                    depth: 0,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return Result<ResolvedDownload>.Ok(new ResolvedDownload(files, warnings));
    }

    private async Task<Result<RemoteFile>> ResolveModrinthAsync(
        ContentHit hit,
        string? gameVersion,
        string? loader,
        CancellationToken cancellationToken)
    {
        var versions = await modrinth
            .GetVersionsAsync(hit.Id, gameVersion, loader, cancellationToken)
            .ConfigureAwait(false);
        if (!versions.IsSuccess)
        {
            return Result<RemoteFile>.Fail(versions.Error!);
        }

        var version = PickModrinthVersion(versions.Value!);
        return ToRemoteFile(hit, version);
    }

    private static ModrinthVersion? PickModrinthVersion(IReadOnlyList<ModrinthVersion> versions) =>
        versions
            .OrderBy(version => ReleaseRank(version.VersionType))
            .ThenByDescending(version => version.DatePublished)
            .FirstOrDefault();

    private static int ReleaseRank(string? versionType) => versionType?.ToLowerInvariant() switch
    {
        "release" => 0,
        "beta" => 1,
        "alpha" => 2,
        _ => 3,
    };

    private static Result<RemoteFile> ToRemoteFile(ContentHit hit, ModrinthVersion? version)
    {
        var file = version?.PrimaryFile;
        if (file is null)
        {
            return Result<RemoteFile>.Fail(
                "modrinth.no_file",
                $"{hit.Name} 没有可下载的文件。");
        }

        if (!TryCreateModrinthUri(file.Url, out var uri))
        {
            return Result<RemoteFile>.Fail(
                "modrinth.invalid_url",
                $"{hit.Name} 的文件地址不受支持：{file.Url}");
        }

        if (!IsSafeFileName(file.Filename))
        {
            return Result<RemoteFile>.Fail(
                "modrinth.invalid_file_name",
                $"{hit.Name} 返回了不安全的文件名。");
        }

        return Result<RemoteFile>.Ok(new RemoteFile(
            file.Filename,
            uri,
            file.Hashes.Sha1,
            file.Size > 0 ? file.Size : null,
            version!.Id,
            version.ProjectId));
    }

    private async Task<Result<RemoteFile>> ResolveCurseForgeAsync(
        ContentHit hit,
        string? gameVersion,
        string? loader,
        CancellationToken cancellationToken)
    {
        if (!int.TryParse(hit.Id, out var projectId) || projectId <= 0)
        {
            return Result<RemoteFile>.Fail("curseforge.invalid_project", "CurseForge 项目 ID 无效。");
        }

        var mod = await curseForgeClient.GetModAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (!mod.IsSuccess)
        {
            return Result<RemoteFile>.Fail(mod.Error!);
        }

        var mappedLoader = CurseForgeLoaders.FromInstanceLoader(loader);
        CurseForgeFile? chosen = null;
        var index = mod.Value!.LatestFilesIndexes
            .Where(item => item.FileId > 0)
            .Where(item => mappedLoader is null || item.ModLoader == (int)mappedLoader.Value)
            .Where(item => string.IsNullOrWhiteSpace(gameVersion) ||
                           string.Equals(item.GameVersion, gameVersion, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.ReleaseType == 1 ? 0 : 1)
            .FirstOrDefault();

        if (index is not null)
        {
            var file = await curseForgeClient
                .GetFileAsync(projectId, index.FileId, cancellationToken)
                .ConfigureAwait(false);
            if (file.IsSuccess)
            {
                chosen = file.Value;
            }
        }

        if (chosen is null)
        {
            var files = await curseForgeClient
                .GetFilesForModAsync(projectId, gameVersion, mappedLoader, 50, 0, cancellationToken)
                .ConfigureAwait(false);
            if (!files.IsSuccess)
            {
                return Result<RemoteFile>.Fail(files.Error!);
            }

            chosen = files.Value!
                .Where(file => string.IsNullOrWhiteSpace(gameVersion) || file.SupportsGameVersion(gameVersion))
                .Where(file => mappedLoader is null || file.SupportsLoader(mappedLoader.Value))
                .OrderBy(file => file.ReleaseType == 1 ? 0 : 1)
                .ThenByDescending(file => file.FileDate)
                .FirstOrDefault();
        }

        if (chosen is null)
        {
            return Result<RemoteFile>.Fail(
                "curseforge.no_compatible_file",
                $"{hit.Name} 没有适用于当前实例的文件。");
        }

        var url = chosen.DownloadUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            var resolved = await curseForgeClient
                .GetDownloadUrlAsync(projectId, chosen.Id, cancellationToken)
                .ConfigureAwait(false);
            url = resolved.IsSuccess ? resolved.Value : null;
        }

        if (!CurseForgeDownloads.TryCreateUri(url, out var uri))
        {
            return Result<RemoteFile>.Fail(
                "curseforge.distribution_restricted",
                $"{hit.Name} 没有可用的 CurseForge CDN 地址；作者可能禁止第三方分发。");
        }

        if (!IsSafeFileName(chosen.FileName))
        {
            return Result<RemoteFile>.Fail("curseforge.invalid_file_name", "CurseForge 返回了不安全的文件名。");
        }

        return Result<RemoteFile>.Ok(new RemoteFile(
            chosen.FileName,
            uri,
            chosen.Sha1,
            chosen.FileLength > 0 ? chosen.FileLength : null,
            chosen.Id.ToString(),
            projectId.ToString()));
    }

    private async Task AddModrinthDependenciesAsync(
        RemoteFile file,
        string? gameVersion,
        string? loader,
        List<RemoteFile> files,
        List<string> warnings,
        HashSet<string> visitedProjects,
        int depth,
        CancellationToken cancellationToken)
    {
        if (files.Count >= MaxDependencyFiles)
        {
            const string warning = "Modrinth 必需依赖数量超过 128 个，已停止继续解析；请手动检查整合包依赖。";
            if (!warnings.Contains(warning, StringComparer.Ordinal))
            {
                warnings.Add(warning);
            }

            return;
        }

        if (depth >= MaxDependencyDepth || string.IsNullOrWhiteSpace(file.VersionId))
        {
            if (depth >= MaxDependencyDepth)
            {
                warnings.Add("Modrinth 依赖层级超过限制，请手动检查缺失的依赖。");
            }

            return;
        }

        var version = await modrinth.GetVersionAsync(file.VersionId, cancellationToken).ConfigureAwait(false);
        if (!version.IsSuccess)
        {
            warnings.Add($"读取 {file.FileName} 的依赖失败：{version.Error!.Message}");
            return;
        }

        foreach (var dependency in version.Value!.Dependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (files.Count >= MaxDependencyFiles)
            {
                const string warning = "Modrinth 必需依赖数量超过 128 个，已停止继续解析；请手动检查整合包依赖。";
                if (!warnings.Contains(warning, StringComparer.Ordinal))
                {
                    warnings.Add(warning);
                }

                return;
            }
            if (!string.Equals(dependency.DependencyType, "required", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(dependency.ProjectId))
            {
                continue;
            }

            if (!visitedProjects.Add(dependency.ProjectId))
            {
                continue;
            }

            ModrinthVersion? dependencyVersion = null;
            if (!string.IsNullOrWhiteSpace(dependency.VersionId))
            {
                var exact = await modrinth
                    .GetVersionAsync(dependency.VersionId, cancellationToken)
                    .ConfigureAwait(false);
                dependencyVersion = exact.IsSuccess ? exact.Value : null;
            }

            if (dependencyVersion is null)
            {
                var candidates = await modrinth
                    .GetVersionsAsync(dependency.ProjectId, gameVersion, loader, cancellationToken)
                    .ConfigureAwait(false);
                dependencyVersion = candidates.IsSuccess ? PickModrinthVersion(candidates.Value!) : null;
            }

            if (dependencyVersion is null)
            {
                warnings.Add($"依赖项目 {dependency.ProjectId} 没有适用于当前实例的版本。");
                continue;
            }

            var dependencyFile = ToRemoteFile(
                new ContentHit(
                    ContentSource.Modrinth,
                    dependency.ProjectId,
                    null,
                    dependency.FileName ?? dependency.ProjectId,
                    string.Empty,
                    null,
                    0,
                    null,
                    null,
                    null,
                    ContentKind.Mod),
                dependencyVersion);
            if (!dependencyFile.IsSuccess)
            {
                warnings.Add(dependencyFile.Error!.Message);
                continue;
            }

            if (files.Any(item => string.Equals(item.FileName, dependencyFile.Value!.FileName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var resolvedDependency = dependencyFile.Value!;
            files.Add(resolvedDependency);
            await AddModrinthDependenciesAsync(
                    resolvedDependency,
                    gameVersion,
                    loader,
                    files,
                    warnings,
                    visitedProjects,
                    depth + 1,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<Result<IReadOnlyList<string>>> DownloadFilesAsync(
        ResolvedDownload resolved,
        string targetDirectory,
        IProgress<ContentProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetDirectory);

        var requests = resolved.Files
            .Select(file => new DownloadRequest(
                Path.Combine(targetDirectory, file.FileName),
                [file.Url],
                file.Sha1,
                HashingAlgorithm.Sha1,
                file.Size,
                file.FileName))
            .ToArray();

        var downloading = localizer.Get("content.stage.download");
        var forwarding = new ForwardingProgress<DownloadProgress>(update =>
            progress?.Report(new ContentProgress(
                "download",
                downloading,
                update.CompletedFiles,
                update.TotalFiles)
            {
                CompletedBytes = update.CompletedBytes,
                TotalBytes = update.IsTotalBytesKnown ? update.TotalBytes : 0,
                BytesPerSecond = update.BytesPerSecond,
                CurrentFile = update.CurrentFile,
            }));

        try
        {
            await downloads.DownloadAsync(requests, forwarding, cancellationToken).ConfigureAwait(false);
        }
        catch (DownloadException exception)
        {
            return Result<IReadOnlyList<string>>.Fail(
                "download.failed",
                $"下载失败：{exception.Message}",
                string.Join("; ", exception.Failures.Take(5)));
        }

        return Result<IReadOnlyList<string>>.Ok(requests
            .Select(request => Path.GetFileName(request.DestinationPath))
            .ToArray());
    }

    private static bool TryCreateModrinthUri(string? value, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) ||
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !(string.Equals(parsed.Host, ModrinthHost, StringComparison.OrdinalIgnoreCase) ||
              parsed.Host.EndsWith("." + ModrinthHost, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool IsSafeFileName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        fileName is not "." and not ".." &&
        string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) &&
        fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static string TrimName(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Length switch
        {
            0 => "整合包实例",
            > 48 => trimmed[..48],
            _ => trimmed,
        };
    }

    private sealed record RemoteFile(
        string FileName,
        Uri Url,
        string? Sha1,
        long? Size,
        string? VersionId,
        string? ProjectId);

    private sealed record ResolvedDownload(
        IReadOnlyList<RemoteFile> Files,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// 内容安装/下载进度映射到任务中心：解析、下载、读取元数据、导入等阶段
    /// 通过稳定 StageId 表达，下载阶段额外提供字节、速度与当前文件。
    /// </summary>
    private static OperationProgressUpdate MapContentProgress(ContentProgress progress) => new()
    {
        StageId = $"content.{progress.Stage}",
        StageText = progress.Message,
        CurrentItem = progress.CurrentFile,
        Completed = progress.CompletedFiles,
        Total = progress.TotalFiles > 0 ? progress.TotalFiles : null,
        BytesDownloaded = progress.CompletedBytes,
        TotalBytes = progress.TotalBytes > 0 ? progress.TotalBytes : null,
        BytesPerSecond = progress.BytesPerSecond > 0 ? progress.BytesPerSecond : null,
    };

    private static void Finish<T>(OperationProgressBridge<ContentProgress> operation, Result<T> result)
    {
        if (result.IsSuccess)
        {
            operation.Complete();
            return;
        }

        operation.Fail(OperationErrors.FromCode(result.Error!.Code, result.Error.Message, result.Error.Detail));
    }

    private sealed class ForwardingProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}

/// <summary>从 .mrpack / CurseForge .zip 中读取创建实例所需的元数据。</summary>
public static class ModpackArchiveInspector
{
    /// <summary>
    /// 清单声明的待安装模组；<see cref="RelativePath"/> 仅 Modrinth .mrpack 提供，
    /// CurseForge 清单只有项目/文件 ID。页面据此展示预览，不解析实际下载内容。
    /// </summary>
    public sealed record ModpackModEntry(string? RelativePath, int? ProjectId, int? FileId);

    public sealed record ModpackMetadata(
        string Name,
        string? GameVersion,
        string Loader,
        string? LoaderVersion,
        string? PackVersion)
    {
        /// <summary>清单声明的待安装模组；<c>null</c> 表示清单没有可读取的文件列表（数量未知）。</summary>
        public IReadOnlyList<ModpackModEntry>? ModFiles { get; init; }

        /// <summary>可靠识别出的模组数量；未知时为 <c>null</c>，不显示为 0。</summary>
        public int? ModCount => ModFiles?.Count;

        /// <summary>
        /// 整合包随附的启动器配置（如 <c>overrides/hmclversion.cfg</c>、<c>mcbbs.packmeta</c>、
        /// <c>overrides/PCL/Setup.ini</c>）及 1.12.2 Cleanroom 切换建议。
        /// </summary>
        public ModpackEmbeddedConfig? EmbeddedConfig { get; init; }
    }

    public static Result<ModpackMetadata> Read(string archivePath)
    {
        if (!File.Exists(archivePath))
        {
            return Result<ModpackMetadata>.Fail("modpack.not_found", $"整合包不存在：{archivePath}");
        }

        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var modrinthIndex = archive.Entries.FirstOrDefault(entry =>
                string.Equals(entry.FullName, "modrinth.index.json", StringComparison.OrdinalIgnoreCase));
            Result<ModpackMetadata> result;
            if (modrinthIndex is not null)
            {
                result = ReadModrinth(modrinthIndex);
            }
            else
            {
                var manifest = archive.Entries.FirstOrDefault(entry =>
                    string.Equals(entry.FullName, "manifest.json", StringComparison.OrdinalIgnoreCase));
                result = manifest is not null
                    ? ReadCurseForge(manifest, archivePath)
                    : Result<ModpackMetadata>.Fail(
                        "modpack.unsupported",
                        "不是受支持的整合包：缺少 modrinth.index.json 或 manifest.json。");
            }

            if (!result.IsSuccess || result.Value is null)
            {
                return result;
            }

            var embedded = ModpackEmbeddedConfigParser.InspectArchive(
                archive,
                result.Value.GameVersion,
                result.Value.Loader);
            return Result<ModpackMetadata>.Ok(result.Value with { EmbeddedConfig = embedded });
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Result<ModpackMetadata>.Fail("modpack.invalid_archive", $"读取整合包失败：{exception.Message}");
        }
    }

    private static Result<ModpackMetadata> ReadModrinth(ZipArchiveEntry indexEntry)
    {
        using var document = JsonDocument.Parse(ReadText(indexEntry));
        var root = document.RootElement;
        var name = GetString(root, "name") ?? "整合包实例";
        var version = GetString(root, "versionId");
        var dependencies = root.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object
            ? deps
            : default;

        var gameVersion = dependencies.ValueKind == JsonValueKind.Object
            ? GetString(dependencies, "minecraft")
            : null;

        var (loader, loaderVersion) = DetectModrinthLoader(dependencies);
        return Result<ModpackMetadata>.Ok(new ModpackMetadata(name, gameVersion, loader, loaderVersion, version)
        {
            ModFiles = ReadModrinthModFiles(root),
        });
    }

    /// <summary>
    /// Modrinth 清单：<c>files</c> 数组的每项都会被下载到对应相对路径。模组数量只统计
    /// 直接位于 <c>mods/</c> 下、且没有被声明为客户端不支持的文件；缺失文件列表时返回 null（未知）。
    /// </summary>
    private static IReadOnlyList<ModpackModEntry>? ReadModrinthModFiles(JsonElement root)
    {
        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var entries = new List<ModpackModEntry>();
        foreach (var file in files.EnumerateArray())
        {
            var path = GetString(file, "path");
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var normalized = path.Replace('\\', '/').TrimStart('/');
            if (!normalized.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) ||
                normalized.EndsWith("/", StringComparison.Ordinal))
            {
                continue;
            }

            if (file.TryGetProperty("env", out var env) &&
                env.ValueKind == JsonValueKind.Object &&
                env.TryGetProperty("client", out var client) &&
                client.ValueKind == JsonValueKind.String &&
                string.Equals(client.GetString(), "unsupported", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            entries.Add(new ModpackModEntry(normalized, null, null));
        }

        return entries;
    }

    /// <summary>
    /// CurseForge 清单：<c>files</c> 中必需（<c>required</c> 缺省为 true）的条目会被安装；
    /// 清单本身不含文件名，预览只显示项目/文件 ID，不猜测文件名。缺失文件列表时返回 null（未知）。
    /// </summary>
    private static IReadOnlyList<ModpackModEntry>? ReadCurseForgeModFiles(JsonElement root)
    {
        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var entries = new List<ModpackModEntry>();
        foreach (var file in files.EnumerateArray())
        {
            var fileId = GetInt(file, "fileID") ?? GetInt(file, "fileId");
            if (fileId is null or <= 0)
            {
                continue;
            }

            if (GetBool(file, "required") == false)
            {
                continue;
            }

            var projectId = GetInt(file, "projectID") ?? GetInt(file, "projectId");
            entries.Add(new ModpackModEntry(null, projectId is > 0 ? projectId : null, fileId));
        }

        return entries;
    }

    private static (string Loader, string? Version) DetectModrinthLoader(JsonElement dependencies)
    {
        if (dependencies.ValueKind != JsonValueKind.Object)
        {
            return ("vanilla", null);
        }

        if (dependencies.TryGetProperty("fabric-loader", out var fabric))
        {
            return ("fabric", fabric.GetString());
        }

        if (dependencies.TryGetProperty("neoforge", out var neoforge))
        {
            return ("neoforge", neoforge.GetString());
        }

        if (dependencies.TryGetProperty("cleanroom", out var cleanroom))
        {
            return ("cleanroom", cleanroom.GetString());
        }

        if (dependencies.TryGetProperty("cleanroom-loader", out var cleanroomLoader))
        {
            return ("cleanroom", cleanroomLoader.GetString());
        }

        if (dependencies.TryGetProperty("forge", out var forge))
        {
            return ("forge", forge.GetString());
        }

        if (dependencies.TryGetProperty("quilt-loader", out _))
        {
            return ("quilt", null);
        }

        return ("vanilla", null);
    }

    private static Result<ModpackMetadata> ReadCurseForge(ZipArchiveEntry manifestEntry, string archivePath)
    {
        using var document = JsonDocument.Parse(ReadText(manifestEntry));
        var root = document.RootElement;
        var name = GetString(root, "name") ?? Path.GetFileNameWithoutExtension(archivePath);
        var version = GetString(root, "version");
        var minecraft = root.TryGetProperty("minecraft", out var mc) && mc.ValueKind == JsonValueKind.Object
            ? mc
            : default;
        var gameVersion = minecraft.ValueKind == JsonValueKind.Object ? GetString(minecraft, "version") : null;

        var loader = "vanilla";
        string? loaderVersion = null;
        if (minecraft.ValueKind == JsonValueKind.Object &&
            minecraft.TryGetProperty("modLoaders", out var loaders) &&
            loaders.ValueKind == JsonValueKind.Array)
        {
            var primary = loaders.EnumerateArray().FirstOrDefault(item => GetBool(item, "primary") == true);
            var id = primary.ValueKind == JsonValueKind.Undefined
                ? loaders.EnumerateArray().Select(item => GetString(item, "id")).FirstOrDefault()
                : GetString(primary, "id");
            if (!string.IsNullOrWhiteSpace(id))
            {
                var separator = id.IndexOf('-');
                loader = (separator < 0 ? id : id[..separator]).ToLowerInvariant();
                loaderVersion = separator < 0 ? null : id[(separator + 1)..];
            }
        }

        return Result<ModpackMetadata>.Ok(new ModpackMetadata(name, gameVersion, loader, loaderVersion, version)
        {
            ModFiles = ReadCurseForgeModFiles(root),
        });
    }

    private const long MaxMetadataEntryBytes = 4L * 1024 * 1024;

    private static string ReadText(ZipArchiveEntry entry)
    {
        if (entry.Length < 0 || entry.Length > MaxMetadataEntryBytes)
        {
            throw new InvalidDataException(
                $"整合包元数据条目过大：{entry.FullName}（上限 {MaxMetadataEntryBytes / (1024 * 1024)} MiB）。");
        }

        using var source = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long totalBytes = 0;

        while (true)
        {
            var read = source.Read(chunk, 0, chunk.Length);
            if (read == 0)
            {
                break;
            }

            if (read > MaxMetadataEntryBytes - totalBytes)
            {
                throw new InvalidDataException(
                    $"整合包元数据条目过大：{entry.FullName}（上限 {MaxMetadataEntryBytes / (1024 * 1024)} MiB）。");
            }

            buffer.Write(chunk, 0, read);
            totalBytes += read;
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer);
        return reader.ReadToEnd();
    }

    private static string? GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? GetInt(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var result)
            ? result
            : null;

    private static bool? GetBool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;
}
