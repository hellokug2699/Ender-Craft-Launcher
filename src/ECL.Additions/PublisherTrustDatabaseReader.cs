// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using Ecl.Core;
using Ecl.Core.Json;

namespace Ecl.Additions;

/// <summary>发布者、项目或分发来源的核验状态（ADR 0043 / ecl.publisher-trust-database）。</summary>
public enum PublisherTrustStatus
{
    Unknown,
    VerifiedReference,
    CommunityReviewed,
    Disputed,
    Revoked,
}

public sealed record PublisherTrustMetadata(
    int SchemaVersion,
    string DatabaseVersion,
    string DataSource,
    string Scope,
    DateTimeOffset UpdatedAtUtc,
    string MaintainerNote);

public sealed record PublisherTrustEntry(
    string PublisherId,
    string DisplayName,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<string> OfficialOrigins,
    PublisherTrustStatus Status,
    string VerificationBasis,
    string? RevocationReason,
    string? FalsePositiveNote,
    DateTimeOffset ReviewedAtUtc);

public sealed record ProjectTrustEntry(
    string ProjectId,
    string Name,
    string PublisherId,
    string Platform,
    IReadOnlyList<string> KnownHashes,
    PublisherTrustStatus Status,
    string VerificationBasis,
    string? AdvisoryNote,
    DateTimeOffset ReviewedAtUtc);

public sealed record SourceTrustEntry(
    string SourceId,
    string Origin,
    string Category,
    PublisherTrustStatus Status,
    string VerificationBasis,
    DateTimeOffset ReviewedAtUtc);

public sealed record PublisherTrustDatabaseSnapshot(
    PublisherTrustMetadata Metadata,
    IReadOnlyList<PublisherTrustEntry> Publishers,
    IReadOnlyList<ProjectTrustEntry> Projects,
    IReadOnlyList<SourceTrustEntry> Sources);

public sealed record PublisherTrustLookupResult(
    bool DatabaseAvailable,
    string? DatabaseVersion,
    DateTimeOffset? UpdatedAtUtc,
    PublisherTrustStatus Status,
    string MatchKind,
    string? MatchedId,
    string? DisplayName,
    string? VerificationBasis,
    string? AdvisoryOrRevocationNote);

/// <summary>
/// <c>ecl.publisher-trust-database</c> Data Addition 的只读消费入口（ADR 0043）：
/// 经 <see cref="AdditionDataStore"/> 逐文件校验路径、大小与 SHA-256 后加载，
/// 未安装或禁用时显式返回未安装状态，不影响 Security Center 或 Multiplayer 主流程运行。
/// </summary>
public sealed class PublisherTrustDatabaseReader(IAdditionDataGateway dataGateway)
{
    public static readonly AdditionId DatabaseAdditionId = AdditionId.Parse("ecl.publisher-trust-database");
    public const int SupportedSchemaVersion = 1;

    private readonly IAdditionDataGateway _dataGateway = dataGateway ?? throw new ArgumentNullException(nameof(dataGateway));

    public async Task<Result<PublisherTrustDatabaseSnapshot>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var manifestBytes = await _dataGateway
            .ReadFileAsync(DatabaseAdditionId, "data/manifest.json", cancellationToken)
            .ConfigureAwait(false);
        if (!manifestBytes.IsSuccess)
        {
            return Result<PublisherTrustDatabaseSnapshot>.Fail(manifestBytes.Error!);
        }

        var publishersBytes = await _dataGateway
            .ReadFileAsync(DatabaseAdditionId, "data/publishers.json", cancellationToken)
            .ConfigureAwait(false);
        if (!publishersBytes.IsSuccess)
        {
            return Result<PublisherTrustDatabaseSnapshot>.Fail(publishersBytes.Error!);
        }

        var projectsBytes = await _dataGateway
            .ReadFileAsync(DatabaseAdditionId, "data/projects.json", cancellationToken)
            .ConfigureAwait(false);
        if (!projectsBytes.IsSuccess)
        {
            return Result<PublisherTrustDatabaseSnapshot>.Fail(projectsBytes.Error!);
        }

        var sourcesBytes = await _dataGateway
            .ReadFileAsync(DatabaseAdditionId, "data/sources.json", cancellationToken)
            .ConfigureAwait(false);
        if (!sourcesBytes.IsSuccess)
        {
            return Result<PublisherTrustDatabaseSnapshot>.Fail(sourcesBytes.Error!);
        }

        try
        {
            var metadata = JsonSerializer.Deserialize<PublisherTrustMetadata>(manifestBytes.Value!, EclJson.Default);
            if (metadata is null || metadata.SchemaVersion != SupportedSchemaVersion)
            {
                return Result<PublisherTrustDatabaseSnapshot>.Fail(
                    "trust_db.schema_unsupported",
                    $"Publisher Trust Database schema 版本不受支持：{metadata?.SchemaVersion.ToString() ?? "null"}。");
            }

            if (string.IsNullOrWhiteSpace(metadata.DataSource) ||
                string.IsNullOrWhiteSpace(metadata.Scope) ||
                string.IsNullOrWhiteSpace(metadata.DatabaseVersion))
            {
                return Result<PublisherTrustDatabaseSnapshot>.Fail(
                    "trust_db.metadata_incomplete",
                    "Publisher Trust Database 元数据缺少来源、范围或版本号。");
            }

            var publishersDoc = JsonSerializer.Deserialize<PublishersDocument>(publishersBytes.Value!, EclJson.Default);
            var projectsDoc = JsonSerializer.Deserialize<ProjectsDocument>(projectsBytes.Value!, EclJson.Default);
            var sourcesDoc = JsonSerializer.Deserialize<SourcesDocument>(sourcesBytes.Value!, EclJson.Default);
            if (publishersDoc is null || projectsDoc is null || sourcesDoc is null)
            {
                return Result<PublisherTrustDatabaseSnapshot>.Fail(
                    "trust_db.invalid_payload",
                    "Publisher Trust Database JSON 内容为空或格式无效。");
            }

            return Result<PublisherTrustDatabaseSnapshot>.Ok(new PublisherTrustDatabaseSnapshot(
                metadata,
                publishersDoc.Publishers ?? [],
                projectsDoc.Projects ?? [],
                sourcesDoc.Sources ?? []));
        }
        catch (JsonException exception)
        {
            return Result<PublisherTrustDatabaseSnapshot>.Fail(
                "trust_db.parse_failed",
                "无法解析 Publisher Trust Database JSON 文件。",
                exception.Message);
        }
    }

    public static PublisherTrustLookupResult Lookup(
        PublisherTrustDatabaseSnapshot? snapshot,
        string? sha256 = null,
        string? projectId = null,
        string? publisherId = null,
        string? origin = null)
    {
        if (snapshot is null)
        {
            return new PublisherTrustLookupResult(
                DatabaseAvailable: false,
                DatabaseVersion: null,
                UpdatedAtUtc: null,
                Status: PublisherTrustStatus.Unknown,
                MatchKind: "none",
                MatchedId: null,
                DisplayName: null,
                VerificationBasis: null,
                AdvisoryOrRevocationNote: null);
        }

        if (!string.IsNullOrWhiteSpace(sha256))
        {
            var normalizedHash = sha256.Trim().ToLowerInvariant();
            var hashProject = snapshot.Projects.FirstOrDefault(p =>
                p.KnownHashes.Any(h => string.Equals(h, normalizedHash, StringComparison.OrdinalIgnoreCase)));
            if (hashProject is not null)
            {
                return new PublisherTrustLookupResult(
                    true,
                    snapshot.Metadata.DatabaseVersion,
                    snapshot.Metadata.UpdatedAtUtc,
                    hashProject.Status,
                    "project-hash",
                    hashProject.ProjectId,
                    hashProject.Name,
                    hashProject.VerificationBasis,
                    hashProject.AdvisoryNote);
            }
        }

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var normalizedProject = projectId.Trim();
            var project = snapshot.Projects.FirstOrDefault(p =>
                string.Equals(p.ProjectId, normalizedProject, StringComparison.OrdinalIgnoreCase));
            if (project is not null)
            {
                return new PublisherTrustLookupResult(
                    true,
                    snapshot.Metadata.DatabaseVersion,
                    snapshot.Metadata.UpdatedAtUtc,
                    project.Status,
                    "project-id",
                    project.ProjectId,
                    project.Name,
                    project.VerificationBasis,
                    project.AdvisoryNote);
            }
        }

        if (!string.IsNullOrWhiteSpace(publisherId))
        {
            var normalizedPublisher = publisherId.Trim();
            var publisher = snapshot.Publishers.FirstOrDefault(p =>
                string.Equals(p.PublisherId, normalizedPublisher, StringComparison.OrdinalIgnoreCase) ||
                p.Aliases.Any(a => string.Equals(a, normalizedPublisher, StringComparison.OrdinalIgnoreCase)));
            if (publisher is not null)
            {
                return new PublisherTrustLookupResult(
                    true,
                    snapshot.Metadata.DatabaseVersion,
                    snapshot.Metadata.UpdatedAtUtc,
                    publisher.Status,
                    "publisher",
                    publisher.PublisherId,
                    publisher.DisplayName,
                    publisher.VerificationBasis,
                    publisher.RevocationReason ?? publisher.FalsePositiveNote);
            }
        }

        if (!string.IsNullOrWhiteSpace(origin))
        {
            var normalizedOrigin = origin.Trim().TrimEnd('/');
            var source = snapshot.Sources.FirstOrDefault(s =>
                string.Equals(s.Origin.TrimEnd('/'), normalizedOrigin, StringComparison.OrdinalIgnoreCase));
            if (source is not null)
            {
                return new PublisherTrustLookupResult(
                    true,
                    snapshot.Metadata.DatabaseVersion,
                    snapshot.Metadata.UpdatedAtUtc,
                    source.Status,
                    "source-origin",
                    source.SourceId,
                    source.Origin,
                    source.VerificationBasis,
                    null);
            }
        }

        return new PublisherTrustLookupResult(
            true,
            snapshot.Metadata.DatabaseVersion,
            snapshot.Metadata.UpdatedAtUtc,
            PublisherTrustStatus.Unknown,
            "unmatched",
            null,
            null,
            null,
            null);
    }

    private sealed class PublishersDocument
    {
        public List<PublisherTrustEntry>? Publishers { get; set; }
    }

    private sealed class ProjectsDocument
    {
        public List<ProjectTrustEntry>? Projects { get; set; }
    }

    private sealed class SourcesDocument
    {
        public List<SourceTrustEntry>? Sources { get; set; }
    }
}
