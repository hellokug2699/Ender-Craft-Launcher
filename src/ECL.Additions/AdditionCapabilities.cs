// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.Additions;

/// <summary>宿主能力允许的操作类型；不得把只读与写入合并进同一策略（ADR 0053 §2）。</summary>
[Flags]
public enum AdditionCapabilityOperations
{
    None = 0,
    Read = 1,
    Write = 2,
    Create = 4,
    Delete = 8,
    Network = 16,
    Execute = 32,
}

/// <summary>
/// 由宿主定义的稳定能力。名称、访问范围、允许操作、执行端点与 API 版本都由宿主给出，
/// 扩展只能在清单中声明引用，不能自定义权限语义（ADR 0053 §2）。
/// </summary>
public sealed record AdditionCapabilityDefinition(
    string Id,
    string Version,
    string Name,
    string Description,
    string Scope,
    AdditionCapabilityOperations Operations,
    string Endpoint,
    string ApiVersion,
    string Trigger,
    bool Revocable);

/// <summary>
/// v1 宿主能力目录。当前只开放隔离运行时真实强制执行的两项能力：扩展读取与写入自己的数据目录。
/// 未在此目录声明的能力一律拒绝，不静默降级为宽泛权限。
/// </summary>
public static class AdditionCapabilityCatalog
{
    public const string SelfDataRead = "ecl.additions.self-data.read";
    public const string SelfDataWrite = "ecl.additions.self-data.write";
    public const string CurrentVersion = "1.0.0";

    private static readonly IReadOnlyList<AdditionCapabilityDefinition> Definitions =
    [
        new AdditionCapabilityDefinition(
            SelfDataRead,
            "1.0.0",
            "读取扩展自身数据",
            "读取该扩展专属数据目录中的文件；不能访问其他扩展、实例或任意文件系统位置。",
            "additions/data/<addition-id>/",
            AdditionCapabilityOperations.Read,
            "host.data.read",
            "1.0.0",
            "扩展在初始化或处理用户请求时读取已保存的偏好与数据。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            SelfDataWrite,
            "1.0.0",
            "写入扩展自身数据",
            "在扩展专属数据目录中创建或覆盖文件；路径越界、超限内容与非自有目录会被宿主拒绝。",
            "additions/data/<addition-id>/",
            AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create,
            "host.data.write",
            "1.0.0",
            "扩展保存初始化标记、偏好或用户主动生成的数据。",
            Revocable: true),
    ];

    public static IReadOnlyList<AdditionCapabilityDefinition> Supported => Definitions;

    public static bool TryGet(string? id, string? version, out AdditionCapabilityDefinition definition)
    {
        foreach (var candidate in Definitions)
        {
            if (string.Equals(candidate.Id, id, StringComparison.Ordinal) &&
                string.Equals(candidate.Version, version, StringComparison.Ordinal))
            {
                definition = candidate;
                return true;
            }
        }

        definition = null!;
        return false;
    }

    public static bool IsKnownId(string? id) =>
        Definitions.Any(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));

    /// <summary>校验声明引用宿主已知且版本匹配的能力；未知能力不会被静默授予。</summary>
    public static Result<IReadOnlyList<AdditionCapabilityDefinition>> ResolveDeclarations(
        IReadOnlyList<AdditionCapabilityDeclaration> declarations)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        if (declarations.Count == 0)
        {
            return Result<IReadOnlyList<AdditionCapabilityDefinition>>.Ok([]);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new List<AdditionCapabilityDefinition>(declarations.Count);
        foreach (var declaration in declarations)
        {
            if (string.IsNullOrWhiteSpace(declaration.Id) || !seen.Add(declaration.Id))
            {
                return Result<IReadOnlyList<AdditionCapabilityDefinition>>.Fail(
                    "additions.capability_declaration_invalid",
                    $"能力声明重复或缺少 ID：{declaration.Id}");
            }

            if (!IsKnownId(declaration.Id))
            {
                return Result<IReadOnlyList<AdditionCapabilityDefinition>>.Fail(
                    "additions.capability_unknown",
                    $"宿主不支持能力 {declaration.Id}，拒绝静默授予。");
            }

            if (!TryGet(declaration.Id, declaration.Version, out var definition))
            {
                return Result<IReadOnlyList<AdditionCapabilityDefinition>>.Fail(
                    "additions.capability_version_unsupported",
                    $"宿主不支持能力 {declaration.Id} 的版本 {declaration.Version}。");
            }

            resolved.Add(definition);
        }

        return Result<IReadOnlyList<AdditionCapabilityDefinition>>.Ok(resolved);
    }

    /// <summary>
    /// 权限清单摘要：只覆盖能力 ID、版本与必需性，顺序无关。发布者、版本和摘要共同决定
    /// 旧授权是否仍覆盖新清单（ADR 0053 §5）。
    /// </summary>
    public static string ComputePermissionsDigest(IEnumerable<AdditionCapabilityDeclaration> declarations)
    {
        var lines = declarations
            .OrderBy(item => item.Id, StringComparer.Ordinal)
            .ThenBy(item => item.Version, StringComparer.Ordinal)
            .Select(item => $"{item.Id}@{item.Version}:{(item.Required ? "required" : "optional")}");
        var canonical = string.Join('\n', lines);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}

/// <summary>一条已授予的能力记录，绑定扩展、发布者、版本、权限清单摘要、范围与授权时间。</summary>
public sealed record AdditionCapabilityGrant(
    AdditionId Id,
    string PublisherKeyId,
    ReleaseVersion Version,
    string PermissionsDigest,
    string CapabilityId,
    string CapabilityVersion,
    string Scope,
    DateTimeOffset GrantedAtUtc);

/// <summary>一次完整授权确认记录，即使扩展没有声明任何能力也保存，避免无谓地重复打扰用户。</summary>
public sealed record AdditionConsentRecord(
    AdditionId Id,
    string PublisherKeyId,
    ReleaseVersion Version,
    string PermissionsDigest,
    DateTimeOffset GrantedAtUtc);

public sealed class AdditionGrantDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public List<AdditionGrantRecord> Consents { get; set; } = [];

    public List<AdditionCapabilityGrant> Grants { get; set; } = [];
}

/// <summary>持久化用的授权记录（主键与能力授权分开存储，便于审计与撤销）。</summary>
public sealed record AdditionGrantRecord(
    AdditionId Id,
    string PublisherKeyId,
    ReleaseVersion Version,
    string PermissionsDigest,
    DateTimeOffset GrantedAtUtc);

public sealed record AdditionGrantLoad(AdditionGrantDocument Document, bool IsCorrupt, string? Error);

/// <summary>授权记录存储：临时文件 + 原子替换；损坏时拒绝猜测并 fail-closed。</summary>
public sealed class AdditionGrantStore(string path)
{
    public string Path { get; } = System.IO.Path.GetFullPath(path);

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters =
        {
            new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase),
            new ReleaseVersionJsonConverter(),
            new AdditionIdJsonConverter(),
        },
    };

    public AdditionGrantLoad Load()
    {
        if (!File.Exists(Path))
        {
            return new AdditionGrantLoad(new AdditionGrantDocument(), IsCorrupt: false, null);
        }

        try
        {
            var document = System.Text.Json.JsonSerializer.Deserialize<AdditionGrantDocument>(
                File.ReadAllText(Path),
                JsonOptions);
            if (document is null || document.SchemaVersion > AdditionGrantDocument.CurrentSchemaVersion)
            {
                return new AdditionGrantLoad(
                    new AdditionGrantDocument(),
                    IsCorrupt: true,
                    "授权记录文件版本不受支持。");
            }

            document.Consents ??= [];
            document.Grants ??= [];
            return new AdditionGrantLoad(document, IsCorrupt: false, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            return new AdditionGrantLoad(
                new AdditionGrantDocument(),
                IsCorrupt: true,
                $"授权记录文件损坏：{exception.Message}");
        }
    }

    public Result Save(AdditionGrantDocument document)
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        var temporary = $"{Path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(
                temporary,
                System.Text.Json.JsonSerializer.Serialize(document, JsonOptions),
                new UTF8Encoding(false));
            File.Move(temporary, Path, overwrite: true);
            return Result.Ok();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result.Fail("additions.grants_write_failed", "写入授权记录失败。", exception.Message);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}

/// <summary>授权确认弹窗中展示的一项能力：宿主定义、扩展声明与已有授权状态。</summary>
public sealed record AdditionCapabilityPrompt(
    AdditionCapabilityDefinition Definition,
    AdditionCapabilityDeclaration Declaration,
    bool AlreadyGranted);

public sealed record AdditionConsentPromptEntry(
    AdditionEntry Entry,
    string PublisherKeyId,
    bool SignatureVerified,
    bool IsUpdate,
    bool RequiresAuthorization,
    IReadOnlyList<AdditionCapabilityPrompt> Capabilities);

public sealed record AdditionConsentPrompt(IReadOnlyList<AdditionConsentPromptEntry> Entries)
{
    public bool RequiresConsent => Entries.Any(entry => entry.RequiresAuthorization);

    public int DeclaredCapabilityCount => Entries.Sum(entry => entry.Capabilities.Count);

    public int RequiredCapabilityCount => Entries.Sum(entry => entry.Capabilities.Count(item => item.Declaration.Required));
}

public sealed record AdditionCapabilityApproval(
    AdditionId Id,
    string CapabilityId,
    string CapabilityVersion,
    bool Required);

/// <summary>用户对一次安装/更新计划的明确授权选择：包含完整计划内的扩展与获准能力。</summary>
public sealed record AdditionConsentDecision(
    IReadOnlyList<AdditionId> ApprovedAdditions,
    IReadOnlyList<AdditionCapabilityApproval> ApprovedCapabilities,
    DateTimeOffset DecidedAtUtc);

public sealed record AdditionCapabilityState(
    AdditionCapabilityDefinition Definition,
    AdditionCapabilityDeclaration Declaration,
    bool Granted,
    DateTimeOffset? GrantedAtUtc);

/// <summary>授权记录中引用到的权威宿主目录，供运行期检查与权限查看复用。</summary>
public static class AdditionConsentValidation
{
    public static Result ValidateDecision(AdditionConsentPrompt prompt, AdditionConsentDecision decision)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(decision);

        if (decision.ApprovedAdditions.Count != prompt.Entries.Count ||
            prompt.Entries.Any(entry => !decision.ApprovedAdditions.Contains(entry.Entry.Id)))
        {
            return Result.Fail(
                "additions.consent_incomplete",
                "授权确认未覆盖计划中的所有扩展，取消安装。");
        }

        var approved = decision.ApprovedCapabilities
            .GroupBy(item => (item.Id, item.CapabilityId))
            .ToDictionary(group => group.Key, group => group.ToArray());
        if (approved.Values.Any(group => group.Length != 1))
        {
            return Result.Fail("additions.consent_duplicate_capability", "授权选择包含重复能力。");
        }

        foreach (var entry in prompt.Entries)
        {
            var declared = entry.Capabilities
                .ToDictionary(item => item.Definition.Id, item => item, StringComparer.Ordinal);
            foreach (var approval in decision.ApprovedCapabilities.Where(item => item.Id == entry.Entry.Id))
            {
                if (!declared.TryGetValue(approval.CapabilityId, out var item) ||
                    !string.Equals(item.Definition.Version, approval.CapabilityVersion, StringComparison.Ordinal) ||
                    item.Declaration.Required != approval.Required)
                {
                    return Result.Fail(
                        "additions.consent_unknown_capability",
                        $"授权选择包含扩展 {entry.Entry.Id.Value} 未声明或不匹配的能力：{approval.CapabilityId}");
                }
            }

            foreach (var item in entry.Capabilities)
            {
                var accepted = decision.ApprovedCapabilities.Any(approval =>
                    approval.Id == entry.Entry.Id &&
                    string.Equals(approval.CapabilityId, item.Definition.Id, StringComparison.Ordinal));
                if (item.Declaration.Required && !accepted)
                {
                    return Result.Fail(
                        "additions.capability_required_denied",
                        $"必需能力未获授权：{item.Definition.Name}；安装已取消。");
                }
            }
        }

        return Result.Ok();
    }
}
