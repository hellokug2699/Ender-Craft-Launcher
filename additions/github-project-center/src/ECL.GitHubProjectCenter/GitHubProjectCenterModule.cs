// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.Minecraft.GitHub;

namespace Ecl.GitHubProjectCenter;

/// <summary>
/// GitHub Project Center 的隔离运行时入口（ADR 0049）。公开 Releases/Issues/Pull Requests/评论
/// 通过宿主受控 HTTPS 网关匿名读取；Discussions、账户摘要与 Issue 写入通过宿主 GitHub 网关
/// （ecl.github.authorized.read / write 能力）执行，用户令牌始终留在宿主受保护存储中，不进入
/// 本模块。所有请求固定 hellokug2699/Ender-Craft-Launcher 仓库，不加载 HTML 或远程图片；
/// GitHub 返回内容一律作为不可信输入做有界解析。
/// </summary>
public sealed class GitHubProjectCenterModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string ApiOrigin = "https://api.github.com";
    private const int MaxBodyPreviewChars = 240;

    private static readonly JsonSerializerOptions InputJson = new(EclJson.Default)
    {
        PropertyNameCaseInsensitive = true,
    };

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        switch (command)
        {
            case "status":
                return new AdditionModuleCommandResult(
                    true,
                    JsonSerializer.Serialize(
                        new
                        {
                            id = context.Id.Value,
                            version = context.AdditionVersion,
                            coreApi = context.CoreApiVersion,
                            repository = GitHubRepositoryPolicy.Target.Slug,
                            apiOrigin = ApiOrigin,
                            mode = "anonymous-public-read-with-optional-authorized-operations",
                            resources = new[]
                            {
                                "releases", "issues", "pulls", "comments", "resolve",
                                "account", "discussions", "create-issue", "create-comment", "update-issue", "close-issue",
                            },
                            writeOperationsEnabled = true,
                            writeAccessMode = "host-github-gateway",
                            note = "公开数据无需令牌匿名读取；账户摘要、Discussions 与 Issue 创建/评论/编辑/关闭需宿主 GitHub App 用户授权及对应能力，令牌不暴露给扩展。",
                        },
                        EclJson.Default));

            case "account":
            case "discussions":
            case "create-issue":
            case "create-comment":
            case "update-issue":
            case "close-issue":
                return await ExecuteHostOperationAsync(command, payload, context, cancellationToken).ConfigureAwait(false);

            case "releases":
                return await GetReleasesAsync(payload, context, cancellationToken).ConfigureAwait(false);

            case "issues":
                return await GetIssuesAsync(payload, context, cancellationToken).ConfigureAwait(false);

            case "pulls":
                return await GetPullsAsync(payload, context, cancellationToken).ConfigureAwait(false);

            case "comments":
                return await GetCommentsAsync(payload, context, cancellationToken).ConfigureAwait(false);

            case "resolve":
                return Resolve(payload);

            default:
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "github_project_center.unknown_command",
                    ErrorMessage: $"未知命令：{command}");
        }
    }

    private static async Task<AdditionModuleCommandResult> GetReleasesAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<ReleasesPayload>(payload, out var error);
        if (error is not null)
        {
            return error;
        }

        var perPage = Math.Clamp(request?.PerPage ?? 20, 1, 20);
        var url = $"{ApiOrigin}/repos/{GitHubRepositoryPolicy.Target.Slug}/releases?per_page={perPage}";
        var response = await SendAsync(url, context, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        try
        {
            var releases = JsonSerializer.Deserialize<List<ReleaseDto>>(response.Content!, EclJson.Default) ?? [];
            return new AdditionModuleCommandResult(
                true,
                JsonSerializer.Serialize(
                    new
                    {
                        repository = GitHubRepositoryPolicy.Target.Slug,
                        releases = releases.Select(release => new
                        {
                            id = release.Id,
                            tagName = release.TagName ?? string.Empty,
                            name = release.Name ?? release.TagName ?? string.Empty,
                            draft = release.Draft,
                            prerelease = release.Prerelease,
                            publishedAt = release.PublishedAt,
                            htmlUrl = release.HtmlUrl ?? string.Empty,
                            bodyPreview = Preview(release.Body),
                        }),
                    },
                    EclJson.Default));
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.invalid_response",
                ErrorMessage: $"GitHub Releases 响应无法解析：{exception.Message}");
        }
    }

    private static async Task<AdditionModuleCommandResult> GetIssuesAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<IssuesPayload>(payload, out var error);
        if (error is not null)
        {
            return error;
        }

        var state = request?.State is "open" or "closed" or "all" ? request.State : "open";
        var perPage = Math.Clamp(request?.PerPage ?? 20, 1, 20);
        var url = $"{ApiOrigin}/repos/{GitHubRepositoryPolicy.Target.Slug}/issues?state={state}&per_page={perPage}";
        var response = await SendAsync(url, context, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        try
        {
            var issues = JsonSerializer.Deserialize<List<IssueDto>>(response.Content!, EclJson.Default) ?? [];
            return new AdditionModuleCommandResult(
                true,
                JsonSerializer.Serialize(
                    new
                    {
                        repository = GitHubRepositoryPolicy.Target.Slug,
                        state,
                        issues = issues.Select(issue => new
                        {
                            id = issue.Id,
                            number = issue.Number,
                            title = issue.Title ?? string.Empty,
                            state = issue.State ?? "unknown",
                            author = issue.User?.Login ?? string.Empty,
                            isPullRequest = issue.PullRequest is { ValueKind: not JsonValueKind.Null },
                            createdAt = issue.CreatedAt,
                            updatedAt = issue.UpdatedAt,
                            htmlUrl = issue.HtmlUrl ?? string.Empty,
                            bodyPreview = Preview(issue.Body),
                        }),
                    },
                    EclJson.Default));
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.invalid_response",
                ErrorMessage: $"GitHub Issues 响应无法解析：{exception.Message}");
        }
    }

    private static async Task<AdditionModuleCommandResult> GetPullsAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<PullsPayload>(payload, out var error);
        if (error is not null)
        {
            return error;
        }

        var state = request?.State is "open" or "closed" or "all" ? request.State : "open";
        var perPage = Math.Clamp(request?.PerPage ?? 20, 1, 20);
        var url = $"{ApiOrigin}/repos/{GitHubRepositoryPolicy.Target.Slug}/pulls?state={state}&per_page={perPage}";
        var response = await SendAsync(url, context, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        try
        {
            var pulls = JsonSerializer.Deserialize<List<PullDto>>(response.Content!, EclJson.Default) ?? [];
            return new AdditionModuleCommandResult(
                true,
                JsonSerializer.Serialize(
                    new
                    {
                        repository = GitHubRepositoryPolicy.Target.Slug,
                        state,
                        pulls = pulls.Select(pull => new
                        {
                            id = pull.Id,
                            number = pull.Number,
                            title = pull.Title ?? string.Empty,
                            state = pull.State ?? "unknown",
                            draft = pull.Draft,
                            merged = pull.MergedAt is not null,
                            author = pull.User?.Login ?? string.Empty,
                            headRef = pull.Head?.Ref ?? string.Empty,
                            baseRef = pull.Base?.Ref ?? string.Empty,
                            createdAt = pull.CreatedAt,
                            updatedAt = pull.UpdatedAt,
                            htmlUrl = pull.HtmlUrl ?? string.Empty,
                            bodyPreview = Preview(pull.Body),
                        }),
                    },
                    EclJson.Default));
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.invalid_response",
                ErrorMessage: $"GitHub Pull Requests 响应无法解析：{exception.Message}");
        }
    }

    private static async Task<AdditionModuleCommandResult> GetCommentsAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<CommentsPayload>(payload, out var error);
        if (error is not null)
        {
            return error;
        }

        if (request?.IssueNumber is not > 0)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.invalid_issue",
                ErrorMessage: "Issue 编号不合法。");
        }

        var perPage = Math.Clamp(request.PerPage ?? 30, 1, 50);
        var url = $"{ApiOrigin}/repos/{GitHubRepositoryPolicy.Target.Slug}/issues/{request.IssueNumber}/comments?per_page={perPage}";
        var response = await SendAsync(url, context, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        try
        {
            var comments = JsonSerializer.Deserialize<List<CommentDto>>(response.Content!, EclJson.Default) ?? [];
            return new AdditionModuleCommandResult(
                true,
                JsonSerializer.Serialize(
                    new
                    {
                        repository = GitHubRepositoryPolicy.Target.Slug,
                        issueNumber = request.IssueNumber,
                        comments = comments.Select(comment => new
                        {
                            id = comment.Id,
                            author = comment.User?.Login ?? string.Empty,
                            createdAt = comment.CreatedAt,
                            htmlUrl = comment.HtmlUrl ?? string.Empty,
                            bodyPreview = Preview(comment.Body),
                        }),
                    },
                    EclJson.Default));
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.invalid_response",
                ErrorMessage: $"GitHub 评论 响应无法解析：{exception.Message}");
        }
    }

    private static AdditionModuleCommandResult Resolve(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.reference_empty",
                ErrorMessage: "需要提供 GitHub 引用。");
        }

        if (!GitHubRepositoryPolicy.TryParse(payload.Trim(), null, out var resource, out var rejection))
        {
            return new AdditionModuleCommandResult(
                true,
                JsonSerializer.Serialize(
                    new
                    {
                        accepted = false,
                        rejection,
                        resource = (object?)null,
                    },
                    EclJson.Default));
        }

        return new AdditionModuleCommandResult(
            true,
            JsonSerializer.Serialize(
                new
                {
                    accepted = true,
                    rejection = (string?)null,
                    resource = new
                    {
                        kind = resource.Kind.ToString(),
                        owner = resource.Owner,
                        repository = resource.Repository,
                        identifier = resource.Identifier,
                        path = resource.Path,
                        anchor = resource.Anchor,
                        route = resource.NativeRoute,
                    },
                },
                EclJson.Default));
    }

    private static async Task<AdditionModuleCommandResult> ExecuteHostOperationAsync(
        string operation,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var result = await context
            .ExecuteGitHubOperationAsync(operation, string.IsNullOrWhiteSpace(payload) ? null : payload, cancellationToken)
            .ConfigureAwait(false);
        return result.Success
            ? new AdditionModuleCommandResult(true, result.PayloadJson)
            : new AdditionModuleCommandResult(
                false,
                ErrorCode: result.ErrorCode ?? "github.request_failed",
                ErrorMessage: result.ErrorMessage ?? "GitHub 项目操作失败。");
    }

    private static T? ParsePayload<T>(string? payload, out AdditionModuleCommandResult? error)
        where T : class
    {
        error = null;
        if (string.IsNullOrWhiteSpace(payload))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, InputJson);
        }
        catch (JsonException exception)
        {
            error = new AdditionModuleCommandResult(
                false,
                ErrorCode: "github_project_center.payload_invalid",
                ErrorMessage: $"请求 JSON 无效：{exception.Message}");
            return default;
        }
    }

    private static async Task<(bool IsSuccess, string? Content, AdditionModuleCommandResult? Error)> SendAsync(
        string url,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !GitHubRepositoryPolicy.IsAllowedApiUri(uri))
        {
            return (false, null, new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.request_boundary_denied",
                ErrorMessage: "请求越出固定 GitHub 仓库边界。"));
        }

        var response = await context
            .SendHttpAsync(
                new AdditionHostHttpRequest(
                    "GET",
                    url,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Accept"] = "application/vnd.github+json",
                        ["User-Agent"] = "ECL-GitHubProjectCenter/0.1",
                    }),
                cancellationToken)
            .ConfigureAwait(false);
        if (!response.Success)
        {
            return (false, null, new AdditionModuleCommandResult(
                false,
                ErrorCode: response.ErrorCode ?? "github.unavailable",
                ErrorMessage: response.ErrorMessage ?? "GitHub 请求失败。"));
        }

        if (response.StatusCode == 401)
        {
            return (false, null, new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.unauthorized",
                ErrorMessage: "GitHub 返回 401；公开读取应无需授权，请稍后重试。"));
        }

        if (response.StatusCode is 403 or 429)
        {
            return (false, null, new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.rate_limited",
                ErrorMessage: $"GitHub API 速率限制或拒绝访问（HTTP {response.StatusCode}）；请稍后重试。"));
        }

        if (response.StatusCode is < 200 or >= 300)
        {
            return (false, null, new AdditionModuleCommandResult(
                false,
                ErrorCode: "github.request_failed",
                ErrorMessage: $"GitHub 请求失败（HTTP {response.StatusCode}）。"));
        }

        return (true, Encoding.UTF8.GetString(response.Content ?? []), null);
    }

    private static string Preview(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim();
        return normalized.Length <= MaxBodyPreviewChars
            ? normalized
            : normalized[..MaxBodyPreviewChars] + "…";
    }

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    private sealed class ReleasesPayload
    {
        public int? PerPage { get; init; }
    }

    private sealed class IssuesPayload
    {
        public string? State { get; init; }

        public int? PerPage { get; init; }
    }

    private sealed class PullsPayload
    {
        public string? State { get; init; }

        public int? PerPage { get; init; }
    }

    private sealed class CommentsPayload
    {
        public int? IssueNumber { get; init; }

        public int? PerPage { get; init; }
    }

    private sealed class ReleaseDto
    {
        [JsonPropertyName("id")]
        public long Id { get; init; }

        [JsonPropertyName("tag_name")]
        public string? TagName { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("draft")]
        public bool Draft { get; init; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; init; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }
    }

    private sealed class IssueUserDto
    {
        [JsonPropertyName("login")]
        public string? Login { get; init; }
    }

    private sealed class IssueDto
    {
        [JsonPropertyName("id")]
        public long Id { get; init; }

        [JsonPropertyName("number")]
        public int Number { get; init; }

        [JsonPropertyName("title")]
        public string? Title { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("state")]
        public string? State { get; init; }

        [JsonPropertyName("user")]
        public IssueUserDto? User { get; init; }

        [JsonPropertyName("created_at")]
        public DateTimeOffset CreatedAt { get; init; }

        [JsonPropertyName("updated_at")]
        public DateTimeOffset UpdatedAt { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }

        [JsonPropertyName("pull_request")]
        public JsonElement? PullRequest { get; init; }
    }

    private sealed class PullRefDto
    {
        [JsonPropertyName("ref")]
        public string? Ref { get; init; }
    }

    private sealed class PullDto
    {
        [JsonPropertyName("id")]
        public long Id { get; init; }

        [JsonPropertyName("number")]
        public int Number { get; init; }

        [JsonPropertyName("title")]
        public string? Title { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("state")]
        public string? State { get; init; }

        [JsonPropertyName("draft")]
        public bool Draft { get; init; }

        [JsonPropertyName("user")]
        public IssueUserDto? User { get; init; }

        [JsonPropertyName("head")]
        public PullRefDto? Head { get; init; }

        [JsonPropertyName("base")]
        public PullRefDto? Base { get; init; }

        [JsonPropertyName("created_at")]
        public DateTimeOffset CreatedAt { get; init; }

        [JsonPropertyName("updated_at")]
        public DateTimeOffset UpdatedAt { get; init; }

        [JsonPropertyName("merged_at")]
        public DateTimeOffset? MergedAt { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }
    }

    private sealed class CommentDto
    {
        [JsonPropertyName("id")]
        public long Id { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("user")]
        public IssueUserDto? User { get; init; }

        [JsonPropertyName("created_at")]
        public DateTimeOffset CreatedAt { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }
    }
}
