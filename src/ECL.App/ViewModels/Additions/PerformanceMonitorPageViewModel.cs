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
using Ecl.Minecraft.Performance;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「性能监控」原生页（P1 优先级 5）：通过隔离宿主中的 <c>ecl.performance-monitor</c>
/// 模块读取实例 <c>.ecl/telemetry/tick.jsonl</c> 并展示逐条健康阶段评估；
/// 缺失/不可读 telemetry 明确显示失败，不伪造 TPS/MSPT，也不把“进程存在”当作健康。
/// </summary>
public sealed partial class PerformanceMonitorPageViewModel : ObservableObject, IInstanceScopedToolPage
{
    public static readonly AdditionId MonitorAdditionId = AdditionId.Parse("ecl.performance-monitor");

    private readonly IInstanceService _instances;
    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private readonly IGameTickTelemetryCollector? _tickCollector;
    private string? _pendingInstanceId;

    public PerformanceMonitorPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer,
        IGameTickTelemetryCollector? tickCollector = null)
    {
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _instances = instances;
        _additions = additions;
        _localizer = localizer;
        _tickCollector = tickCollector;
        _availabilityText = localizer.Get("tools.additions.status.loading");
        _status = string.Empty;
        _tickStatus = string.Empty;
    }

    /// <summary>打开设置中心「扩展管理」并定位到本扩展（由 Shell 注入）。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    [RelayCommand]
    private void ManageAdditions() => OpenAdditionsManagement?.Invoke();

    public ObservableCollection<InstanceChoice> Instances { get; } = [];

    public ObservableCollection<PerformanceAssessmentRow> Assessments { get; } = [];

    [ObservableProperty]
    private InstanceChoice? _selectedInstance;

    [ObservableProperty]
    private string _telemetryRelativePath = ".ecl/telemetry/tick.jsonl";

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
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _warning = string.Empty;

    [ObservableProperty]
    private string _emptyText = string.Empty;

    [ObservableProperty]
    private string _tickStatus = string.Empty;

    public bool CanCollectTicks => _tickCollector is not null;

    public bool HasAssessments => Assessments.Count > 0;

    public bool ShowNoAssessments => !HasAssessments;

    public async Task ActivateAsync()
    {
        Assessments.Clear();
        RaiseAssessmentFlags();
        Summary = string.Empty;
        Warning = string.Empty;
        EmptyText = string.Empty;
        TickStatus = string.Empty;
        IsReady = false;
        ShowInstallHint = false;

        Result<AdditionFeatureState> state;
        try
        {
            state = await _additions.GetStateAsync(MonitorAdditionId).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            state = Result<AdditionFeatureState>.Fail("additions.state_unreadable", exception.Message);
        }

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
            var instances = await _instances.GetInstancesAsync().ConfigureAwait(true);
            Instances.Clear();
            foreach (var instance in instances)
            {
                Instances.Add(new InstanceChoice(instance.Id, $"{instance.Name} · {instance.GameVersion}"));
            }

            SelectedInstance = Instances.FirstOrDefault(i => string.Equals(i.Id, currentId, StringComparison.Ordinal))
                ?? Instances.FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Status = _localizer.Get("additions.performance.status.failed", exception.Message);
            return;
        }

        Status = Instances.Count == 0
            ? _localizer.Get("settings.noInstances")
            : _localizer.Get("additions.performance.status.ready");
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

    [RelayCommand]
    private async Task AssessAsync()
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

        if (string.IsNullOrWhiteSpace(TelemetryRelativePath))
        {
            Status = _localizer.Get("additions.performance.path.empty");
            return;
        }

        IsBusy = true;
        Status = _localizer.Get("additions.performance.status.running");
        Summary = string.Empty;
        Warning = string.Empty;
        Assessments.Clear();
        RaiseAssessmentFlags();
        try
        {
            var payload = JsonSerializer.Serialize(
                new
                {
                    instanceId = SelectedInstance.Id,
                    relativePath = TelemetryRelativePath.Trim().Replace('\\', '/'),
                },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(MonitorAdditionId, "telemetry", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.performance.status.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            var root = document.RootElement;
            var sampleCount = root.TryGetProperty("sampleCount", out var countElement) && countElement.TryGetInt32(out var count)
                ? count
                : 0;
            var finalPhase = root.TryGetProperty("finalPhase", out var phaseElement) ? phaseElement.GetString() ?? "undetermined" : "undetermined";
            Warning = root.TryGetProperty("warning", out var warningElement)
                ? _localizer.Get("additions.performance.warning", warningElement.GetString() ?? string.Empty)
                : string.Empty;
            if (root.TryGetProperty("assessments", out var assessments) && assessments.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in assessments.EnumerateArray())
                {
                    var phase = item.TryGetProperty("phase", out var itemPhase) ? itemPhase.GetString() ?? "undetermined" : "undetermined";
                    var reason = item.TryGetProperty("reason", out var reasonElement) ? reasonElement.GetString() ?? string.Empty : string.Empty;
                    var evidence = item.TryGetProperty("evidence", out var evidenceElement) && evidenceElement.ValueKind == JsonValueKind.Array
                        ? string.Join("；", evidenceElement.EnumerateArray().Select(entry => entry.GetString()).Where(entry => !string.IsNullOrWhiteSpace(entry)))
                        : string.Empty;
                    var requiresAttention = item.TryGetProperty("requiresAttention", out var attentionElement) && attentionElement.ValueKind == JsonValueKind.True;
                    Assessments.Add(new PerformanceAssessmentRow(
                        PhaseText(phase),
                        reason,
                        evidence,
                        requiresAttention
                            ? _localizer.Get("additions.performance.attention")
                            : _localizer.Get("additions.performance.noAttention")));
                }
            }

            var finalPhaseText = PhaseText(finalPhase);
            Summary = _localizer.Get("additions.performance.summary", finalPhaseText, sampleCount);
            Status = _localizer.Get("additions.performance.status.completed", finalPhaseText, sampleCount);
            EmptyText = _localizer.Get("additions.performance.assessments.empty");
            RaiseAssessmentFlags();
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException)
        {
            Status = _localizer.Get("additions.performance.status.failed", exception.Message);
            Assessments.Clear();
            RaiseAssessmentFlags();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CollectTicksAsync()
    {
        if (!IsReady)
        {
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        if (_tickCollector is null)
        {
            TickStatus = _localizer.Get("additions.performance.ticks.unavailable");
            return;
        }

        if (SelectedInstance is null)
        {
            Status = _localizer.Get("instances.selectFirst");
            return;
        }

        IsBusy = true;
        TickStatus = _localizer.Get("additions.performance.ticks.running");
        try
        {
            var result = await _tickCollector.CollectAsync(SelectedInstance.Id, 5).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                TickStatus = _localizer.Get("additions.performance.ticks.failed", result.Error?.Message ?? "error");
                return;
            }

            var value = result.Value!;
            var culture = _localizer.Culture;
            TickStatus = _localizer.Get(
                "additions.performance.ticks.completed",
                value.Samples,
                (value.AverageMspt ?? 0).ToString("0.00", culture),
                (value.AverageTps ?? 0).ToString("0.00", culture),
                value.RelativePath,
                value.Source);
        }
        catch (OperationCanceledException)
        {
            TickStatus = _localizer.Get("additions.performance.ticks.failed", "cancelled");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            TickStatus = _localizer.Get("additions.performance.ticks.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RaiseAssessmentFlags()
    {
        OnPropertyChanged(nameof(HasAssessments));
        OnPropertyChanged(nameof(ShowNoAssessments));
    }

    private string PhaseText(string phase) => phase switch
    {
        "notStarted" => _localizer.Get("additions.performance.phase.notStarted"),
        "starting" => _localizer.Get("additions.performance.phase.starting"),
        "running" => _localizer.Get("additions.performance.phase.running"),
        "degraded" => _localizer.Get("additions.performance.phase.degraded"),
        "stalled" => _localizer.Get("additions.performance.phase.stalled"),
        "suspectedHang" => _localizer.Get("additions.performance.phase.suspectedHang"),
        "exited" => _localizer.Get("additions.performance.phase.exited"),
        _ => phase,
    };
}

public sealed record PerformanceAssessmentRow(
    string PhaseText,
    string Reason,
    string EvidenceText,
    string AttentionText)
{
    public bool HasEvidence => !string.IsNullOrWhiteSpace(EvidenceText);
}
