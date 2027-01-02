// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Localization;
using Ecl.Minecraft.GitHub;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「GitHub 项目中心」原生页（P1 优先级 9）：调用隔离模块匿名读取固定仓库
/// hellokug2699/Ender-Craft-Launcher 的 Releases/Issues/Pull Requests 并解析仓库引用；
/// 用户明确连接 GitHub App 并获得授权能力后，可读取 Discussions、创建 Issue/评论、
/// 编辑或关闭自己有权操作的 Issue（均由宿主网关使用受保护令牌执行，页面不接触令牌）；
/// 不加载网页或远程图片。
/// </summary>
public sealed partial class GitHubProjectCenterPageViewModel : ObservableObject
{
    public static readonly AdditionId GitHubAdditionId = AdditionId.Parse("ecl.github-project-center");
    public const string AuthorizedReadCapability = AdditionCapabilityCatalog.GitHubAuthorizedRead;
    public const string AuthorizedWriteCapability = AdditionCapabilityCatalog.GitHubAuthorizedWrite;

    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private readonly IGitHubAuthService? _gitHubAuth;

    public GitHubProjectCenterPageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer,
        IGitHubAuthService? gitHubAuth = null)
    {
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _additions = additions;
        _localizer = localizer;
        _gitHubAuth = gitHubAuth;
        _availabilityText = localizer.Get("tools.additions.status.loading");
        _status = string.Empty;
        _listTitle = localizer.Get("additions.github.list.default");
        _authStatusText = localizer.Get("additions.github.auth.notConnected");
        _authNote = localizer.Get("additions.github.auth.note");
    }

    /// <summary>打开设置中心「扩展管理」并定位到本扩展（由 Shell 注入）。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    /// <summary>GitHub 设备流授权成功完成后的通知回调（由 Shell 注入，用于提示并激活主窗口）。</summary>
    public Action<string>? NotifyAuthConnected { get; set; }

    [RelayCommand]
    private void ManageAdditions() => OpenAdditionsManagement?.Invoke();

    public ObservableCollection<GitHubItemRow> Items { get; } = [];

    public ObservableCollection<GitHubDiscussionRow> Discussions { get; } = [];

    public IReadOnlyList<GitHubStateOption> StateOptions { get; } =
    [
        new("open", "open"),
        new("closed", "closed"),
        new("all", "all"),
    ];

    [ObservableProperty]
    private GitHubStateOption? _selectedState;

    [ObservableProperty]
    private bool _isReady;

    [ObservableProperty]
    private bool _showInstallHint;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _availabilityText;

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private string _boundaryNote = string.Empty;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private string _listTitle;

    [ObservableProperty]
    private string _resolveInput = string.Empty;

    [ObservableProperty]
    private string _resolveResult = string.Empty;

    [ObservableProperty]
    private string _authStatusText = string.Empty;

    [ObservableProperty]
    private string _authNote = string.Empty;

    [ObservableProperty]
    private bool _isAuthBusy;

    [ObservableProperty]
    private bool _isAwaitingAuthorization;

    [ObservableProperty]
    private bool _isGitHubConnected;

    [ObservableProperty]
    private string _deviceUserCode = string.Empty;

    [ObservableProperty]
    private string _verificationUri = string.Empty;

    [ObservableProperty]
    private bool _canReadAuthorized;

    [ObservableProperty]
    private bool _canWriteAuthorized;

    [ObservableProperty]
    private string _discussionStatus = string.Empty;

    [ObservableProperty]
    private string _issueTitle = string.Empty;

    [ObservableProperty]
    private string _issueBody = string.Empty;

    [ObservableProperty]
    private bool _confirmIssueSubmit;

    [ObservableProperty]
    private string _issueSubmitStatus = string.Empty;

    [ObservableProperty]
    private string _commentIssueNumber = string.Empty;

    [ObservableProperty]
    private string _commentBody = string.Empty;

    [ObservableProperty]
    private bool _confirmCommentSubmit;

    [ObservableProperty]
    private string _commentStatus = string.Empty;

    [ObservableProperty]
    private string _manageIssueNumber = string.Empty;

    [ObservableProperty]
    private string _manageIssueTitle = string.Empty;

    [ObservableProperty]
    private string _manageIssueBody = string.Empty;

    [ObservableProperty]
    private bool _confirmManageSubmit;

    [ObservableProperty]
    private string _manageStatus = string.Empty;

    [ObservableProperty]
    private bool _isSubmittingAction;

    public bool HasItems => Items.Count > 0;

    public bool ShowNoItems => !HasItems;

    public bool HasDiscussions => Discussions.Count > 0;

    public bool ShowNoDiscussions => !HasDiscussions;

    public bool IsAuthSupported => _gitHubAuth is { IsSupported: true };

    public bool ShowAuthUnavailable => !IsAuthSupported;

    public bool CanLoadDiscussions => IsReady && IsGitHubConnected && CanReadAuthorized;

    public bool CanCreateIssue => IsGitHubConnected && CanWriteAuthorized;

    public bool CanCommentIssue => IsGitHubConnected && CanWriteAuthorized;

    public bool CanManageIssue => IsGitHubConnected && CanWriteAuthorized;

    public async Task ActivateAsync()
    {
        Items.Clear();
        Discussions.Clear();
        RaiseFlags();
        IsReady = false;
        ShowInstallHint = false;
        ResolveResult = string.Empty;
        ListTitle = _localizer.Get("additions.github.list.default");
        BoundaryNote = _localizer.Get("additions.github.boundaryNote");
        SelectedState = StateOptions[0];
        DiscussionStatus = string.Empty;
        IssueSubmitStatus = string.Empty;
        CommentStatus = string.Empty;
        ManageStatus = string.Empty;
        IsAwaitingAuthorization = false;
        DeviceUserCode = string.Empty;
        VerificationUri = string.Empty;
        CanReadAuthorized = false;
        CanWriteAuthorized = false;
        IsGitHubConnected = false;
        AuthNote = _localizer.Get("additions.github.auth.note");

        var state = await AdditionPageAccess.GetStateAsync(_additions, GitHubAdditionId).ConfigureAwait(true);
        if (!state.IsSuccess)
        {
            AvailabilityText = _localizer.Get("additions.page.state.stateCorrupt");
            Status = _localizer.Get("additions.page.stateFailed", state.Error?.Message ?? "error");
            RaiseAuthorizationFlags();
            return;
        }

        var value = state.Value!;
        AvailabilityText = AdditionAvailabilityText.Describe(value, _localizer);
        VersionText = value.Version is null ? string.Empty : _localizer.Get("additions.page.version", value.Version);
        if (!value.IsReady)
        {
            ShowInstallHint = true;
            Status = _localizer.Get("additions.page.notReadyAction");
            RaiseAuthorizationFlags();
            return;
        }

        IsReady = true;
        CanReadAuthorized = value.IsCapabilityGranted(AuthorizedReadCapability);
        CanWriteAuthorized = value.IsCapabilityGranted(AuthorizedWriteCapability);
        Status = _localizer.Get("additions.github.status.ready");
        await RefreshAuthCoreAsync(loadAccount: true).ConfigureAwait(true);
        RaiseAuthorizationFlags();
    }

    [RelayCommand]
    private async Task StartAuthAsync()
    {
        if (_gitHubAuth is null || !_gitHubAuth.IsSupported)
        {
            AuthStatusText = _localizer.Get("additions.github.auth.unavailable");
            return;
        }

        IsAuthBusy = true;
        try
        {
            var result = await _gitHubAuth.StartDeviceAuthorizationAsync().ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                AuthStatusText = _localizer.Get("additions.github.auth.failed", result.Error?.Message ?? "error");
                return;
            }

            var authorization = result.Value!;
            DeviceUserCode = authorization.UserCode;
            VerificationUri = authorization.VerificationUri;
            IsAwaitingAuthorization = true;
            AuthStatusText = _localizer.Get(
                "additions.github.auth.awaiting",
                authorization.UserCode,
                authorization.VerificationUri,
                authorization.ExpiresInSeconds);
        }
        finally
        {
            IsAuthBusy = false;
            RaiseAuthorizationFlags();
        }
    }

    [RelayCommand]
    private void OpenVerification()
    {
        if (!Uri.TryCreate(VerificationUri, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            AuthStatusText = _localizer.Get("additions.github.auth.openFailed");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AuthStatusText = _localizer.Get("additions.github.auth.openFailed");
        }
    }

    [RelayCommand]
    private async Task PollAuthAsync()
    {
        if (_gitHubAuth is null || !IsAwaitingAuthorization)
        {
            return;
        }

        IsAuthBusy = true;
        try
        {
            var result = await _gitHubAuth.PollAuthorizationAsync().ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                AuthStatusText = _localizer.Get("additions.github.auth.failed", result.Error?.Message ?? "error");
                return;
            }

            var poll = result.Value!;
            switch (poll.Status)
            {
                case GitHubAuthorizationPollStatus.Pending:
                    AuthStatusText = poll.Message ?? _localizer.Get("additions.github.auth.pending");
                    break;

                case GitHubAuthorizationPollStatus.SlowDown:
                    AuthStatusText = poll.RetryAfterSeconds is { } wait
                        ? _localizer.Get("additions.github.auth.slowDown", wait)
                        : poll.Message ?? _localizer.Get("additions.github.auth.pending");
                    break;

                case GitHubAuthorizationPollStatus.Connected:
                    IsGitHubConnected = true;
                    IsAwaitingAuthorization = false;
                    DeviceUserCode = string.Empty;
                    VerificationUri = string.Empty;
                    await RefreshAuthCoreAsync(loadAccount: true).ConfigureAwait(true);
                    NotifyAuthConnected?.Invoke(AuthStatusText);
                    break;

                case GitHubAuthorizationPollStatus.Expired:
                case GitHubAuthorizationPollStatus.Denied:
                case GitHubAuthorizationPollStatus.Failed:
                    IsAwaitingAuthorization = false;
                    DeviceUserCode = string.Empty;
                    VerificationUri = string.Empty;
                    AuthStatusText = poll.Message ?? _localizer.Get("additions.github.auth.failed", poll.Status.ToString());
                    break;
            }
        }
        finally
        {
            IsAuthBusy = false;
            RaiseAuthorizationFlags();
        }
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (_gitHubAuth is null)
        {
            return;
        }

        IsAuthBusy = true;
        try
        {
            var result = await _gitHubAuth.SignOutAsync().ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                AuthStatusText = _localizer.Get("additions.github.auth.failed", result.Error?.Message ?? "error");
                return;
            }

            IsGitHubConnected = false;
            IsAwaitingAuthorization = false;
            DeviceUserCode = string.Empty;
            VerificationUri = string.Empty;
            AuthStatusText = _localizer.Get("additions.github.auth.signedOut");
            Discussions.Clear();
            DiscussionStatus = string.Empty;
            RaiseFlags();
        }
        finally
        {
            IsAuthBusy = false;
            RaiseAuthorizationFlags();
        }
    }

    [RelayCommand]
    private async Task LoadDiscussionsAsync()
    {
        if (!EnsureReady())
        {
            return;
        }

        if (_gitHubAuth is null || !CanReadAuthorized)
        {
            DiscussionStatus = _localizer.Get("additions.github.auth.needReadCapability");
            return;
        }

        if (!IsGitHubConnected)
        {
            DiscussionStatus = _localizer.Get("additions.github.auth.required");
            return;
        }

        Discussions.Clear();
        RaiseFlags();
        DiscussionStatus = _localizer.Get("additions.github.discussions.running");
        try
        {
            var result = await _additions
                .ExecuteCommandAsync(GitHubAdditionId, "discussions")
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                DiscussionStatus = MessageForFailure(result.Error, "additions.github.discussions.failed");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            foreach (var discussion in document.RootElement.GetProperty("discussions").EnumerateArray())
            {
                var number = discussion.GetProperty("number").GetInt32();
                var title = discussion.GetProperty("title").GetString() ?? string.Empty;
                var category = discussion.GetProperty("category").GetString() ?? string.Empty;
                var author = discussion.GetProperty("author").GetString() ?? string.Empty;
                Discussions.Add(new GitHubDiscussionRow(
                    $"#{number} {title}",
                    string.IsNullOrWhiteSpace(category) ? author : $"{category} · {author}",
                    discussion.GetProperty("bodyPreview").GetString() ?? string.Empty));
            }

            DiscussionStatus = _localizer.Get("additions.github.discussions.loaded", Discussions.Count);
            RaiseFlags();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException or KeyNotFoundException)
        {
            DiscussionStatus = _localizer.Get("additions.github.discussions.failed", exception.Message);
        }
    }

    [RelayCommand]
    private async Task CreateIssueAsync()
    {
        if (!EnsureReady())
        {
            return;
        }

        if (GetWriteBlockedMessage() is { } issueSubmitStatusBlocked)
        {
            IssueSubmitStatus = issueSubmitStatusBlocked;
            return;
        }

        var title = IssueTitle.Trim();
        var body = IssueBody ?? string.Empty;
        if (!ConfirmIssueSubmit)
        {
            IssueSubmitStatus = _localizer.Get("additions.github.confirm.required");
            return;
        }

        if (string.IsNullOrWhiteSpace(title) || title.Length > 256)
        {
            IssueSubmitStatus = _localizer.Get("additions.github.issue.titleInvalid");
            return;
        }

        if (body.Length > 65536)
        {
            IssueSubmitStatus = _localizer.Get("additions.github.bodyTooLong");
            return;
        }

        var payload = JsonSerializer.Serialize(new { title, body }, EclJson.Default);
        var result = await _additions.ExecuteCommandAsync(GitHubAdditionId, "create-issue", payload).ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            IssueSubmitStatus = MessageForFailure(result.Error, "additions.github.action.failed");
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            var issue = document.RootElement.GetProperty("issue");
            var number = issue.GetProperty("number").GetInt32();
            var url = issue.GetProperty("htmlUrl").GetString() ?? string.Empty;
            IssueSubmitStatus = _localizer.Get("additions.github.issue.created", number, url);
            IssueTitle = string.Empty;
            IssueBody = string.Empty;
            ConfirmIssueSubmit = false;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            IssueSubmitStatus = _localizer.Get("additions.github.action.failed", exception.Message);
        }
    }

    [RelayCommand]
    private async Task CreateCommentAsync()
    {
        if (!EnsureReady())
        {
            return;
        }

        if (GetWriteBlockedMessage() is { } commentStatusBlocked)
        {
            CommentStatus = commentStatusBlocked;
            return;
        }

        if (!ConfirmCommentSubmit)
        {
            CommentStatus = _localizer.Get("additions.github.confirm.required");
            return;
        }

        if (!int.TryParse(CommentIssueNumber.Trim(), out var issueNumber) || issueNumber <= 0)
        {
            CommentStatus = _localizer.Get("additions.github.issue.numberInvalid");
            return;
        }

        var body = CommentBody ?? string.Empty;
        if (string.IsNullOrWhiteSpace(body) || body.Length > 65536)
        {
            CommentStatus = _localizer.Get("additions.github.comment.bodyInvalid");
            return;
        }

        var payload = JsonSerializer.Serialize(new { issueNumber, body }, EclJson.Default);
        var result = await _additions.ExecuteCommandAsync(GitHubAdditionId, "create-comment", payload).ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            CommentStatus = MessageForFailure(result.Error, "additions.github.action.failed");
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            var comment = document.RootElement.GetProperty("comment");
            var id = comment.GetProperty("id").GetInt64();
            CommentStatus = _localizer.Get("additions.github.comment.created", issueNumber, id);
            CommentBody = string.Empty;
            ConfirmCommentSubmit = false;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            CommentStatus = _localizer.Get("additions.github.action.failed", exception.Message);
        }
    }

    [RelayCommand]
    private async Task UpdateIssueAsync()
    {
        if (!EnsureReady())
        {
            return;
        }

        if (GetWriteBlockedMessage() is { } manageStatusBlocked)
        {
            ManageStatus = manageStatusBlocked;
            return;
        }

        if (!ConfirmManageSubmit)
        {
            ManageStatus = _localizer.Get("additions.github.confirm.required");
            return;
        }

        if (!int.TryParse(ManageIssueNumber.Trim(), out var issueNumber) || issueNumber <= 0)
        {
            ManageStatus = _localizer.Get("additions.github.issue.numberInvalid");
            return;
        }

        var title = ManageIssueTitle.Trim();
        var body = ManageIssueBody ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title) || title.Length > 256)
        {
            ManageStatus = _localizer.Get("additions.github.issue.titleInvalid");
            return;
        }

        if (body.Length > 65536)
        {
            ManageStatus = _localizer.Get("additions.github.bodyTooLong");
            return;
        }

        var payload = JsonSerializer.Serialize(new { issueNumber, title, body }, EclJson.Default);
        var result = await _additions.ExecuteCommandAsync(GitHubAdditionId, "update-issue", payload).ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            ManageStatus = MessageForFailure(result.Error, "additions.github.action.failed");
            return;
        }

        ManageStatus = _localizer.Get("additions.github.issue.updated", issueNumber);
        ConfirmManageSubmit = false;
    }

    [RelayCommand]
    private async Task CloseIssueAsync()
    {
        if (!EnsureReady())
        {
            return;
        }

        if (GetWriteBlockedMessage() is { } manageStatusBlocked)
        {
            ManageStatus = manageStatusBlocked;
            return;
        }

        if (!ConfirmManageSubmit)
        {
            ManageStatus = _localizer.Get("additions.github.confirm.required");
            return;
        }

        if (!int.TryParse(ManageIssueNumber.Trim(), out var issueNumber) || issueNumber <= 0)
        {
            ManageStatus = _localizer.Get("additions.github.issue.numberInvalid");
            return;
        }

        var payload = JsonSerializer.Serialize(new { issueNumber }, EclJson.Default);
        var result = await _additions.ExecuteCommandAsync(GitHubAdditionId, "close-issue", payload).ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            ManageStatus = MessageForFailure(result.Error, "additions.github.action.failed");
            return;
        }

        ManageStatus = _localizer.Get("additions.github.issue.closed", issueNumber);
        ConfirmManageSubmit = false;
    }

    private string? GetWriteBlockedMessage()
    {
        if (_gitHubAuth is null || !CanWriteAuthorized)
        {
            return _localizer.Get("additions.github.auth.needWriteCapability");
        }

        if (!IsGitHubConnected)
        {
            return _localizer.Get("additions.github.auth.required");
        }

        return null;
    }

    private string MessageForFailure(EclError? error, string key)
    {
        if (error is not null && string.Equals(error.Code, "github.auth_required", StringComparison.Ordinal))
        {
            IsGitHubConnected = false;
            RaiseAuthorizationFlags();
            return _localizer.Get("additions.github.auth.required");
        }

        return _localizer.Get(key, error?.Message ?? "error");
    }

    private async Task RefreshAuthCoreAsync(bool loadAccount)
    {
        if (_gitHubAuth is null)
        {
            AuthStatusText = _localizer.Get("additions.github.auth.unavailable");
            return;
        }

        if (!_gitHubAuth.IsSupported)
        {
            AuthStatusText = _localizer.Get("additions.github.auth.unavailable");
            return;
        }

        var connected = await _gitHubAuth.IsConnectedAsync().ConfigureAwait(true);
        if (!connected.IsSuccess)
        {
            AuthStatusText = _localizer.Get("additions.github.auth.failed", connected.Error?.Message ?? "error");
            RaiseAuthorizationFlags();
            return;
        }

        IsGitHubConnected = connected.Value;
        if (!IsGitHubConnected)
        {
            AuthStatusText = _localizer.Get("additions.github.auth.notConnected");
            RaiseAuthorizationFlags();
            return;
        }

        AuthStatusText = _localizer.Get("additions.github.auth.connected");
        if (loadAccount && CanReadAuthorized)
        {
            var account = await _additions.ExecuteCommandAsync(GitHubAdditionId, "account").ConfigureAwait(true);
            if (account.IsSuccess)
            {
                try
                {
                    using var document = JsonDocument.Parse(account.Value ?? string.Empty);
                    var login = document.RootElement.TryGetProperty("login", out var loginElement)
                        ? loginElement.GetString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(login))
                    {
                        AuthStatusText = _localizer.Get("additions.github.auth.connectedAs", login);
                    }
                }
                catch (JsonException)
                {
                    // 保留“已连接”状态文本，不回退暴露令牌或猜测账户。
                }
            }
        }

        RaiseAuthorizationFlags();
    }

    [RelayCommand]
    private async Task LoadReleasesAsync()
    {
        if (!EnsureReady())
        {
            return;
        }

        IsBusy = true;
        Items.Clear();
        RaiseFlags();
        Status = _localizer.Get("additions.github.status.running");
        try
        {
            var result = await _additions
                .ExecuteCommandAsync(GitHubAdditionId, "releases", "{\"perPage\":20}")
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.github.status.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            foreach (var release in document.RootElement.GetProperty("releases").EnumerateArray())
            {
                var flags = new List<string>();
                if (release.GetProperty("draft").GetBoolean())
                {
                    flags.Add(_localizer.Get("additions.github.draft"));
                }

                if (release.GetProperty("prerelease").GetBoolean())
                {
                    flags.Add(_localizer.Get("additions.github.prerelease"));
                }

                var published = release.TryGetProperty("publishedAt", out var publishedElement) &&
                                publishedElement.ValueKind == JsonValueKind.String &&
                                publishedElement.TryGetDateTimeOffset(out var publishedAt)
                    ? publishedAt.ToLocalTime().ToString("yyyy-MM-dd", _localizer.Culture)
                    : _localizer.Get("additions.github.unpublished");
                Items.Add(new GitHubItemRow(
                    release.GetProperty("name").GetString() ?? string.Empty,
                    $"{(release.GetProperty("tagName").GetString() ?? string.Empty)} · {published}{(flags.Count > 0 ? " · " + string.Join(" / ", flags) : string.Empty)}",
                    release.GetProperty("bodyPreview").GetString() ?? string.Empty));
            }

            ListTitle = _localizer.Get("additions.github.releases.title");
            Status = _localizer.Get("additions.github.status.releases", Items.Count);
            RaiseFlags();
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            Status = _localizer.Get("additions.github.status.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadIssuesAsync()
    {
        if (!EnsureReady())
        {
            return;
        }

        IsBusy = true;
        Items.Clear();
        RaiseFlags();
        Status = _localizer.Get("additions.github.status.running");
        try
        {
            var payload = JsonSerializer.Serialize(
                new { state = SelectedState?.Value ?? "open", perPage = 20 },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(GitHubAdditionId, "issues", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.github.status.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            foreach (var issue in document.RootElement.GetProperty("issues").EnumerateArray())
            {
                var number = issue.GetProperty("number").GetInt32();
                var title = issue.GetProperty("title").GetString() ?? string.Empty;
                var state = issue.GetProperty("state").GetString() ?? "unknown";
                var author = issue.GetProperty("author").GetString() ?? string.Empty;
                var isPullRequest = issue.GetProperty("isPullRequest").GetBoolean();
                Items.Add(new GitHubItemRow(
                    $"#{number} {title}",
                    $"{(isPullRequest ? _localizer.Get("additions.github.pullRequest") : _localizer.Get("additions.github.issue"))} · {state} · {author}",
                    issue.GetProperty("bodyPreview").GetString() ?? string.Empty));
            }

            ListTitle = _localizer.Get("additions.github.issues.title");
            Status = _localizer.Get("additions.github.status.issues", Items.Count);
            RaiseFlags();
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            Status = _localizer.Get("additions.github.status.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadPullsAsync()
    {
        if (!EnsureReady())
        {
            return;
        }

        IsBusy = true;
        Items.Clear();
        RaiseFlags();
        Status = _localizer.Get("additions.github.status.running");
        try
        {
            var payload = JsonSerializer.Serialize(
                new { state = SelectedState?.Value ?? "open", perPage = 20 },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(GitHubAdditionId, "pulls", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.github.status.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            foreach (var pull in document.RootElement.GetProperty("pulls").EnumerateArray())
            {
                var number = pull.GetProperty("number").GetInt32();
                var title = pull.GetProperty("title").GetString() ?? string.Empty;
                var isDraft = pull.GetProperty("draft").GetBoolean();
                var merged = pull.GetProperty("merged").GetBoolean();
                var state = merged
                    ? _localizer.Get("additions.github.merged")
                    : pull.GetProperty("state").GetString() ?? "unknown";
                var author = pull.GetProperty("author").GetString() ?? string.Empty;
                var headRef = pull.GetProperty("headRef").GetString() ?? string.Empty;
                var baseRef = pull.GetProperty("baseRef").GetString() ?? string.Empty;
                var flags = isDraft ? $" · {_localizer.Get("additions.github.draft")}" : string.Empty;
                Items.Add(new GitHubItemRow(
                    $"#{number} {title}",
                    $"{_localizer.Get("additions.github.pullRequest")} · {state} · {author} · {headRef} → {baseRef}{flags}",
                    pull.GetProperty("bodyPreview").GetString() ?? string.Empty));
            }

            ListTitle = _localizer.Get("additions.github.pulls.title");
            Status = _localizer.Get("additions.github.status.pulls", Items.Count);
            RaiseFlags();
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            Status = _localizer.Get("additions.github.status.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ResolveAsync()
    {
        if (!EnsureReady())
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ResolveInput))
        {
            ResolveResult = _localizer.Get("additions.github.resolve.empty");
            return;
        }

        try
        {
            var result = await _additions
                .ExecuteCommandAsync(GitHubAdditionId, "resolve", ResolveInput.Trim())
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                ResolveResult = _localizer.Get("additions.github.status.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            var root = document.RootElement;
            if (root.GetProperty("accepted").GetBoolean())
            {
                var resource = root.GetProperty("resource");
                ResolveResult = _localizer.Get(
                    "additions.github.resolve.accepted",
                    resource.GetProperty("kind").GetString() ?? string.Empty,
                    resource.GetProperty("route").GetString() ?? string.Empty);
            }
            else
            {
                ResolveResult = _localizer.Get(
                    "additions.github.resolve.rejected",
                    root.GetProperty("rejection").GetString() ?? string.Empty);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        {
            ResolveResult = _localizer.Get("additions.github.status.failed", exception.Message);
        }
    }

    private bool EnsureReady()
    {
        if (IsReady)
        {
            return true;
        }

        Status = _localizer.Get("additions.page.notReadyAction");
        return false;
    }

    private void RaiseFlags()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ShowNoItems));
        OnPropertyChanged(nameof(HasDiscussions));
        OnPropertyChanged(nameof(ShowNoDiscussions));
    }

    private void RaiseAuthorizationFlags()
    {
        OnPropertyChanged(nameof(IsAuthSupported));
        OnPropertyChanged(nameof(ShowAuthUnavailable));
        OnPropertyChanged(nameof(CanLoadDiscussions));
        OnPropertyChanged(nameof(CanCreateIssue));
        OnPropertyChanged(nameof(CanCommentIssue));
        OnPropertyChanged(nameof(CanManageIssue));
    }
}

public sealed record GitHubStateOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record GitHubItemRow(string PrimaryText, string MetaText, string BodyPreview);

public sealed record GitHubDiscussionRow(string PrimaryText, string MetaText, string BodyPreview);
