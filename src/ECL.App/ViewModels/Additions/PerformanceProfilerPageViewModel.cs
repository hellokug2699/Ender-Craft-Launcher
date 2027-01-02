// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「性能分析」原生页（P1 优先级 6）。调用隔离的 <c>ecl.performance-profiler</c>
/// 分析实例内导入的 Profile 证据，展示热点、线程与调用树；并在授予可选实时分析能力后，
/// 经宿主受控会话执行真实 JVM 实时采样（当前内建 JFR backend，无需安装 Spark）。
/// </summary>
public sealed partial class PerformanceProfilerPageViewModel : ObservableObject, IInstanceScopedToolPage
{
    public static readonly AdditionId ProfilerAdditionId = AdditionId.Parse("ecl.performance-profiler");
    public const string ProfilerSessionCapabilityId = "ecl.instance.profiler.session";

    private readonly IInstanceService _instances;
    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private string? _liveSessionId;
    private string? _pendingInstanceId;

    public PerformanceProfilerPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _instances = instances;
        _additions = additions;
        _localizer = localizer;
        _availabilityText = localizer.Get("tools.additions.status.loading");
        _status = string.Empty;
    }

    /// <summary>打开设置中心「扩展管理」并定位到本扩展（由 Shell 注入）。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    [RelayCommand]
    private void ManageAdditions() => OpenAdditionsManagement?.Invoke();

    public ObservableCollection<InstanceChoice> Instances { get; } = [];

    public ObservableCollection<ProfilerHotspotRow> Hotspots { get; } = [];

    public ObservableCollection<ProfilerThreadRow> Threads { get; } = [];

    public ObservableCollection<string> CallTreeLines { get; } = [];

    public ObservableCollection<ProfilerLiveBackendRow> LiveBackends { get; } = [];

    [ObservableProperty]
    private InstanceChoice? _selectedInstance;

    [ObservableProperty]
    private string _profileRelativePath = ".ecl/profiler/profile.json";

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
    private string _backendNote = string.Empty;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _note = string.Empty;

    [ObservableProperty]
    private ProfilerLiveBackendRow? _selectedLiveBackend;

    [ObservableProperty]
    private bool _canUseLiveSession;

    [ObservableProperty]
    private bool _isLiveRunning;

    [ObservableProperty]
    private string _liveNote = string.Empty;

    [ObservableProperty]
    private string _liveStatusText = string.Empty;

    [ObservableProperty]
    private string _liveDurationSeconds = "60";

    public bool HasHotspots => Hotspots.Count > 0;

    public bool ShowNoHotspots => !HasHotspots;

    public async Task ActivateAsync()
    {
        ClearAnalysis();
        LiveBackends.Clear();
        SelectedLiveBackend = null;
        CanUseLiveSession = false;
        IsLiveRunning = false;
        LiveNote = string.Empty;
        LiveStatusText = string.Empty;
        _liveSessionId = null;
        IsReady = false;
        ShowInstallHint = false;
        BackendNote = _localizer.Get("additions.profiler.backendNote");

        var state = await AdditionPageAccess.GetStateAsync(_additions, ProfilerAdditionId).ConfigureAwait(true);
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
        try
        {
            var currentId = _pendingInstanceId ?? SelectedInstance?.Id;
            _pendingInstanceId = null;
            var list = await _instances.GetInstancesAsync().ConfigureAwait(true);
            Instances.Clear();
            foreach (var instance in list)
            {
                Instances.Add(new InstanceChoice(instance.Id, $"{instance.Name} · {instance.GameVersion}"));
            }

            SelectedInstance = Instances.FirstOrDefault(i => string.Equals(i.Id, currentId, StringComparison.Ordinal))
                ?? Instances.FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Status = _localizer.Get("additions.profiler.status.failed", exception.Message);
            return;
        }

        Status = Instances.Count == 0
            ? _localizer.Get("settings.noInstances")
            : _localizer.Get("additions.profiler.status.ready");

        CanUseLiveSession = value.IsCapabilityGranted(ProfilerSessionCapabilityId);
        if (!CanUseLiveSession)
        {
            LiveNote = _localizer.Get("additions.profiler.live.permissionRequired");
            return;
        }

        await LoadLiveBackendsAsync().ConfigureAwait(true);
    }

    public void FocusInstance(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        _pendingInstanceId = instanceId;
        var existing = Instances.FirstOrDefault(i => string.Equals(i.Id, instanceId, StringComparison.Ordinal));
        if (existing is not null)
        {
            SelectedInstance = existing;
        }
    }

    private async Task LoadLiveBackendsAsync()
    {
        LiveBackends.Clear();
        SelectedLiveBackend = null;
        var result = await _additions
            .ExecuteCommandAsync(ProfilerAdditionId, "live-backends")
            .ConfigureAwait(true);
        if (!result.IsSuccess)
        {
            LiveNote = _localizer.Get("additions.profiler.live.backendsFailed", result.Error?.Message ?? "error");
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            if (document.RootElement.TryGetProperty("backends", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var id = item.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    LiveBackends.Add(new ProfilerLiveBackendRow(
                        id,
                        item.TryGetProperty("displayName", out var nameElement) ? nameElement.GetString() ?? id : id,
                        item.TryGetProperty("available", out var availableElement) && availableElement.GetBoolean(),
                        item.TryGetProperty("liveCapture", out var liveElement) && liveElement.GetBoolean(),
                        item.TryGetProperty("note", out var noteElement) ? noteElement.GetString() ?? string.Empty : string.Empty));
                }
            }
        }
        catch (JsonException exception)
        {
            LiveNote = _localizer.Get("additions.profiler.live.backendsFailed", exception.Message);
            return;
        }

        SelectedLiveBackend = LiveBackends.FirstOrDefault(item => item.Available) ?? LiveBackends.FirstOrDefault();
        LiveNote = SelectedLiveBackend is null || !SelectedLiveBackend.Available
            ? _localizer.Get("additions.profiler.live.noneAvailable")
            : string.IsNullOrWhiteSpace(SelectedLiveBackend.Note)
                ? _localizer.Get("additions.profiler.live.note")
                : $"{_localizer.Get("additions.profiler.live.note")} {SelectedLiveBackend.Note}";
    }

    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        if (!IsReady)
        {
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        if (SelectedInstance is null)
        {
            Status = _localizer.Get("instances.selectFirst");
            return;
        }

        if (string.IsNullOrWhiteSpace(ProfileRelativePath))
        {
            Status = _localizer.Get("additions.profiler.path.empty");
            return;
        }

        IsBusy = true;
        ClearAnalysis();
        Status = _localizer.Get("additions.profiler.status.running");
        try
        {
            var payload = JsonSerializer.Serialize(
                new
                {
                    instanceId = SelectedInstance.Id,
                    relativePath = ProfileRelativePath.Trim().Replace('\\', '/'),
                    topFrames = 20,
                },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(ProfilerAdditionId, "analyze", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.profiler.status.failed", result.Error?.Message ?? "error");
                return;
            }

            var sampleCount = RenderAnalysis(result.Value ?? string.Empty);
            Status = _localizer.Get("additions.profiler.status.completed", sampleCount);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            Status = _localizer.Get("additions.profiler.status.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task StartLiveAsync()
    {
        if (!IsReady)
        {
            LiveStatusText = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        if (!CanUseLiveSession)
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.permissionRequired");
            return;
        }

        if (IsLiveRunning || !string.IsNullOrWhiteSpace(_liveSessionId))
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.alreadyRunning");
            return;
        }

        if (SelectedInstance is null)
        {
            LiveStatusText = _localizer.Get("instances.selectFirst");
            return;
        }

        if (SelectedLiveBackend is null || !SelectedLiveBackend.Available)
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.noneAvailable");
            return;
        }

        if (!int.TryParse(LiveDurationSeconds?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration) ||
            duration is < 15 or > 300)
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.durationInvalid");
            return;
        }

        IsBusy = true;
        LiveStatusText = _localizer.Get("additions.profiler.live.starting");
        try
        {
            var payload = JsonSerializer.Serialize(
                new
                {
                    instanceId = SelectedInstance.Id,
                    backendId = SelectedLiveBackend.Id,
                    durationSeconds = duration,
                },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(ProfilerAdditionId, "live-start", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                LiveStatusText = _localizer.Get("additions.profiler.live.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            var root = document.RootElement;
            var sessionId = root.TryGetProperty("sessionId", out var sessionElement) ? sessionElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                LiveStatusText = _localizer.Get("additions.profiler.live.failed", "missing sessionId");
                return;
            }

            _liveSessionId = sessionId;
            IsLiveRunning = true;
            LiveStatusText = _localizer.Get("additions.profiler.live.started", sessionId, duration);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task StopLiveAsync()
    {
        if (!IsReady)
        {
            LiveStatusText = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        if (!CanUseLiveSession)
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.permissionRequired");
            return;
        }

        if (string.IsNullOrWhiteSpace(_liveSessionId))
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.noSession");
            return;
        }

        IsBusy = true;
        LiveStatusText = _localizer.Get("additions.profiler.live.stopping");
        try
        {
            var sessionId = _liveSessionId;
            var stop = await _additions
                .ExecuteCommandAsync(
                    ProfilerAdditionId,
                    "live-stop",
                    JsonSerializer.Serialize(new { sessionId }, EclJson.Default))
                .ConfigureAwait(true);
            if (!stop.IsSuccess)
            {
                LiveStatusText = _localizer.Get("additions.profiler.live.failed", stop.Error?.Message ?? "error");
                return;
            }

            var state = string.Empty;
            try
            {
                using var document = JsonDocument.Parse(stop.Value ?? string.Empty);
                state = document.RootElement.TryGetProperty("state", out var stateElement)
                    ? stateElement.GetString() ?? string.Empty
                    : string.Empty;
                if (document.RootElement.TryGetProperty("errorMessage", out var errorElement) &&
                    errorElement.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(errorElement.GetString()))
                {
                    LiveStatusText = _localizer.Get("additions.profiler.live.failed", errorElement.GetString()!);
                    IsLiveRunning = false;
                    return;
                }
            }
            catch (JsonException)
            {
                state = string.Empty;
            }

            if (!string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
            {
                IsLiveRunning = string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);
                LiveStatusText = _localizer.Get("additions.profiler.live.failed", $"state={state}");
                return;
            }

            IsLiveRunning = false;
            LiveStatusText = _localizer.Get("additions.profiler.live.analyzing");
            var analyze = await _additions
                .ExecuteCommandAsync(
                    ProfilerAdditionId,
                    "live-analyze",
                    JsonSerializer.Serialize(new { sessionId, topFrames = 20 }, EclJson.Default))
                .ConfigureAwait(true);
            if (!analyze.IsSuccess)
            {
                LiveStatusText = _localizer.Get("additions.profiler.live.failed", analyze.Error?.Message ?? "error");
                return;
            }

            var sampleCount = RenderAnalysis(analyze.Value ?? string.Empty);
            LiveStatusText = _localizer.Get("additions.profiler.live.completed", sampleCount);
            Status = _localizer.Get("additions.profiler.status.completed", sampleCount);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshLiveAsync()
    {
        if (!IsReady || !CanUseLiveSession)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_liveSessionId))
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.noSession");
            return;
        }

        try
        {
            var status = await _additions
                .ExecuteCommandAsync(
                    ProfilerAdditionId,
                    "live-status",
                    JsonSerializer.Serialize(new { sessionId = _liveSessionId }, EclJson.Default))
                .ConfigureAwait(true);
            if (!status.IsSuccess)
            {
                LiveStatusText = _localizer.Get("additions.profiler.live.failed", status.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(status.Value ?? string.Empty);
            var state = document.RootElement.TryGetProperty("state", out var stateElement)
                ? stateElement.GetString() ?? "unknown"
                : "unknown";
            IsLiveRunning = string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);
            LiveStatusText = _localizer.Get("additions.profiler.live.state", state);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        {
            LiveStatusText = _localizer.Get("additions.profiler.live.failed", exception.Message);
        }
    }

    private int RenderAnalysis(string payload)
    {
        ClearAnalysis();
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var sampleCount = root.GetProperty("sampleCount").GetInt32();
        string summary;
        if (root.TryGetProperty("mspt", out var mspt) && mspt.ValueKind == JsonValueKind.Object)
        {
            var average = mspt.GetProperty("average").GetDouble();
            var maximum = mspt.GetProperty("maximum").GetDouble();
            summary = _localizer.Get("additions.profiler.summary.withMspt", sampleCount, average, maximum);
        }
        else
        {
            summary = _localizer.Get("additions.profiler.summary", sampleCount);
        }

        Summary = summary;
        Note = root.TryGetProperty("note", out var note) ? note.GetString() ?? string.Empty : string.Empty;
        foreach (var item in root.GetProperty("hotspots").EnumerateArray())
        {
            Hotspots.Add(new ProfilerHotspotRow(
                item.GetProperty("frame").GetString() ?? string.Empty,
                _localizer.Get("additions.profiler.hotspot.total", item.GetProperty("totalPercent").GetDouble(), item.GetProperty("totalSamples").GetInt32()),
                _localizer.Get("additions.profiler.hotspot.self", item.GetProperty("selfPercent").GetDouble(), item.GetProperty("selfSamples").GetInt32())));
        }

        foreach (var item in root.GetProperty("threads").EnumerateArray())
        {
            Threads.Add(new ProfilerThreadRow(
                item.GetProperty("name").GetString() ?? string.Empty,
                _localizer.Get("additions.profiler.thread.line", item.GetProperty("samples").GetInt32(), item.GetProperty("percent").GetDouble()),
                item.GetProperty("topFrame").GetString() ?? string.Empty));
        }

        AppendTree(root.GetProperty("callTree"), 0);
        RaiseFlags();
        return sampleCount;
    }

    private void ClearAnalysis()
    {
        Hotspots.Clear();
        Threads.Clear();
        CallTreeLines.Clear();
        Summary = string.Empty;
        Note = string.Empty;
        RaiseFlags();
    }

    private void AppendTree(JsonElement nodes, int depth)
    {
        if (depth > 8 || CallTreeLines.Count >= 120)
        {
            return;
        }

        foreach (var node in nodes.EnumerateArray())
        {
            if (CallTreeLines.Count >= 120)
            {
                return;
            }

            var frame = node.GetProperty("frame").GetString() ?? string.Empty;
            var samples = node.GetProperty("samples").GetInt32();
            CallTreeLines.Add($"{new string(' ', depth * 2)}{frame} · {samples}");
            if (node.TryGetProperty("children", out var children))
            {
                AppendTree(children, depth + 1);
            }
        }
    }

    private void RaiseFlags()
    {
        OnPropertyChanged(nameof(HasHotspots));
        OnPropertyChanged(nameof(ShowNoHotspots));
    }
}

public sealed record ProfilerHotspotRow(string Frame, string TotalText, string SelfText);

public sealed record ProfilerThreadRow(string Name, string SamplesText, string TopFrame);

public sealed record ProfilerLiveBackendRow(
    string Id,
    string DisplayName,
    bool Available,
    bool LiveCapture,
    string Note)
{
    public string Label => $"{DisplayName} · {Id}";

    public override string ToString() => Label;
}
