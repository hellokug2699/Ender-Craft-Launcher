// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.App.Tests.Support;

/// <summary>
/// 扩展管理页的领域替身：状态、目录与写入都只在内存里，测试可以精确断言“有没有真的调用领域”，
/// 不需要真实扩展包或网络。默认没有任何安装记录，也没有目录。
/// </summary>
internal sealed class FakeAdditionsService : IAdditionsService
{
    private readonly AdditionPlanner _planner = new();

    public List<InstalledAddition> Installed { get; } = [];

    public bool Corrupt { get; set; }

    public string? CorruptError { get; set; }

    public AdditionCatalogSnapshot? Catalog { get; set; }

    public EclError? CatalogError { get; set; }

    public EclError? SetEnabledError { get; set; }

    public EclError? UninstallError { get; set; }

    public EclError? RollbackError { get; set; }

    public EclError? ApplyError { get; set; }

    public int CatalogCalls { get; private set; }

    public int PlanCalls { get; private set; }

    public int ApplyCalls { get; private set; }

    public AdditionConsentPrompt? ConsentPrompt { get; set; }

    public List<AdditionCapabilityState> CapabilityStates { get; } = [];

    public List<(AdditionId Id, string CapabilityId)> RevokedCapabilities { get; } = [];

    public List<(AdditionId Id, string CapabilityId)> GrantedCapabilities { get; } = [];

    public AdditionConsentDecision? LastDecision { get; private set; }

    public EclError? ConsentPromptError { get; set; }

    public int UninstallCalls { get; private set; }

    public int RollbackCalls { get; private set; }

    public List<(AdditionId Id, bool Enabled)> EnabledRequests { get; } = [];

    public Dictionary<string, Result<LocalAdditionPackageInspection>> LocalInspections { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int LocalInstallCalls { get; private set; }

    public string ImportsDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "ecl-additions-test-imports");

    public string GetImportsDirectory() => ImportsDirectory;

    public Task<Result<LocalAdditionPackageInspection>> InspectLocalPackageAsync(
        string packagePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(
            LocalInspections.TryGetValue(packagePath, out var result)
                ? result
                : Result<LocalAdditionPackageInspection>.Fail(
                    "additions.local_package_missing",
                    "未找到测试本地扩展包。"));

    public Task<Result<InstalledAddition>> InstallLocalPackageAsync(
        LocalAdditionPackageInspection inspection,
        AdditionConsentDecision? decision = null,
        CancellationToken cancellationToken = default)
    {
        LocalInstallCalls++;
        LastDecision = decision;
        if (ApplyError is { } error)
        {
            return Task.FromResult(Result<InstalledAddition>.Fail(error));
        }

        var record = InstalledRecord(inspection.Entry);
        Installed.RemoveAll(item => item.Id == inspection.Entry.Id);
        Installed.Add(record);
        return Task.FromResult(Result<InstalledAddition>.Ok(record));
    }

    public AdditionStateLoad LoadState()
    {
        var document = new InstalledAdditionsDocument { Additions = [.. Installed] };
        return Corrupt
            ? new AdditionStateLoad(document, IsCorrupt: true, CorruptError)
            : new AdditionStateLoad(document, IsCorrupt: false, null);
    }

    public Task<Result<AdditionCatalogSnapshot>> GetCatalogAsync(
        bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        CatalogCalls++;
        return Task.FromResult(
            CatalogError is { } error
                ? Result<AdditionCatalogSnapshot>.Fail(error)
                : Catalog is null
                    ? Result<AdditionCatalogSnapshot>.Fail(
                        "additions.catalog_not_loaded",
                        "尚未读取官方扩展目录。")
                    : Result<AdditionCatalogSnapshot>.Ok(Catalog));
    }

    public Task<Result<AdditionInstallPlan>> CreatePlanAsync(
        IReadOnlyList<AdditionId> targets,
        CancellationToken cancellationToken = default)
    {
        PlanCalls++;
        if (Catalog is null)
        {
            return Task.FromResult(Result<AdditionInstallPlan>.Fail(
                "additions.catalog_not_loaded",
                "尚未读取官方扩展目录。"));
        }

        return Task.FromResult(_planner.Plan(
            Catalog.Catalog,
            Installed,
            targets,
            AdditionCoreApi.Version,
            "windows"));
    }

    public Task<Result<AdditionConsentPrompt>> CreateConsentPromptAsync(
        AdditionInstallPlan plan,
        CancellationToken cancellationToken = default)
    {
        if (ConsentPromptError is { } error)
        {
            return Task.FromResult(Result<AdditionConsentPrompt>.Fail(error));
        }

        if (ConsentPrompt is not null)
        {
            return Task.FromResult(Result<AdditionConsentPrompt>.Ok(ConsentPrompt));
        }

        var installedIds = Installed.Select(record => record.Id).ToHashSet();
        var entries = plan.All
            .Select(item => new AdditionConsentPromptEntry(
                item.Entry,
                "ecl-test-publisher",
                SignatureVerified: true,
                IsUpdate: installedIds.Contains(item.Entry.Id),
                RequiresAuthorization: false,
                Capabilities: []))
            .ToArray();
        return Task.FromResult(Result<AdditionConsentPrompt>.Ok(new AdditionConsentPrompt(entries)));
    }

    public Task<Result> ApplyPlanAsync(
        AdditionInstallPlan plan,
        AdditionConsentDecision? decision = null,
        CancellationToken cancellationToken = default)
    {
        ApplyCalls++;
        LastDecision = decision;
        if (ApplyError is { } error)
        {
            return Task.FromResult(Result.Fail(error));
        }

        foreach (var item in plan.Install.Concat(plan.Update))
        {
            Installed.RemoveAll(record => record.Id == item.Entry.Id);
            Installed.Add(InstalledRecord(item.Entry));
        }

        return Task.FromResult(Result.Ok());
    }

    public Task<Result<IReadOnlyList<AdditionCapabilityState>>> GetCapabilityStatesAsync(
        AdditionId id,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<IReadOnlyList<AdditionCapabilityState>>.Ok(CapabilityStates.ToArray()));

    public Task<Result> RevokeCapabilityAsync(
        AdditionId id,
        string capabilityId,
        CancellationToken cancellationToken = default)
    {
        RevokedCapabilities.Add((id, capabilityId));
        for (var index = 0; index < CapabilityStates.Count; index++)
        {
            var state = CapabilityStates[index];
            if (state.Definition.Id == capabilityId)
            {
                CapabilityStates[index] = state with { Granted = false, GrantedAtUtc = null };
            }
        }

        return Task.FromResult(Result.Ok());
    }

    public Task<Result> GrantCapabilityAsync(
        AdditionId id,
        string capabilityId,
        CancellationToken cancellationToken = default)
    {
        GrantedCapabilities.Add((id, capabilityId));
        for (var index = 0; index < CapabilityStates.Count; index++)
        {
            var state = CapabilityStates[index];
            if (state.Definition.Id == capabilityId)
            {
                CapabilityStates[index] = state with { Granted = true, GrantedAtUtc = DateTimeOffset.UtcNow };
            }
        }

        return Task.FromResult(Result.Ok());
    }

    public Task<Result> SetEnabledAsync(
        AdditionId id,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        EnabledRequests.Add((id, enabled));
        if (SetEnabledError is { } error)
        {
            return Task.FromResult(Result.Fail(error));
        }

        var index = Installed.FindIndex(record => record.Id == id);
        if (index >= 0)
        {
            Installed[index] = Installed[index] with { Enabled = enabled };
        }

        return Task.FromResult(Result.Ok());
    }

    public Task<Result> UninstallAsync(AdditionId id, CancellationToken cancellationToken = default)
    {
        UninstallCalls++;
        if (UninstallError is { } error)
        {
            return Task.FromResult(Result.Fail(error));
        }

        Installed.RemoveAll(record => record.Id == id);
        return Task.FromResult(Result.Ok());
    }

    public Task<Result<InstalledAddition>> RollbackAsync(
        AdditionId id,
        CancellationToken cancellationToken = default)
    {
        RollbackCalls++;
        if (RollbackError is { } error)
        {
            return Task.FromResult(Result<InstalledAddition>.Fail(error));
        }

        var index = Installed.FindIndex(record => record.Id == id);
        if (index < 0 || Installed[index].PreviousVersion is not { } previous)
        {
            return Task.FromResult(Result<InstalledAddition>.Fail(
                "additions.no_previous_version",
                "该扩展没有可回滚的上一版本。"));
        }

        var rolled = Installed[index] with { Version = previous, PreviousVersion = null };
        Installed[index] = rolled;
        return Task.FromResult(Result<InstalledAddition>.Ok(rolled));
    }

    private static InstalledAddition InstalledRecord(AdditionEntry entry) =>
        new(
            entry.Id,
            entry.Type,
            entry.Version,
            Path.Combine(Path.GetTempPath(), "ecl-additions-tests", entry.Id.Value, entry.Version.ToString()),
            "Ecl.TestAddition.dll",
            Enabled: true,
            DataSchemaVersion: null,
            Files: [],
            DateTimeOffset.UtcNow)
        {
            Dependencies = entry.Dependencies.Where(dependency => !dependency.Optional)
                .Select(dependency => dependency.Id)
                .ToArray(),
            CoreApiMin = entry.CoreApi.Min,
            CoreApiMax = entry.CoreApi.Max,
        };
}
