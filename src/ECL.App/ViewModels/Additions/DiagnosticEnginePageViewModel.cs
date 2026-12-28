// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Localization;
using Ecl.Diagnostics;
using Ecl.Minecraft.Instances;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「诊断引擎（扩展）」原生页（P1 优先级 3）：通过 <see cref="IAdditionFeatureService"/>
/// 调用隔离宿主中的 <c>ecl.diagnostic-engine</c> 模块；页面不替隔离模块读取知识库数据、
/// 不解析实例目录、不联网、不伪造规则结论。已安装知识库仅在隔离模块获得
/// <c>ecl.additions.data.read</c> 授权后由模块经受控数据接口自行读取，页面只展示其状态摘要。
/// </summary>
public sealed partial class DiagnosticEnginePageViewModel : ObservableObject
{
    public static readonly AdditionId EngineAdditionId = AdditionId.Parse("ecl.diagnostic-engine");
    public static readonly AdditionId KnowledgeBaseAdditionId = AdditionId.Parse("ecl.diagnostic-knowledge-base");
    public const string DataReadCapabilityId = "ecl.additions.data.read";

    private readonly IInstanceService _instances;
    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private bool _canSelfReadKnowledgeBase;

    public DiagnosticEnginePageViewModel(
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

    public ObservableCollection<DiagnosticFindingRow> Findings { get; } = [];

    [ObservableProperty]
    private InstanceChoice? _selectedInstance;

    [ObservableProperty]
    private string _logRelativePath = "logs/latest.log";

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
    private string _knowledgeBaseStatus = string.Empty;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _uncertainty = string.Empty;

    [ObservableProperty]
    private string _warnings = string.Empty;

    public bool HasFindings => Findings.Count > 0;

    public bool ShowNoFindings => !HasFindings;

    public async Task ActivateAsync()
    {
        Findings.Clear();
        RaiseFindingFlags();
        Summary = string.Empty;
        Uncertainty = string.Empty;
        Warnings = string.Empty;
        IsReady = false;
        ShowInstallHint = false;

        Result<AdditionFeatureState> state;
        try
        {
            state = await _additions.GetStateAsync(EngineAdditionId).ConfigureAwait(true);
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
            KnowledgeBaseStatus = _localizer.Get("additions.diagnostic.kb.unavailable");
            return;
        }

        IsReady = true;
        _canSelfReadKnowledgeBase = value.IsCapabilityGranted(DataReadCapabilityId);
        await LoadKnowledgeBaseStatusAsync().ConfigureAwait(true);
        try
        {
            var instances = await _instances.GetInstancesAsync().ConfigureAwait(true);
            Instances.Clear();
            foreach (var instance in instances)
            {
                Instances.Add(new InstanceChoice(instance.Id, $"{instance.Name} · {instance.GameVersion}"));
            }

            SelectedInstance = Instances.FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Status = _localizer.Get("additions.diagnostic.status.failed", exception.Message);
            return;
        }

        Status = Instances.Count == 0
            ? _localizer.Get("settings.noInstances")
            : _localizer.Get("additions.diagnostic.status.ready");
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

        if (string.IsNullOrWhiteSpace(LogRelativePath))
        {
            Status = _localizer.Get("additions.diagnostic.log.empty");
            return;
        }

        IsBusy = true;
        Status = _localizer.Get("additions.diagnostic.status.running");
        try
        {
            // 知识库读取必须由隔离模块通过 ecl.additions.data.read 自行完成；页面不得代替扩展读取后
            // 作为 knowledgeBaseJson 注入，否则撤销该可选能力后仍会得到规则结论、绕过授权边界。
            var payload = JsonSerializer.Serialize(
                new
                {
                    instanceId = SelectedInstance.Id,
                    relativePath = LogRelativePath.Trim().Replace('\\', '/'),
                },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(EngineAdditionId, "analyze", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.diagnostic.status.failed", result.Error?.Message ?? "error");
                Findings.Clear();
                RaiseFindingFlags();
                Summary = string.Empty;
                Uncertainty = string.Empty;
                Warnings = string.Empty;
                return;
            }

            DiagnosticReport? report;
            try
            {
                report = string.IsNullOrWhiteSpace(result.Value)
                    ? null
                    : JsonSerializer.Deserialize<DiagnosticReport>(result.Value!, EclJson.Default);
            }
            catch (JsonException exception)
            {
                Status = _localizer.Get("additions.diagnostic.status.failed", exception.Message);
                return;
            }

            if (report is null)
            {
                Status = _localizer.Get("additions.diagnostic.status.failed", "empty report");
                return;
            }

            ApplyReport(report);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Status = _localizer.Get("additions.diagnostic.status.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadKnowledgeBaseStatusAsync()
    {
        try
        {
            var data = await _additions
                .ReadDataFileAsync(KnowledgeBaseAdditionId, "data/knowledge.json")
                .ConfigureAwait(true);
            if (!data.IsSuccess)
            {
                KnowledgeBaseStatus = _localizer.Get("additions.diagnostic.kb.unavailable");
                return;
            }

            var loaded = KnowledgeBaseLoader.Load(Encoding.UTF8.GetString(data.Value!), "data/knowledge.json");
            KnowledgeBaseStatus = loaded.IsSuccess
                ? _canSelfReadKnowledgeBase
                    ? _localizer.Get(
                        "additions.diagnostic.kb.loaded",
                        loaded.Value!.KnowledgeVersion,
                        loaded.Value.EnabledRuleCount)
                    : _localizer.Get(
                        "additions.diagnostic.kb.capabilityRequired",
                        loaded.Value!.KnowledgeVersion,
                        loaded.Value.EnabledRuleCount)
                : _localizer.Get("additions.diagnostic.kb.unavailable");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            KnowledgeBaseStatus = _localizer.Get("additions.diagnostic.kb.unavailable");
        }
    }

    private void ApplyReport(DiagnosticReport report)
    {
        Findings.Clear();
        foreach (var finding in report.Findings)
        {
            var evidence = finding.Evidence
                .Select(item => _localizer.Get("diagnostics.evidence.line", item.File, item.Line, item.Excerpt))
                .ToArray();
            var hypotheses = finding.Hypotheses
                .Select(hypothesis => $"{hypothesis.Statement}（{ConfidenceText(hypothesis.Confidence)}）")
                .ToArray();
            var missingEvidence = finding.Hypotheses
                .SelectMany(hypothesis => hypothesis.MissingEvidence)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            Findings.Add(new DiagnosticFindingRow(
                finding.Title,
                SeverityText(finding.Severity),
                ConfidenceText(finding.Confidence),
                finding.Category,
                evidence,
                finding.SuggestedActions,
                hypotheses,
                missingEvidence,
                finding.Explanation));
        }

        RaiseFindingFlags();
        Summary = _localizer.Get("diagnostics.summary", report.Findings.Count, ConfidenceText(report.OverallConfidence));
        Uncertainty = report.UncertaintyNote ?? string.Empty;
        Warnings = report.Warnings.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, report.Warnings);
        Status = report.Findings.Count == 0
            ? _localizer.Get("additions.diagnostic.status.noFindings")
            : _localizer.Get("additions.diagnostic.status.completed", report.Findings.Count, ConfidenceText(report.OverallConfidence));
    }

    private void RaiseFindingFlags()
    {
        OnPropertyChanged(nameof(HasFindings));
        OnPropertyChanged(nameof(ShowNoFindings));
    }

    private string ConfidenceText(DiagnosticConfidence confidence) => confidence switch
    {
        DiagnosticConfidence.DirectEvidence => _localizer.Get("diagnostics.confidence.directEvidence"),
        DiagnosticConfidence.HighlyLikely => _localizer.Get("diagnostics.confidence.highlyLikely"),
        _ => _localizer.Get("diagnostics.confidence.undetermined"),
    };

    private string SeverityText(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Critical => _localizer.Get("diagnostics.severity.critical"),
        DiagnosticSeverity.Error => _localizer.Get("diagnostics.severity.error"),
        DiagnosticSeverity.Warning => _localizer.Get("diagnostics.severity.warning"),
        _ => _localizer.Get("diagnostics.severity.info"),
    };
}
