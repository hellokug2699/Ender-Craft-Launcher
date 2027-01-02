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
using Ecl.Sessions;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「诊断引擎（扩展）」原生页（P1 优先级 3）：通过 <see cref="IAdditionFeatureService"/>
/// 调用隔离宿主中的 <c>ecl.diagnostic-engine</c> 模块；页面不替隔离模块读取知识库、会话日志正文
/// 或实例文件正文，只提交会话/来源标识或相对路径，由隔离模块在获得对应能力授权后经受控 API 自行读取。
/// 日志来源支持 ECL 会话日志（默认优先，展示隔离方式与归属置信度）与兼容的实例文件模式。
/// </summary>
public sealed partial class DiagnosticEnginePageViewModel : ObservableObject, IInstanceScopedToolPage
{
    public static readonly AdditionId EngineAdditionId = AdditionId.Parse("ecl.diagnostic-engine");
    public static readonly AdditionId KnowledgeBaseAdditionId = AdditionId.Parse("ecl.diagnostic-knowledge-base");
    public const string DataReadCapabilityId = "ecl.additions.data.read";
    public const string LogSessionReadCapabilityId = "ecl.instance.log-session.read";

    public const string InputModeSession = "session";
    public const string InputModeInstanceFile = "instance-file";

    public const string SourceGameLog = "game_log";
    public const string SourceStdout = "stdout";
    public const string SourceStderr = "stderr";
    public const string SourceSharedGameLog = "shared_game_log";
    public const string SourceEvidence = "evidence";

    private readonly IInstanceService _instances;
    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private readonly IGameSessionService? _gameSessions;
    private readonly ISessionLogReader? _sessionLogReader;
    private bool _canSelfReadKnowledgeBase;
    private bool _canReadLogSession;
    private string? _pendingInstanceId;
    private string? _pendingSessionId;

    public DiagnosticEnginePageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer,
        IGameSessionService? gameSessions = null,
        ISessionLogReader? sessionLogReader = null)
    {
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _instances = instances;
        _additions = additions;
        _localizer = localizer;
        _gameSessions = gameSessions;
        _sessionLogReader = sessionLogReader;
        _availabilityText = localizer.Get("tools.additions.status.loading");
        _status = string.Empty;

        InputModes.Add(new DiagnosticInputModeOption(
            InputModeSession,
            localizer.Get("additions.diagnostic.mode.session")));
        InputModes.Add(new DiagnosticInputModeOption(
            InputModeInstanceFile,
            localizer.Get("additions.diagnostic.mode.instanceFile")));
        _selectedInputMode = InputModes[1];
    }

    /// <summary>打开设置中心「扩展管理」并定位到本扩展（由 Shell 注入）。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    [RelayCommand]
    private void ManageAdditions() => OpenAdditionsManagement?.Invoke();

    public ObservableCollection<InstanceChoice> Instances { get; } = [];

    public ObservableCollection<DiagnosticFindingRow> Findings { get; } = [];

    public ObservableCollection<DiagnosticInputModeOption> InputModes { get; } = [];

    public ObservableCollection<DiagnosticSessionOption> Sessions { get; } = [];

    public ObservableCollection<DiagnosticSessionSourceOption> SessionSources { get; } = [];

    [ObservableProperty]
    private InstanceChoice? _selectedInstance;

    [ObservableProperty]
    private DiagnosticInputModeOption? _selectedInputMode;

    [ObservableProperty]
    private DiagnosticSessionOption? _selectedSession;

    [ObservableProperty]
    private DiagnosticSessionSourceOption? _selectedSessionSource;

    [ObservableProperty]
    private string _sessionSourceNote = string.Empty;

    [ObservableProperty]
    private string _sessionSourceWarning = string.Empty;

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

    public bool IsSessionLogMode =>
        string.Equals(SelectedInputMode?.Key, InputModeSession, StringComparison.Ordinal);

    public bool IsInstanceFileMode => !IsSessionLogMode;

    public bool HasSessions => Sessions.Count > 0;

    public bool ShowNoSessions => IsSessionLogMode && !HasSessions;

    public bool ShowNoSessionSources =>
        IsSessionLogMode && HasSessions && SelectedSession is not null && SessionSources.Count == 0;

    public bool ShowSessionCapabilityHint => IsSessionLogMode && !_canReadLogSession;

    public bool ShowSessionSourceNote => !string.IsNullOrWhiteSpace(SessionSourceNote);

    public bool ShowSessionSourceWarning => !string.IsNullOrWhiteSpace(SessionSourceWarning);

    public bool CanAnalyze =>
        IsReady &&
        (IsInstanceFileMode || (_canReadLogSession && SelectedSession is not null && SelectedSessionSource is not null));

    public async Task ActivateAsync()
    {
        Findings.Clear();
        RaiseFindingFlags();
        Summary = string.Empty;
        Uncertainty = string.Empty;
        Warnings = string.Empty;
        IsReady = false;
        ShowInstallHint = false;
        _canReadLogSession = false;
        Sessions.Clear();
        SessionSources.Clear();
        SelectedSession = null;
        SelectedSessionSource = null;
        SessionSourceNote = string.Empty;
        SessionSourceWarning = string.Empty;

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
            RaiseSourceFlags();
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
            RaiseSourceFlags();
            return;
        }

        IsReady = true;
        _canSelfReadKnowledgeBase = value.IsCapabilityGranted(DataReadCapabilityId);
        _canReadLogSession = value.IsCapabilityGranted(LogSessionReadCapabilityId);
        await LoadKnowledgeBaseStatusAsync().ConfigureAwait(true);
        try
        {
            var instances = await _instances.GetInstancesAsync().ConfigureAwait(true);
            Instances.Clear();
            foreach (var instance in instances)
            {
                Instances.Add(new InstanceChoice(instance.Id, $"{instance.Name} · {instance.GameVersion}"));
            }

            var target = _pendingInstanceId is { Length: > 0 }
                ? Instances.FirstOrDefault(item => string.Equals(item.Id, _pendingInstanceId, StringComparison.Ordinal))
                : null;
            SelectedInstance = target ?? Instances.FirstOrDefault();
            ReloadSessions();
            ApplyPendingSessionFocus();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Status = _localizer.Get("additions.diagnostic.status.failed", exception.Message);
            RaiseSourceFlags();
            return;
        }

        Status = Instances.Count == 0
            ? _localizer.Get("settings.noInstances")
            : _localizer.Get("additions.diagnostic.status.ready");
        RaiseSourceFlags();
    }

    public void FocusInstance(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        _pendingInstanceId = instanceId;
        var existing = Instances.FirstOrDefault(item => string.Equals(item.Id, instanceId, StringComparison.Ordinal));
        if (existing is not null)
        {
            SelectedInstance = existing;
        }
    }

    /// <summary>
    /// 由日志工作区「用诊断引擎分析此会话」调用：记录目标并在页面就绪后选中对应实例/会话/首选来源。
    /// 只传会话标识，不传日志正文。
    /// </summary>
    public void FocusSession(string? instanceId, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        _pendingInstanceId = instanceId;
        _pendingSessionId = sessionId;
        if (!IsReady)
        {
            return;
        }

        ApplyPendingSessionFocus();
    }

    [RelayCommand]
    private void RefreshSessions()
    {
        ReloadSessions(defaultToSessionMode: false);
        Status = Sessions.Count == 0
            ? _localizer.Get("additions.diagnostic.session.none")
            : _localizer.Get("additions.diagnostic.session.refreshed", Sessions.Count);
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

        string payload;
        if (IsSessionLogMode)
        {
            if (!_canReadLogSession)
            {
                Status = _localizer.Get("additions.diagnostic.session.capabilityRequired");
                return;
            }

            if (SelectedSession is null)
            {
                Status = _localizer.Get("additions.diagnostic.session.none");
                return;
            }

            if (SelectedSessionSource is null)
            {
                Status = _localizer.Get("additions.diagnostic.session.sourceUnavailable");
                return;
            }

            var sessionPayload = new Dictionary<string, object?>
            {
                ["instanceId"] = SelectedInstance.Id,
                ["logSessionId"] = SelectedSession.SessionId,
                ["logSourceKind"] = SelectedSessionSource.SourceKind,
            };
            if (SelectedSessionSource.IsEvidence &&
                !string.IsNullOrWhiteSpace(SelectedSessionSource.ArtifactId))
            {
                sessionPayload["logEvidenceArtifactId"] = SelectedSessionSource.ArtifactId;
            }

            payload = JsonSerializer.Serialize(sessionPayload, EclJson.Default);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(LogRelativePath))
            {
                Status = _localizer.Get("additions.diagnostic.log.empty");
                return;
            }

            // 知识库读取必须由隔离模块通过 ecl.additions.data.read 自行完成；页面不得代替扩展读取后
            // 作为 knowledgeBaseJson 注入，否则撤销该可选能力后仍会得到规则结论、绕过授权边界。
            // 会话日志正文同理：页面只提交 sessionId/sourceKind，由模块经宿主受控 API 读取。
            payload = JsonSerializer.Serialize(
                new
                {
                    instanceId = SelectedInstance.Id,
                    relativePath = LogRelativePath.Trim().Replace('\\', '/'),
                },
                EclJson.Default);
        }

        IsBusy = true;
        Status = _localizer.Get("additions.diagnostic.status.running");
        try
        {
            var result = await _additions
                .ExecuteCommandAsync(EngineAdditionId, "analyze", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                if (string.Equals(result.Error?.Code, "additions.capability_denied", StringComparison.Ordinal))
                {
                    _canReadLogSession = false;
                    RaiseSourceFlags();
                }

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

    private void ReloadSessions(bool defaultToSessionMode = true)
    {
        Sessions.Clear();
        SessionSources.Clear();
        SelectedSession = null;
        SelectedSessionSource = null;
        SessionSourceNote = string.Empty;
        SessionSourceWarning = string.Empty;

        if (_gameSessions is null || _sessionLogReader is null || SelectedInstance is null)
        {
            if (defaultToSessionMode)
            {
                SetInputMode(InputModeInstanceFile);
            }

            RaiseSourceFlags();
            return;
        }

        var sessions = _gameSessions
            .List()
            .Where(session => string.Equals(session.Manifest.InstanceId, SelectedInstance.Id, StringComparison.Ordinal))
            .OrderByDescending(session => session.Manifest.CreatedAtUtc)
            .ToArray();
        foreach (var session in sessions)
        {
            var stateText = DescribeState(session.Manifest);
            var isolationText = DescribeIsolation(session.Manifest.LogIsolation);
            var created = session.Manifest.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", _localizer.Culture);
            Sessions.Add(new DiagnosticSessionOption(
                session.SessionId,
                SelectedInstance.Id,
                _localizer.Get("additions.diagnostic.session.item", created, stateText, isolationText, session.SessionId),
                stateText,
                isolationText));
        }

        if (Sessions.Count == 0)
        {
            if (defaultToSessionMode)
            {
                SetInputMode(InputModeInstanceFile);
            }

            RaiseSourceFlags();
            return;
        }

        if (defaultToSessionMode)
        {
            SetInputMode(InputModeSession);
        }

        var preferred = _pendingSessionId is { Length: > 0 }
            ? Sessions.FirstOrDefault(item => string.Equals(item.SessionId, _pendingSessionId, StringComparison.Ordinal))
            : null;
        SelectedSession = preferred ?? Sessions[0];
        RaiseSourceFlags();
    }

    private void ApplyPendingSessionFocus()
    {
        if (_pendingInstanceId is null || _pendingSessionId is null)
        {
            return;
        }

        var instance = Instances.FirstOrDefault(item =>
            string.Equals(item.Id, _pendingInstanceId, StringComparison.Ordinal));
        if (instance is null)
        {
            _pendingInstanceId = null;
            _pendingSessionId = null;
            return;
        }

        if (!ReferenceEquals(SelectedInstance, instance))
        {
            SelectedInstance = instance;
        }

        ReloadSessions(defaultToSessionMode: true);
        var target = Sessions.FirstOrDefault(item =>
            string.Equals(item.SessionId, _pendingSessionId, StringComparison.Ordinal));
        if (target is not null)
        {
            SetInputMode(InputModeSession);
            SelectedSession = target;
        }

        _pendingInstanceId = null;
        _pendingSessionId = null;
        RaiseSourceFlags();
    }

    partial void OnSelectedInstanceChanged(InstanceChoice? value) => ReloadSessions(defaultToSessionMode: true);

    partial void OnSelectedInputModeChanged(DiagnosticInputModeOption? value)
    {
        RaiseSourceFlags();
    }

    partial void OnSelectedSessionChanged(DiagnosticSessionOption? value)
    {
        ReloadSources(value);
    }

    partial void OnSelectedSessionSourceChanged(DiagnosticSessionSourceOption? value)
    {
        UpdateSourceNote();
        RaiseSourceFlags();
    }

    private void SetInputMode(string key)
    {
        var mode = InputModes.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.Ordinal));
        if (mode is not null && !ReferenceEquals(SelectedInputMode, mode))
        {
            SelectedInputMode = mode;
        }
    }

    private void ReloadSources(DiagnosticSessionOption? option)
    {
        SessionSources.Clear();
        SelectedSessionSource = null;
        SessionSourceNote = string.Empty;
        SessionSourceWarning = string.Empty;
        if (option is null || _gameSessions is null || _sessionLogReader is null)
        {
            UpdateSourceNote();
            RaiseSourceFlags();
            return;
        }

        var session = _gameSessions.Get(option.SessionId);
        if (session is null)
        {
            UpdateSourceNote();
            RaiseSourceFlags();
            return;
        }

        var options = new List<DiagnosticSessionSourceOption>();
        foreach (var source in _sessionLogReader.DescribeSources(session))
        {
            if (source.Availability is not (SessionSourceAvailability.Available or SessionSourceAvailability.Partial))
            {
                continue;
            }

            var ownership = source.Ownership?.ToString() ?? "Unknown";
            if (source.Kind == SessionLogSourceKind.GameLog)
            {
                if (source.Ownership == ArtifactOwnership.Direct)
                {
                    options.Add(new DiagnosticSessionSourceOption(
                        SourceGameLog,
                        null,
                        _localizer.Get(
                            string.Equals(session.Manifest.LogIsolation, SessionLogIsolationModes.Pending, StringComparison.OrdinalIgnoreCase)
                                ? "additions.diagnostic.source.gameLogPending"
                                : "additions.diagnostic.source.gameLogDirect"),
                        ownership,
                        source.Warning,
                        IsEvidence: false));
                }
                else if (source.Ownership == ArtifactOwnership.SharedOrAmbiguous)
                {
                    options.Add(new DiagnosticSessionSourceOption(
                        SourceSharedGameLog,
                        null,
                        _localizer.Get("additions.diagnostic.source.gameLogShared"),
                        ownership,
                        source.Warning ?? _localizer.Get("additions.diagnostic.session.sharedWarning"),
                        IsEvidence: false));
                }

                continue;
            }

            if (source.Ownership != ArtifactOwnership.Direct)
            {
                continue;
            }

            var streamName = source.Kind == SessionLogSourceKind.Stdout
                ? _localizer.Get("logs.source.stdout")
                : _localizer.Get("logs.source.stderr");
            options.Add(new DiagnosticSessionSourceOption(
                source.Kind == SessionLogSourceKind.Stdout ? SourceStdout : SourceStderr,
                null,
                _localizer.Get("additions.diagnostic.source.stream", streamName, ownership),
                ownership,
                source.Warning,
                IsEvidence: false));
        }

        foreach (var evidence in _sessionLogReader.DescribeEvidence(session))
        {
            if (evidence.Availability is not (SessionSourceAvailability.Available or SessionSourceAvailability.Partial))
            {
                continue;
            }

            var artifact = evidence.Artifact;
            if (artifact.Kind is not (SessionArtifactKinds.ClientCrashReport
                or SessionArtifactKinds.ServerCrashReport
                or SessionArtifactKinds.JvmFatalError) ||
                artifact.Ownership == ArtifactOwnership.Unassociated)
            {
                continue;
            }

            var kindLabel = artifact.Kind == SessionArtifactKinds.JvmFatalError
                ? _localizer.Get("additions.diagnostic.source.jvmFatalError")
                : _localizer.Get("additions.diagnostic.source.crashReport");
            var fileName = Path.GetFileName(evidence.Path ?? artifact.CapturedPath ?? artifact.SourcePath ?? artifact.Id);
            options.Add(new DiagnosticSessionSourceOption(
                SourceEvidence,
                artifact.Id,
                _localizer.Get("additions.diagnostic.source.evidence", kindLabel, fileName, artifact.Ownership),
                artifact.Ownership.ToString(),
                artifact.Warning,
                IsEvidence: true));
        }

        foreach (var item in options)
        {
            SessionSources.Add(item);
        }

        if (options.Count > 0)
        {
            // 不由 shared_game_log 隐式作为默认；只有用户显式选择时才读取共享 latest.log。
            SelectedSessionSource =
                options.FirstOrDefault(item => item.SourceKind == SourceGameLog) ??
                options.FirstOrDefault(item => item.SourceKind == SourceStdout) ??
                options.FirstOrDefault(item => item.SourceKind == SourceStderr) ??
                options.FirstOrDefault(item => item.IsEvidence);
        }

        UpdateSourceNote();
        RaiseSourceFlags();
    }

    private void UpdateSourceNote()
    {
        if (SelectedSession is null)
        {
            SessionSourceNote = string.Empty;
            SessionSourceWarning = string.Empty;
            return;
        }

        if (SelectedSessionSource is null)
        {
            SessionSourceNote = SessionSources.Any(item => item.SourceKind == SourceSharedGameLog)
                ? _localizer.Get("additions.diagnostic.session.sharedOnly")
                : _localizer.Get("additions.diagnostic.session.sourceUnavailable");
            SessionSourceWarning = string.Empty;
            return;
        }

        SessionSourceNote = _localizer.Get(
            "additions.diagnostic.session.sourceNote",
            SelectedSession.SessionId,
            SelectedSessionSource.DisplayName,
            SelectedSession.IsolationText,
            SelectedSession.StateText);
        SessionSourceWarning = string.IsNullOrWhiteSpace(SelectedSessionSource.Warning)
            ? string.Empty
            : SelectedSessionSource.Warning;
    }

    private string DescribeState(SessionManifest manifest)
    {
        var stateKey = manifest.State switch
        {
            GameSessionState.Preparing or GameSessionState.Starting => "logs.state.starting",
            GameSessionState.Running => "logs.state.running",
            GameSessionState.GameExitedDraining => "logs.state.draining",
            GameSessionState.CaptureCompleted => manifest.ExitCode is { } exitCode && exitCode != 0
                ? "logs.state.exitedNonZero"
                : "logs.state.exited",
            GameSessionState.CaptureIncomplete => "logs.state.incomplete",
            GameSessionState.Interrupted => "logs.state.interrupted",
            GameSessionState.RecoveryPending => "logs.state.recoveryPending",
            _ => "logs.state.unknown",
        };
        return stateKey == "logs.state.exitedNonZero"
            ? _localizer.Get(stateKey, manifest.ExitCode ?? 0)
            : _localizer.Get(stateKey);
    }

    private string DescribeIsolation(string? isolation) =>
        (isolation ?? string.Empty).ToLowerInvariant() switch
        {
            SessionLogIsolationModes.Direct => _localizer.Get("logs.isolation.direct"),
            SessionLogIsolationModes.Pending => _localizer.Get("logs.isolation.pending"),
            SessionLogIsolationModes.Shared => _localizer.Get("logs.isolation.shared"),
            _ => _localizer.Get("logs.isolation.unavailable"),
        };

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

    private void RaiseSourceFlags()
    {
        OnPropertyChanged(nameof(IsSessionLogMode));
        OnPropertyChanged(nameof(IsInstanceFileMode));
        OnPropertyChanged(nameof(HasSessions));
        OnPropertyChanged(nameof(ShowNoSessions));
        OnPropertyChanged(nameof(ShowNoSessionSources));
        OnPropertyChanged(nameof(ShowSessionCapabilityHint));
        OnPropertyChanged(nameof(ShowSessionSourceNote));
        OnPropertyChanged(nameof(ShowSessionSourceWarning));
        OnPropertyChanged(nameof(CanAnalyze));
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

public sealed record DiagnosticInputModeOption(string Key, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record DiagnosticSessionOption(
    string SessionId,
    string InstanceId,
    string DisplayName,
    string StateText,
    string IsolationText)
{
    public override string ToString() => DisplayName;
}

public sealed record DiagnosticSessionSourceOption(
    string SourceKind,
    string? ArtifactId,
    string DisplayName,
    string Ownership,
    string? Warning,
    bool IsEvidence)
{
    public override string ToString() => DisplayName;
}
