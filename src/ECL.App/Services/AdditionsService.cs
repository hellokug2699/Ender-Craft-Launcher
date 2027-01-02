// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.App.Services.Downloads;
using Ecl.Core;
using Ecl.Deployment;
using Ecl.Download;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.App.Services;

/// <summary>
/// 设置中心「扩展管理」页的领域入口：把已安装状态、目录获取与安装/启停/移除/回滚收敛到一处，
/// 页面只做呈现与确认，不自行读写 <c>additions/</c>、不解析目录 JSON、不构造包地址。
///
/// 目录读取沿用 ADR 0032 的既有边界：地址只来自 <c>ECL_ADDITIONS_CATALOG</c>（HTTPS），
/// 签名公钥来自随包提供的 <c>additions-trust.json</c>；目录、签名或缓存不通过校验时如实失败。
/// 页面与这里都不声明扩展能力授权：权限执行属于 ADR 0053，当前实现尚未开始。
/// </summary>
public interface IAdditionsService
{
    /// <summary>扩展安装、更新、启停、卸载、回滚或权限变更后触发，便于工具页与全局入口即时同步状态。</summary>
    event EventHandler? StateChanged
    {
        add { }
        remove { }
    }

    /// <summary>读取本机已安装扩展记录；文件损坏时返回损坏标记，不猜测内容。</summary>
    AdditionStateLoad LoadState();

    /// <summary>
    /// 读取官方扩展目录。<paramref name="refresh"/> 为 <c>true</c> 时忽略进程内缓存重新请求；
    /// 未配置地址、缺少信任信息或签名不通过时返回稳定错误码，不降级为“空目录”。
    /// </summary>
    Task<Result<AdditionCatalogSnapshot>> GetCatalogAsync(bool refresh = false, CancellationToken cancellationToken = default);

    /// <summary>按目录与已安装记录生成安装/更新计划；依赖、Core API、平台与冲突检查都在领域层。</summary>
    Task<Result<AdditionInstallPlan>> CreatePlanAsync(
        IReadOnlyList<AdditionId> targets,
        CancellationToken cancellationToken = default);

    /// <summary>生成安装前知情授权清单；未知能力、清单不匹配或授权记录损坏时返回稳定错误。</summary>
    Task<Result<AdditionConsentPrompt>> CreateConsentPromptAsync(
        AdditionInstallPlan plan,
        CancellationToken cancellationToken = default);

    /// <summary>按计划给出的顺序安装/更新；有新增权限时必须以用户明确授权决定执行。</summary>
    Task<Result> ApplyPlanAsync(
        AdditionInstallPlan plan,
        AdditionConsentDecision? decision = null,
        CancellationToken cancellationToken = default);

    /// <summary>读取某已安装扩展的声明能力、实际授予状态与授权时间。</summary>
    Task<Result<IReadOnlyList<AdditionCapabilityState>>> GetCapabilityStatesAsync(
        AdditionId id,
        CancellationToken cancellationToken = default);

    /// <summary>撤销一项已授予能力；后续运行时请求立即被拒绝。</summary>
    Task<Result> RevokeCapabilityAsync(
        AdditionId id,
        string capabilityId,
        CancellationToken cancellationToken = default);

    /// <summary>重新授予已声明且仍在宿主目录中的能力。</summary>
    Task<Result> GrantCapabilityAsync(
        AdditionId id,
        string capabilityId,
        CancellationToken cancellationToken = default);

    /// <summary>只改写启用标记，不删除扩展文件或用户数据。</summary>
    Task<Result> SetEnabledAsync(AdditionId id, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>移除扩展包与记录；用户数据目录保留（ADR 0032 §7）。</summary>
    Task<Result> UninstallAsync(AdditionId id, CancellationToken cancellationToken = default);

    /// <summary>移除扩展包与记录，并可选同步清理 <c>additions/data/&lt;id&gt;</c> 数据目录。</summary>
    Task<Result> UninstallAsync(AdditionId id, bool removeData, CancellationToken cancellationToken = default) =>
        UninstallAsync(id, cancellationToken);

    /// <summary>回滚到安装记录中的上一版本（只在该版本目录仍存在时可用）。</summary>
    Task<Result<InstalledAddition>> RollbackAsync(AdditionId id, CancellationToken cancellationToken = default);

    /// <summary>在安装包含 Audio Bridge Agent (ABA) 的扩展时读取受管理实例，以便按 MC 版本/加载器自动推荐对应 ABA 变体。</summary>
    Task<IReadOnlyList<Ecl.Minecraft.Instances.GameInstance>> GetManagedInstancesForAbaRecommendationAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Ecl.Minecraft.Instances.GameInstance>>([]);

    /// <summary>返回离线/手动扩展包导入目录（<c>additions/imports</c>），并在不存在时自动创建。</summary>
    string GetImportsDirectory() => Path.Combine(Path.GetTempPath(), "ecl-additions-imports");

    /// <summary>
    /// 离线解析并校验本地 <c>.zip</c> 扩展包：校验 <c>addition.json</c> 清单，并与本地已签名官方目录比对包大小与 SHA-256；
    /// 全程不发起网络请求。
    /// </summary>
    Task<Result<LocalAdditionPackageInspection>> InspectLocalPackageAsync(
        string packagePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<LocalAdditionPackageInspection>.Fail(
            "additions.local_import_unsupported",
            "当前服务未启用本地扩展包导入。"));

    /// <summary>
    /// 离线安装已通过解析的本地 <c>.zip</c> 扩展包：完整执行 zip 路径安全校验、包内逐文件 SHA-256 校验与能力授权记录。
    /// </summary>
    Task<Result<InstalledAddition>> InstallLocalPackageAsync(
        LocalAdditionPackageInspection inspection,
        AdditionConsentDecision? decision = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<InstalledAddition>.Fail(
            "additions.local_import_unsupported",
            "当前服务未启用本地扩展包导入。"));
}

/// <summary>扩展安装三段校验模式：A 在线官方源自动校验 / B 本地包命中签名目录 SHA-256 校验 / C 纯离线未验签风险安装。</summary>
public enum AdditionInstallVerificationMode
{
    /// <summary>A 档：在线从官方 HTTPS 仓库下载并自动校验签名、包 SHA-256 与逐文件完整性。</summary>
    OnlineCatalogVerified,

    /// <summary>B 档：导入本地 .zip 扩展包，并通过在线或本地已签名官方目录核对包体积与 SHA-256 完全匹配。</summary>
    LocalPackageCatalogVerified,

    /// <summary>C 档：离线且未在已签名官方目录中匹配到该版本，跳过官方签名与目录包哈希校验，需显式风险警告与 5 秒倒计时确认。</summary>
    OfflineUnverified,
}

/// <summary>离线本地 <c>.zip</c> 扩展包的预检结果，供安装前授权确认与离线安装使用。</summary>
public sealed record LocalAdditionPackageInspection(
    string PackagePath,
    AdditionEntry Entry,
    string PublisherKeyId,
    bool SignatureVerified,
    bool IsUpdate,
    AdditionConsentPrompt ConsentPrompt,
    AdditionInstallVerificationMode VerificationMode = AdditionInstallVerificationMode.OfflineUnverified);

public sealed class AdditionsService : IAdditionsService
{
    private static readonly TimeSpan CatalogTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LocalInspectCatalogTimeout = TimeSpan.FromSeconds(5);

    private readonly IAppPaths _paths;
    private readonly IHttpClientProvider _http;
    private readonly ILogger<AdditionsService> _logger;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly Ecl.App.Services.Downloads.IDownloadTaskManager? _downloadTasks;
    private readonly Func<AdditionId, CancellationToken, Task>? _deactivateAddition;
    private readonly Ecl.Minecraft.Instances.IInstanceService? _instances;
    private readonly AdditionStateStore _state;
    private readonly AdditionCapabilityManager _capabilities;
    private readonly AdditionInstaller _installer;
    private readonly AdditionPlanner _planner = new();

    private AdditionCatalogSnapshot? _catalog;

    public event EventHandler? StateChanged;

    public AdditionsService(
        IAppPaths paths,
        IDownloadService download,
        IHttpClientProvider http,
        ILogger<AdditionsService>? logger = null,
        Ecl.Minecraft.Instances.IInstanceService? instances = null,
        ILoggerFactory? loggerFactory = null,
        Ecl.App.Services.Downloads.IDownloadTaskManager? downloadTasks = null,
        Func<AdditionId, CancellationToken, Task>? deactivateAddition = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(download);
        ArgumentNullException.ThrowIfNull(http);

        _paths = paths;
        _http = http;
        _logger = logger ?? NullLogger<AdditionsService>.Instance;
        _loggerFactory = loggerFactory;
        _downloadTasks = downloadTasks;
        _deactivateAddition = deactivateAddition;
        _instances = instances;

        var root = paths.AdditionsDirectory;
        _state = new AdditionStateStore(Path.Combine(root, "installed.json"));
        _capabilities = new AdditionCapabilityManager(
            new AdditionGrantStore(Path.Combine(root, "grants.json")));
        _installer = new AdditionInstaller(
            new DownloadAdditionPackageProvider(download, Path.Combine(root, "tmp")),
            _state,
            root,
            _loggerFactory?.CreateLogger<AdditionInstaller>(),
            _deactivateAddition);
    }

    public AdditionStateLoad LoadState() => _state.Load();

    public async Task<IReadOnlyList<Ecl.Minecraft.Instances.GameInstance>> GetManagedInstancesForAbaRecommendationAsync(
        CancellationToken cancellationToken = default)
    {
        if (_instances is null)
        {
            return [];
        }

        try
        {
            return await _instances.GetInstancesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return [];
        }
    }

    public async Task<Result<AdditionCatalogSnapshot>> GetCatalogAsync(
        bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!refresh && _catalog is not null)
        {
            return Result<AdditionCatalogSnapshot>.Ok(_catalog);
        }

        var configured = ReadCatalogUris();
        if (!configured.IsSuccess)
        {
            return Result<AdditionCatalogSnapshot>.Fail(configured.Error!);
        }

        var trust = await AdditionCatalogService
            .LoadTrustAsync(
                Path.Combine(AppContext.BaseDirectory, AdditionCatalogService.TrustFileName),
                cancellationToken)
            .ConfigureAwait(false);
        if (!trust.IsSuccess)
        {
            return Result<AdditionCatalogSnapshot>.Fail(trust.Error!);
        }

        using var http = _http.CreateClient();
        http.Timeout = CatalogTimeout;
        var catalogStore = new AdditionCatalogStore(Path.Combine(_paths.AdditionsDirectory, "catalog"));
        var service = new AdditionCatalogService(
            new HttpAdditionCatalogSource(http, configured.Value!.Catalog, configured.Value.Signature),
            catalogStore,
            trust.Value!);

        var snapshot = await service.GetAsync(allowCache: true, cancellationToken).ConfigureAwait(false);
        var isDefaultOfficialCatalog = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ECL_ADDITIONS_CATALOG"));
        if (isDefaultOfficialCatalog && (!snapshot.IsSuccess || snapshot.Value!.FromCache))
        {
            var bundled = await TryLoadBundledCatalogAsync(trust.Value!, cancellationToken).ConfigureAwait(false);
            if (bundled is not null &&
                (!snapshot.IsSuccess ||
                 IsCatalogNewer(bundled.Catalog, snapshot.Value!.Catalog)))
            {
                var now = DateTimeOffset.UtcNow;
                await catalogStore.SaveAsync(bundled.Payload, now, cancellationToken).ConfigureAwait(false);
                var warnings = new List<string>();
                if (!snapshot.IsSuccess && !string.IsNullOrWhiteSpace(snapshot.Error?.Message))
                {
                    warnings.Add(snapshot.Error.Message);
                }

                warnings.Add("远程目录暂不可达，已载入随程序附带的已签名官方扩展目录。");
                snapshot = Result<AdditionCatalogSnapshot>.Ok(
                    new AdditionCatalogSnapshot(bundled.Catalog, FromCache: true, now, warnings)
                    {
                        PublisherKeyId = bundled.PublisherKeyId,
                    });
            }
        }

        if (!snapshot.IsSuccess)
        {
            return snapshot;
        }

        _catalog = snapshot.Value!;
        _logger.LogInformation(
            "扩展目录已载入（缓存={FromCache}，条目={Count}）。",
            _catalog.FromCache,
            _catalog.Catalog.Additions.Count);
        return snapshot;
    }

    public string GetImportsDirectory()
    {
        var imports = Path.Combine(_paths.AdditionsDirectory, "imports");
        Directory.CreateDirectory(imports);
        return imports;
    }

    public async Task<Result<LocalAdditionPackageInspection>> InspectLocalPackageAsync(
        string packagePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
        {
            return Result<LocalAdditionPackageInspection>.Fail(
                "additions.local_package_missing",
                "选择的本地扩展包文件不存在。");
        }

        var fullPath = Path.GetFullPath(packagePath);
        if (!string.Equals(Path.GetExtension(fullPath), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Result<LocalAdditionPackageInspection>.Fail(
                "additions.local_package_invalid",
                "本地扩展包必须是 .zip 文件。");
        }

        var load = _state.Load();
        if (load.IsCorrupt)
        {
            return Result<LocalAdditionPackageInspection>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，无法导入本地扩展包。",
                load.Error);
        }

        long size;
        try
        {
            var info = new FileInfo(fullPath);
            size = info.Length;
            if (size <= 0)
            {
                return Result<LocalAdditionPackageInspection>.Fail(
                    "additions.local_package_invalid",
                    "本地扩展包为空文件。");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<LocalAdditionPackageInspection>.Fail(
                "additions.package_unreadable",
                "无法读取本地扩展包文件。",
                exception.Message);
        }

        var manifestResult = await ReadPackageManifestFromZipAsync(fullPath, cancellationToken).ConfigureAwait(false);
        if (!manifestResult.IsSuccess)
        {
            return Result<LocalAdditionPackageInspection>.Fail(manifestResult.Error!);
        }

        var manifest = manifestResult.Value!;
        var sha256 = await UpdateHash.ComputeSha256Async(fullPath, cancellationToken).ConfigureAwait(false);

        // B 档优先尝试联网获取最新已签名官方目录（短超时，避免断网久等）；断网时自动回退到本地已验签缓存/随包目录。
        var verifiedCatalog = await TryGetBestVerifiedCatalogForLocalInspectionAsync(cancellationToken).ConfigureAwait(false);
        var catalogById = verifiedCatalog?.Catalog.Additions.FirstOrDefault(
            item => item.Id == manifest.Id && !item.Withdrawn);

        var sameCatalogVersion =
            catalogById is not null &&
            verifiedCatalog?.PublisherKeyId is { Length: > 0 } &&
            catalogById.Version.CompareTo(manifest.Version) == 0;

        if (sameCatalogVersion)
        {
            var sizeMatches = catalogById!.Package.Size == size;
            var hashMatches = string.Equals(catalogById.Package.Sha256, sha256, StringComparison.OrdinalIgnoreCase);
            if (!sizeMatches || !hashMatches)
            {
                // 明确命中官方已签名目录中的同 ID 同版本，但体积或 SHA-256 冲突：绝不降级到 C 档，直接拒绝。
                return Result<LocalAdditionPackageInspection>.Fail(
                    "additions.local_package_hash_mismatch",
                    $"本地扩展包 {manifest.Id.Value} {manifest.Version} 与官方签名目录记录的体积或 SHA-256 不一致，文件可能已损坏或被篡改，已拒绝安装。");
            }
        }

        var matchesSignedCatalog = sameCatalogVersion;
        var verificationMode = matchesSignedCatalog
            ? AdditionInstallVerificationMode.LocalPackageCatalogVerified
            : AdditionInstallVerificationMode.OfflineUnverified;

        AdditionEntry entry;
        string publisherKeyId;
        if (matchesSignedCatalog)
        {
            entry = catalogById!;
            publisherKeyId = verifiedCatalog!.PublisherKeyId!;
        }
        else
        {
            var type = manifest.DataSchemaVersion is > 0 ? AdditionType.Data : AdditionType.Feature;
            var name = catalogById is { Name.Length: > 0 } ? catalogById.Name : manifest.Id.Value;
            var description = catalogById is { Description.Length: > 0 }
                ? catalogById.Description
                : "本地离线导入的扩展包";
            var coreApi = catalogById?.CoreApi ?? new AdditionCoreApiRange(AdditionCoreApi.Version, AdditionCoreApi.Version);
            var dependencies = catalogById?.Dependencies ?? [];
            var conflicts = catalogById?.ConflictsWith ?? [];
            var platforms = catalogById?.Platforms ?? [];
            entry = new AdditionEntry(
                manifest.Id,
                type,
                name,
                description,
                manifest.Version,
                new AdditionPackage(
                    $"https://local-import.invalid/{Uri.EscapeDataString(Path.GetFileName(fullPath))}",
                    size,
                    sha256),
                coreApi,
                dependencies,
                conflicts,
                manifest.DataSchemaVersion,
                platforms,
                Withdrawn: false)
            {
                Capabilities = manifest.Capabilities,
            };
            publisherKeyId = "local-import";
        }

        var promptResult = _capabilities.BuildPrompt(
            [new PlannedAddition(entry, "local-import")],
            load.Document.Additions,
            publisherKeyId);
        if (!promptResult.IsSuccess)
        {
            return Result<LocalAdditionPackageInspection>.Fail(promptResult.Error!);
        }

        // C 档（离线未验签）即使声明 0 项能力也必须强制弹出风险确认与 5 秒倒计时窗口。
        var prompt = matchesSignedCatalog
            ? promptResult.Value!
            : new AdditionConsentPrompt(
                promptResult.Value!.Entries
                    .Select(item => item with
                    {
                        SignatureVerified = false,
                        RequiresAuthorization = true,
                    })
                    .ToArray());

        var isUpdate = load.Document.Additions.Any(item => item.Id == entry.Id);
        return Result<LocalAdditionPackageInspection>.Ok(new LocalAdditionPackageInspection(
            fullPath,
            entry,
            publisherKeyId,
            matchesSignedCatalog,
            isUpdate,
            prompt,
            verificationMode));
    }

    public async Task<Result<InstalledAddition>> InstallLocalPackageAsync(
        LocalAdditionPackageInspection inspection,
        AdditionConsentDecision? decision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        var prompt = inspection.ConsentPrompt;
        if (decision is null && prompt.RequiresConsent)
        {
            return Result<InstalledAddition>.Fail(
                "additions.consent_missing",
                "该本地扩展包需要用户逐项授权，未执行任何安装操作。");
        }

        if (decision is not null)
        {
            var validated = AdditionConsentValidation.ValidateDecision(prompt, decision);
            if (!validated.IsSuccess)
            {
                return Result<InstalledAddition>.Fail(validated.Error!);
            }
        }

        var root = _paths.AdditionsDirectory;
        var localInstaller = new AdditionInstaller(
            new SingleFileAdditionPackageProvider(inspection.PackagePath),
            _state,
            root,
            _loggerFactory?.CreateLogger<AdditionInstaller>(),
            _deactivateAddition);

        var installed = await localInstaller
            .InstallAsync(inspection.Entry, cancellationToken, inspection.PublisherKeyId)
            .ConfigureAwait(false);
        if (!installed.IsSuccess)
        {
            return installed;
        }

        if (decision is not null)
        {
            var recorded = _capabilities.RecordConsent(prompt, decision);
            if (!recorded.IsSuccess)
            {
                await RevertFailedConsentInstallAsync(
                        localInstaller,
                        inspection.Entry.Id,
                        inspection.IsUpdate,
                        cancellationToken)
                    .ConfigureAwait(false);
                return Result<InstalledAddition>.Fail(recorded.Error!);
            }
        }

        _logger.LogInformation(
            "本地扩展 {Addition} {Version} 已离线安装（签名匹配={Verified}）。",
            inspection.Entry.Id.Value,
            inspection.Entry.Version,
            inspection.SignatureVerified);
        RaiseStateChanged();
        return installed;
    }

    public Task<Result<AdditionInstallPlan>> CreatePlanAsync(
        IReadOnlyList<AdditionId> targets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);

        var load = _state.Load();
        if (load.IsCorrupt)
        {
            return Task.FromResult(Result<AdditionInstallPlan>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，无法生成安装计划。",
                load.Error));
        }

        if (_catalog is null)
        {
            return Task.FromResult(Result<AdditionInstallPlan>.Fail(
                "additions.catalog_not_loaded",
                "尚未读取官方扩展目录，无法生成安装计划。"));
        }

        return Task.FromResult(_planner.Plan(
            _catalog.Catalog,
            load.Document.Additions,
            targets,
            AdditionCoreApi.Version,
            CurrentPlatform()));
    }

    public Task<Result<AdditionConsentPrompt>> CreateConsentPromptAsync(
        AdditionInstallPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (_catalog is null)
        {
            return Task.FromResult(Result<AdditionConsentPrompt>.Fail(
                "additions.catalog_not_loaded",
                "尚未读取官方扩展目录，无法生成授权清单。"));
        }

        var load = _state.Load();
        if (load.IsCorrupt)
        {
            return Task.FromResult(Result<AdditionConsentPrompt>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，无法生成授权清单。",
                load.Error));
        }

        return Task.FromResult(_capabilities.BuildPrompt(
            plan.All,
            load.Document.Additions,
            _catalog.PublisherKeyId));
    }

    public async Task<Result> ApplyPlanAsync(
        AdditionInstallPlan plan,
        AdditionConsentDecision? decision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var promptResult = await CreateConsentPromptAsync(plan, cancellationToken).ConfigureAwait(false);
        if (!promptResult.IsSuccess)
        {
            return Result.Fail(promptResult.Error!);
        }

        var prompt = promptResult.Value!;
        if (decision is null && prompt.RequiresConsent)
        {
            return Result.Fail(
                "additions.consent_missing",
                "该安装或更新请求需要用户逐项授权，未执行任何安装操作。");
        }

        if (decision is not null)
        {
            var validated = AdditionConsentValidation.ValidateDecision(prompt, decision);
            if (!validated.IsSuccess)
            {
                return validated;
            }
        }

        foreach (var item in plan.All)
        {
            var wasInstalled = _state.Load().Document.Additions.Any(record => record.Id == item.Entry.Id);
            using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var taskItem = _downloadTasks?.RegisterContentTask(
                item.Entry.Name,
                item.Entry.Version.ToString(),
                wasInstalled ? "扩展更新" : "扩展安装",
                itemCts);
            taskItem?.UpdateProgress(0, true, string.Empty, $"正在下载并校验 {item.Entry.Name} {item.Entry.Version}…");

            Result<InstalledAddition> installed;
            try
            {
                installed = await _installer
                    .InstallAsync(item.Entry, itemCts.Token, _catalog!.PublisherKeyId)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (itemCts.IsCancellationRequested)
            {
                taskItem?.MarkCancelled($"已取消{(wasInstalled ? "更新" : "安装")} {item.Entry.Name}。");
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return Result.Fail("additions.cancelled", $"已取消{(wasInstalled ? "更新" : "安装")} {item.Entry.Name}。");
            }

            if (!installed.IsSuccess)
            {
                taskItem?.MarkFailed(installed.Error!.Message);
                return Result.Fail(installed.Error!);
            }

            if (decision is not null)
            {
                var singlePromptResult = _capabilities.BuildPrompt(
                    [item],
                    _state.Load().Document.Additions.Where(record => record.Id != item.Entry.Id).ToArray(),
                    _catalog.PublisherKeyId);
                if (!singlePromptResult.IsSuccess)
                {
                    await RevertFailedConsentInstallAsync(_installer, item.Entry.Id, wasInstalled, cancellationToken)
                        .ConfigureAwait(false);
                    taskItem?.MarkFailed(singlePromptResult.Error!.Message);
                    return Result.Fail(singlePromptResult.Error!);
                }

                var approvedIds = decision.ApprovedAdditions.Where(id => id == item.Entry.Id).ToArray();
                var approvedCaps = decision.ApprovedCapabilities.Where(capability => capability.Id == item.Entry.Id).ToArray();
                var singleDecision = new AdditionConsentDecision(approvedIds, approvedCaps, decision.DecidedAtUtc);
                var recorded = _capabilities.RecordConsent(singlePromptResult.Value!, singleDecision);
                if (!recorded.IsSuccess)
                {
                    // 授权写入失败时：已安装扩展优先回滚回上一可用版本，仅新装扩展才卸载。
                    await RevertFailedConsentInstallAsync(_installer, item.Entry.Id, wasInstalled, cancellationToken)
                        .ConfigureAwait(false);
                    taskItem?.MarkFailed(recorded.Error!.Message);
                    return Result.Fail(recorded.Error!);
                }
            }

            taskItem?.MarkSucceeded($"已完成 {item.Entry.Name} {item.Entry.Version} {(wasInstalled ? "更新" : "安装")}。");
            _logger.LogInformation("扩展 {Addition} {Version} 已完成安装或更新。", item.Entry.Id.Value, item.Entry.Version);
        }

        RaiseStateChanged();
        return Result.Ok();
    }

    public Task<Result<IReadOnlyList<AdditionCapabilityState>>> GetCapabilityStatesAsync(
        AdditionId id,
        CancellationToken cancellationToken = default)
    {
        var record = FindInstalled(id);
        return Task.FromResult(record.IsSuccess
            ? _capabilities.GetStates(record.Value!)
            : Result<IReadOnlyList<AdditionCapabilityState>>.Fail(record.Error!));
    }

    public Task<Result> RevokeCapabilityAsync(
        AdditionId id,
        string capabilityId,
        CancellationToken cancellationToken = default)
    {
        var record = FindInstalled(id);
        if (!record.IsSuccess)
        {
            return Task.FromResult(Result.Fail(record.Error!));
        }

        var result = _capabilities.RevokeCapability(record.Value!, capabilityId);
        if (result.IsSuccess)
        {
            RaiseStateChanged();
        }

        return Task.FromResult(result);
    }

    public Task<Result> GrantCapabilityAsync(
        AdditionId id,
        string capabilityId,
        CancellationToken cancellationToken = default)
    {
        var record = FindInstalled(id);
        if (!record.IsSuccess)
        {
            return Task.FromResult(Result.Fail(record.Error!));
        }

        var result = _capabilities.RegrantCapability(record.Value!, capabilityId);
        if (result.IsSuccess)
        {
            RaiseStateChanged();
        }

        return Task.FromResult(result);
    }

    private Result<InstalledAddition> FindInstalled(AdditionId id)
    {
        var load = _state.Load();
        if (load.IsCorrupt)
        {
            return Result<InstalledAddition>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，无法读取扩展记录。",
                load.Error);
        }

        var record = load.Document.Additions.FirstOrDefault(item => item.Id == id);
        return record is null
            ? Result<InstalledAddition>.Fail("additions.not_installed", $"扩展 {id.Value} 未安装。")
            : Result<InstalledAddition>.Ok(record);
    }

    public async Task<Result> SetEnabledAsync(
        AdditionId id,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var result = await _installer.SetEnabledAsync(id, enabled, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            RaiseStateChanged();
        }

        return result;
    }

    public Task<Result> UninstallAsync(AdditionId id, CancellationToken cancellationToken = default) =>
        UninstallAsync(id, removeData: false, cancellationToken);

    public async Task<Result> UninstallAsync(
        AdditionId id,
        bool removeData,
        CancellationToken cancellationToken = default)
    {
        var result = await _installer
            .UninstallAsync(id, force: false, cancellationToken, removeData)
            .ConfigureAwait(false);
        if (result.IsSuccess)
        {
            var grantCleanup = _capabilities.RemoveGrants(id);
            if (!grantCleanup.IsSuccess)
            {
                _logger.LogWarning(
                    "扩展 {Addition} 已卸载，但清理授权残留失败：{Code} {Message}",
                    id.Value,
                    grantCleanup.Error!.Code,
                    grantCleanup.Error.Message);
            }

            RaiseStateChanged();
        }

        return result;
    }

    private async Task RevertFailedConsentInstallAsync(
        AdditionInstaller installer,
        AdditionId id,
        bool wasInstalled,
        CancellationToken cancellationToken)
    {
        if (wasInstalled)
        {
            var rolledBack = await installer.RollbackAsync(id, cancellationToken).ConfigureAwait(false);
            if (rolledBack.IsSuccess)
            {
                _logger.LogWarning("扩展 {Addition} 授权写入失败，已自动回滚到上一版本 {Version}。", id.Value, rolledBack.Value!.Version);
                return;
            }

            _logger.LogWarning(
                "扩展 {Addition} 授权写入失败且回滚上一版本失败：{Code} {Message}；保留当前安装状态供人工处理。",
                id.Value,
                rolledBack.Error!.Code,
                rolledBack.Error.Message);
            return;
        }

        await installer.UninstallAsync(id, force: true, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsCatalogNewer(AdditionCatalog candidate, AdditionCatalog baseline)
    {
        var baselineById = baseline.Additions.ToDictionary(item => item.Id);
        var hasNewerEntry = false;
        foreach (var entry in candidate.Additions)
        {
            if (!baselineById.TryGetValue(entry.Id, out var existing))
            {
                hasNewerEntry = true;
                continue;
            }

            var comparison = entry.Version.CompareTo(existing.Version);
            if (comparison > 0)
            {
                hasNewerEntry = true;
            }
            else if (comparison < 0)
            {
                return false;
            }
        }

        return hasNewerEntry;
    }

    public async Task<Result<InstalledAddition>> RollbackAsync(
        AdditionId id,
        CancellationToken cancellationToken = default)
    {
        var result = await _installer.RollbackAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            RaiseStateChanged();
        }

        return result;
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 解析官方扩展目录地址：默认指向独立的 <c>hellokug2699/Ender-Craft-Launcher-Additions</c> 仓库签名目录，
    /// 并支持通过 <c>ECL_ADDITIONS_CATALOG</c> / <c>ECL_ADDITIONS_CATALOG_SIGNATURE</c> 环境变量覆盖（仅允许 HTTPS）。
    /// </summary>
    private Result<CatalogUris> ReadCatalogUris()
    {
        var catalogOverride = Environment.GetEnvironmentVariable("ECL_ADDITIONS_CATALOG");
        var catalogValue = string.IsNullOrWhiteSpace(catalogOverride)
            ? AdditionCatalogDefaults.OfficialCatalogUrl
            : catalogOverride.Trim();

        if (!Uri.TryCreate(catalogValue, UriKind.Absolute, out var catalog) ||
            !string.Equals(catalog.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Result<CatalogUris>.Fail(
                "additions.catalog_url_invalid",
                "扩展目录地址必须是 HTTPS 绝对地址。");
        }

        var signatureOverride = Environment.GetEnvironmentVariable("ECL_ADDITIONS_CATALOG_SIGNATURE");
        if (string.IsNullOrWhiteSpace(signatureOverride))
        {
            var defaultSig = string.IsNullOrWhiteSpace(catalogOverride)
                ? new Uri(AdditionCatalogDefaults.OfficialSignatureUrl)
                : new Uri(catalog.AbsoluteUri + ".sig");
            return Result<CatalogUris>.Ok(new CatalogUris(catalog, defaultSig));
        }

        if (!Uri.TryCreate(signatureOverride.Trim(), UriKind.Absolute, out var signature) ||
            !string.Equals(signature.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Result<CatalogUris>.Fail(
                "additions.catalog_signature_url_invalid",
                "扩展目录签名地址必须是 HTTPS 绝对地址。");
        }

        return Result<CatalogUris>.Ok(new CatalogUris(catalog, signature));
    }

    private async Task<AdditionCatalogSnapshot?> TryGetBestVerifiedCatalogForLocalInspectionAsync(
        CancellationToken cancellationToken)
    {
        var live = await TryFetchLiveCatalogQuickAsync(cancellationToken).ConfigureAwait(false);
        if (live is not null)
        {
            _catalog = live;
            return live;
        }

        return await TryGetVerifiedOfflineCatalogAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<AdditionCatalogSnapshot?> TryFetchLiveCatalogQuickAsync(CancellationToken cancellationToken)
    {
        var configured = ReadCatalogUris();
        if (!configured.IsSuccess)
        {
            return null;
        }

        var trust = await AdditionCatalogService
            .LoadTrustAsync(
                Path.Combine(AppContext.BaseDirectory, AdditionCatalogService.TrustFileName),
                cancellationToken)
            .ConfigureAwait(false);
        if (!trust.IsSuccess)
        {
            return null;
        }

        try
        {
            using var http = _http.CreateClient();
            http.Timeout = LocalInspectCatalogTimeout;
            var catalogStore = new AdditionCatalogStore(Path.Combine(_paths.AdditionsDirectory, "catalog"));
            var service = new AdditionCatalogService(
                new HttpAdditionCatalogSource(http, configured.Value!.Catalog, configured.Value.Signature),
                catalogStore,
                trust.Value!);
            var snapshot = await service.GetAsync(allowCache: false, cancellationToken).ConfigureAwait(false);
            return snapshot.IsSuccess ? snapshot.Value : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<AdditionCatalogSnapshot?> TryGetVerifiedOfflineCatalogAsync(CancellationToken cancellationToken)
    {
        if (_catalog is not null)
        {
            return _catalog;
        }

        var trust = await AdditionCatalogService
            .LoadTrustAsync(
                Path.Combine(AppContext.BaseDirectory, AdditionCatalogService.TrustFileName),
                cancellationToken)
            .ConfigureAwait(false);
        if (!trust.IsSuccess)
        {
            return null;
        }

        var store = new AdditionCatalogStore(Path.Combine(_paths.AdditionsDirectory, "catalog"));
        VerifiedBundledCatalog? cachedVerified = null;
        var cached = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            cachedVerified = VerifyPayload(cached.Payload, trust.Value!);
        }

        var bundled = await TryLoadBundledCatalogAsync(trust.Value!, cancellationToken).ConfigureAwait(false);
        var chosen = bundled is not null &&
                     (cachedVerified is null || IsCatalogNewer(bundled.Catalog, cachedVerified.Catalog))
            ? bundled
            : cachedVerified;
        if (chosen is null)
        {
            return null;
        }

        return new AdditionCatalogSnapshot(chosen.Catalog, FromCache: true, DateTimeOffset.UtcNow, [])
        {
            PublisherKeyId = chosen.PublisherKeyId,
        };
    }

    private static async Task<VerifiedBundledCatalog?> TryLoadBundledCatalogAsync(
        UpdateTrustStore trustStore,
        CancellationToken cancellationToken)
    {
        var bundledDir = Path.Combine(AppContext.BaseDirectory, "additions-catalog");
        var catalogPath = Path.Combine(bundledDir, AdditionCatalogStore.CatalogFileName);
        var signaturePath = Path.Combine(bundledDir, AdditionCatalogStore.SignatureFileName);
        if (!File.Exists(catalogPath) || !File.Exists(signaturePath))
        {
            return null;
        }

        try
        {
            var catalogJson = await File.ReadAllTextAsync(catalogPath, cancellationToken).ConfigureAwait(false);
            var signatureJson = await File.ReadAllTextAsync(signaturePath, cancellationToken).ConfigureAwait(false);
            return VerifyPayload(new AdditionCatalogPayload(catalogJson, signatureJson), trustStore);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static VerifiedBundledCatalog? VerifyPayload(AdditionCatalogPayload payload, UpdateTrustStore trustStore)
    {
        var parsed = AdditionCatalogParser.Parse(payload.CatalogJson);
        if (!parsed.IsSuccess)
        {
            return null;
        }

        var verifier = new UpdateSignatureVerifier(trustStore);
        var verified = verifier.Verify(
            Encoding.UTF8.GetBytes(payload.CatalogJson),
            Encoding.UTF8.GetBytes(payload.SignatureJson));
        if (!verified.IsSuccess)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload.SignatureJson);
            if (!document.RootElement.TryGetProperty("keyId", out var keyIdElement) ||
                keyIdElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(keyIdElement.GetString()))
            {
                return null;
            }

            return new VerifiedBundledCatalog(parsed.Value!, keyIdElement.GetString()!, payload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<Result<AdditionPackageManifest>> ReadPackageManifestFromZipAsync(
        string packagePath,
        CancellationToken cancellationToken)
    {
        const long maxManifestBytes = 1024 * 1024;
        try
        {
            await using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            var entry = archive.Entries.FirstOrDefault(candidate =>
                string.Equals(
                    candidate.FullName.Replace('\\', '/').TrimStart('/'),
                    AdditionPackageManifestParser.FileName,
                    StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return Result<AdditionPackageManifest>.Fail(
                    "additions.package_manifest_missing",
                    "扩展包缺少 addition.json，无法识别为有效的 ECL 扩展包。");
            }

            if (entry.Length > maxManifestBytes)
            {
                return Result<AdditionPackageManifest>.Fail(
                    "additions.package_manifest_invalid",
                    "扩展包中的 addition.json 体积超过限制。");
            }

            using var reader = new StreamReader(entry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            return AdditionPackageManifestParser.Parse(json);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Result<AdditionPackageManifest>.Fail(
                "additions.local_package_invalid",
                "无法解压读取本地扩展包，请确认文件是完整的 .zip 扩展包。",
                exception.Message);
        }
    }

    private static string CurrentPlatform() => OperatingSystem.IsWindows()
        ? "windows"
        : OperatingSystem.IsLinux()
            ? "linux"
            : "macos";

    private sealed record CatalogUris(Uri Catalog, Uri Signature);

    private sealed record VerifiedBundledCatalog(
        AdditionCatalog Catalog,
        string PublisherKeyId,
        AdditionCatalogPayload Payload);

    private sealed class SingleFileAdditionPackageProvider(string packagePath) : IAdditionPackageProvider
    {
        public Task<Result<AcquiredAdditionPackage>> AcquireAsync(
            AdditionEntry entry,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(
                File.Exists(packagePath)
                    ? Result<AcquiredAdditionPackage>.Ok(new AcquiredAdditionPackage(packagePath, OwnsFile: false))
                    : Result<AcquiredAdditionPackage>.Fail(
                        "additions.local_package_missing",
                        $"未找到本地扩展包：{packagePath}"));
    }
}
