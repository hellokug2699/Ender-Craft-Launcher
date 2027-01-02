// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Diagnostics;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「诊断知识库」原生页（P1 优先级 4）：只读取已安装 Data Addition 的
/// <c>data/knowledge.json</c> 并经 <see cref="KnowledgeBaseLoader"/> 校验后展示版本、规则与来源；
/// 数据损坏、未安装或已禁用时明确说明，不展示过期/猜测规则。
/// </summary>
public sealed partial class KnowledgeBasePageViewModel : ObservableObject
{
    public static readonly AdditionId DataAdditionId = AdditionId.Parse("ecl.diagnostic-knowledge-base");

    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;

    public KnowledgeBasePageViewModel(IAdditionFeatureService additions, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _additions = additions;
        _localizer = localizer;
        _availabilityText = localizer.Get("tools.additions.status.loading");
        _status = string.Empty;
    }

    /// <summary>打开设置中心「扩展管理」并定位到本扩展（由 Shell 注入）。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    [RelayCommand]
    private void ManageAdditions() => OpenAdditionsManagement?.Invoke();

    public ObservableCollection<KnowledgeRuleRow> Rules { get; } = [];

    public ObservableCollection<KnowledgeSourceRow> Sources { get; } = [];

    [ObservableProperty]
    private bool _isReady;

    [ObservableProperty]
    private bool _showInstallHint;

    [ObservableProperty]
    private string _availabilityText;

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private string _publishedText = string.Empty;

    [ObservableProperty]
    private string _ruleCountText = string.Empty;

    [ObservableProperty]
    private string _status;

    public bool HasRules => Rules.Count > 0;

    public bool ShowNoRules => !HasRules;

    public bool HasSources => Sources.Count > 0;

    public async Task ActivateAsync()
    {
        Rules.Clear();
        Sources.Clear();
        RaiseCollectionFlags();
        IsReady = false;
        ShowInstallHint = false;
        VersionText = string.Empty;
        PublishedText = string.Empty;
        RuleCountText = string.Empty;

        Result<AdditionFeatureState> state;
        try
        {
            state = await _additions.GetStateAsync(DataAdditionId).ConfigureAwait(true);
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
        if (!value.IsReady)
        {
            ShowInstallHint = true;
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        var data = await _additions
            .ReadDataFileAsync(DataAdditionId, "data/knowledge.json")
            .ConfigureAwait(true);
        if (!data.IsSuccess)
        {
            Status = _localizer.Get("additions.knowledge.status.failed", data.Error?.Message ?? "error");
            return;
        }

        var loaded = KnowledgeBaseLoader.Load(Encoding.UTF8.GetString(data.Value!), "data/knowledge.json");
        if (!loaded.IsSuccess)
        {
            Status = _localizer.Get("additions.knowledge.status.failed", loaded.Error?.Message ?? "error");
            return;
        }

        var knowledge = loaded.Value!;
        IsReady = true;
        VersionText = _localizer.Get("additions.knowledge.version", knowledge.KnowledgeVersion);
        PublishedText = _localizer.Get("additions.knowledge.published", knowledge.PublishedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", _localizer.Culture));
        RuleCountText = _localizer.Get("additions.knowledge.ruleCount", knowledge.Rules.Count, knowledge.EnabledRuleCount);
        foreach (var rule in knowledge.Rules)
        {
            Rules.Add(new KnowledgeRuleRow(
                rule.Id,
                rule.Title,
                SeverityText(rule.Severity),
                ConfidenceText(rule.Confidence),
                rule.Category,
                rule.Disabled
                    ? _localizer.Get("additions.knowledge.rule.disabled")
                    : _localizer.Get("additions.knowledge.rule.enabled"),
                rule.Explanation,
                rule.SuggestedActions));
        }

        foreach (var source in knowledge.Sources)
        {
            Sources.Add(new KnowledgeSourceRow(
                source.Title,
                _localizer.Get("additions.knowledge.source", source.Id, source.Publisher ?? string.Empty)));
        }

        RaiseCollectionFlags();
        Status = _localizer.Get("additions.knowledge.status.ready", knowledge.KnowledgeVersion);
    }

    private void RaiseCollectionFlags()
    {
        OnPropertyChanged(nameof(HasRules));
        OnPropertyChanged(nameof(ShowNoRules));
        OnPropertyChanged(nameof(HasSources));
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

public sealed record KnowledgeRuleRow(
    string Id,
    string Title,
    string SeverityText,
    string ConfidenceText,
    string Category,
    string StateText,
    string Explanation,
    IReadOnlyList<string> SuggestedActions)
{
    public bool HasActions => SuggestedActions.Count > 0;

    public string ActionsText => string.Join(" / ", SuggestedActions);
}

public sealed record KnowledgeSourceRow(string Title, string SourceText);
