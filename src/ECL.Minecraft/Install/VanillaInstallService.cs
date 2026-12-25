// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Localization;
using Ecl.Core.Storage;
using Ecl.Download;
using Ecl.Minecraft.Engine.Snapshots;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Java;
using Ecl.Minecraft.Loaders;
using Ecl.Minecraft.Versions;
using Ecl.Operations;
using Microsoft.Extensions.Logging;

namespace Ecl.Minecraft.Install;

public sealed class VanillaInstallService : IVersionInstallService, IInstanceConfigurationInstaller
{
    private const string OfficialLibrariesRoot = "https://libraries.minecraft.net/";
    private const string OfficialAssetsRoot = "https://resources.download.minecraft.net/";
    private const string CleanroomReleasesRoot =
        "https://github.com/CleanroomMC/Cleanroom/releases/download";
    private const string OptiFineRoot = "https://bmclapi2.bangbang93.com/optifine";

    private readonly IInstanceService _instances;
    private readonly IAppPaths _paths;
    private readonly IDownloadService _downloads;
    private readonly DownloadSourceResolver _sources;
    private readonly ILoaderCatalog _catalog;
    private readonly IJavaSelectionService _javaSelection;
    private readonly IForgeProcessorRunner _forgeRunner;
    private readonly ILocalizer _localizer;
    private readonly IOperationService? _operations;
    private readonly ILogger<VanillaInstallService> _logger;
    private readonly ISharedJsonTransactionService? _sharedJson;
    private readonly ISnapshotProtectionService? _snapshotProtection;

    public VanillaInstallService(
        IInstanceService instances,
        IAppPaths paths,
        IDownloadService downloads,
        DownloadSourceResolver sources,
        ILoaderCatalog catalog,
        IJavaSelectionService javaSelection,
        IForgeProcessorRunner forgeRunner,
        ILocalizer localizer,
        ILogger<VanillaInstallService> logger,
        IOperationService? operations = null,
        ISharedJsonTransactionService? sharedJson = null,
        ISnapshotProtectionService? snapshotProtection = null)
    {
        _instances = instances;
        _paths = paths;
        _downloads = downloads;
        _sources = sources;
        _catalog = catalog;
        _javaSelection = javaSelection;
        _forgeRunner = forgeRunner;
        _localizer = localizer;
        _operations = operations;
        _logger = logger;
        _sharedJson = sharedJson;
        _snapshotProtection = snapshotProtection;
    }

    public async Task<Result<InstallReport>> InstallAsync(
        string instanceId,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var outcome = await RunInstallAsync(instanceId, progress, cancellationToken).ConfigureAwait(false);
        if (outcome.IsSuccess)
        {
            return Result<InstallReport>.Ok(outcome.Report!);
        }

        // 取消沿用既有语义（Operation 已标记为取消，调用方按取消处理），其余失败返回错误。
        if (string.Equals(outcome.Error!.Code, "install.cancelled", StringComparison.Ordinal))
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return Result<InstallReport>.Fail(outcome.Error!);
    }

    public async Task<InstallOutcome> ReconfigureAsync(
        string instanceId,
        string gameVersion,
        string loader,
        string? loaderVersion = null,
        string? fabricApiVersion = null,
        string? optiFineVersion = null,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var original = await _instances.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (original is null)
        {
            return Failed("install.instance_missing", _localizer.Get("install.error.instanceMissing", instanceId));
        }

        // F-04 §8.8：先准备目标配置（不写元数据），文件/共享 JSON 事务提交后再写元数据。
        var target = InstanceService.PreviewConfiguration(
            original,
            gameVersion,
            loader,
            loaderVersion,
            fabricApiVersion,
            optiFineVersion);
        if (!target.IsSuccess)
        {
            return Failed(target.Error!);
        }

        if (_snapshotProtection is not null)
        {
            var protection = await _snapshotProtection.EnsureAsync(
                instanceId,
                SnapshotProtectionRequirement.Required,
                SnapshotOrigin.PreChange,
                cancellationToken).ConfigureAwait(false);
            if (!protection.IsSuccess)
            {
                return Failed(protection.Error!);
            }
        }

        return await ApplyConfigurationAsync(instanceId, target.Value!, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 已确定目标配置后的文件安装与元数据提交（F-03 §3.4 唯一允许的顺序）：
    /// 共享 JSON/文件事务提交 → 实例元数据提交 → 失败时元数据保持旧值。
    /// 调用方负责快照、生命周期 journal 与提交后校验。
    /// </summary>
    public async Task<InstallOutcome> ApplyConfigurationAsync(
        string instanceId,
        GameInstance target,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        InstallOutcome outcome;
        try
        {
            outcome = await RunInstallAsync(instanceId, progress, cancellationToken, target)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // 文件级回滚状态未知；元数据尚未提交，实例仍指向旧配置。
            var error = new EclError("install.failed", _localizer.Get("install.failed", exception.Message));
            var rollback = new InstallRollbackResult(
                [],
                [$"rollback state unknown: {exception.Message}"]);
            return InstallOutcome.Fail(new InstallFailure(
                error,
                rollback,
                MetadataRestored: true,
                DiagnosticPath: null));
        }

        if (!outcome.IsSuccess)
        {
            // 安装失败时共享 JSON 已由安装事务撤销；元数据从未写入，实例仍使用旧配置。
            return outcome;
        }

        var metadata = await _instances.UpdateConfigurationAsync(
            instanceId,
            target.GameVersion,
            target.Loader,
            target.LoaderVersion,
            target.FabricApiVersion,
            target.OptiFineVersion,
            cancellationToken).ConfigureAwait(false);
        if (!metadata.IsSuccess)
        {
            var failure = new InstallFailure(
                new EclError(
                    "install.metadata_failed",
                    "文件已安装，但实例配置未能提交；当前实例仍使用旧配置。",
                    metadata.Error?.Message),
                InstallRollbackResult.Empty,
                MetadataRestored: true,
                DiagnosticPath: null);
            return InstallOutcome.Fail(failure);
        }

        _logger.LogInformation(
            "实例 {InstanceId} 已完成原地配置变更；旧版本文件保留以便安全回退。",
            instanceId);
        return outcome;
    }

    /// <summary>
    /// 实际安装流程：所有失败分支都只返回事务的真实结果（回滚是否完整、诊断文件位置），
    /// 不在这里猜测实例是否已回到原状态。
    /// </summary>
    private async Task<InstallOutcome> RunInstallAsync(
        string instanceId,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken,
        GameInstance? configurationOverride = null)
    {
        var instance = configurationOverride ?? await _instances.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return Failed("install.instance_missing", _localizer.Get("install.error.instanceMissing", instanceId));
        }

        if (!LoaderKinds.TryParse(instance.Loader, out var loaderKind))
        {
            return Failed(
                "install.unsupported_loader",
                _localizer.Get("install.error.unsupportedLoader"));
        }

        if (loaderKind != LoaderKind.Vanilla && string.IsNullOrWhiteSpace(instance.LoaderVersion))
        {
            return Failed(
                "install.loader_version_missing",
                _localizer.Get("install.error.loaderVersionMissing"));
        }

        var transaction = new InstallTransaction();

        // 整个安装只登记一个任务：下载批次复用该任务，不再产生重复条目。
        using var operation = new OperationProgressBridge<InstallProgress>(
            _operations,
            new OperationStart
            {
                Kind = OperationKind.Install,
                Title = _localizer.Get("install.task.title", instance.Name),
                StageId = "install",
                Source = "Mojang",
                CanCancel = true,
                CanRetry = true,
            },
            progress,
            MapInstallProgress);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = cancellation.Token;
        operation.AttachControl(cancellation, retryToken => InstallAsync(instanceId, progress, retryToken));

        try
        {
            var result = await InstallCoreAsync(instance, loaderKind, transaction, operation, cancellationToken)
                .ConfigureAwait(false);

            if (result.IsSuccess)
            {
                var sharedTransactions = transaction.SharedTransactions.ToArray();
                transaction.Commit();
                if (_sharedJson is not null)
                {
                    foreach (var sharedTransaction in sharedTransactions)
                    {
                        var confirmed = await _sharedJson
                            .ConfirmAsync(sharedTransaction, CancellationToken.None)
                            .ConfigureAwait(false);
                        if (!confirmed.IsSuccess)
                        {
                            _logger.LogWarning(
                                "安装成功后清理共享事务 {TransactionId} 的恢复材料失败：{Code}",
                                sharedTransaction,
                                confirmed.Error!.Code);
                        }
                    }
                }

                operation.Complete();
                return InstallOutcome.Ok(result.Value!);
            }

            return await FailedWithRollbackAsync(instance, transaction, operation, result.Error!).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            var error = new EclError("install.cancelled", _localizer.Get("install.cancelled"));
            return await FailedWithRollbackAsync(instance, transaction, operation, error, failOperation: false).ConfigureAwait(false);
        }
        catch (DownloadException exception)
        {
            operation.Fail(new OperationError(
                exception.Kind,
                "install.download_failed",
                exception.Message,
                exception.Failures.FirstOrDefault()));
            _logger.LogError(exception, "安装实例 {InstanceId} 时下载失败。", instance.Id);
            var error = new EclError(
                "install.download_failed",
                _localizer.Get("install.downloadFailed", exception.Message),
                string.Join("; ", exception.Failures.Take(5)));
            return await FailedWithRollbackAsync(instance, transaction, operation, error, failOperation: false).ConfigureAwait(false);
        }
        catch (SharedJsonInstallException exception)
        {
            operation.Fail(ToOperationError(exception.Error));
            _logger.LogError(
                "安装实例 {InstanceId} 时共享 JSON 事务失败：{Code} {Message}",
                instance.Id,
                exception.Error.Code,
                exception.Error.Message);
            return await FailedWithRollbackAsync(instance, transaction, operation, exception.Error, failOperation: false).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException
                                              or InvalidOperationException or InvalidDataException
                                              or System.ComponentModel.Win32Exception)
        {
            operation.Fail(OperationErrors.FromException("install.failed", exception));
            _logger.LogError(exception, "安装实例 {InstanceId} 失败。", instance.Id);
            var error = new EclError("install.failed", _localizer.Get("install.failed", exception.Message));
            return await FailedWithRollbackAsync(instance, transaction, operation, error, failOperation: false).ConfigureAwait(false);
        }
    }

    /// <summary>回滚并提供可验证的失败结果；诊断文件路径与回滚失败项一并返回。</summary>
    private async Task<InstallOutcome> FailedWithRollbackAsync(
        GameInstance instance,
        InstallTransaction transaction,
        OperationProgressBridge<InstallProgress> operation,
        EclError error,
        bool failOperation = true)
    {
        var rollback = transaction.Rollback();
        var actions = rollback.Actions.ToList();
        var failures = rollback.Failures.ToList();
        if (_sharedJson is not null)
        {
            foreach (var transactionId in transaction.SharedTransactions)
            {
                var reverted = await _sharedJson.RevertAsync(transactionId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!reverted.IsSuccess)
                {
                    failures.Add($"shared {transactionId}: {reverted.Error!.Code}");
                }
                else if (reverted.Value!.State == SharedJsonTransactionState.NeedsRecovery)
                {
                    failures.Add(
                        $"shared {transactionId}: needs recovery ({reverted.Value.ErrorCode}: {reverted.Value.ErrorMessage})");
                }
                else
                {
                    foreach (var target in reverted.Value!.Targets)
                    {
                        actions.Add($"reverted shared {target.TargetPath}");
                    }
                }
            }

            transaction.ClearSharedTransactions();
        }

        rollback = new InstallRollbackResult(actions, failures);
        var diagnosticPath = WriteDiagnostics(instance, error, rollback.Actions);
        if (failOperation)
        {
            operation.Fail(ToOperationError(error));
        }

        return InstallOutcome.Fail(new InstallFailure(
            error,
            rollback,
            MetadataRestored: failures.Count == 0,
            diagnosticPath));
    }

    /// <summary>还没有开始写入（或写入前就失败）时使用的失败结果。</summary>
    private static InstallOutcome Failed(string code, string message) =>
        Failed(new EclError(code, message));

    private static InstallOutcome Failed(EclError error) =>
        InstallOutcome.Fail(new InstallFailure(
            error,
            InstallRollbackResult.Empty,
            MetadataRestored: true,
            DiagnosticPath: null));

    private static InstallRollbackResult WithMetadataFailure(InstallRollbackResult rollback, string failure) =>
        new(rollback.Actions, [.. rollback.Failures, failure]);

    /// <summary>把实例记录恢复为变更前的原值；返回元数据是否确实恢复。</summary>
    private async Task<bool> RestoreConfigurationAsync(GameInstance original)
    {
        try
        {
            var restored = await _instances
                .RestoreConfigurationAsync(original, CancellationToken.None)
                .ConfigureAwait(false);
            if (!restored.IsSuccess)
            {
                _logger.LogWarning(
                    "实例 {InstanceId} 的元数据未能恢复为变更前的值：{Error}",
                    original.Id,
                    restored.Error);
            }

            return restored.IsSuccess;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "恢复实例 {InstanceId} 元数据时失败。", original.Id);
            return false;
        }
    }

    private async Task<Result<InstallReport>> InstallCoreAsync(
        GameInstance instance,
        LoaderKind loaderKind,
        InstallTransaction transaction,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var total = Stopwatch.StartNew();

        MinecraftVersion version;
        ForgeInstallPlan? forgePlan = null;

        if (loaderKind == LoaderKind.Cleanroom)
        {
            var cleanroomResult = await InstallCleanroomLoaderAsync(instance, transaction, progress, cancellationToken)
                .ConfigureAwait(false);
            if (!cleanroomResult.IsSuccess)
            {
                return Result<InstallReport>.Fail(cleanroomResult.Error!);
            }

            version = cleanroomResult.Value!;
        }
        else
        {
            var baseResult = await ResolveBaseVersionAsync(instance, loaderKind, transaction, progress, cancellationToken)
                .ConfigureAwait(false);
            if (!baseResult.IsSuccess)
            {
                return Result<InstallReport>.Fail(baseResult.Error!);
            }

            version = baseResult.Value!;

            if (LoaderKinds.UsesInstaller(loaderKind))
            {
                var planResult = await PrepareForgeInstallerAsync(
                        instance,
                        loaderKind,
                        version,
                        transaction,
                        progress,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!planResult.IsSuccess)
                {
                    return Result<InstallReport>.Fail(planResult.Error!);
                }

                forgePlan = planResult.Value!;
                version = forgePlan.Version;
            }
        }

        var downloadedFiles = 0;
        var skippedFiles = 0;
        long bytes = 0;

        var mainFiles = await InstallMainFilesAsync(
                instance,
                version,
                transaction,
                progress,
                cancellationToken)
            .ConfigureAwait(false);
        if (!mainFiles.IsSuccess)
        {
            return Result<InstallReport>.Fail(mainFiles.Error!);
        }

        Add(mainFiles.Value!, ref downloadedFiles, ref skippedFiles, ref bytes);

        var components = new List<string>();

        if (forgePlan is not null)
        {
            if (ForgeProcessorPlanner.HasClientProcessors(forgePlan.Profile))
            {
                var processors = await InstallForgeProcessorLibrariesAsync(
                        forgePlan,
                        transaction,
                        progress,
                        cancellationToken)
                    .ConfigureAwait(false);
                Add(processors, ref downloadedFiles, ref skippedFiles, ref bytes);

                var javaResult = await ResolveInstallJavaAsync(instance, version, cancellationToken)
                    .ConfigureAwait(false);
                if (!javaResult.IsSuccess)
                {
                    return Result<InstallReport>.Fail(javaResult.Error!);
                }

                var patchedPath = ForgeProcessorPlanner.ResolveClientPatchedPath(
                    forgePlan.Profile,
                    _paths.LibrariesDirectory);
                if (!string.IsNullOrWhiteSpace(patchedPath))
                {
                    // processors 生成的是派生客户端 jar，不属于下载列表；失败时同样要清理。
                    transaction.TrackFile(patchedPath);
                }

                var runResult = await _forgeRunner
                    .RunAsync(
                        new ForgeProcessorRunRequest(
                            javaResult.Value!,
                            forgePlan.InstallerPath,
                            VersionFilePlanner.GetClientJarPath(_paths, instance.VersionId),
                            instance.GameVersion,
                            ForgeProcessorPlanner.ClientSide,
                            forgePlan.Profile),
                        progress,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!runResult.IsSuccess)
                {
                    return Result<InstallReport>.Fail(runResult.Error!);
                }
            }

            // spec 0 没有 processors，直接使用 -universal.jar；但仍然算安装了加载器组件。
            components.Add($"{LoaderKinds.ToId(loaderKind)}:{instance.LoaderVersion}");
        }

        if (loaderKind == LoaderKind.Fabric)
        {
            var fabricApi = await InstallFabricApiAsync(instance, transaction, progress, cancellationToken)
                .ConfigureAwait(false);
            if (!fabricApi.IsSuccess)
            {
                return Result<InstallReport>.Fail(fabricApi.Error!);
            }

            Add(fabricApi.Value!.Result, ref downloadedFiles, ref skippedFiles, ref bytes);
            components.Add($"fabric-api:{fabricApi.Value.Version}");
        }

        if (loaderKind is LoaderKind.Cleanroom or LoaderKind.Forge &&
            !string.IsNullOrWhiteSpace(instance.OptiFineVersion))
        {
            var optiFine = await InstallOptiFineAsync(instance, transaction, progress, cancellationToken)
                .ConfigureAwait(false);
            if (!optiFine.IsSuccess)
            {
                return Result<InstallReport>.Fail(optiFine.Error!);
            }

            Add(optiFine.Value!.Result, ref downloadedFiles, ref skippedFiles, ref bytes);
            components.Add($"optifine:{instance.OptiFineVersion}");
        }

        total.Stop();
        var report = new InstallReport(
            instance.VersionId,
            downloadedFiles,
            skippedFiles,
            bytes,
            total.Elapsed,
            components);

        Report(
            progress,
            InstallStage.Completed,
            "install.stage.completed",
            downloadedFiles + skippedFiles,
            downloadedFiles + skippedFiles,
            bytes,
            bytes,
            null);

        _logger.LogInformation(
            "实例 {InstanceId} 安装完成：加载器 {Loader}，下载 {Downloaded}，跳过 {Skipped}，{Bytes} 字节，耗时 {Duration}。",
            instance.Id,
            instance.Loader,
            downloadedFiles,
            skippedFiles,
            bytes,
            total.Elapsed);

        return Result<InstallReport>.Ok(report);
    }

    /// <summary>写入失败诊断文件；返回真实路径，写入失败时返回 null（由调用方如实报告）。</summary>
    private string? WriteDiagnostics(GameInstance instance, EclError error, IReadOnlyList<string> rollbackActions)
    {
        try
        {
            var path = InstallTransaction.WriteDiagnostics(_paths, instance, error, rollbackActions);
            _logger.LogInformation("安装失败诊断已写入 {Path}。", path);
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(exception, "写入安装失败诊断失败。");
            return null;
        }
    }

    private async Task<Result<MinecraftVersion>> ResolveBaseVersionAsync(
        GameInstance instance,
        LoaderKind loaderKind,
        InstallTransaction transaction,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        Report(progress, InstallStage.Manifest, "install.stage.manifest", 0, 0, 0, 0, null);

        var manifestText = await _downloads
            .DownloadTextAsync(_sources.GetManifestCandidates(), cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var manifest = JsonSerializer.Deserialize<VersionManifest>(manifestText, EclJson.Default);
        if (manifest is null || manifest.Versions.Count == 0)
        {
            return Result<MinecraftVersion>.Fail("install.manifest_invalid", _localizer.Get("install.error.manifestInvalid"));
        }

        var entry = manifest.Versions.FirstOrDefault(
            item => string.Equals(item.Id, instance.GameVersion, StringComparison.Ordinal));

        if (entry is null)
        {
            return Result<MinecraftVersion>.Fail(
                "install.version_not_found",
                _localizer.Get("install.error.versionNotFound", instance.GameVersion));
        }

        Report(progress, InstallStage.Version, "install.stage.version", 0, 0, 0, 0, null);

        var baseVersion = await ResolveVersionChainAsync(entry, manifest, transaction, cancellationToken).ConfigureAwait(false);
        if (baseVersion is null)
        {
            return Result<MinecraftVersion>.Fail("install.version_invalid", _localizer.Get("install.error.versionInvalid"));
        }

        if (loaderKind != LoaderKind.Fabric)
        {
            return Result<MinecraftVersion>.Ok(baseVersion);
        }

        Report(progress, InstallStage.Loader, "install.stage.loader", 0, 0, 0, 0, null);

        var profile = await _catalog
            .GetFabricProfileAsync(instance.GameVersion, instance.LoaderVersion!, cancellationToken)
            .ConfigureAwait(false);

        if (!profile.IsSuccess)
        {
            return Result<MinecraftVersion>.Fail(profile.Error!);
        }

        var version = JsonSerializer.Deserialize<MinecraftVersion>(profile.Value!, EclJson.Default);
        if (version is null || string.IsNullOrWhiteSpace(version.MainClass))
        {
            return Result<MinecraftVersion>.Fail(
                "install.loader_failed",
                _localizer.Get("install.error.loaderFailed", "Fabric"));
        }

        version.Id = instance.VersionId;
        version.InheritsFrom = instance.GameVersion;
        var jsonWritten = await WriteVersionJsonAsync(
            instance.Id,
            instance.VersionId,
            version,
            transaction,
            cancellationToken).ConfigureAwait(false);
        if (!jsonWritten.IsSuccess)
        {
            return Result<MinecraftVersion>.Fail(jsonWritten.Error!);
        }

        var merged = VersionMerger.Merge(baseVersion, version);
        return Result<MinecraftVersion>.Ok(merged);
    }

    private async Task<Result<MinecraftVersion>> InstallCleanroomLoaderAsync(
        GameInstance instance,
        InstallTransaction transaction,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var loaderVersion = instance.LoaderVersion!;
        var installerName = $"cleanroom-{loaderVersion}-installer.jar";
        var installerPath = Path.Combine(_paths.CacheDirectory, "cleanroom", installerName);
        var installerUrl = $"{CleanroomReleasesRoot}/{loaderVersion}/{installerName}";

        Report(progress, InstallStage.Loader, "install.stage.loader", 0, 0, 0, 0, null);

        var request = new DownloadRequest(
            installerPath,
            [new Uri(installerUrl)],
            DisplayName: installerName);

        await DownloadBatchAsync(
                InstallStage.Loader,
                "install.stage.loader",
                [request],
                transaction,
                progress,
                cancellationToken,
                trackFiles: false)
            .ConfigureAwait(false);

        try
        {
            var content = CleanroomInstallerReader.Read(installerPath);
            content.Version.Id = instance.VersionId;
            var jsonWritten = await WriteVersionJsonAsync(
                instance.Id,
                instance.VersionId,
                content.Version,
                transaction,
                cancellationToken).ConfigureAwait(false);
            return jsonWritten.IsSuccess
                ? Result<MinecraftVersion>.Ok(content.Version)
                : Result<MinecraftVersion>.Fail(jsonWritten.Error!);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or JsonException)
        {
            _logger.LogError(exception, "解析 Cleanroom 安装器失败：{Path}", installerPath);
            return Result<MinecraftVersion>.Fail(
                "install.loader_failed",
                _localizer.Get("install.error.loaderFailed", "Cleanroom"));
        }
    }

    private async Task<Result<ForgeInstallPlan>> PrepareForgeInstallerAsync(
        GameInstance instance,
        LoaderKind loaderKind,
        MinecraftVersion baseVersion,
        InstallTransaction transaction,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        Report(progress, InstallStage.Loader, "install.stage.loader", 0, 0, 0, 0, null);

        var mavenRoot = ForgeInstallers.GetMavenRoot(loaderKind);
        var installerUrl = ForgeInstallers.GetInstallerUrl(loaderKind, instance.GameVersion, instance.LoaderVersion!);
        var installerName = Path.GetFileName(new Uri(installerUrl, UriKind.Absolute).AbsolutePath);
        var installerPath = Path.Combine(_paths.CacheDirectory, LoaderKinds.ToId(loaderKind), installerName);

        await DownloadBatchAsync(
                InstallStage.Loader,
                "install.stage.loader",
                [CreateRequest(installerPath, installerUrl, null, null, installerName)],
                transaction,
                progress,
                cancellationToken,
                trackFiles: false)
            .ConfigureAwait(false);

        try
        {
            var content = ForgeInstallerReader.Read(installerPath, mavenRoot);
            var version = content.Version;
            version.Id = instance.VersionId;
            version.InheritsFrom = instance.GameVersion;
            var jsonWritten = await WriteVersionJsonAsync(
                instance.Id,
                instance.VersionId,
                version,
                transaction,
                cancellationToken).ConfigureAwait(false);
            if (!jsonWritten.IsSuccess)
            {
                return Result<ForgeInstallPlan>.Fail(jsonWritten.Error!);
            }

            _logger.LogInformation(
                "已解析 {Loader} 安装器：spec {Spec}，processors {Processors}，libraries {Libraries}。",
                LoaderKinds.ToId(loaderKind),
                content.Profile.Spec,
                content.Profile.Processors.Count,
                content.Profile.Libraries.Count);

            return Result<ForgeInstallPlan>.Ok(new ForgeInstallPlan(
                VersionMerger.Merge(baseVersion, version),
                content.Profile,
                installerPath,
                mavenRoot));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or JsonException)
        {
            _logger.LogError(exception, "解析安装器失败：{Path}", installerPath);
            return Result<ForgeInstallPlan>.Fail(
                "install.loader_failed",
                _localizer.Get("install.error.loaderFailed", LoaderKinds.ToId(loaderKind)));
        }
    }

    private async Task<DownloadBatchResult> InstallForgeProcessorLibrariesAsync(
        ForgeInstallPlan plan,
        InstallTransaction transaction,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var requests = new List<DownloadRequest>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var library in plan.Profile.Libraries)
        {
            var artifact = library.Downloads?.Artifact;
            var relativePath = artifact?.Path ?? MavenCoordinates.GetPath(library.Name);
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                continue;
            }

            var url = artifact?.Url;
            if (string.IsNullOrWhiteSpace(url))
            {
                url = library.Url;
            }

            if (!string.IsNullOrWhiteSpace(url))
            {
                url = LibraryRules.ResolveArtifactUrl(url, relativePath);
            }
            else
            {
                url = new Uri(
                    new Uri(plan.MavenRoot.EndsWith('/') ? plan.MavenRoot : plan.MavenRoot + "/"),
                    relativePath.Replace('\\', '/')).ToString();
            }

            var destination = Path.Combine(
                _paths.LibrariesDirectory,
                relativePath.Replace('/', Path.DirectorySeparatorChar));

            if (!seen.Add(destination))
            {
                continue;
            }

            requests.Add(CreateRequest(
                destination,
                url,
                artifact?.Sha1,
                artifact?.Size,
                Path.GetFileName(relativePath)));
        }

        return await DownloadBatchAsync(
                InstallStage.Processors,
                "install.stage.processors",
                requests,
                transaction,
                progress,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Result<string>> ResolveInstallJavaAsync(
        GameInstance instance,
        MinecraftVersion version,
        CancellationToken cancellationToken)
    {
        var selection = await _javaSelection.ResolveAsync(instance, version, cancellationToken).ConfigureAwait(false);
        if (selection.Runtime is null)
        {
            return Result<string>.Fail("install.java_missing", _localizer.Get("install.error.javaMissing"));
        }

        return Result<string>.Ok(selection.Runtime.ExecutablePath);
    }

    private async Task<MinecraftVersion?> ResolveVersionChainAsync(
        VersionManifestEntry entry,
        VersionManifest manifest,
        InstallTransaction transaction,
        CancellationToken cancellationToken)
    {
        var chain = new List<MinecraftVersion>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = entry;

        while (true)
        {
            if (!visited.Add(current.Id))
            {
                throw new InvalidOperationException("版本继承链存在循环。");
            }

            var destination = VersionFilePlanner.GetVersionJsonPath(_paths, current.Id);
            var json = await EnsureTextFileAsync(
                    _sources.GetCandidates(current.Url),
                    destination,
                    current.Sha1,
                    current.Size,
                    transaction,
                    cancellationToken)
                .ConfigureAwait(false);

            var version = JsonSerializer.Deserialize<MinecraftVersion>(json, EclJson.Default)
                          ?? throw new InvalidOperationException($"版本文件无效：{current.Id}");
            if (string.IsNullOrWhiteSpace(version.Id))
            {
                version.Id = current.Id;
            }

            chain.Add(version);

            if (string.IsNullOrWhiteSpace(version.InheritsFrom))
            {
                break;
            }

            var parent = manifest.Versions.FirstOrDefault(
                item => string.Equals(item.Id, version.InheritsFrom, StringComparison.Ordinal));

            if (parent is null)
            {
                throw new InvalidOperationException($"版本清单中找不到父版本：{version.InheritsFrom}");
            }

            current = parent;
        }

        var merged = chain[^1];
        for (var index = chain.Count - 2; index >= 0; index--)
        {
            merged = VersionMerger.Merge(merged, chain[index]);
        }

        return merged;
    }

    /// <summary>
    /// 将已知的 Client、Libraries、Assets Objects 与 Logging 组织为一个下载计划。
    /// Asset Index 是计划的输入，必须先校验并解析；其余目标在执行前一次登记，
    /// 下载引擎再统一并发，避免多个旧批次争用事务与连接生命周期。
    /// </summary>
    private async Task<Result<DownloadBatchResult>> InstallMainFilesAsync(
        GameInstance instance,
        MinecraftVersion version,
        InstallTransaction transaction,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var planned = new List<PlannedInstallDownload>();

        var clientRequest = CreateClientRequest(instance, version);
        if (clientRequest is null)
        {
            return Result<DownloadBatchResult>.Fail(
                "install.client_missing",
                _localizer.Get("install.error.clientMissing"));
        }

        planned.Add(PrepareDownload(clientRequest, InstallStage.Client, "install.download.client"));
        planned.AddRange(CreateLibraryRequests(version)
            .Select(request => PrepareDownload(request, InstallStage.Libraries, "install.download.libraries")));

        var assetRequests = await CreateAssetRequestsAsync(version, transaction, cancellationToken)
            .ConfigureAwait(false);
        if (assetRequests is null)
        {
            return Result<DownloadBatchResult>.Fail(
                "install.assets_missing",
                _localizer.Get("install.error.assetsMissing"));
        }

        planned.AddRange(assetRequests.Select(
            request => PrepareDownload(request, InstallStage.Assets, "install.download.assets")));

        var loggingRequest = CreateLoggingRequest(version);
        if (loggingRequest is not null)
        {
            planned.Add(PrepareDownload(loggingRequest, InstallStage.Logging, "install.download.logging"));
        }

        var plan = InstallDownloadPlanner.Merge(planned);
        if (plan.Items is null)
        {
            var conflict = plan.Conflict!;
            var destination = Path.GetFullPath(conflict.Incoming.Request.DestinationPath);
            return Result<DownloadBatchResult>.Fail(
                "install.download_conflict",
                _localizer.Get(
                    "install.error.downloadConflict",
                    destination,
                    _localizer.Get(conflict.Existing.CategoryMessageKey),
                    _localizer.Get(conflict.Incoming.CategoryMessageKey)));
        }

        var items = plan.Items;
        foreach (var item in items)
        {
            transaction.TrackFile(item.Request.DestinationPath);
        }

        var requests = items.Select(item => item.Request).ToArray();
        var lookup = items.ToDictionary(
            item => Path.GetFullPath(item.Request.DestinationPath),
            StringComparer.OrdinalIgnoreCase);
        var totalBytes = requests.Sum(request => request.Size ?? 0);
        var message = _localizer.Get("install.stage.download");
        progress?.Report(new InstallProgress(
            InstallStage.Download,
            message,
            0,
            requests.Length,
            0,
            totalBytes,
            null)
        {
            IsTotalBytesKnown = requests.All(request => request.Size.HasValue),
        });

        var forwarding = new ForwardingProgress<DownloadProgress>(download =>
        {
            PlannedInstallDownload? current = null;
            if (!string.IsNullOrWhiteSpace(download.DestinationPath))
            {
                lookup.TryGetValue(download.DestinationPath, out current);
            }

            progress?.Report(new InstallProgress(
                InstallStage.Download,
                message,
                download.CompletedFiles,
                download.TotalFiles,
                download.CompletedBytes,
                download.TotalBytes,
                download.CurrentFile)
            {
                BytesPerSecond = download.BytesPerSecond,
                IsPaused = download.IsPaused,
                CurrentFileStage = current?.Stage,
                CurrentFileCategory = current is null ? null : _localizer.Get(current.CategoryMessageKey),
                IsTotalBytesKnown = download.IsTotalBytesKnown,
            });
        });

        return Result<DownloadBatchResult>.Ok(
            await _downloads.DownloadAsync(requests, forwarding, cancellationToken).ConfigureAwait(false));
    }

    private DownloadRequest? CreateClientRequest(GameInstance instance, MinecraftVersion version)
    {
        var client = version.Downloads?.Client;
        if (string.IsNullOrWhiteSpace(client?.Url))
        {
            return null;
        }

        return CreateRequest(
            VersionFilePlanner.GetClientJarPath(_paths, instance.VersionId),
            client.Url,
            client.Sha1,
            client.Size,
            $"{instance.VersionId}.jar");
    }

    private IEnumerable<DownloadRequest> CreateLibraryRequests(MinecraftVersion version)
    {
        var plan = PlatformLibrarySelector.Plan(
            version.Libraries,
            LibraryRules.CurrentOsName,
            LibraryRules.CurrentArch);

        foreach (var artifact in PlatformLibrarySelector.GetDownloadArtifacts(plan))
        {
            if (artifact.Path is null)
            {
                continue;
            }

            var url = artifact.Url;
            if (string.IsNullOrWhiteSpace(url))
            {
                url = new Uri(new Uri(OfficialLibrariesRoot), artifact.Path.Replace('\\', '/')).ToString();
            }

            yield return CreateRequest(
                VersionFilePlanner.GetLibraryPath(_paths, artifact),
                url,
                artifact.Sha1,
                artifact.Size,
                Path.GetFileName(artifact.Path));
        }
    }

    private async Task<IReadOnlyList<DownloadRequest>?> CreateAssetRequestsAsync(
        MinecraftVersion version,
        InstallTransaction transaction,
        CancellationToken cancellationToken)
    {
        var assetIndex = version.AssetIndex;
        if (assetIndex is null || string.IsNullOrWhiteSpace(assetIndex.Id) || string.IsNullOrWhiteSpace(assetIndex.Url))
        {
            return null;
        }

        var indexPath = VersionFilePlanner.GetAssetIndexPath(_paths, assetIndex.Id);
        var indexJson = await EnsureTextFileAsync(
                _sources.GetCandidates(assetIndex.Url),
                indexPath,
                assetIndex.Sha1,
                assetIndex.Size,
                transaction,
                cancellationToken)
            .ConfigureAwait(false);

        var index = JsonSerializer.Deserialize<AssetIndexFile>(indexJson, EclJson.Default);
        if (index is null)
        {
            throw new InvalidOperationException("资源索引无效。");
        }

        var requests = new List<DownloadRequest>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in index.Objects.Values)
        {
            if (string.IsNullOrWhiteSpace(asset.Hash) || !seen.Add(asset.Hash))
            {
                continue;
            }

            var relative = $"{asset.Hash[..2]}/{asset.Hash}";
            requests.Add(CreateRequest(
                VersionFilePlanner.GetAssetObjectPath(_paths, asset.Hash),
                OfficialAssetsRoot + relative,
                asset.Hash,
                asset.Size,
                relative));
        }

        return requests;
    }

    private DownloadRequest? CreateLoggingRequest(MinecraftVersion version)
    {
        var file = version.Logging?.Client?.File;
        if (file is null || string.IsNullOrWhiteSpace(file.Id) || string.IsNullOrWhiteSpace(file.Url))
        {
            return null;
        }

        return CreateRequest(
            VersionFilePlanner.GetLoggingFilePath(_paths, file.Id),
            file.Url,
            file.Sha1,
            file.Size,
            file.Id);
    }

    private PlannedInstallDownload PrepareDownload(
        DownloadRequest request,
        InstallStage stage,
        string categoryMessageKey) =>
        new(
            request with { FailureContext = _localizer.Get(categoryMessageKey) },
            stage,
            categoryMessageKey);

    private async Task<Result<(DownloadBatchResult Result, string Version)>> InstallFabricApiAsync(
        GameInstance instance,
        InstallTransaction transaction,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        Report(progress, InstallStage.FabricApi, "install.stage.fabricApi", 0, 0, 0, 0, null);

        var versions = await _catalog
            .GetFabricApiVersionsAsync(instance.GameVersion, cancellationToken)
            .ConfigureAwait(false);

        if (!versions.IsSuccess)
        {
            return Result<(DownloadBatchResult, string)>.Fail(versions.Error!);
        }

        var selected = string.IsNullOrWhiteSpace(instance.FabricApiVersion)
            ? versions.Value!.FirstOrDefault()
            : versions.Value!.FirstOrDefault(item =>
                string.Equals(item.Version, instance.FabricApiVersion, StringComparison.OrdinalIgnoreCase));

        if (selected is null)
        {
            return Result<(DownloadBatchResult, string)>.Fail(
                "install.fabric_api_missing",
                _localizer.Get("install.error.fabricApiMissing", instance.GameVersion));
        }

        var destination = Path.Combine(
            InstancePaths.GetGameDirectory(_paths, instance),
            "mods",
            selected.FileName);
        transaction.TrackDirectory(Path.GetDirectoryName(destination)!);

        var request = new DownloadRequest(
            destination,
            [new Uri(selected.DownloadUrl)],
            selected.Sha1,
            HashingAlgorithm.Sha1,
            selected.Size,
            selected.FileName);

        var result = await DownloadBatchAsync(
                InstallStage.FabricApi,
                "install.stage.fabricApi",
                [request],
                transaction,
                progress,
                cancellationToken)
            .ConfigureAwait(false);

        return Result<(DownloadBatchResult, string)>.Ok((result, selected.Version));
    }

    private async Task<Result<(DownloadBatchResult Result, string Version)>> InstallOptiFineAsync(
        GameInstance instance,
        InstallTransaction transaction,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        Report(progress, InstallStage.OptiFine, "install.stage.optifine", 0, 0, 0, 0, null);

        var versions = await _catalog
            .GetOptiFineVersionsAsync(instance.GameVersion, cancellationToken)
            .ConfigureAwait(false);

        if (!versions.IsSuccess)
        {
            return Result<(DownloadBatchResult, string)>.Fail(versions.Error!);
        }

        var selected = versions.Value!.FirstOrDefault(item =>
            string.Equals(item.Key, instance.OptiFineVersion, StringComparison.OrdinalIgnoreCase));

        if (selected is null)
        {
            return Result<(DownloadBatchResult, string)>.Fail(
                "install.optifine_missing",
                _localizer.Get("install.error.optifineMissing", instance.OptiFineVersion ?? string.Empty));
        }

        var url = $"{OptiFineRoot}/{Uri.EscapeDataString(instance.GameVersion)}/" +
                  $"{Uri.EscapeDataString(selected.Type)}/{Uri.EscapeDataString(selected.Patch)}";
        var destination = Path.Combine(
            InstancePaths.GetGameDirectory(_paths, instance),
            "mods",
            selected.FileName);
        transaction.TrackDirectory(Path.GetDirectoryName(destination)!);

        var request = new DownloadRequest(
            destination,
            [new Uri(url)],
            DisplayName: selected.FileName);

        var result = await DownloadBatchAsync(
                InstallStage.OptiFine,
                "install.stage.optifine",
                [request],
                transaction,
                progress,
                cancellationToken)
            .ConfigureAwait(false);

        return Result<(DownloadBatchResult, string)>.Ok((result, instance.OptiFineVersion!));
    }

    private DownloadRequest CreateRequest(
        string destination,
        string url,
        string? hash,
        long? size,
        string displayName)
    {
        var candidates = _sources.GetCandidates(url);
        if (candidates.Count == 0 && Uri.TryCreate(url, UriKind.Absolute, out var direct))
        {
            // 第三方 Maven / Modrinth / BMCLAPI 等地址没有镜像映射，仍应直接下载。
            candidates = [direct];
        }

        return new DownloadRequest(destination, candidates, hash, HashingAlgorithm.Sha1, size, displayName);
    }

    private async Task<DownloadBatchResult> DownloadBatchAsync(
        InstallStage stage,
        string messageKey,
        IReadOnlyList<DownloadRequest> requests,
        InstallTransaction transaction,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken,
        bool trackFiles = true)
    {
        if (requests.Count == 0)
        {
            return new DownloadBatchResult(0, 0, 0);
        }

        if (trackFiles)
        {
            foreach (var request in requests)
            {
                transaction.TrackFile(request.DestinationPath);
            }
        }

        var message = _localizer.Get(messageKey);
        var totalFiles = requests.Count;
        var totalBytes = requests.Sum(request => request.Size ?? 0);
        Report(progress, stage, messageKey, 0, totalFiles, 0, totalBytes, null);

        var forwarding = new ForwardingProgress<DownloadProgress>(download =>
            progress?.Report(new InstallProgress(
                stage,
                message,
                download.CompletedFiles,
                download.TotalFiles,
                download.CompletedBytes,
                download.TotalBytes,
                download.CurrentFile)
            {
                BytesPerSecond = download.BytesPerSecond,
                IsPaused = download.IsPaused,
                IsTotalBytesKnown = download.IsTotalBytesKnown,
            }));

        return await _downloads
            .DownloadAsync(requests, forwarding, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Result> WriteVersionJsonAsync(
        string instanceId,
        string versionId,
        MinecraftVersion version,
        InstallTransaction transaction,
        CancellationToken cancellationToken)
    {
        var path = VersionFilePlanner.GetVersionJsonPath(_paths, versionId);
        if (_sharedJson is null)
        {
            transaction.TrackFileWithBackup(path);
            transaction.TrackDirectory(Path.GetDirectoryName(path)!);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(version, EclJson.Default));
            File.Move(temporary, path, overwrite: true);
            return Result.Ok();
        }

        var written = await _sharedJson.ExecuteAsync(
            new SharedJsonTransactionPlan(
                [new SharedJsonWrite(
                    SharedJsonTargetKind.VersionManifest,
                    path,
                    JsonSerializer.SerializeToUtf8Bytes(version, EclJson.Default))],
                $"安装/重配置版本清单 {versionId}",
                InstanceId: instanceId,
                KeepRecoveryOnCommit: true),
            cancellationToken).ConfigureAwait(false);
        if (written.IsSuccess)
        {
            transaction.TrackSharedTransaction(written.Value!.TransactionId);
        }

        return written.IsSuccess ? Result.Ok() : Result.Fail(written.Error!);
    }

    /// <summary>
    /// 读取并校正共享的基础版本 JSON、资产索引等文本文件（ADR 0045/0047，决策 §6.4 a）。
    /// <para>
    /// 这些文件位于共享的 <c>versions/&lt;id&gt;/</c> 与 <c>assets/indexes/</c>，可能由其它启动器写入并包含
    /// 合并后的加载器配置。写入前把原文件纳入安装事务：失败时恢复原始内容，成功时按安装结果保留。
    /// 这样回滚信号（<see cref="InstallFailure.Rollback"/>）覆盖本次真正发生的替换。
    /// </para>
    /// </summary>
    private async Task<string> EnsureTextFileAsync(
        IReadOnlyList<Uri> urls,
        string destination,
        string? expectedHash,
        long? expectedSize,
        InstallTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (File.Exists(destination) && MatchesHash(destination, expectedHash, expectedSize))
        {
            return await File.ReadAllTextAsync(destination, cancellationToken).ConfigureAwait(false);
        }

        var text = await _downloads
            .DownloadTextAsync(urls, expectedHash, expectedSize, HashingAlgorithm.Sha1, cancellationToken)
            .ConfigureAwait(false);

        if (_sharedJson is not null && IsSharedJsonTarget(destination))
        {
            // 共享版本 JSON / 资产索引必须经过独立事务：journal + 备份 + E2-1 所有权检查。
            var kind = WorkspacePathValidator.IsUnder(
                destination,
                Path.Combine(_paths.AssetsDirectory, "indexes"))
                ? SharedJsonTargetKind.AssetIndex
                : SharedJsonTargetKind.VersionManifest;
            var written = await _sharedJson.ExecuteAsync(
                new SharedJsonTransactionPlan(
                    [new SharedJsonWrite(kind, destination, Encoding.UTF8.GetBytes(text))],
                    $"安装共享 JSON {Path.GetFileName(destination)}",
                    KeepRecoveryOnCommit: true),
                cancellationToken).ConfigureAwait(false);
            if (!written.IsSuccess)
            {
                throw new SharedJsonInstallException(written.Error!);
            }

            transaction.TrackSharedTransaction(written.Value!.TransactionId);
            return text;
        }

        var directory = Path.GetDirectoryName(destination);
        var existed = File.Exists(destination);
        if (existed)
        {
            _logger.LogInformation(
                "安装将替换已存在的共享文件 {Path}；原内容已纳入安装事务，失败时恢复。",
                destination);
        }

        // TrackFileWithBackup 同时覆盖“已存在但内容不匹配（可能是其它启动器写入的合并配置）”与
        // “本次新建”两种情况：前者失败时写回原始字节，后者失败时删除。
        transaction.TrackFileWithBackup(destination);
        if (!string.IsNullOrEmpty(directory))
        {
            transaction.TrackDirectory(directory);
            Directory.CreateDirectory(directory);
        }

        var temporary = $"{destination}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(temporary, text, cancellationToken).ConfigureAwait(false);
        File.Move(temporary, destination, overwrite: true);
        return text;
    }

    private bool IsSharedJsonTarget(string path)
    {
        var full = Path.GetFullPath(path);
        return WorkspacePathValidator.IsUnder(full, _paths.VersionsDirectory) ||
               WorkspacePathValidator.IsUnder(full, Path.Combine(_paths.AssetsDirectory, "indexes"));
    }

    private static bool MatchesHash(string path, string? expectedHash, long? expectedSize)
    {
        var info = new FileInfo(path);
        if (expectedSize.HasValue && info.Length != expectedSize.Value)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            return true;
        }

        var actual = Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        return string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    private static void Add(DownloadBatchResult result, ref int downloaded, ref int skipped, ref long bytes)
    {
        downloaded += result.DownloadedFiles;
        skipped += result.SkippedFiles;
        bytes += result.Bytes;
    }

    private void Report(
        IProgress<InstallProgress>? progress,
        InstallStage stage,
        string messageKey,
        int completedFiles,
        int totalFiles,
        long completedBytes,
        long totalBytes,
        string? currentFile)
    {
        progress?.Report(new InstallProgress(
            stage,
            _localizer.Get(messageKey),
            completedFiles,
            totalFiles,
            completedBytes,
            totalBytes,
            currentFile));
    }

    /// <summary>
    /// 安装进度按阶段映射到任务中心：字节与项目数量都是当前阶段的值，
    /// 阶段切换由稳定的 StageId 与用户可读的 StageText 表达。
    /// </summary>
    private static OperationProgressUpdate MapInstallProgress(InstallProgress progress) => new()
    {
        StageId = InstallStageId(progress.Stage),
        StageText = progress.CurrentFileCategory is null
            ? progress.Message
            : $"{progress.Message} · {progress.CurrentFileCategory}",
        CurrentItem = progress.CurrentFile,
        Completed = progress.CompletedFiles,
        Total = progress.TotalFiles > 0 ? progress.TotalFiles : null,
        BytesDownloaded = progress.CompletedBytes,
        TotalBytes = progress.IsTotalBytesKnown && progress.TotalBytes > 0 ? progress.TotalBytes : null,
        BytesPerSecond = progress.BytesPerSecond > 0 ? progress.BytesPerSecond : null,
        IsPaused = progress.IsPaused,
    };

    private static string InstallStageId(InstallStage stage) => stage switch
    {
        InstallStage.Manifest => "install.manifest",
        InstallStage.Version => "install.version",
        InstallStage.Loader => "install.loader",
        InstallStage.Processors => "install.processors",
        InstallStage.Client => "install.client",
        InstallStage.Libraries => "install.libraries",
        InstallStage.Assets => "install.assets",
        InstallStage.Logging => "install.logging",
        InstallStage.FabricApi => "install.fabric-api",
        InstallStage.OptiFine => "install.optifine",
        InstallStage.Completed => "install.completed",
        InstallStage.Download => "install.download",
        _ => "install",
    };

    private static OperationError ToOperationError(EclError error) =>
        OperationErrors.FromCode(error.Code, error.Message, error.Detail);

    private sealed record ForgeInstallPlan(
        MinecraftVersion Version,
        ForgeInstallProfile Profile,
        string InstallerPath,
        string MavenRoot);

    private sealed class SharedJsonInstallException(EclError error) : Exception(error.Message)
    {
        public EclError Error { get; } = error;
    }

    private sealed class ForwardingProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
