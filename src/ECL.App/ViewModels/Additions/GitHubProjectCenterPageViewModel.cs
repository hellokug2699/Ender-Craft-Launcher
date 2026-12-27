// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Localization;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「GitHub 项目中心」原生页（P1 优先级 9）：调用隔离模块匿名读取固定仓库
/// hellokug2699/Ender-Craft-Launcher 的 Releases/Issues 并解析仓库引用；
/// 不持有用户令牌、不执行写入、不加载网页或远程图片。
/// </summary>
public sealed partial class GitHubProjectCenterPageViewModel : ObservableObject
{
    public static readonly AdditionId GitHubAdditionId = AdditionId.Parse("ecl.github-project-center");

    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;

    public GitHubProjectCenterPageViewModel(IAdditionFeatureService additions, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _additions = additions;
        _localizer = localizer;
        _availabilityText = localizer.Get("tools.additions.status.loading");
        _status = string.Empty;
        _listTitle = localizer.Get("additions.github.list.default");
    }

    public ObservableCollection<GitHubItemRow> Items { get; } = [];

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

    public bool HasItems => Items.Count > 0;

    public bool ShowNoItems => !HasItems;

    public async Task ActivateAsync()
    {
        Items.Clear();
        RaiseFlags();
        IsReady = false;
        ShowInstallHint = false;
        ResolveResult = string.Empty;
        ListTitle = _localizer.Get("additions.github.list.default");
        BoundaryNote = _localizer.Get("additions.github.boundaryNote");
        SelectedState = StateOptions[0];

        var state = await AdditionPageAccess.GetStateAsync(_additions, GitHubAdditionId).ConfigureAwait(true);
        if (!state.IsSuccess)
        {
            AvailabilityText = _localizer.Get("additions.page.state.stateCorrupt");
            Status = _localizer.Get("additions.page.stateFailed", state.Error?.Message ?? "error");
            return;
        }

        var value = state.Value!;
        AvailabilityText = AdditionAvailabilityText.Describe(value, _localizer);
        VersionText = value.Version is null ? string.Empty : _localizer.Get("additions.page.version", value.Version);
        if (!value.IsReady)
        {
            ShowInstallHint = true;
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        IsReady = true;
        Status = _localizer.Get("additions.github.status.ready");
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
    }
}

public sealed record GitHubStateOption(string Value, string Label);

public sealed record GitHubItemRow(string PrimaryText, string MetaText, string BodyPreview);
