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
using Ecl.Minecraft.Instances;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「性能分析」原生页（P1 优先级 6）。调用隔离的 <c>ecl.performance-profiler</c>
/// 分析实例内导入的 Profile 证据，展示热点、线程与调用树；未集成的实时 backend 如实标注不可用。
/// </summary>
public sealed partial class PerformanceProfilerPageViewModel : ObservableObject
{
    public static readonly AdditionId ProfilerAdditionId = AdditionId.Parse("ecl.performance-profiler");

    private readonly IInstanceService _instances;
    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;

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

    public ObservableCollection<InstanceChoice> Instances { get; } = [];

    public ObservableCollection<ProfilerHotspotRow> Hotspots { get; } = [];

    public ObservableCollection<ProfilerThreadRow> Threads { get; } = [];

    public ObservableCollection<string> CallTreeLines { get; } = [];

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

    public bool HasHotspots => Hotspots.Count > 0;

    public bool ShowNoHotspots => !HasHotspots;

    public async Task ActivateAsync()
    {
        Hotspots.Clear();
        Threads.Clear();
        CallTreeLines.Clear();
        RaiseFlags();
        Summary = string.Empty;
        Note = string.Empty;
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
            var list = await _instances.GetInstancesAsync().ConfigureAwait(true);
            Instances.Clear();
            foreach (var instance in list)
            {
                Instances.Add(new InstanceChoice(instance.Id, $"{instance.Name} · {instance.GameVersion}"));
            }

            SelectedInstance = Instances.FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Status = _localizer.Get("additions.profiler.status.failed", exception.Message);
            return;
        }

        Status = Instances.Count == 0
            ? _localizer.Get("settings.noInstances")
            : _localizer.Get("additions.profiler.status.ready");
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
        Hotspots.Clear();
        Threads.Clear();
        CallTreeLines.Clear();
        Summary = string.Empty;
        Note = string.Empty;
        RaiseFlags();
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

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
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
            Status = _localizer.Get("additions.profiler.status.completed", sampleCount);
            RaiseFlags();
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
