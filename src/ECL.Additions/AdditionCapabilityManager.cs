// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.Additions;

/// <summary>
/// 能力授权领域入口（ADR 0053）：生成安装前知情授权清单、校验用户决定、持久化授权记录、
/// 处理撤销/重新授权，并供运行时在每次受保护访问前复核。权限清单与授权记录本身不是安全边界；
/// 实际执行由隔离运行时主机进程中的 <see cref="AdditionResourceBroker"/> 在调用边界强制检查。
/// </summary>
public sealed class AdditionCapabilityManager(AdditionGrantStore grantStore)
{
    public AdditionGrantStore GrantStore { get; } = grantStore;

    public Result<AdditionConsentPrompt> BuildPrompt(
        IReadOnlyList<PlannedAddition> planned,
        IReadOnlyList<InstalledAddition> installed,
        string? publisherKeyId,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(planned);
        ArgumentNullException.ThrowIfNull(installed);
        if (string.IsNullOrWhiteSpace(publisherKeyId))
        {
            return Result<AdditionConsentPrompt>.Fail(
                "additions.publisher_missing",
                "扩展目录缺少经过验证的发布者密钥标识，无法记录或复用授权。");
        }

        var load = GrantStore.Load();
        if (load.IsCorrupt)
        {
            return Result<AdditionConsentPrompt>.Fail(
                "additions.grants_corrupt",
                "授权记录文件损坏，拒绝继续安装或更新以免丢失已有授权。",
                load.Error);
        }

        var installedById = installed.ToDictionary(item => item.Id);
        var entries = new List<AdditionConsentPromptEntry>();
        foreach (var item in planned)
        {
            var entry = item.Entry;
            var resolved = AdditionCapabilityCatalog.ResolveDeclarations(entry.Capabilities);
            if (!resolved.IsSuccess)
            {
                return Result<AdditionConsentPrompt>.Fail(resolved.Error!);
            }

            var digest = AdditionCapabilityCatalog.ComputePermissionsDigest(entry.Capabilities);
            var consent = load.Document.Consents.FirstOrDefault(record =>
                record.Id == entry.Id &&
                string.Equals(record.PublisherKeyId, publisherKeyId, StringComparison.Ordinal) &&
                string.Equals(record.PermissionsDigest, digest, StringComparison.Ordinal));
            var existing = installedById.GetValueOrDefault(entry.Id);
            var validGrants = load.Document.Grants
                .Where(grant =>
                    grant.Id == entry.Id &&
                    string.Equals(grant.PublisherKeyId, publisherKeyId, StringComparison.Ordinal) &&
                    string.Equals(grant.PermissionsDigest, digest, StringComparison.Ordinal))
                .ToArray();
            var prompts = new List<AdditionCapabilityPrompt>(resolved.Value!.Count);
            var allGranted = true;
            for (var index = 0; index < entry.Capabilities.Count; index++)
            {
                var declaration = entry.Capabilities[index];
                var definition = resolved.Value![index];
                var effectiveScope = AdditionCapabilityCatalog.EffectiveScope(definition, declaration);
                var grant = validGrants.FirstOrDefault(candidate =>
                    string.Equals(candidate.CapabilityId, definition.Id, StringComparison.Ordinal) &&
                    string.Equals(candidate.CapabilityVersion, definition.Version, StringComparison.Ordinal) &&
                    string.Equals(candidate.Scope, effectiveScope, StringComparison.Ordinal));
                allGranted &= !declaration.Required || grant is not null;
                prompts.Add(new AdditionCapabilityPrompt(definition, declaration, grant is not null));
            }

            var requiresAuthorization = existing is null || consent is null || !allGranted;
            entries.Add(new AdditionConsentPromptEntry(
                entry,
                publisherKeyId!,
                SignatureVerified: true,
                IsUpdate: existing is not null,
                RequiresAuthorization: requiresAuthorization,
                prompts));
        }

        return Result<AdditionConsentPrompt>.Ok(new AdditionConsentPrompt(entries));
    }

    /// <summary>
    /// 在安装成功后写入授权记录。若写入失败，调用方负责回滚刚安装的扩展；
    /// 授权记录与安装记录分开保存，权限检查在每次调用时都读取最新记录。
    /// </summary>
    public Result<AdditionGrantRecord> RecordConsent(
        AdditionConsentPrompt prompt,
        AdditionConsentDecision decision,
        TimeProvider? timeProvider = null)
    {
        var validated = AdditionConsentValidation.ValidateDecision(prompt, decision);
        if (!validated.IsSuccess)
        {
            return Result<AdditionGrantRecord>.Fail(validated.Error!);
        }

        var load = GrantStore.Load();
        if (load.IsCorrupt)
        {
            return Result<AdditionGrantRecord>.Fail(
                "additions.grants_corrupt",
                "授权记录文件损坏，拒绝写入新的授权。",
                load.Error);
        }

        var document = load.Document;
        var now = decision.DecidedAtUtc == default ? (timeProvider ?? TimeProvider.System).GetUtcNow() : decision.DecidedAtUtc;
        AdditionGrantRecord? last = null;
        foreach (var entry in prompt.Entries)
        {
            var digest = AdditionCapabilityCatalog.ComputePermissionsDigest(entry.Entry.Capabilities);
            document.Consents.RemoveAll(record => record.Id == entry.Entry.Id);
            document.Grants.RemoveAll(grant => grant.Id == entry.Entry.Id);
            var consent = new AdditionGrantRecord(
                entry.Entry.Id,
                entry.PublisherKeyId,
                entry.Entry.Version,
                digest,
                now);
            document.Consents.Add(consent);
            last = consent;

            foreach (var capability in entry.Capabilities)
            {
                if (!decision.ApprovedCapabilities.Any(approval =>
                        approval.Id == entry.Entry.Id &&
                        string.Equals(approval.CapabilityId, capability.Definition.Id, StringComparison.Ordinal)))
                {
                    continue;
                }

                document.Grants.Add(new AdditionCapabilityGrant(
                    entry.Entry.Id,
                    entry.PublisherKeyId,
                    entry.Entry.Version,
                    digest,
                    capability.Definition.Id,
                    capability.Definition.Version,
                    AdditionCapabilityCatalog.EffectiveScope(capability.Definition, capability.Declaration),
                    now));
            }
        }

        var saved = GrantStore.Save(document);
        return saved.IsSuccess ? Result<AdditionGrantRecord>.Ok(last!) : Result<AdditionGrantRecord>.Fail(saved.Error!);
    }

    /// <summary>每次受保护访问都从安装记录与授权记录复核，不信任启动时的缓存授权。</summary>
    public Result<AdditionCapabilityDefinition> AuthorizeCapability(
        InstalledAddition installed,
        string capabilityId,
        AdditionCapabilityOperations requiredOperation)
    {
        ArgumentNullException.ThrowIfNull(installed);
        if (string.IsNullOrWhiteSpace(installed.PublisherKeyId) || string.IsNullOrWhiteSpace(installed.PermissionsDigest))
        {
            return Result<AdditionCapabilityDefinition>.Fail(
                "additions.capability_context_missing",
                "扩展记录缺少发布者或权限摘要绑定，拒绝能力调用。");
        }

        var declaration = installed.Capabilities.FirstOrDefault(item =>
            string.Equals(item.Id, capabilityId, StringComparison.Ordinal));
        if (declaration is null ||
            !AdditionCapabilityCatalog.TryGet(declaration.Id, declaration.Version, out var definition))
        {
            return Result<AdditionCapabilityDefinition>.Fail(
                "additions.capability_unknown",
                $"扩展未声明或宿主不支持能力：{capabilityId}");
        }

        if ((definition.Operations & requiredOperation) != requiredOperation)
        {
            return Result<AdditionCapabilityDefinition>.Fail(
                "additions.capability_operation_denied",
                $"能力 {capabilityId} 不允许所需操作。");
        }

        var load = GrantStore.Load();
        if (load.IsCorrupt)
        {
            return Result<AdditionCapabilityDefinition>.Fail(
                "additions.grants_corrupt",
                "授权记录文件损坏，拒绝能力调用。",
                load.Error);
        }

        var digest = AdditionCapabilityCatalog.ComputePermissionsDigest(installed.Capabilities);
        var hasConsent = load.Document.Consents.Any(record =>
            record.Id == installed.Id &&
            string.Equals(record.PublisherKeyId, installed.PublisherKeyId, StringComparison.Ordinal) &&
            string.Equals(record.PermissionsDigest, digest, StringComparison.Ordinal));
        var effectiveScope = AdditionCapabilityCatalog.EffectiveScope(definition, declaration);
        var hasGrant = load.Document.Grants.Any(grant =>
            grant.Id == installed.Id &&
            string.Equals(grant.PublisherKeyId, installed.PublisherKeyId, StringComparison.Ordinal) &&
            string.Equals(grant.PermissionsDigest, digest, StringComparison.Ordinal) &&
            string.Equals(grant.CapabilityId, definition.Id, StringComparison.Ordinal) &&
            string.Equals(grant.CapabilityVersion, definition.Version, StringComparison.Ordinal) &&
            string.Equals(grant.Scope, effectiveScope, StringComparison.Ordinal));
        if (!hasConsent || !hasGrant)
        {
            return Result<AdditionCapabilityDefinition>.Fail(
                "additions.capability_denied",
                $"能力未获授权或授权已撤销：{definition.Id}");
        }

        return Result<AdditionCapabilityDefinition>.Ok(definition);
    }

    public Result RequireAllRequiredGranted(InstalledAddition installed)
    {
        ArgumentNullException.ThrowIfNull(installed);
        foreach (var declaration in installed.Capabilities.Where(item => item.Required))
        {
            var authorized = AuthorizeCapability(installed, declaration.Id, AdditionCapabilityOperations.None);
            if (!authorized.IsSuccess)
            {
                return Result.Fail(
                    "additions.capability_required_missing",
                    $"必需能力未获授权：{declaration.Id}；扩展不能启用或加载。");
            }
        }

        return Result.Ok();
    }

    public Result<IReadOnlyList<AdditionCapabilityState>> GetStates(InstalledAddition installed)
    {
        ArgumentNullException.ThrowIfNull(installed);
        var load = GrantStore.Load();
        if (load.IsCorrupt)
        {
            return Result<IReadOnlyList<AdditionCapabilityState>>.Fail(
                "additions.grants_corrupt",
                "授权记录文件损坏，无法读取权限状态。",
                load.Error);
        }

        var digest = AdditionCapabilityCatalog.ComputePermissionsDigest(installed.Capabilities);
        var states = new List<AdditionCapabilityState>();
        foreach (var declaration in installed.Capabilities)
        {
            if (!AdditionCapabilityCatalog.TryGet(declaration.Id, declaration.Version, out var definition))
            {
                continue;
            }

            var grant = load.Document.Grants.FirstOrDefault(item =>
                item.Id == installed.Id &&
                string.Equals(item.PublisherKeyId, installed.PublisherKeyId, StringComparison.Ordinal) &&
                string.Equals(item.PermissionsDigest, digest, StringComparison.Ordinal) &&
                string.Equals(item.CapabilityId, definition.Id, StringComparison.Ordinal) &&
                string.Equals(item.CapabilityVersion, definition.Version, StringComparison.Ordinal) &&
                string.Equals(item.Scope, AdditionCapabilityCatalog.EffectiveScope(definition, declaration), StringComparison.Ordinal));
            states.Add(new AdditionCapabilityState(definition, declaration, grant is not null, grant?.GrantedAtUtc));
        }

        return Result<IReadOnlyList<AdditionCapabilityState>>.Ok(states);
    }

    public Result RevokeCapability(
        InstalledAddition installed,
        string capabilityId,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(installed);
        if (!AdditionCapabilityCatalog.TryGet(capabilityId, AdditionCapabilityCatalog.CurrentVersion, out var definition) &&
            !installed.Capabilities.Any(item => string.Equals(item.Id, capabilityId, StringComparison.Ordinal)))
        {
            return Result.Fail("additions.capability_unknown", $"未知能力：{capabilityId}");
        }

        var load = GrantStore.Load();
        if (load.IsCorrupt)
        {
            return Result.Fail("additions.grants_corrupt", "授权记录文件损坏，拒绝撤销。", load.Error);
        }

        var removed = load.Document.Grants.RemoveAll(grant =>
            grant.Id == installed.Id &&
            string.Equals(grant.CapabilityId, capabilityId, StringComparison.Ordinal));
        if (removed == 0)
        {
            return Result.Ok();
        }

        var saved = GrantStore.Save(load.Document);
        return saved;
    }

    public Result RegrantCapability(
        InstalledAddition installed,
        string capabilityId,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(installed);
        var declaration = installed.Capabilities.FirstOrDefault(item =>
            string.Equals(item.Id, capabilityId, StringComparison.Ordinal));
        if (declaration is null)
        {
            return Result.Fail("additions.capability_unknown", $"扩展未声明能力：{capabilityId}");
        }

        if (!AdditionCapabilityCatalog.TryGet(declaration.Id, declaration.Version, out var definition))
        {
            return Result.Fail("additions.capability_unknown", $"宿主不支持能力：{capabilityId}");
        }

        if (string.IsNullOrWhiteSpace(installed.PublisherKeyId) || string.IsNullOrWhiteSpace(installed.PermissionsDigest))
        {
            return Result.Fail("additions.capability_context_missing", "扩展记录缺少发布者或权限摘要绑定。");
        }

        var load = GrantStore.Load();
        if (load.IsCorrupt)
        {
            return Result.Fail("additions.grants_corrupt", "授权记录文件损坏，拒绝重新授权。", load.Error);
        }

        var digest = AdditionCapabilityCatalog.ComputePermissionsDigest(installed.Capabilities);
        var hasConsent = load.Document.Consents.Any(record =>
            record.Id == installed.Id &&
            string.Equals(record.PublisherKeyId, installed.PublisherKeyId, StringComparison.Ordinal) &&
            string.Equals(record.PermissionsDigest, digest, StringComparison.Ordinal));
        if (!hasConsent)
        {
            return Result.Fail("additions.consent_missing", "该版本尚未获得安装授权，请重新安装并完成授权确认。");
        }

        if (load.Document.Grants.Any(grant =>
                grant.Id == installed.Id &&
                string.Equals(grant.CapabilityId, definition.Id, StringComparison.Ordinal) &&
                string.Equals(grant.CapabilityVersion, definition.Version, StringComparison.Ordinal)))
        {
            return Result.Ok();
        }

        load.Document.Grants.Add(new AdditionCapabilityGrant(
            installed.Id,
            installed.PublisherKeyId,
            installed.Version,
            digest,
            definition.Id,
            definition.Version,
            AdditionCapabilityCatalog.EffectiveScope(definition, declaration),
            (timeProvider ?? TimeProvider.System).GetUtcNow()));
        return GrantStore.Save(load.Document);
    }

    /// <summary>卸载扩展后清理该扩展在授权存储中的 Consent 与 Grant 残留记录。</summary>
    public Result RemoveGrants(AdditionId id)
    {
        var load = GrantStore.Load();
        if (load.IsCorrupt)
        {
            return Result.Fail("additions.grants_corrupt", "授权记录文件损坏，无法清理授权记录。", load.Error);
        }

        var removedConsents = load.Document.Consents.RemoveAll(record => record.Id == id);
        var removedGrants = load.Document.Grants.RemoveAll(grant => grant.Id == id);
        if (removedConsents == 0 && removedGrants == 0)
        {
            return Result.Ok();
        }

        return GrantStore.Save(load.Document);
    }
}
