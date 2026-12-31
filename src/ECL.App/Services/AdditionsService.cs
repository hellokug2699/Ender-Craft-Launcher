// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Ecl.Additions;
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

    /// <summary>回滚到安装记录中的上一版本（只在该版本目录仍存在时可用）。</summary>
    Task<Result<InstalledAddition>> RollbackAsync(AdditionId id, CancellationToken cancellationToken = default);

    /// <summary>在安装包含 Audio Bridge Agent (ABA) 的扩展时读取受管理实例，以便按 MC 版本/加载器自动推荐对应 ABA 变体。</summary>
    Task<IReadOnlyList<Ecl.Minecraft.Instances.GameInstance>> GetManagedInstancesForAbaRecommendationAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Ecl.Minecraft.Instances.GameInstance>>([]);
}

public sealed class AdditionsService : IAdditionsService
{
    private static readonly TimeSpan CatalogTimeout = TimeSpan.FromSeconds(20);

    private readonly IAppPaths _paths;
    private readonly IHttpClientProvider _http;
    private readonly ILogger<AdditionsService> _logger;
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
        Ecl.Minecraft.Instances.IInstanceService? instances = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(download);
        ArgumentNullException.ThrowIfNull(http);

        _paths = paths;
        _http = http;
        _logger = logger ?? NullLogger<AdditionsService>.Instance;
        _instances = instances;

        var root = Path.Combine(paths.Root, "additions");
        _state = new AdditionStateStore(Path.Combine(root, "installed.json"));
        _capabilities = new AdditionCapabilityManager(
            new AdditionGrantStore(Path.Combine(root, "grants.json")));
        _installer = new AdditionInstaller(
            new DownloadAdditionPackageProvider(download, Path.Combine(root, "tmp")),
            _state,
            root,
            null);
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
        var service = new AdditionCatalogService(
            new HttpAdditionCatalogSource(http, configured.Value!.Catalog, configured.Value.Signature),
            new AdditionCatalogStore(Path.Combine(_paths.Root, "additions", "catalog")),
            trust.Value!);

        var snapshot = await service.GetAsync(allowCache: true, cancellationToken).ConfigureAwait(false);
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
            var installed = await _installer
                .InstallAsync(item.Entry, cancellationToken, _catalog!.PublisherKeyId)
                .ConfigureAwait(false);
            if (!installed.IsSuccess)
            {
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
                    await _installer.UninstallAsync(item.Entry.Id, force: true, cancellationToken).ConfigureAwait(false);
                    return Result.Fail(singlePromptResult.Error!);
                }

                var approvedIds = decision.ApprovedAdditions.Where(id => id == item.Entry.Id).ToArray();
                var approvedCaps = decision.ApprovedCapabilities.Where(capability => capability.Id == item.Entry.Id).ToArray();
                var singleDecision = new AdditionConsentDecision(approvedIds, approvedCaps, decision.DecidedAtUtc);
                var recorded = _capabilities.RecordConsent(singlePromptResult.Value!, singleDecision);
                if (!recorded.IsSuccess)
                {
                    // 授权写入失败时撤除刚安装的版本，避免留下“已安装但无授权记录”的半成品。
                    await _installer.UninstallAsync(item.Entry.Id, force: true, cancellationToken).ConfigureAwait(false);
                    return Result.Fail(recorded.Error!);
                }
            }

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

    public async Task<Result> UninstallAsync(AdditionId id, CancellationToken cancellationToken = default)
    {
        var result = await _installer.UninstallAsync(id, force: false, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            RaiseStateChanged();
        }

        return result;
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

    private static string CurrentPlatform() => OperatingSystem.IsWindows()
        ? "windows"
        : OperatingSystem.IsLinux()
            ? "linux"
            : "macos";

    private sealed record CatalogUris(Uri Catalog, Uri Signature);
}
