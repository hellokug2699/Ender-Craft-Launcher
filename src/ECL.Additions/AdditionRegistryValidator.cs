// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Ecl.Deployment;

namespace Ecl.Additions;

public sealed record AdditionRegistryViolation(string Code, string Path, string Message);

public sealed record AdditionRegistryReport(IReadOnlyList<AdditionRegistryViolation> Violations)
{
    public bool IsValid => Violations.Count == 0;
}

/// <summary>
/// ADR 0054 官方 Additions 登记一致性校验：逐个 Manifest 验证 schema 语义、引用文件、宿主能力、
/// README 表格字段以及已签名 catalog 与发布资产的一致性。校验器只报告问题，不修改任何记录。
/// </summary>
public static partial class AdditionRegistryValidator
{
    private const string ManifestSchemaVersion = "1.0.0";
    private const string CatalogSignatureScheme = "catalog-detached-signature";
    private const string RsaPssSha256 = "RSA-PSS-SHA256";

    public static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
    };

    public static async Task<AdditionRegistryReport> ValidateAsync(
        string repositoryRoot,
        CancellationToken cancellationToken = default)
    {
        var violations = new List<AdditionRegistryViolation>();
        var root = Path.GetFullPath(repositoryRoot);
        var additionsRoot = Path.Combine(root, "docs", "additions");
        var mainReadmePath = Path.Combine(additionsRoot, "README.md");
        if (!File.Exists(mainReadmePath))
        {
            violations.Add(new("registry.readme_missing", "docs/additions/README.md", "缺少官方 Additions 总目录 README.md。"));
            return new AdditionRegistryReport(violations);
        }

        var rows = ParseMainReadme(await File.ReadAllTextAsync(mainReadmePath, cancellationToken).ConfigureAwait(false), violations);
        var manifests = new Dictionary<string, ParsedManifest>(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(additionsRoot).OrderBy(path => path, StringComparer.Ordinal))
        {
            var folder = Path.GetFileName(directory);
            var manifestPath = Path.Combine(directory, "manifest.json");
            var readmePath = Path.Combine(directory, "README.md");
            var hasManifest = File.Exists(manifestPath);
            var hasReadme = File.Exists(readmePath);
            if (!hasManifest && !hasReadme)
            {
                continue;
            }

            var relativeManifest = Path.Combine("docs", "additions", folder, "manifest.json").Replace('\\', '/');
            if (!hasManifest || !hasReadme)
            {
                violations.Add(new(
                    "registry.entry_files_missing",
                    relativeManifest,
                    $"条目 {folder} 必须同时包含 README.md 与 manifest.json。"));
                continue;
            }

            var manifest = await ParseManifestAsync(manifestPath, folder, root, cancellationToken).ConfigureAwait(false);
            if (manifest is null)
            {
                violations.Add(new("registry.manifest_invalid_json", relativeManifest, $"条目 {folder} 的 manifest.json 无法解析或包含未知字段。"));
                continue;
            }

            manifests[folder] = manifest;
            if (manifest.Dto is not null)
            {
                await ValidateReadmeAsync(readmePath, folder, manifest.Dto, violations, cancellationToken).ConfigureAwait(false);
            }
        }

        var knownIds = manifests.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var (folder, manifest) in manifests)
        {
            ValidateManifestCore(
                manifest,
                folder,
                root,
                Path.Combine("docs", "additions", folder, "manifest.json").Replace('\\', '/'),
                knownIds,
                violations);
        }

        foreach (var (folder, manifest) in manifests)
        {

            if (manifest.Dto is not null && !string.Equals(manifest.Dto.AdditionId, folder, StringComparison.Ordinal))
            {
                violations.Add(new("registry.id_mismatch", folder, $"manifest.additionId（{manifest.Dto.AdditionId}）必须与目录名（{folder}）一致。"));
            }

            if (!rows.TryGetValue(folder, out var row))
            {
                violations.Add(new("registry.readme_row_missing", "docs/additions/README.md", $"总目录缺少 {folder} 的登记行。"));
                continue;
            }

            if (manifest.Dto is null)
            {
                continue;
            }

            if (!string.Equals(row.Name, manifest.Dto.Name, StringComparison.Ordinal))
            {
                violations.Add(new("registry.readme_name_mismatch", folder, $"总目录名称“{row.Name}”与 Manifest 名称“{manifest.Dto.Name}”不一致。"));
            }

            if (!string.Equals(row.Status, manifest.Dto.RegistryStatus, StringComparison.Ordinal))
            {
                violations.Add(new("registry.readme_status_mismatch", folder, $"总目录状态“{row.Status}”与 Manifest 状态“{manifest.Dto.RegistryStatus}”不一致。"));
            }

            if (!string.Equals(row.Type, manifest.Dto.Type, StringComparison.Ordinal))
            {
                violations.Add(new("registry.readme_type_mismatch", folder, $"总目录将 {folder} 列在 {row.Type} 分类，但 Manifest 类型为 {manifest.Dto.Type}。"));
            }
        }

        foreach (var row in rows.Values)
        {
            if (!manifests.ContainsKey(row.Id))
            {
                violations.Add(new("registry.readme_orphan", row.Id, $"总目录登记的 {row.Id} 没有对应目录与 Manifest。"));
            }
        }

        await ValidateCatalogAsync(root, manifests, violations, cancellationToken).ConfigureAwait(false);
        return new AdditionRegistryReport(violations);
    }

    private static async Task<ParsedManifest?> ParseManifestAsync(
        string path,
        string folder,
        string root,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            var dto = JsonSerializer.Deserialize<ManifestDto>(json, ManifestJsonOptions);
            return dto is null ? null : new ParsedManifest(path, dto, folder);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ValidateManifestCore(
        ParsedManifest manifest,
        string folder,
        string root,
        string relativePath,
        IReadOnlySet<string> registeredIds,
        List<AdditionRegistryViolation> violations)
    {
        var dto = manifest.Dto!;
        if (!string.Equals(dto.ManifestSchemaVersion, ManifestSchemaVersion, StringComparison.Ordinal))
        {
            violations.Add(new("registry.schema_version", relativePath, $"manifestSchemaVersion 必须为 {ManifestSchemaVersion}。"));
        }

        if (!AdditionId.TryParse(dto.AdditionId, out _))
        {
            violations.Add(new("registry.id_invalid", relativePath, $"additionId 无效：{dto.AdditionId}"));
        }

        if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Category) || string.IsNullOrWhiteSpace(dto.Summary))
        {
            violations.Add(new("registry.metadata_missing", relativePath, "name、category、summary 不能为空。"));
        }

        if (dto.Type is not ("Feature" or "Data"))
        {
            violations.Add(new("registry.type_invalid", relativePath, "type 必须是 Feature 或 Data。"));
        }

        if (dto.RegistryStatus is not ("Proposed" or "Planned" or "In Development" or "Available" or "Deprecated" or "Withdrawn"))
        {
            violations.Add(new("registry.status_invalid", relativePath, $"registryStatus 无效：{dto.RegistryStatus}"));
        }

        if (dto.CurrentVersion is not null && !IsStrictVersion(dto.CurrentVersion))
        {
            violations.Add(new("registry.version_invalid", relativePath, $"currentVersion 无效：{dto.CurrentVersion}"));
        }

        var isAvailable = dto.RegistryStatus == "Available";
        if (isAvailable && dto.CurrentVersion is null)
        {
            violations.Add(new("registry.available_without_version", relativePath, "状态 Available 必须指定 currentVersion。"));
        }

        if (!isAvailable && dto.CurrentVersion is not null)
        {
            violations.Add(new("registry.unpublished_with_version", relativePath, "未达到 Available 的条目不得声明 currentVersion。"));
        }

        ValidateCoreApi(dto, relativePath, violations);
        ValidateDependencies(dto, folder, registeredIds, relativePath, violations);
        ValidateCapabilities(dto, relativePath, isAvailable, violations);
        ValidateEnvironment(dto, relativePath, isAvailable, violations);
        ValidateDataSchema(dto, relativePath, isAvailable, violations);
        ValidateReleaseAssets(dto, relativePath, isAvailable, violations);
        ValidateLicense(dto, relativePath, isAvailable, violations);
        ValidateDocuments(dto, manifest.Path, root, relativePath, violations);
        ValidateLifecycle(dto, relativePath, violations);
    }

    private static void ValidateCoreApi(ManifestDto dto, string path, List<AdditionRegistryViolation> violations)
    {
        if (dto.CoreApiCompatibility is not { } coreApi)
        {
            violations.Add(new("registry.core_api_missing", path, "缺少 coreApiCompatibility。"));
            return;
        }

        if (coreApi.Status is not ("pending-definition" or "defined"))
        {
            violations.Add(new("registry.core_api_status", path, $"coreApiCompatibility.status 无效：{coreApi.Status}"));
            return;
        }

        if (coreApi.Status == "pending-definition")
        {
            if (coreApi.Minimum is not null || coreApi.Maximum is not null)
            {
                violations.Add(new("registry.core_api_pending_values", path, "pending-definition 状态下 minimum/maximum 必须为 null。"));
            }

            if (dto.RegistryStatus == "Available")
            {
                violations.Add(new("registry.available_core_api_pending", path, "Available 条目必须定义 Core API 兼容范围。"));
            }

            return;
        }

        if (!ReleaseVersion.TryParse(coreApi.Minimum, out var minimum) ||
            !ReleaseVersion.TryParse(coreApi.Maximum, out var maximum) ||
            minimum.CompareTo(maximum) > 0)
        {
            violations.Add(new("registry.core_api_range", path, "Core API 兼容范围无效或 minimum 大于 maximum。"));
            return;
        }

        if (dto.RegistryStatus == "Available" && !new AdditionCoreApiRange(minimum, maximum).Contains(AdditionCoreApi.Version))
        {
            violations.Add(new(
                "registry.core_api_incompatible",
                path,
                $"Core API 范围 {minimum}-{maximum} 不包含当前 Core API {AdditionCoreApi.Version}。"));
        }
    }

    private static void ValidateDependencies(
        ManifestDto dto,
        string folder,
        IReadOnlySet<string> registeredIds,
        string path,
        List<AdditionRegistryViolation> violations)
    {
        if (dto.Dependencies is not { } dependencies)
        {
            violations.Add(new("registry.dependencies_missing", path, "缺少 dependencies。"));
            return;
        }

        var all = new List<(string Kind, string? Id)>();
        all.AddRange((dependencies.RequiredAdditions ?? []).Select(id => ("required", (string?)id)));
        all.AddRange((dependencies.OptionalAdditions ?? []).Select(id => ("optional", (string?)id)));
        all.AddRange((dependencies.Conflicts ?? []).Select(id => ("conflict", (string?)id)));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (kind, id) in all)
        {
            if (!AdditionId.TryParse(id, out _) || string.Equals(id, folder, StringComparison.Ordinal) || !seen.Add(id))
            {
                violations.Add(new("registry.dependency_invalid", path, $"依赖声明无效、重复或指向自身：{kind} {id}"));
                continue;
            }

            if (!registeredIds.Contains(id!))
            {
                violations.Add(new("registry.dependency_unknown", path, $"依赖 {kind} 指向未登记的 Addition：{id}"));
            }
        }

        var required = (dependencies.RequiredAdditions ?? []).ToHashSet(StringComparer.Ordinal);
        foreach (var optional in dependencies.OptionalAdditions ?? [])
        {
            if (required.Contains(optional))
            {
                violations.Add(new("registry.dependency_overlap", path, $"依赖 {optional} 同时标记为必需和可选。"));
            }
        }
    }

    private static void ValidateCapabilities(
        ManifestDto dto,
        string path,
        bool isAvailable,
        List<AdditionRegistryViolation> violations)
    {
        if (dto.CapabilitiesPermissions is not { } capabilities)
        {
            violations.Add(new("registry.capabilities_missing", path, "缺少 capabilitiesPermissions。"));
            return;
        }

        if (capabilities.Status is not ("pending-definition" or "defined"))
        {
            violations.Add(new("registry.capabilities_status", path, $"capabilitiesPermissions.status 无效：{capabilities.Status}"));
            return;
        }

        var declarations = capabilities.DeclaredCapabilities ?? [];
        if (capabilities.Status == "pending-definition")
        {
            if (declarations.Count > 0)
            {
                violations.Add(new("registry.capabilities_pending_values", path, "pending-definition 状态下不得声明具体能力。"));
            }

            if (isAvailable)
            {
                violations.Add(new("registry.available_capabilities_pending", path, "Available 条目必须完成能力清单定义。"));
            }

            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declaration in declarations)
        {
            if (string.IsNullOrWhiteSpace(declaration.Id) ||
                !seen.Add(declaration.Id) ||
                !AdditionCapabilityCatalog.IsKnownId(declaration.Id))
            {
                violations.Add(new("registry.capability_unknown", path, $"能力未在宿主目录中定义、版本缺失或重复：{declaration.Id}"));
                continue;
            }

            var resolved = AdditionCapabilityCatalog.ResolveDeclaration(new AdditionCapabilityDeclaration(
                declaration.Id ?? string.Empty,
                declaration.Version ?? string.Empty,
                declaration.Required,
                declaration.Purpose)
            {
                Targets = declaration.Targets ?? [],
            });
            if (!resolved.IsSuccess)
            {
                violations.Add(new("registry.capability_invalid", path, $"能力声明无效：{declaration.Id}：{resolved.Error!.Message}"));
            }
        }
    }

    private static void ValidateEnvironment(
        ManifestDto dto,
        string path,
        bool isAvailable,
        List<AdditionRegistryViolation> violations)
    {
        if (dto.EnvironmentCompatibility is not { } environment)
        {
            violations.Add(new("registry.environment_missing", path, "缺少 environmentCompatibility。"));
            return;
        }

        if (environment.Status is not ("pending-validation" or "validated"))
        {
            violations.Add(new("registry.environment_status", path, $"environmentCompatibility.status 无效：{environment.Status}"));
            return;
        }

        if (environment.Status == "validated" && (environment.Platforms?.Count ?? 0) == 0)
        {
            violations.Add(new("registry.environment_platforms", path, "validated 状态必须声明支持的平台。"));
        }

        if (isAvailable && environment.Status != "validated")
        {
            violations.Add(new("registry.available_environment_pending", path, "Available 条目必须完成环境兼容性验证。"));
        }
    }

    private static void ValidateDataSchema(
        ManifestDto dto,
        string path,
        bool isAvailable,
        List<AdditionRegistryViolation> violations)
    {
        if (dto.Type == "Feature")
        {
            if (dto.DataSchema is not null)
            {
                violations.Add(new("registry.feaschema_not_null", path, "Feature 条目的 dataSchema 必须为 null。"));
            }

            return;
        }

        if (dto.DataSchema is not { } schema)
        {
            violations.Add(new("registry.data_schema_missing", path, "Data 条目必须声明 dataSchema。"));
            return;
        }

        if (schema.Status is not ("pending-definition" or "defined"))
        {
            violations.Add(new("registry.data_schema_status", path, $"dataSchema.status 无效：{schema.Status}"));
            return;
        }

        if (schema.Status == "pending-definition")
        {
            if (schema.SchemaVersion is not null)
            {
                violations.Add(new("registry.data_schema_pending_values", path, "pending-definition 状态下 dataSchema.schemaVersion 必须为 null。"));
            }

            if (isAvailable)
            {
                violations.Add(new("registry.available_data_schema_pending", path, "Available 的 Data 条目必须定义 dataSchema。"));
            }

            return;
        }

        if (schema.SchemaVersion is null or <= 0)
        {
            violations.Add(new("registry.data_schema_version", path, "defined 状态必须给出正整数 dataSchema.schemaVersion。"));
        }
    }

    private static void ValidateReleaseAssets(
        ManifestDto dto,
        string path,
        bool isAvailable,
        List<AdditionRegistryViolation> violations)
    {
        var assets = dto.ReleaseAssets ?? [];
        if (isAvailable && assets.Count == 0)
        {
            violations.Add(new("registry.available_without_asset", path, "Available 条目必须至少包含一个发布资产。"));
        }

        if (!isAvailable && dto.RegistryStatus is "Proposed" or "Planned" or "In Development" && assets.Count > 0)
        {
            violations.Add(new("registry.unpublished_has_asset", path, "未发布条目不得声明 releaseAssets。"));
        }

        if (dto.RegistryStatus == "Withdrawn" && assets.Count > 0)
        {
            violations.Add(new("registry.withdrawn_has_asset", path, "Withdrawn 条目不得继续声明 releaseAssets；撤回后应停止分发安装资产。"));
        }

        var seenVersions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in assets)
        {
            if (!IsStrictVersion(asset.Version) || !seenVersions.Add(asset.Version!))
            {
                violations.Add(new("registry.asset_version", path, $"发布资产版本无效或重复：{asset.Version}"));
            }

            if (string.IsNullOrWhiteSpace(asset.Url) ||
                !Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                violations.Add(new("registry.asset_url", path, $"发布资产地址必须是 HTTPS 绝对地址：{asset.Url}"));
            }

            if (asset.Size is null or <= 0)
            {
                violations.Add(new("registry.asset_size", path, $"发布资产大小无效：{asset.Size}"));
            }

            if (asset.Sha256 is not { Length: 64 } || !asset.Sha256.All(Uri.IsHexDigit))
            {
                violations.Add(new("registry.asset_sha256", path, $"发布资产 SHA-256 无效：{asset.Sha256}"));
            }

            if (asset.Signature is not { } signature ||
                signature.Scheme != CatalogSignatureScheme ||
                signature.Algorithm != RsaPssSha256 ||
                string.IsNullOrWhiteSpace(signature.KeyId))
            {
                violations.Add(new("registry.asset_signature", path, "发布资产必须声明 catalog 分离签名信息。"));
            }
        }

        if (isAvailable && dto.CurrentVersion is not null &&
            !assets.Any(asset => string.Equals(asset.Version, dto.CurrentVersion, StringComparison.Ordinal)))
        {
            violations.Add(new("registry.available_asset_version", path, "releaseAssets 中必须包含 currentVersion 对应的资产。"));
        }
    }

    private static void ValidateLicense(
        ManifestDto dto,
        string path,
        bool isAvailable,
        List<AdditionRegistryViolation> violations)
    {
        if (dto.LicenseDataSources is not { } license)
        {
            violations.Add(new("registry.license_missing", path, "缺少 licenseDataSources。"));
            return;
        }

        if (license.Status is not ("pending-review" or "reviewed"))
        {
            violations.Add(new("registry.license_status", path, $"licenseDataSources.status 无效：{license.Status}"));
            return;
        }

        if (license.Status == "reviewed" && string.IsNullOrWhiteSpace(license.CodeLicense))
        {
            violations.Add(new("registry.license_code", path, "reviewed 状态必须声明 codeLicense。"));
        }

        if (isAvailable && license.Status != "reviewed")
        {
            violations.Add(new("registry.available_license_pending", path, "Available 条目必须完成许可审核。"));
        }
    }

    private static void ValidateDocuments(
        ManifestDto dto,
        string manifestPath,
        string repositoryRoot,
        string path,
        List<AdditionRegistryViolation> violations)
    {
        var documents = dto.RelatedDocuments ?? [];
        if (documents.Count == 0)
        {
            violations.Add(new("registry.documents_missing", path, "relatedDocuments 至少包含一份相关文档。"));
            return;
        }

        var directory = Path.GetDirectoryName(manifestPath)!;
        foreach (var document in documents)
        {
            if (string.IsNullOrWhiteSpace(document))
            {
                violations.Add(new("registry.document_invalid", path, "relatedDocuments 包含空路径。"));
                continue;
            }

            var full = Path.GetFullPath(Path.Combine(directory, document));
            if (!UpdatePathSafety.IsContainedIn(repositoryRoot, full))
            {
                violations.Add(new("registry.document_outside_repo", path, $"相关文档越出仓库根目录：{document}"));
            }
            else if (!File.Exists(full))
            {
                violations.Add(new("registry.document_missing", path, $"相关文档不存在：{document}"));
            }
        }
    }

    private static void ValidateLifecycle(ManifestDto dto, string path, List<AdditionRegistryViolation> violations)
    {
        if (dto.LifecycleMetadata is not { } lifecycle)
        {
            violations.Add(new("registry.lifecycle_missing", path, "缺少 lifecycleMetadata。"));
            return;
        }

        if (!TryParseDate(lifecycle.FirstRegistered, out var first) ||
            !TryParseDate(lifecycle.LastUpdated, out var last) ||
            last < first)
        {
            violations.Add(new("registry.lifecycle_dates", path, "lifecycleMetadata 日期无效或 lastUpdated 早于 firstRegistered。"));
        }

        if (dto.RegistryStatus is "Deprecated" or "Withdrawn" && string.IsNullOrWhiteSpace(lifecycle.Deprecation))
        {
            violations.Add(new("registry.lifecycle_deprecation", path, "Deprecated / Withdrawn 条目必须说明弃用或撤回原因。"));
        }
    }

    private static async Task ValidateReadmeAsync(
        string readmePath,
        string folder,
        ManifestDto dto,
        List<AdditionRegistryViolation> violations,
        CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(readmePath, cancellationToken).ConfigureAwait(false);
        var relative = Path.Combine("docs", "additions", folder, "README.md").Replace('\\', '/');
        MatchHeader(text, "Addition ID", relative, violations, value =>
        {
            if (!string.Equals(value, dto.AdditionId, StringComparison.Ordinal))
            {
                violations.Add(new("registry.readme_header_id", relative, $"README Addition ID “{value}”与 Manifest 不一致。"));
            }
        });
        MatchHeader(text, "Type", relative, violations, value =>
        {
            if (!string.Equals(value, dto.Type, StringComparison.Ordinal))
            {
                violations.Add(new("registry.readme_header_type", relative, $"README Type “{value}”与 Manifest 不一致。"));
            }
        });
        MatchHeader(text, "Registry Status", relative, violations, value =>
        {
            if (!string.Equals(value, dto.RegistryStatus, StringComparison.Ordinal))
            {
                violations.Add(new("registry.readme_header_status", relative, $"README Registry Status “{value}”与 Manifest 不一致。"));
            }
        });
        MatchHeader(text, "Current Version", relative, violations, value =>
        {
            var expected = dto.CurrentVersion is null ? "尚未发布" : dto.CurrentVersion;
            if (!string.Equals(value, expected, StringComparison.Ordinal))
            {
                violations.Add(new("registry.readme_header_version", relative, $"README Current Version “{value}”应为“{expected}”。"));
            }
        });
    }

    private static void MatchHeader(
        string text,
        string header,
        string path,
        List<AdditionRegistryViolation> violations,
        Action<string> validate)
    {
        var match = Regex.Match(text, $@"^- {Regex.Escape(header)}: `?([^`\r\n]+)`?\s*$", RegexOptions.Multiline);
        if (!match.Success)
        {
            violations.Add(new("registry.readme_header_missing", path, $"README 缺少 “- {header}: …” 字段。"));
            return;
        }

        validate(match.Groups[1].Value.Trim());
    }

    private static Dictionary<string, ReadmeRow> ParseMainReadme(
        string text,
        List<AdditionRegistryViolation> violations)
    {
        var rows = new Dictionary<string, ReadmeRow>(StringComparer.Ordinal);
        string? section = null;
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("### Feature Additions", StringComparison.Ordinal))
            {
                section = "Feature";
                continue;
            }

            if (trimmed.StartsWith("### Data Additions", StringComparison.Ordinal))
            {
                section = "Data";
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                section = null;
                continue;
            }

            if (section is null)
            {
                continue;
            }

            var match = MainReadmeRowRegex().Match(trimmed);
            if (!match.Success)
            {
                continue;
            }

            var id = match.Groups["id"].Value;
            var name = match.Groups["name"].Value.Trim();
            var status = match.Groups["status"].Value.Trim();
            var link = match.Groups["link"].Value.Trim();
            if (!string.Equals(link, $"{id}/README.md", StringComparison.Ordinal))
            {
                violations.Add(new("registry.readme_link", "docs/additions/README.md", $"条目 {id} 的链接应为 {id}/README.md，实际为 {link}。"));
            }

            if (!rows.TryAdd(id, new ReadmeRow(id, name, status, section)))
            {
                violations.Add(new("registry.readme_duplicate", "docs/additions/README.md", $"总目录重复登记 {id}。"));
            }
        }

        return rows;
    }

    private static async Task ValidateCatalogAsync(
        string root,
        Dictionary<string, ParsedManifest> manifests,
        List<AdditionRegistryViolation> violations,
        CancellationToken cancellationToken)
    {
        var catalogPath = Path.Combine(root, "additions", "catalog.json");
        var signaturePath = Path.Combine(root, "additions", "catalog.json.sig");
        var trustPath = Path.Combine(root, "build", "additions-trust.json");
        if (!File.Exists(catalogPath))
        {
            foreach (var (_, manifest) in manifests)
            {
                if (manifest.Dto?.RegistryStatus == "Available")
                {
                    violations.Add(new("registry.catalog_missing", "additions/catalog.json", "存在 Available 条目但缺少官方 catalog.json。"));
                }
            }

            return;
        }

        var catalogJson = await File.ReadAllTextAsync(catalogPath, cancellationToken).ConfigureAwait(false);
        var parsed = AdditionCatalogParser.Parse(catalogJson);
        if (!parsed.IsSuccess)
        {
            violations.Add(new("registry.catalog_invalid", "additions/catalog.json", parsed.Error!.ToString()));
            return;
        }

        string? publisherKeyId = null;
        if (!File.Exists(signaturePath) || !File.Exists(trustPath))
        {
            violations.Add(new("registry.catalog_unverified", "additions/catalog.json", "缺少 catalog 签名或 additions-trust.json，无法证明发布资产来源。"));
        }
        else
        {
            var trust = await UpdateTrustStore.FromFileAsync(trustPath, cancellationToken).ConfigureAwait(false);
            if (!trust.IsSuccess)
            {
                violations.Add(new("registry.trust_invalid", "build/additions-trust.json", trust.Error!.Message));
            }
            else
            {
                var signature = await File.ReadAllTextAsync(signaturePath, cancellationToken).ConfigureAwait(false);
                var verify = new UpdateSignatureVerifier(trust.Value!).Verify(
                    Encoding.UTF8.GetBytes(catalogJson),
                    Encoding.UTF8.GetBytes(signature));
                if (!verify.IsSuccess)
                {
                    violations.Add(new("registry.catalog_signature_invalid", "additions/catalog.json", verify.Error!.Message));
                }
                else
                {
                    try
                    {
                        using var document = JsonDocument.Parse(signature);
                        publisherKeyId = document.RootElement.TryGetProperty("keyId", out var keyId) ? keyId.GetString() : null;
                    }
                    catch (JsonException)
                    {
                        publisherKeyId = null;
                    }
                }
            }
        }

        var byId = parsed.Value!.Additions.ToDictionary(entry => entry.Id.Value, StringComparer.Ordinal);
        foreach (var (id, entry) in byId)
        {
            if (!manifests.TryGetValue(id, out var manifest) || manifest.Dto is null)
            {
                violations.Add(new("registry.catalog_unknown_entry", "additions/catalog.json", $"catalog 条目 {id} 没有对应登记 Manifest。"));
                continue;
            }

            var dto = manifest.Dto;
            if (dto.RegistryStatus != "Available")
            {
                violations.Add(new("registry.catalog_status_mismatch", "additions/catalog.json", $"catalog 包含 {id}，但 Manifest 状态为 {dto.RegistryStatus}。"));
            }

            if (!string.Equals(dto.CurrentVersion, entry.Version.ToString(), StringComparison.Ordinal))
            {
                violations.Add(new("registry.catalog_version_mismatch", "additions/catalog.json", $"catalog 中 {id} 版本 {entry.Version} 与 Manifest currentVersion 不一致。"));
            }

            if (!string.Equals(dto.Name, entry.Name, StringComparison.Ordinal) ||
                !string.Equals(dto.Type, entry.Type.ToString(), StringComparison.Ordinal))
            {
                violations.Add(new("registry.catalog_metadata_mismatch", "additions/catalog.json", $"catalog 中 {id} 的名称或类型与 Manifest 不一致。"));
            }

            var asset = (dto.ReleaseAssets ?? []).FirstOrDefault(item =>
                string.Equals(item.Version, entry.Version.ToString(), StringComparison.Ordinal));
            if (asset is null ||
                !string.Equals(asset.Url, entry.Package.Url, StringComparison.Ordinal) ||
                asset.Size != entry.Package.Size ||
                !string.Equals(asset.Sha256, entry.Package.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                violations.Add(new("registry.catalog_asset_mismatch", "additions/catalog.json", $"catalog 中 {id} 的资产地址、大小或 SHA-256 与 Manifest releaseAssets 不一致。"));
            }

            if (asset?.Signature is { } assetSignature &&
                !string.IsNullOrWhiteSpace(publisherKeyId) &&
                !string.Equals(assetSignature.KeyId, publisherKeyId, StringComparison.Ordinal))
            {
                violations.Add(new("registry.catalog_publisher_mismatch", "additions/catalog.json", $"catalog 中 {id} 声明的签名 keyId 与签名信封不一致。"));
            }

            var declared = dto.CapabilitiesPermissions?.DeclaredCapabilities ?? [];
            if (declared.Count != entry.Capabilities.Count ||
                declared.Any(d =>
                    !entry.Capabilities.Any(c =>
                        string.Equals(c.Id, d.Id, StringComparison.Ordinal) &&
                        string.Equals(c.Version, d.Version, StringComparison.Ordinal) &&
                        c.Required == d.Required &&
                        c.Targets.OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                            .SequenceEqual(
                                (d.Targets ?? []).OrderBy(t => t, StringComparer.OrdinalIgnoreCase),
                                StringComparer.OrdinalIgnoreCase))))
            {
                violations.Add(new("registry.catalog_capability_mismatch", "additions/catalog.json", $"catalog 中 {id} 的能力声明与 Manifest 不一致。"));
            }
        }

        foreach (var (id, manifest) in manifests)
        {
            if (manifest.Dto?.RegistryStatus == "Available" && !byId.ContainsKey(id))
            {
                violations.Add(new("registry.catalog_entry_missing", "additions/catalog.json", $"Manifest 标记 {id} 为 Available，但 catalog 中没有条目。"));
            }
        }
    }

    private static bool TryParseDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool IsStrictVersion(string? value) =>
        value is not null && StrictVersionRegex().IsMatch(value);

    private sealed record ParsedManifest(string Path, ManifestDto? Dto, string Folder);

    private sealed record ReadmeRow(string Id, string Name, string Status, string Type);

    private sealed class ManifestDto
    {
        public string? ManifestSchemaVersion { get; init; }

        public string? AdditionId { get; init; }

        public string? Name { get; init; }

        public string? Type { get; init; }

        public string? Category { get; init; }

        public string? Summary { get; init; }

        public string? RegistryStatus { get; init; }

        public string? CurrentVersion { get; init; }

        public CoreApiCompatibilityDto? CoreApiCompatibility { get; init; }

        public DependenciesDto? Dependencies { get; init; }

        public CapabilitiesPermissionsDto? CapabilitiesPermissions { get; init; }

        public EnvironmentCompatibilityDto? EnvironmentCompatibility { get; init; }

        public DataSchemaDto? DataSchema { get; init; }

        public List<ReleaseAssetDto>? ReleaseAssets { get; init; }

        public LicenseDataSourcesDto? LicenseDataSources { get; init; }

        public List<string>? RelatedDocuments { get; init; }

        public LifecycleMetadataDto? LifecycleMetadata { get; init; }
    }

    private sealed class CoreApiCompatibilityDto
    {
        public string? Status { get; init; }

        public string? Minimum { get; init; }

        public string? Maximum { get; init; }
    }

    private sealed class DependenciesDto
    {
        public List<string>? RequiredAdditions { get; init; }

        public List<string>? OptionalAdditions { get; init; }

        public List<string>? Conflicts { get; init; }
    }

    private sealed class CapabilitiesPermissionsDto
    {
        public string? Status { get; init; }

        public List<CapabilityDeclarationDto>? DeclaredCapabilities { get; init; }
    }

    private sealed class CapabilityDeclarationDto
    {
        public string? Id { get; init; }

        public string? Version { get; init; }

        public bool Required { get; init; }

        public string? Purpose { get; init; }

        public List<string>? Targets { get; init; }
    }

    private sealed class EnvironmentCompatibilityDto
    {
        public string? Status { get; init; }

        public List<string>? Minecraft { get; init; }

        public List<string>? Loaders { get; init; }

        public List<string>? Platforms { get; init; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Additional { get; init; }
    }

    private sealed class DataSchemaDto
    {
        public string? Status { get; init; }

        public int? SchemaVersion { get; init; }
    }

    private sealed class ReleaseAssetDto
    {
        public string? Version { get; init; }

        public string? Url { get; init; }

        public long? Size { get; init; }

        public string? Sha256 { get; init; }

        public string? PublishedAtUtc { get; init; }

        public ReleaseSignatureDto? Signature { get; init; }
    }

    private sealed class ReleaseSignatureDto
    {
        public string? Scheme { get; init; }

        public string? Algorithm { get; init; }

        public string? KeyId { get; init; }
    }

    private sealed class LicenseDataSourcesDto
    {
        public string? Status { get; init; }

        public string? CodeLicense { get; init; }

        public List<DataSourceDto>? DataSources { get; init; }
    }

    private sealed class DataSourceDto
    {
        public string? Name { get; init; }

        public string? License { get; init; }

        public string? Source { get; init; }
    }

    private sealed class LifecycleMetadataDto
    {
        public string? FirstRegistered { get; init; }

        public string? LastUpdated { get; init; }

        public string? Deprecation { get; init; }

        public string? Replacement { get; init; }
    }

    [GeneratedRegex(@"^\|\s*(?<name>[^|]+?)\s*\|\s*\[`(?<id>[^`]+)`\]\((?<link>[^)]+)\)\s*\|\s*(?<status>[^|]+?)\s*\|")]
    private static partial Regex MainReadmeRowRegex();

    [GeneratedRegex(@"^\d+\.\d+\.\d+$")]
    private static partial Regex StrictVersionRegex();
}
