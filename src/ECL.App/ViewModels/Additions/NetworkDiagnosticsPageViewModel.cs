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
using Ecl.Minecraft.Network;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「网络诊断」原生页（P1 优先级 7）：通过隔离模块经宿主 HTTPS 网关探测清单声明的来源；
/// 仅做轻量 HEAD 探测，不附加凭据、不主动测速、不上传结果，并支持查看/清除本地历史。
/// </summary>
public sealed partial class NetworkDiagnosticsPageViewModel : ObservableObject
{
    public static readonly AdditionId NetworkAdditionId = AdditionId.Parse("ecl.network-diagnostics");

    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private readonly INetworkDiagnosticsService? _nativeDiagnostics;
    private NetworkPath? _currentPath;
    private bool _comparisonAttempted;

    public NetworkDiagnosticsPageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer,
        INetworkDiagnosticsService? nativeDiagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _additions = additions;
        _localizer = localizer;
        _nativeDiagnostics = nativeDiagnostics;
        _availabilityText = localizer.Get("tools.additions.status.loading");
        _status = string.Empty;
        _nativeStatus = string.Empty;
    }

    /// <summary>打开设置中心「扩展管理」并定位到本扩展（由 Shell 注入）。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    [RelayCommand]
    private void ManageAdditions() => OpenAdditionsManagement?.Invoke();

    public ObservableCollection<NetworkTargetOption> Targets { get; } = [];

    public ObservableCollection<NetworkProbeRow> Results { get; } = [];

    public ObservableCollection<NetworkNativeStageRow> NativeResults { get; } = [];

    public ObservableCollection<NetworkNativeStageRow> DirectResults { get; } = [];

    public ObservableCollection<NetworkPathComparisonRow> ComparisonRows { get; } = [];

    public ObservableCollection<string> History { get; } = [];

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
    private string _status;

    [ObservableProperty]
    private string _pathNote = string.Empty;

    [ObservableProperty]
    private string _privacyNote = string.Empty;

    [ObservableProperty]
    private string _nativeStatus = string.Empty;

    [ObservableProperty]
    private string _nativeNote = string.Empty;

    [ObservableProperty]
    private bool _compareDirect;

    [ObservableProperty]
    private string _currentPathNote = string.Empty;

    [ObservableProperty]
    private bool _canComparePaths;

    public bool HasResults => Results.Count > 0;

    public bool ShowNoResults => !HasResults;

    public bool HasNativeResults => NativeResults.Count > 0;

    public bool ShowNoNativeResults => !HasNativeResults;

    public bool HasDirectResults => DirectResults.Count > 0;

    public bool ShowNoDirectResults => !HasDirectResults;

    public bool HasComparisonRows => ComparisonRows.Count > 0;

    /// <summary>
    /// 仅当用户明确发起路径对比（含进行中与失败状态）或已有原生结果时显示原生分阶段/对比区；
    /// 未勾选对比或直连模式下不保留空区块与诱导性说明。
    /// </summary>
    public bool ShowNativeStages =>
        _comparisonAttempted || HasNativeResults || HasDirectResults || HasComparisonRows;

    public bool HasHistory => History.Count > 0;

    public bool ShowNoHistory => !HasHistory;

    public async Task ActivateAsync()
    {
        Results.Clear();
        NativeResults.Clear();
        DirectResults.Clear();
        ComparisonRows.Clear();
        History.Clear();
        Targets.Clear();
        _comparisonAttempted = false;
        RaiseFlags();
        IsReady = false;
        ShowInstallHint = false;
        PathNote = string.Empty;
        PrivacyNote = string.Empty;
        NativeStatus = string.Empty;
        NativeNote = _nativeDiagnostics is null ? string.Empty : _localizer.Get("additions.network.native.note");
        CompareDirect = false;
        CanComparePaths = false;
        CurrentPathNote = string.Empty;
        _currentPath = null;

        var state = await AdditionPageAccess.GetStateAsync(_additions, NetworkAdditionId).ConfigureAwait(true);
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
        var targets = await _additions.ExecuteCommandAsync(NetworkAdditionId, "targets").ConfigureAwait(true);
        if (!targets.IsSuccess)
        {
            Status = _localizer.Get("additions.network.status.failed", targets.Error?.Message ?? "error");
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(targets.Value ?? string.Empty);
            foreach (var item in document.RootElement.GetProperty("targets").EnumerateArray())
            {
                Targets.Add(new NetworkTargetOption(
                    item.GetProperty("id").GetString() ?? string.Empty,
                    item.GetProperty("displayName").GetString() ?? string.Empty,
                    item.GetProperty("host").GetString() ?? string.Empty,
                    item.GetProperty("origin").GetString() ?? string.Empty,
                    item.GetProperty("category").GetString() ?? string.Empty));
            }
        }
        catch (JsonException exception)
        {
            Status = _localizer.Get("additions.network.status.failed", exception.Message);
            return;
        }

        if (_nativeDiagnostics is not null)
        {
            _currentPath = _nativeDiagnostics.ResolveCurrentPath();
            CanComparePaths = !_currentPath.IsDirect;
            CurrentPathNote = _localizer.Get("additions.network.currentPath", _currentPath.DisplayName);
            NativeNote = _currentPath.IsDirect
                ? _localizer.Get("additions.network.native.directOnly")
                : _localizer.Get("additions.network.native.note", _currentPath.DisplayName);
        }

        await RefreshHistoryCoreAsync(showErrors: false).ConfigureAwait(true);
        Status = _localizer.Get("additions.network.status.ready");
    }

    [RelayCommand]
    private async Task ProbeAsync()
    {
        if (!IsReady)
        {
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        var selected = Targets.Where(target => target.IsSelected).Select(target => target.Id).ToArray();
        if (selected.Length == 0)
        {
            Status = _localizer.Get("additions.network.targets.noneSelected");
            return;
        }

        IsBusy = true;
        Results.Clear();
        NativeResults.Clear();
        DirectResults.Clear();
        ComparisonRows.Clear();
        _comparisonAttempted = false;
        RaiseFlags();
        NativeStatus = string.Empty;
        Status = _localizer.Get("additions.network.status.running");
        try
        {
            var payload = JsonSerializer.Serialize(new { targetIds = selected, timeoutSeconds = 8 }, EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(NetworkAdditionId, "probe", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.network.status.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            var root = document.RootElement;
            PathNote = root.GetProperty("path").GetProperty("label").GetString() ?? string.Empty;
            PrivacyNote = root.GetProperty("privacyNote").GetString() ?? string.Empty;
            foreach (var item in root.GetProperty("results").EnumerateArray())
            {
                var stages = item.GetProperty("stages").EnumerateArray()
                    .Select(stage =>
                    {
                        var name = stage.GetProperty("stage").GetString() ?? string.Empty;
                        var stateText = stage.GetProperty("status").GetString() ?? string.Empty;
                        var detail = stage.TryGetProperty("detail", out var detailElement) ? detailElement.GetString() : null;
                        return string.IsNullOrWhiteSpace(detail) ? $"{name}: {stateText}" : $"{name}: {stateText} ({detail})";
                    });
                var statusCode = item.TryGetProperty("statusCode", out var codeElement) && codeElement.ValueKind == JsonValueKind.Number
                    ? codeElement.GetInt32()
                    : (int?)null;
                var latency = item.TryGetProperty("latencyMs", out var latencyElement) && latencyElement.ValueKind == JsonValueKind.Number
                    ? latencyElement.GetDouble()
                    : (double?)null;
                Results.Add(new NetworkProbeRow(
                    item.GetProperty("displayName").GetString() ?? string.Empty,
                    item.GetProperty("host").GetString() ?? string.Empty,
                    item.GetProperty("reachedApplication").GetBoolean()
                        ? _localizer.Get("additions.network.reached.yes", statusCode?.ToString() ?? "-")
                        : _localizer.Get("additions.network.reached.no"),
                    latency is null ? string.Empty : _localizer.Get("additions.network.latency", latency.Value),
                    item.GetProperty("summary").GetString() ?? string.Empty,
                    string.Join(" · ", stages)));
            }

            Status = _localizer.Get("additions.network.status.completed", Results.Count);
            RaiseFlags();
            await RefreshHistoryCoreAsync(showErrors: false).ConfigureAwait(true);
            if (_nativeDiagnostics is not null)
            {
                if (CompareDirect && CanComparePaths && _currentPath is not null)
                {
                    await PopulateNativeComparisonAsync(selected).ConfigureAwait(true);
                }
                else
                {
                    NativeStatus = _currentPath?.IsDirect == true
                        ? _localizer.Get("additions.network.native.directOnly")
                        : _localizer.Get("additions.network.native.notRequested");
                    NativeNote = _localizer.Get("additions.network.native.notRunNote");
                }
            }
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            Status = _localizer.Get("additions.network.status.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task PopulateNativeComparisonAsync(IReadOnlyList<string> targetIds)
    {
        NativeResults.Clear();
        DirectResults.Clear();
        ComparisonRows.Clear();
        _comparisonAttempted = true;
        RaiseFlags();
        NativeStatus = _localizer.Get("additions.network.native.running");
        NativeNote = _currentPath is null
            ? _localizer.Get("additions.network.native.note", string.Empty)
            : _localizer.Get("additions.network.native.note", _currentPath.DisplayName);
        try
        {
            var comparison = await _nativeDiagnostics!
                .CompareAsync(targetIds, new NetworkProbeOptions(TimeSpan.FromSeconds(4)))
                .ConfigureAwait(true);
            if (!comparison.IsSuccess)
            {
                NativeStatus = _localizer.Get("additions.network.native.failed", comparison.Error?.Message ?? "error");
                NativeNote = _localizer.Get("additions.network.native.failedNote");
                return;
            }

            var value = comparison.Value!;
            foreach (var item in value.Current.Results)
            {
                NativeResults.Add(BuildNativeRow(item));
            }

            foreach (var item in value.Direct.Results)
            {
                DirectResults.Add(BuildNativeRow(item));
            }

            foreach (var pair in value.Targets)
            {
                ComparisonRows.Add(new NetworkPathComparisonRow(
                    pair.DisplayName,
                    pair.Host,
                    FormatOutcome(pair.Current),
                    FormatOutcome(pair.Direct),
                    FormatDelta(pair.Current, pair.Direct)));
            }

            NativeStatus = _localizer.Get("additions.network.native.completed", value.Targets.Count);
            NativeNote = _localizer.Get("additions.network.native.compareDoneNote", value.CurrentPath.DisplayName);
        }
        catch (OperationCanceledException)
        {
            NativeStatus = _localizer.Get("additions.network.native.failed", "cancelled");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            NativeStatus = _localizer.Get("additions.network.native.failed", exception.Message);
        }
        finally
        {
            RaiseFlags();
        }
    }

    private NetworkNativeStageRow BuildNativeRow(NetworkTargetResult item)
    {
        var stages = string.Join(
            " · ",
            item.Stages.Select(stage =>
            {
                var status = stage.Status.ToString().ToLowerInvariant();
                var milliseconds = stage.Milliseconds is { } value
                    ? $" ({value.ToString("0.0", _localizer.Culture)} ms)"
                    : string.Empty;
                var detail = string.IsNullOrWhiteSpace(stage.Detail) ? string.Empty : $" [{stage.Detail}]";
                return $"{stage.Stage}: {status}{milliseconds}{detail}";
            }));
        var outcome = item.ReachedApplication
            ? _localizer.Get("additions.network.native.reached", item.HttpStatusCode?.ToString() ?? "-")
            : _localizer.Get("additions.network.native.notReached");
        return new NetworkNativeStageRow(
            item.DisplayName,
            item.Host,
            _localizer.Get("additions.network.native.path", item.Path.DisplayName),
            outcome,
            item.Summary ?? string.Empty,
            stages);
    }

    private string FormatOutcome(NetworkTargetResult item)
    {
        var outcome = item.ReachedApplication
            ? _localizer.Get("additions.network.native.reached", item.HttpStatusCode?.ToString() ?? "-")
            : _localizer.Get("additions.network.native.notReached");
        return item.TotalMilliseconds is { } total
            ? $"{outcome} · {total.ToString("0.0", _localizer.Culture)} ms"
            : outcome;
    }

    private string FormatDelta(NetworkTargetResult current, NetworkTargetResult direct)
    {
        if (current.TotalMilliseconds is not { } currentTotal || direct.TotalMilliseconds is not { } directTotal)
        {
            return _localizer.Get("additions.network.compare.noDelta");
        }

        var delta = (currentTotal - directTotal).ToString("+0.0;-0.0;0.0", _localizer.Culture);
        return _localizer.Get("additions.network.compare.delta", delta);
    }

    [RelayCommand]
    private async Task RefreshHistoryAsync()
    {
        await RefreshHistoryCoreAsync(showErrors: true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        if (!IsReady)
        {
            return;
        }

        var result = await _additions.ExecuteCommandAsync(NetworkAdditionId, "clear-history").ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            Status = _localizer.Get("additions.network.history.unavailable", result.Error?.Message ?? "error");
            return;
        }

        History.Clear();
        RaiseFlags();
        Status = _localizer.Get("additions.network.history.cleared");
    }

    private async Task RefreshHistoryCoreAsync(bool showErrors)
    {
        History.Clear();
        var history = await _additions.ExecuteCommandAsync(NetworkAdditionId, "history").ConfigureAwait(true);
        if (!history.IsSuccess)
        {
            RaiseFlags();
            if (showErrors)
            {
                Status = _localizer.Get("additions.network.history.unavailable", history.Error?.Message ?? "error");
            }

            return;
        }

        try
        {
            using var document = JsonDocument.Parse(history.Value ?? string.Empty);
            foreach (var entry in document.RootElement.GetProperty("entries").EnumerateArray())
            {
                var started = entry.TryGetProperty("startedAt", out var startedElement) &&
                              startedElement.TryGetDateTimeOffset(out var startedValue)
                    ? startedValue.ToLocalTime().ToString("yyyy-MM-dd HH:mm", _localizer.Culture)
                    : "?";
                var resultCount = entry.TryGetProperty("results", out var resultsElement) && resultsElement.ValueKind == JsonValueKind.Array
                    ? resultsElement.GetArrayLength()
                    : 0;
                History.Add(_localizer.Get("additions.network.history.entry", started, resultCount));
            }
        }
        catch (JsonException)
        {
            if (showErrors)
            {
                Status = _localizer.Get("additions.network.history.unavailable", "invalid history");
            }
        }

        RaiseFlags();
    }

    private void RaiseFlags()
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ShowNoResults));
        OnPropertyChanged(nameof(HasNativeResults));
        OnPropertyChanged(nameof(ShowNoNativeResults));
        OnPropertyChanged(nameof(HasDirectResults));
        OnPropertyChanged(nameof(ShowNoDirectResults));
        OnPropertyChanged(nameof(HasComparisonRows));
        OnPropertyChanged(nameof(ShowNativeStages));
        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(ShowNoHistory));
    }
}

public sealed partial class NetworkTargetOption : ObservableObject
{
    public NetworkTargetOption(string id, string displayName, string host, string origin, string category)
    {
        Id = id;
        DisplayName = displayName;
        Host = host;
        Origin = origin;
        Category = category;
    }

    public string Id { get; }

    public string DisplayName { get; }

    public string Host { get; }

    public string Origin { get; }

    public string Category { get; }

    public string Label => $"{DisplayName} · {Host}";

    [ObservableProperty]
    private bool _isSelected = true;
}

public sealed record NetworkProbeRow(
    string DisplayName,
    string Host,
    string OutcomeText,
    string LatencyText,
    string Summary,
    string StagesText);

public sealed record NetworkNativeStageRow(
    string DisplayName,
    string Host,
    string PathText,
    string OutcomeText,
    string Summary,
    string StagesText);

public sealed record NetworkPathComparisonRow(
    string DisplayName,
    string Host,
    string CurrentText,
    string DirectText,
    string DeltaText);
