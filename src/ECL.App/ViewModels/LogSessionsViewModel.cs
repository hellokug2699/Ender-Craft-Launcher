// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Dialogs;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Services;
using Ecl.App.Shell.Inspector;
using Ecl.App.ViewModels.Home;
using Ecl.App.ViewModels.LogSessions;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Diagnostics;
using Ecl.Core.Localization;
using Ecl.Operations;
using Ecl.Sessions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Ecl.App.ViewModels;

public sealed record LogFilterOption(string Id, string Label)
{
    public override string ToString() => Label;
}

public sealed record LogTimeRangeOption(string Id, string Label, TimeSpan? Range)
{
    public override string ToString() => Label;
}

/// <summary>
/// 日志与诊断工作区（logs.md）。中央阅读器是主体，左侧是按 SessionId 组织的会话栏；
/// 会话详情与证据摘要通过 Shell 的 Inspector 选择层呈现，不建立第二个右侧栏。
/// 页面只通过 <see cref="IGameSessionService"/> / <see cref="ISessionLogReader"/> /
/// <see cref="ISessionExportService"/> 读取与导出，不自行扫描实例目录。
/// </summary>
public sealed partial class LogSessionsViewModel : ObservableObject, IDisposable
{
    private const int MaxLines = 2000;
    private const int InitialChunkBytes = 512 * 1024;
    private const int PollChunkBytes = 512 * 1024;

    private readonly IGameSessionService _sessions;
    private readonly ISessionLogReader _reader;
    private readonly ISessionExportService _exporter;
    private readonly ILocalizer _localizer;
    private readonly IMemoryPressureMonitor _pressure;
    private readonly IOperationService _operations;
    private readonly IDialogEngine _dialogs;
    private readonly IDialogService _dialogService;
    private readonly IAppPaths _paths;
    private readonly ISettingsService _settings;
    private readonly ILogger<LogSessionsViewModel> _logger;
    private readonly DispatcherTimer _timer;
    private readonly List<LogLineViewModel> _allLines = [];
    private readonly List<LogLineViewModel> _matches = [];
    private readonly List<LogSessionRowViewModel> _rows = [];
    private readonly List<LogLineViewModel> _selectedLines = [];

    private int _maxLines = MaxLines;
    private bool _disposed;
    private bool _polling;
    private bool _draining;
    private bool _loadingDisplayPreferences;
    private long _sourceOffset;
    private long _sourceWindowStart;
    private SessionArtifact? _evidenceArtifact;
    /// <summary>当前证据窗口的锚点：崩溃类证据从开头读，其余从末尾读。</summary>
    private SessionEvidenceAnchor _evidenceAnchor = SessionEvidenceAnchor.Tail;
    private string? _targetSessionId;
    private string? _instanceFocusId;
    private string? _instanceFocusName;
    private bool _suppressFilterRefresh;
    private int _currentMatchIndex = -1;
    private Task _sessionsLoad = Task.CompletedTask;
    private Task _sessionSourcesLoad = Task.CompletedTask;
    private Task _sourceLoad = Task.CompletedTask;
    /// <summary>最近一次描述到的来源状态；轮询用它比较变化，也供停滞提示使用，避免每秒回调磁盘。</summary>
    private IReadOnlyList<SessionLogSourceInfo> _sourceStates = [];
    /// <summary>来源/证据身份签名：只有身份字段变化才重建列表，不把每秒的文件大小当成变化。</summary>
    private string _sourceSignature = string.Empty;
    private string _evidenceSignature = string.Empty;
    private CancellationTokenSource? _searchCancellation;
    private int _searchVersion;
    /// <summary>来源/会话切换代次：异步读取返回时若代次已变，丢弃过期结果，避免旧来源覆盖新视图。</summary>
    private CancellationTokenSource _sourceCancellation = new();
    private CancellationTokenSource? _filterDebounce;
    // 小集合直接同步搜索（测试与低延迟），大集合才移出 UI 线程，避免每次键入都等待全量扫描。
    private const int SynchronousSearchThreshold = 4000;

    public LogSessionsViewModel(
        IGameSessionService sessions,
        ISessionLogReader reader,
        ISessionExportService exporter,
        ILocalizer localizer,
        IMemoryPressureMonitor pressure,
        IOperationService operations,
        IDialogEngine dialogs,
        IDialogService dialogService,
        IAppPaths paths,
        ISettingsService settings,
        ILogger<LogSessionsViewModel> logger)
    {
        _sessions = sessions;
        _reader = reader;
        _exporter = exporter;
        _localizer = localizer;
        _pressure = pressure;
        _operations = operations;
        _dialogs = dialogs;
        _dialogService = dialogService;
        _paths = paths;
        _settings = settings;
        _logger = logger;

        SessionsView = CollectionViewSource.GetDefaultView(Sessions);
        SessionsView.Filter = FilterSession;
        SessionsView.SortDescriptions.Add(new SortDescription(
            nameof(LogSessionRowViewModel.GroupOrder),
            ListSortDirection.Ascending));
        SessionsView.SortDescriptions.Add(new SortDescription(
            nameof(LogSessionRowViewModel.CreatedAtUtc),
            ListSortDirection.Descending));
        SessionsView.GroupDescriptions.Add(new PropertyGroupDescription(
            nameof(LogSessionRowViewModel.GroupTitle)));

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTimerTick;
        _pressure.LevelChanged += OnPressureChanged;

        InstanceFilterOptions.Add(new LogFilterOption(string.Empty, _localizer.Get("logs.filter.allInstances")));
        StateFilterOptions =
        [
            new("all", _localizer.Get("logs.filter.allStates")),
            new("running", _localizer.Get("logs.filter.running")),
            new("exited", _localizer.Get("logs.filter.exited")),
            new("interrupted", _localizer.Get("logs.filter.interrupted")),
            new("unknown", _localizer.Get("logs.filter.unknown")),
        ];
        TimeFilterOptions =
        [
            new("all", _localizer.Get("logs.filter.allTime"), null),
            new("5m", _localizer.Get("logs.filter.last5Minutes"), TimeSpan.FromMinutes(5)),
            new("1h", _localizer.Get("logs.filter.lastHour"), TimeSpan.FromHours(1)),
            new("24h", _localizer.Get("logs.filter.lastDay"), TimeSpan.FromDays(1)),
        ];
        _selectedStateFilter = StateFilterOptions[0];
        _selectedTimeFilter = TimeFilterOptions[0];
        _selectedInstanceFilter = InstanceFilterOptions[0];
        LoadDisplayPreferences();
    }

    public ObservableCollection<LogSessionRowViewModel> Sessions { get; } = [];

    public ICollectionView SessionsView { get; }

    public ObservableCollection<LogSourceViewModel> Sources { get; } = [];

    public ObservableCollection<LogEvidenceRowViewModel> Evidence { get; } = [];

    public ObservableCollection<LogLineViewModel> Lines { get; } = [];

    public ObservableCollection<LogFilterOption> InstanceFilterOptions { get; } = [];

    /// <summary>“用诊断引擎分析此会话”入口；由 Shell 注入，页面不自行导航或读取诊断引擎。</summary>
    public Action<string?, string>? OpenDiagnosis { get; set; }

    public IReadOnlyList<LogFilterOption> StateFilterOptions { get; }

    public IReadOnlyList<LogTimeRangeOption> TimeFilterOptions { get; }

    public string Title => _localizer.Get("logs.workspace.title");

    public string Subtitle => _localizer.Get("logs.workspace.subtitle");

    /// <summary>窄窗口隐藏页面副标题，把高度留给中央日志正文。</summary>
    public string PageSubtitle => IsNarrow ? string.Empty : Subtitle;

    /// <summary>Inspector 选择层内容变化；Shell 只在日志工作区处于活动状态时应用。</summary>
    public event EventHandler<InspectorSelectionContext?>? InspectorSelectionChanged;



    [ObservableProperty]
    private LogSessionRowViewModel? _selectedSession;

    [ObservableProperty]
    private Ecl.Minecraft.Diagnostics.CrashAutoDiagnosisResult? _autoCrashDiagnosis;

    [ObservableProperty]
    private string _crashFixFeedback = string.Empty;

    public bool HasAutoCrashDiagnosis => AutoCrashDiagnosis is not null;

    /// <summary>崩溃修复建议跳转：打开指定实例的运行/Java 设置。</summary>
    public Action<string>? OpenInstanceRuntimeSettings { get; set; }

    /// <summary>崩溃修复建议跳转：打开全局 Java 管理设置。</summary>
    public Action? OpenJavaSettings { get; set; }

    /// <summary>崩溃修复建议跳转：打开指定实例的模组页（便于执行二分排错）。</summary>
    public Action<string>? OpenInstanceModsBisect { get; set; }

    /// <summary>崩溃修复建议跳转：前往下载中心为指定实例搜索缺失前置模组。</summary>
    public Action<string, string?>? OpenDependencySearch { get; set; }

    /// <summary>崩溃修复建议跳转：打开指定实例的光影包页检查渲染配置。</summary>
    public Action<string>? OpenInstanceShaders { get; set; }

    [ObservableProperty]
    private LogSourceViewModel? _selectedSource;

    [ObservableProperty]
    private LogEvidenceRowViewModel? _selectedEvidence;

    [ObservableProperty]
    private LogLineViewModel? _selectedLine;

    [ObservableProperty]
    private bool _follow = true;

    [ObservableProperty]
    private bool _autoWrap;

    [ObservableProperty]
    private bool _isSessionListOpen = true;

    [ObservableProperty]
    private bool _hasNewLines;

    [ObservableProperty]
    private bool _hasOlderLines;

    /// <summary>已加载窗口之前/之后都还有内容：证据可以双向翻阅，不能用“更早内容”冒充更晚内容。</summary>
    [ObservableProperty]
    private bool _hasNewerLines;

    /// <summary>搜索与过滤默认收进浮动面板，不占用日志正文的垂直空间。</summary>
    [ObservableProperty]
    private bool _isFilterPanelOpen;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isNarrow;

    /// <summary>
    /// 中央阅读区放不下“多行来源页签 + 工具栏”时改用单行来源选择器。
    /// 只压缩来源选择器，不改变会话栏的折叠策略（那是 <see cref="IsNarrow"/> 的职责）。
    /// </summary>
    [ObservableProperty]
    private bool _isCompactSources;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _sessionSummary = string.Empty;

    [ObservableProperty]
    private string _sourceWarning = string.Empty;

    [ObservableProperty]
    private bool _hasSourceWarning;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _searchStatus = string.Empty;

    [ObservableProperty]
    private bool _searchCaseSensitive;

    [ObservableProperty]
    private bool _searchUseRegex;

    [ObservableProperty]
    private string _threadFilter = string.Empty;

    [ObservableProperty]
    private bool _onlyWarningsAndErrors;

    [ObservableProperty]
    private bool _filterTrace = true;

    [ObservableProperty]
    private bool _filterDebug = true;

    [ObservableProperty]
    private bool _filterInfo = true;

    [ObservableProperty]
    private bool _filterWarn = true;

    [ObservableProperty]
    private bool _filterError = true;

    [ObservableProperty]
    private bool _filterFatal = true;

    [ObservableProperty]
    private string _metadataSearch = string.Empty;

    [ObservableProperty]
    private LogFilterOption _selectedInstanceFilter;

    [ObservableProperty]
    private LogFilterOption _selectedStateFilter;

    [ObservableProperty]
    private LogTimeRangeOption _selectedTimeFilter;

    [ObservableProperty]
    private string _targetUnavailableMessage = string.Empty;

    [ObservableProperty]
    private string _instanceFocusMessage = string.Empty;

    [ObservableProperty]
    private string _loadedRangeText = string.Empty;

    /// <summary>
    /// F-09 S5：运行期停滞提示。它是**不确定**提示：只有“已运行较久 + 一段时间的来源没有增长”
    /// 同时成立才出现，并且永远不表述为“卡死”；控制台模式等采集空洞会说明“静默不代表无输出”。
    /// </summary>
    [ObservableProperty]
    private string _stallHint = string.Empty;

    /// <summary>F-09 S4：启动失败后自动打开日志工作区（只影响导航，不影响采集）。</summary>
    [ObservableProperty]
    private bool _autoOpenOnFailure;

    /// <summary>F-09 S8：当前多选的行数；0 表示只有单选行或没有选择。</summary>
    [ObservableProperty]
    private int _selectedLineCount;

    public bool HasStallHint => !string.IsNullOrWhiteSpace(StallHint);

    public bool HasSelection => SelectedLine is not null || _selectedLines.Count > 0;

    public string CopySelectedText => SelectedLineCount > 1
        ? _localizer.Get("logs.copySelectedCount", SelectedLineCount)
        : _localizer.Get("logs.copySelected");

    public string AutoOpenText => _localizer.Get(
        "logs.autoOpen.toggle",
        _localizer.Get(AutoOpenOnFailure ? "logs.autoOpen.on" : "logs.autoOpen.off"));

    public bool HasTargetUnavailable => !string.IsNullOrWhiteSpace(TargetUnavailableMessage);

    public bool CanDiagnoseSession => SelectedSession is not null;

    public bool CanClearDisplay => Lines.Count > 0 || _allLines.Count > 0;

    public bool CanDeleteSelectedSession => SelectedSession is { } row && IsSessionDeletable(row);

    public bool HasDeletableSessions => _rows.Any(IsSessionDeletable);

    public bool HasInstanceFocus => !string.IsNullOrWhiteSpace(InstanceFocusMessage);

    public bool CanLoadOlder => HasOlderLines &&
                                SelectedSource is { IsAvailable: true } &&
                                _allLines.Count < _maxLines;

    /// <summary>证据窗口之后还有内容时可继续向下读取；崩溃报告的开头窗口通常就停在这里。</summary>
    public bool CanLoadNewer => IsEvidenceSource && HasNewerLines && _allLines.Count < _maxLines;

    public bool IsEvidenceSource => SelectedSource?.IsEvidence == true;

    /// <summary>当前证据是否按开头锚点显示（崩溃报告/JVM 致命错误日志的默认行为）。</summary>
    public bool IsEvidenceHead => IsEvidenceSource && _evidenceAnchor == SessionEvidenceAnchor.Head;

    /// <summary>跟随只对“最新内容在末尾”的视图有意义；按开头阅读证据时不能把人拽到末尾。</summary>
    public bool FollowsTail => Follow && !IsEvidenceHead;

    public bool ShowSessionSplitter => IsSessionListOpen && !IsNarrow;

    public string FollowText => Follow
        ? _localizer.Get("logs.follow.pause")
        : _localizer.Get("logs.follow.resume");

    public string WrapText => AutoWrap
        ? _localizer.Get("logs.wrap.off")
        : _localizer.Get("logs.wrap.on");

    public string SessionListText => IsSessionListOpen
        ? _localizer.Get("logs.sessionList.hide")
        : _localizer.Get("logs.sessionList.show");

    public string EmptySessionsText => _instanceFocusId is not null
        ? _localizer.Get("logs.empty.instance", _instanceFocusName ?? _instanceFocusId)
        : _localizer.Get("logs.empty.none");

    public string EmptyLinesText => SelectedSession is null
        ? _localizer.Get("logs.reader.noSession")
        : SelectedSource is not { IsAvailable: true }
            ? SelectedSource?.Warning ?? _localizer.Get("logs.reader.sourceUnavailable")
            : _localizer.Get("logs.reader.empty");

    public string ExportText => _localizer.Get("logs.export");

    public void Activate()
    {
        // 会话清单来自磁盘（每个会话一个 manifest），不能在 UI 线程同步枚举；
        // 首屏先呈现加载状态，清单在后台读取完成后统一回填（logs.md §9 生命周期）。
        _sessionsLoad = RefreshSessionsAsync(_targetSessionId is null);
        _timer.Start();
    }

    public void Deactivate() => _timer.Stop();

    /// <summary>
    /// 由 Home 错误入口携带失败启动的 SessionId 打开（logs.md §7.1）。目标不存在时保留说明，
    /// 不静默切换其它会话；用户手动选择后才清除说明。
    /// </summary>
    public void FocusSession(string sessionId)
    {
        var target = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        _targetSessionId = target;
        SetTargetUnavailable(string.Empty);
        _sessionsLoad = FocusSessionAsync(target);
    }

    private async Task FocusSessionAsync(string? target)
    {
        await RefreshSessionsAsync(selectFallback: target is null).ConfigureAwait(true);
        if (target is null || _disposed)
        {
            return;
        }

        var row = _rows.FirstOrDefault(item => string.Equals(item.Id, target, StringComparison.Ordinal));
        if (row is not null)
        {
            SelectedSession = row;
            return;
        }

        SelectedSession = null;
        SetTargetUnavailable(_localizer.Get("logs.targetUnavailable", target));
    }

    /// <summary>
    /// 实例工作区快捷入口（logs.md §7.2）：打开同一个 Logs Workspace 并默认按实例筛选。
    /// 不创建实例私有的第二套日志列表。
    /// </summary>
    public void FocusInstance(string instanceId, string? instanceName = null)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        _instanceFocusId = instanceId;
        _instanceFocusName = instanceName;
        SetInstanceFocus(_localizer.Get("logs.instanceFocus", instanceName ?? instanceId));
        _targetSessionId = null;
        SetTargetUnavailable(string.Empty);
        _sessionsLoad = FocusInstanceAsync();
    }

    private async Task FocusInstanceAsync()
    {
        await RefreshSessionsAsync(selectFallback: false).ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }

        // 实例快捷入口的默认选中项必须来自筛选后的可见会话；
        // 没有该实例的会话时保持空选择，由空状态说明实例上下文。
        SelectedSession = SessionsView.Cast<LogSessionRowViewModel>().FirstOrDefault();
    }

    public void ClearInstanceFocus()
    {
        if (_instanceFocusId is null)
        {
            return;
        }

        _instanceFocusId = null;
        _instanceFocusName = null;
        SetInstanceFocus(string.Empty);
        _suppressFilterRefresh = true;
        try
        {
            SelectedInstanceFilter = InstanceFilterOptions[0];
        }
        finally
        {
            _suppressFilterRefresh = false;
        }

        ApplySessionFilter();
        OnPropertyChanged(nameof(EmptySessionsText));
        OnPropertyChanged(nameof(CanDeleteSelectedSession));
        OnPropertyChanged(nameof(HasDeletableSessions));
    }

    [RelayCommand]
    private void RefreshSessions()
    {
        _sessionsLoad = RefreshSessionsAsync(selectFallback: _targetSessionId is null);
    }

    private async Task RefreshSessionsAsync(bool selectFallback)
    {
        var selectedId = SelectedSession?.Id;
        IReadOnlyList<GameLogSession> sessions;
        try
        {
            // 目录枚举与 manifest 反序列化在后台完成；UI 线程只做集合回填。
            sessions = await Task.Run(() => _sessions.List()).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "读取游戏日志会话失败。");
            return;
        }

        if (_disposed)
        {
            return;
        }

        _rows.Clear();
        foreach (var session in sessions)
        {
            _rows.Add(new LogSessionRowViewModel(session, _localizer));
        }

        RebuildInstanceFilterOptions();

        Sessions.Clear();
        foreach (var row in _rows)
        {
            Sessions.Add(row);
        }

        SessionsView.Refresh();

        if (selectedId is not null)
        {
            SelectedSession = _rows.FirstOrDefault(row => row.Id == selectedId);
        }
        else if (_targetSessionId is { Length: > 0 } target)
        {
            SelectedSession = _rows.FirstOrDefault(row => row.Id == target);
            if (SelectedSession is null)
            {
                SetTargetUnavailable(_localizer.Get("logs.targetUnavailable", target));
            }
        }
        else if (selectFallback)
        {
            SelectedSession = _rows.FirstOrDefault();
        }

        OnPropertyChanged(nameof(EmptySessionsText));
        OnPropertyChanged(nameof(CanDeleteSelectedSession));
        OnPropertyChanged(nameof(HasDeletableSessions));
    }

    private void RebuildInstanceFilterOptions()
    {
        var selected = !string.IsNullOrEmpty(SelectedInstanceFilter?.Id)
            ? SelectedInstanceFilter.Id
            : _instanceFocusId ?? string.Empty;
        var options = new List<LogFilterOption>
        {
            new(string.Empty, _localizer.Get("logs.filter.allInstances")),
        };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in _rows)
        {
            var id = row.Manifest.InstanceId ?? string.Empty;
            if (id.Length == 0 || !seen.Add(id))
            {
                continue;
            }

            options.Add(new LogFilterOption(id, row.InstanceName));
        }

        if (_instanceFocusId is { Length: > 0 } focusId && !seen.Contains(focusId))
        {
            options.Add(new LogFilterOption(focusId, _instanceFocusName ?? focusId));
        }

        _suppressFilterRefresh = true;
        try
        {
            InstanceFilterOptions.Clear();
            foreach (var option in options)
            {
                InstanceFilterOptions.Add(option);
            }

            SelectedInstanceFilter = InstanceFilterOptions.FirstOrDefault(option =>
                                     string.Equals(option.Id, selected, StringComparison.Ordinal))
                                 ?? InstanceFilterOptions[0];
        }
        finally
        {
            _suppressFilterRefresh = false;
        }

        ApplySessionFilter();
    }

    private bool FilterSession(object item)
    {
        if (item is not LogSessionRowViewModel row)
        {
            return false;
        }

        if (SelectedInstanceFilter is { Id.Length: > 0 } instance &&
            !string.Equals(row.Manifest.InstanceId, instance.Id, StringComparison.Ordinal))
        {
            return false;
        }

        if (SelectedStateFilter is { } state)
        {
            var filter = state.Id switch
            {
                "running" => SessionStateFilter.Running,
                "exited" => SessionStateFilter.Exited,
                "interrupted" => SessionStateFilter.Interrupted,
                "unknown" => SessionStateFilter.Unknown,
                _ => SessionStateFilter.All,
            };
            if (!row.MatchesState(filter))
            {
                return false;
            }
        }

        if (SelectedTimeFilter is { Range: { } range } &&
            DateTimeOffset.UtcNow - row.CreatedAtUtc > range)
        {
            return false;
        }

        var query = MetadataSearch.Trim();
        if (query.Length > 0 &&
            !row.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private void ApplySessionFilter()
    {
        if (_suppressFilterRefresh)
        {
            return;
        }

        SessionsView.Refresh();

        // 当前选中项被筛掉时保留筛选结果与空状态，不自动改看别的会话。
        if (SelectedSession is { } selected && !SessionsView.Cast<object>().Contains(selected))
        {
            SelectedSession = null;
        }

        OnPropertyChanged(nameof(EmptySessionsText));
        OnPropertyChanged(nameof(CanDeleteSelectedSession));
        OnPropertyChanged(nameof(HasDeletableSessions));
    }

    partial void OnSelectedInstanceFilterChanged(LogFilterOption value) => ApplySessionFilter();

    partial void OnSelectedStateFilterChanged(LogFilterOption value) => ApplySessionFilter();

    partial void OnSelectedTimeFilterChanged(LogTimeRangeOption value)
    {
        ApplySessionFilter();
        ApplyLineFilter();
    }

    partial void OnMetadataSearchChanged(string value) => ApplySessionFilter();

    partial void OnFilterTraceChanged(bool value)
    {
        SaveHiddenLevels();
        ApplyLineFilter();
    }

    partial void OnFilterDebugChanged(bool value)
    {
        SaveHiddenLevels();
        ApplyLineFilter();
    }

    partial void OnFilterInfoChanged(bool value)
    {
        SaveHiddenLevels();
        ApplyLineFilter();
    }

    partial void OnFilterWarnChanged(bool value)
    {
        SaveHiddenLevels();
        ApplyLineFilter();
    }

    partial void OnFilterErrorChanged(bool value)
    {
        SaveHiddenLevels();
        ApplyLineFilter();
    }

    partial void OnFilterFatalChanged(bool value)
    {
        SaveHiddenLevels();
        ApplyLineFilter();
    }

    partial void OnOnlyWarningsAndErrorsChanged(bool value)
    {
        SavePreference(LogDisplayKeys.OnlyWarningsAndErrors, value);
        ApplyLineFilter();
    }

    // 线程/Logger 过滤是逐字输入框：合并快速连击，只重建一次可见集合，
    // 避免每键入一个字符就清空并重新填充上千行（logs.md §6.2 输入必须即时响应）。
    partial void OnThreadFilterChanged(string value)
    {
        if (_suppressFilterRefresh)
        {
            return;
        }

        _filterDebounce?.Cancel();
        _filterDebounce?.Dispose();
        var cancellation = new CancellationTokenSource();
        _filterDebounce = cancellation;
        _ = DebounceFilterAsync(cancellation);
    }

    private async Task DebounceFilterAsync(CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(180, cancellation.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposed || cancellation.IsCancellationRequested)
        {
            return;
        }

        RebuildVisibleLines();
        await ReapplySearchAsync().ConfigureAwait(true);
    }

    partial void OnSearchCaseSensitiveChanged(bool value) => _ = ReapplySearchAsync();

    partial void OnSearchUseRegexChanged(bool value) => _ = ReapplySearchAsync();

    private void ApplyLineFilter()
    {
        RebuildVisibleLines();
        _ = ReapplySearchAsync();
    }

    partial void OnSelectedSessionChanged(LogSessionRowViewModel? value)
    {
        OnPropertyChanged(nameof(CanDiagnoseSession));
        OnPropertyChanged(nameof(CanDeleteSelectedSession));
        if (_disposed)
        {
            return;
        }

        if (!_suppressFilterRefresh &&
            value is not null &&
            _targetSessionId is { Length: > 0 } target &&
            !string.Equals(value.Id, target, StringComparison.Ordinal))
        {
            _targetSessionId = null;
            SetTargetUnavailable(string.Empty);
        }

        ResetSourceRead();
        ClearLoadedLines();
        Evidence.Clear();
        Sources.Clear();
        // 来源/证据签名与快照属于上一个会话，必须一起清空，否则新会话会被误判为“没有变化”。
        _sourceStates = [];
        _sourceSignature = string.Empty;
        _evidenceSignature = string.Empty;
        _evidenceArtifact = null;
        _evidenceAnchor = SessionEvidenceAnchor.Tail;
        NotifyEvidenceAnchorChanged();
        SelectedEvidence = null;
        SearchText = string.Empty;
        // F-09 S5：切换会话后停滞提示必须重新判定，不能沿用上一个会话的静默状态。
        SetStallHint(string.Empty);
        UpdateLineSelection([]);
        UpdateAutoCrashDiagnosis(value);

        if (value is null)
        {
            SessionSummary = string.Empty;
            SetSourceWarning(string.Empty);
            SetInspectorSelection(BuildInspectorContext());
            return;
        }

        SessionSummary = $"{value.InstanceName} · {value.StartedText} · {value.StateText}";
        _sessionSourcesLoad = LoadSourcesAsync(value);
        UpdateInspector(value);
    }

    private bool IsCurrentSession(LogSessionRowViewModel row) =>
        !_disposed && ReferenceEquals(SelectedSession, row);

    /// <summary>
    /// 读取来源/证据清单需要访问磁盘（文件存在性、大小与写入时间）。放到后台线程，
    /// 避免在会话切换时阻塞 UI；返回后再回到 UI 线程填充集合。
    /// </summary>
    private async Task LoadSourcesAsync(LogSessionRowViewModel row)
    {
        IReadOnlyList<SessionLogSourceInfo> sources;
        IReadOnlyList<SessionEvidenceItem> evidence;
        try
        {
            (sources, evidence) = await Task.Run(() => (
                _reader.DescribeSources(row.Session),
                _reader.DescribeEvidence(row.Session))).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "读取会话来源失败：{SessionId}", row.Id);
            return;
        }

        if (_disposed || !IsCurrentSession(row))
        {
            return;
        }

        ApplyEvidence(evidence, force: true);
        ApplySources(sources, evidence, selectPreferred: true);
    }

    /// <summary>
    /// 运行期来源刷新（logs.md §3.3：来源按实际可用性逐步出现）。会话开始时隔离日志可能
    /// 还没有写入、stdout 可能还是空文件、证据要等退出后才登记——这些变化都不会改
    /// manifest，所以必须按文件状态重新描述来源。否则页面会一直停在进入时的快照上，
    /// 表现为“游戏在跑，日志页却仍然显示上一次启动的共享 latest.log”。
    /// </summary>
    private async Task RefreshSourceStateAsync(LogSessionRowViewModel row, bool forceEvidence)
    {
        IReadOnlyList<SessionLogSourceInfo> sources;
        IReadOnlyList<SessionEvidenceItem> evidence;
        try
        {
            (sources, evidence) = await Task.Run(() => (
                _reader.DescribeSources(row.Session),
                _reader.DescribeEvidence(row.Session))).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "刷新会话来源失败：{SessionId}", row.Id);
            return;
        }

        if (_disposed || !IsCurrentSession(row))
        {
            return;
        }

        var sourcesChanged = !string.Equals(
            BuildSourceSignature(sources),
            _sourceSignature,
            StringComparison.Ordinal);
        var evidenceChanged = forceEvidence ||
                              !string.Equals(
                                  BuildEvidenceSignature(evidence),
                                  _evidenceSignature,
                                  StringComparison.Ordinal);
        if (!sourcesChanged && !evidenceChanged)
        {
            _sourceStates = sources;
            return;
        }

        if (evidenceChanged)
        {
            ApplyEvidence(evidence, force: true);
        }

        ApplySources(sources, evidence, selectPreferred: false);
    }

    /// <summary>来源身份签名：只包含决定“这是哪份日志、是否可用”的字段，不含每秒变化的大小。</summary>
    private static string BuildSourceSignature(IReadOnlyList<SessionLogSourceInfo> sources) =>
        string.Join(
            "|",
            sources.Select(source =>
                $"{source.Kind}/{source.Ownership}/{source.Availability}/{source.Path}/{source.Warning}"));

    private static string BuildEvidenceSignature(IReadOnlyList<SessionEvidenceItem> evidence) =>
        string.Join(
            "|",
            evidence.Select(item =>
                $"{item.Artifact.Id}/{item.Availability}/{item.Size}/{item.Detail}"));

    /// <summary>回填证据清单；仅在身份变化时重建，并按 Artifact Id 保留当前选中证据。</summary>
    private void ApplyEvidence(IReadOnlyList<SessionEvidenceItem> evidence, bool force)
    {
        var signature = BuildEvidenceSignature(evidence);
        if (!force && string.Equals(signature, _evidenceSignature, StringComparison.Ordinal))
        {
            return;
        }

        _evidenceSignature = signature;
        var selectedId = SelectedEvidence?.Artifact.Id;
        Evidence.Clear();
        foreach (var item in evidence)
        {
            Evidence.Add(new LogEvidenceRowViewModel(item, _localizer));
        }

        SelectedEvidence = selectedId is null
            ? null
            : Evidence.FirstOrDefault(item =>
                string.Equals(item.Artifact.Id, selectedId, StringComparison.Ordinal));
    }

    /// <summary>
    /// 用当前文件状态回填来源栏。身份未变的条目保留原实例，避免重建集合让选中项失效；
    /// 身份变化的条目就地替换，使选中来源切换到新的真实文件并重新读取正文。
    /// </summary>
    private void ApplySources(
        IReadOnlyList<SessionLogSourceInfo> sources,
        IReadOnlyList<SessionEvidenceItem> evidence,
        bool selectPreferred)
    {
        _sourceStates = sources;
        _sourceSignature = BuildSourceSignature(sources);

        var desired = new List<LogSourceViewModel>(sources.Count + 1);
        foreach (var source in sources)
        {
            desired.Add(new LogSourceViewModel(
                source.Kind,
                _localizer.Get("logs.source." + SourceKey(source.Kind)),
                source.Availability == SessionSourceAvailability.Available,
                _localizer.Get("logs.source.availability." + source.Availability) +
                (source.Size is { } size ? $" · {FormatBytes(size)}" : string.Empty),
                source.Warning,
                source.Ownership));
        }

        desired.Add(new LogSourceViewModel(
            SessionLogSourceKind.Evidence,
            _localizer.Get("logs.source.evidence"),
            evidence.Count > 0,
            evidence.Count == 0
                ? _localizer.Get("logs.source.availability.Missing")
                : _localizer.Get("logs.evidence.count", evidence.Count),
            evidence.Count == 0 ? _localizer.Get("logs.evidence.none") : null,
            null));

        var previousKind = selectPreferred ? (SessionLogSourceKind?)null : SelectedSource?.Kind;
        for (var index = 0; index < desired.Count; index++)
        {
            var item = desired[index];
            if (index >= Sources.Count)
            {
                Sources.Add(item);
                continue;
            }

            // 值相等的条目沿用原实例：来源栏不闪动，正文也不会被无谓重读。
            if (Equals(Sources[index], item))
            {
                continue;
            }

            var wasSelected = Equals(SelectedSource, Sources[index]);
            Sources[index] = item;
            if (wasSelected)
            {
                // 选中的来源换成了新的真实文件：跟随新实例，触发正文重读。
                SelectedSource = item;
            }
        }

        while (Sources.Count > desired.Count)
        {
            Sources.RemoveAt(Sources.Count - 1);
        }

        if (selectPreferred)
        {
            SelectedSource = Sources.FirstOrDefault(source => source.IsGameLog && source.IsAvailable)
                             ?? Sources.FirstOrDefault(source => source.IsAvailable)
                             ?? Sources.FirstOrDefault();
            return;
        }

        if (SelectedSource is null || !Sources.Contains(SelectedSource))
        {
            // 选中的条目被替换或消失：按原来源种类回到新实例，绝不停留在已移除的对象上。
            SelectedSource =
                (previousKind is { } kind ? Sources.FirstOrDefault(source => source.Kind == kind) : null)
                ?? Sources.FirstOrDefault(source => source.IsAvailable)
                ?? Sources.FirstOrDefault();
        }
    }

    partial void OnSelectedSourceChanged(LogSourceViewModel? value)
    {
        OnPropertyChanged(nameof(IsEvidenceSource));
        OnPropertyChanged(nameof(CanLoadOlder));
        NotifyEvidenceAnchorChanged();
        SetSourceWarning(value?.Warning ?? string.Empty);

        // F-09 S5：换来源重新判定，避免把另一个来源的静默算到当前来源上。
        SetStallHint(string.Empty);

        if (value is null || _disposed)
        {
            if (!_disposed)
            {
                ResetSourceRead();
            }

            return;
        }

        _selectedEvidence = null;
        _sourceLoad = LoadSourceAsync(value);
    }

    /// <summary>
    /// 等待当前来源的首屏读取完成；供测试与需要确定时序的调用方使用。
    /// 先等会话清单（磁盘枚举），再等来源清单（文件状态），最后等来源正文读取。
    /// </summary>
    public async Task WaitForSourceLoadAsync()
    {
        // 会话清单与来源清单可能因一次刷新/切换而替换，逐层等待当前链路完成。
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var sessions = _sessionsLoad;
            var sources = _sessionSourcesLoad;
            var content = _sourceLoad;
            await sessions.ConfigureAwait(true);
            await sources.ConfigureAwait(true);
            await content.ConfigureAwait(true);
            if (ReferenceEquals(sessions, _sessionsLoad)
                && ReferenceEquals(sources, _sessionSourcesLoad)
                && ReferenceEquals(content, _sourceLoad))
            {
                return;
            }
        }
    }

    private async Task LoadSourceAsync(LogSourceViewModel source)
    {
        if (SelectedSession is not { } row)
        {
            return;
        }

        var cancellationToken = ResetSourceRead();
        ClearLoadedLines();
        _evidenceArtifact = null;

        if (!source.IsAvailable)
        {
            SetSourceWarning(source.Warning ?? _localizer.Get("logs.reader.sourceUnavailable"));
            return;
        }

        try
        {
            if (source.IsEvidence)
            {
                if (SelectedEvidence is not { IsReadable: true } evidence)
                {
                    SelectedEvidence = Evidence.FirstOrDefault(item => item.IsReadable);
                    evidence = SelectedEvidence;
                }

                if (evidence is null)
                {
                    StatusMessage = _localizer.Get("logs.evidence.noReadable");
                    return;
                }

                await LoadEvidenceWindowAsync(
                    row,
                    source,
                    evidence,
                    DefaultEvidenceAnchor(evidence.Artifact)).ConfigureAwait(true);
                return;
            }

            var loaded = await _reader.ReadLatestAsync(row.Session, source.Kind, InitialChunkBytes, cancellationToken);
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            _sourceWindowStart = loaded.StartOffset;
            _sourceOffset = loaded.EndOffset;
            HasOlderLines = loaded.HasMoreBefore;
            await AppendLinesAsync(loaded.Lines, initial: true, cancellationToken).ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            StatusMessage = loaded.Error is not null
                ? _localizer.Get("logs.readError", loaded.Error)
                : loaded.SkippedPartialLine
                    ? _localizer.Get("logs.loadedTailPartial", _allLines.Count)
                    : _localizer.Get("logs.loadedTail", _allLines.Count);
            UpdateLoadedRangeText();
            if (Follow)
            {
                RequestScrollToEnd();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            _logger.LogWarning(exception, "读取日志来源失败：{SessionId}", row.Id);
            StatusMessage = _localizer.Get("logs.readError", exception.Message);
        }
    }

    /// <summary>
    /// 崩溃报告与 JVM 致命错误日志（hs_err）把结论写在开头：描述、异常类型、问题帧、信号/内存信息。
    /// 这些证据默认从开头读；其它证据（游戏日志、stdout/stderr、轮转归档）仍以最新内容为准。
    /// </summary>
    private static SessionEvidenceAnchor DefaultEvidenceAnchor(SessionArtifact artifact) =>
        artifact.Kind is SessionArtifactKinds.ClientCrashReport
            or SessionArtifactKinds.ServerCrashReport
            or SessionArtifactKinds.JvmFatalError
            ? SessionEvidenceAnchor.Head
            : SessionEvidenceAnchor.Tail;

    /// <summary>
    /// 读取证据的一段窗口。两种锚点都保留真实的字节偏移：可以继续向更早或更新翻阅，
    /// 也能从末尾直接跳到开头，不需要把整份证据载入内存。
    /// </summary>
    private async Task LoadEvidenceWindowAsync(
        LogSessionRowViewModel row,
        LogSourceViewModel source,
        LogEvidenceRowViewModel evidence,
        SessionEvidenceAnchor anchor)
    {
        var cancellationToken = ResetSourceRead();
        ClearLoadedLines();
        SelectedEvidence = evidence;
        _evidenceArtifact = evidence.Artifact;
        _evidenceAnchor = anchor;
        NotifyEvidenceAnchorChanged();

        try
        {
            var chunk = await _reader
                .ReadEvidenceAsync(row.Session, evidence.Artifact, InitialChunkBytes, anchor, cancellationToken)
                .ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            _sourceWindowStart = chunk.StartOffset;
            _sourceOffset = chunk.EndOffset;
            HasOlderLines = chunk.HasMoreBefore;
            HasNewerLines = chunk.HasMoreAfter;
            await AppendLinesAsync(chunk.Lines, initial: true, cancellationToken).ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            UpdateLoadedRangeText();
            StatusMessage = DescribeEvidenceStatus(evidence, chunk, anchor);
            if (anchor == SessionEvidenceAnchor.Head)
            {
                RequestScrollToStart();
            }
            else
            {
                RequestScrollToEnd();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            _logger.LogWarning(
                exception,
                "读取证据失败：{SessionId} {Kind}",
                row.Id,
                evidence.Artifact.Kind);
            StatusMessage = _localizer.Get("logs.readError", exception.Message);
        }
    }

    private string DescribeEvidenceStatus(
        LogEvidenceRowViewModel evidence,
        SessionLogChunk chunk,
        SessionEvidenceAnchor anchor)
    {
        if (chunk.Error is not null)
        {
            return _localizer.Get("logs.readError", chunk.Error);
        }

        if (anchor == SessionEvidenceAnchor.Head)
        {
            return chunk.HasMoreAfter || HasNewerLines
                ? _localizer.Get("logs.evidence.truncatedHead")
                : _localizer.Get("logs.evidence.previewHead", evidence.KindText);
        }

        return chunk.HasMoreBefore
            ? _localizer.Get("logs.evidence.truncatedTail")
            : _localizer.Get("logs.evidence.preview", evidence.KindText);
    }

    private void NotifyEvidenceAnchorChanged()
    {
        OnPropertyChanged(nameof(IsEvidenceHead));
        OnPropertyChanged(nameof(FollowsTail));
        OnPropertyChanged(nameof(CanLoadNewer));
    }

    private static string SourceKey(SessionLogSourceKind kind) =>
        kind switch
        {
            SessionLogSourceKind.GameLog => "gameLog",
            SessionLogSourceKind.Stdout => "stdout",
            SessionLogSourceKind.Stderr => "stderr",
            SessionLogSourceKind.Evidence => "evidence",
            _ => "gameLog",
        };

    private bool IsCurrent(LogSessionRowViewModel row, LogSourceViewModel source) =>
        IsCurrentSession(row) && ReferenceEquals(SelectedSource, source);

    private CancellationToken ResetSourceRead()
    {
        _sourceCancellation.Cancel();
        _sourceCancellation.Dispose();
        _sourceCancellation = new CancellationTokenSource();
        return _sourceCancellation.Token;
    }

    private void ClearLoadedLines()
    {
        _allLines.Clear();
        Lines.Clear();
        _matches.Clear();
        _currentMatchIndex = -1;
        SearchStatus = string.Empty;
        HasOlderLines = false;
        HasNewerLines = false;
        HasNewLines = false;
        _sourceOffset = 0;
        _sourceWindowStart = 0;
        LoadedRangeText = string.Empty;
        OnPropertyChanged(nameof(CanClearDisplay));
    }

    /// <summary>
    /// 增量追加日志行。解析（每行最多 4 个正则）放到后台线程；UI 线程只做有界增量插入，
    /// 不再每次清空并重建整个可见集合，也不逐行 <c>RemoveAt(0)</c>（logs.md §9 背压与锚点）。
    /// </summary>
    private async Task AppendLinesAsync(IReadOnlyList<string> rawLines, bool initial, CancellationToken cancellationToken)
    {
        if (rawLines.Count == 0)
        {
            return;
        }

        var createdAt = SelectedSession?.Manifest.CreatedAtUtc ?? DateTimeOffset.UtcNow;
        var startNumber = _allLines.Count + 1;

        var parsed = await Task.Run(() =>
        {
            var list = new List<LogLineViewModel>(rawLines.Count);
            var number = startNumber;
            foreach (var raw in rawLines)
            {
                cancellationToken.ThrowIfCancellationRequested();
                list.Add(new LogLineViewModel(number++, LogLineParser.Parse(raw, createdAt)));
            }

            return list;
        }, cancellationToken).ConfigureAwait(true);

        // 读取期间会话/来源可能已切换：过期结果直接丢弃，不能写进新视图。
        if (_disposed || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _allLines.AddRange(parsed);
        var excess = _allLines.Count - _maxLines;
        HashSet<LogLineViewModel>? removed = null;
        var trimmed = false;
        if (excess > 0)
        {
            // 显示上限按阅读方向裁剪：常规日志保留最近内容，按开头阅读的证据必须保留开头
            // （崩溃描述与问题帧就在开头），否则大文件会把错因裁掉。
            var keepHead = IsEvidenceHead;
            removed = keepHead
                ? new HashSet<LogLineViewModel>(_allLines.Skip(_maxLines))
                : new HashSet<LogLineViewModel>(_allLines.Take(excess));
            if (keepHead)
            {
                _allLines.RemoveRange(_maxLines, _allLines.Count - _maxLines);
            }
            else
            {
                _allLines.RemoveRange(0, excess);
            }

            for (var index = Lines.Count - 1; index >= 0; index--)
            {
                if (removed.Contains(Lines[index]))
                {
                    Lines.RemoveAt(index);
                }
            }

            trimmed = true;
            RenumberLines();
        }

        foreach (var line in parsed)
        {
            if (removed is not null && removed.Contains(line))
            {
                continue;
            }

            if (MatchesFilters(line))
            {
                Lines.Add(line);
            }
        }

        if (trimmed)
        {
            if (IsEvidenceHead)
            {
                HasNewerLines = true;
            }
            else
            {
                HasOlderLines = false;
            }

            StatusMessage = IsEvidenceHead
                ? _localizer.Get("logs.trimmedHead", _allLines.Count)
                : _localizer.Get("logs.trimmed", _allLines.Count);
        }

        OnPropertyChanged(nameof(CanLoadOlder));
        OnPropertyChanged(nameof(CanClearDisplay));

        if (!initial && !Follow)
        {
            HasNewLines = true;
        }
        else if (!initial)
        {
            RequestScrollToEnd();
        }

        UpdateLoadedRangeText();
        await ReapplySearchAsync().ConfigureAwait(true);
    }

    private void RenumberLines()
    {
        for (var index = 0; index < _allLines.Count; index++)
        {
            _allLines[index].DisplayNumber = index + 1;
        }
    }

    private void UpdateAutoCrashDiagnosis(LogSessionRowViewModel? session)
    {
        CrashFixFeedback = string.Empty;
        if (session?.Session.Manifest.ExitCode is not { } exitCode || exitCode == 0)
        {
            AutoCrashDiagnosis = null;
            OnPropertyChanged(nameof(HasAutoCrashDiagnosis));
            return;
        }

        string? snippet = null;
        try
        {
            var candidates = new[]
            {
                session.Session.StderrPath,
                session.Session.StdoutPath,
                Path.Combine(session.Session.DirectoryPath, "game.log"),
            };
            var sb = new System.Text.StringBuilder();
            foreach (var file in candidates)
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                // 读取尾部最多 64 KB 以定位异常堆栈，避免大日志文件阻塞 UI。
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var length = stream.Length;
                var start = Math.Max(0, length - 65536);
                stream.Seek(start, SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                sb.AppendLine(reader.ReadToEnd());
            }

            snippet = sb.ToString();
        }
        catch (Exception)
        {
        }

        var currentMemoryMb = ResolveSessionMemoryMb(session.Manifest.InstanceId);
        AutoCrashDiagnosis = Ecl.Minecraft.Diagnostics.CrashAutoDiagnosis.Analyze(exitCode, snippet, currentMemoryMb);
        OnPropertyChanged(nameof(HasAutoCrashDiagnosis));
    }

    private int ResolveSessionMemoryMb(string? instanceId)
    {
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            var instanceRaw = _settings.GetRawString("instance.java.memoryMb", instanceId);
            if (!string.IsNullOrWhiteSpace(instanceRaw) &&
                int.TryParse(instanceRaw.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var instanceMb) &&
                instanceMb >= 512)
            {
                return instanceMb;
            }
        }

        var globalRaw = _settings.GetRawString("java.memoryMb");
        if (!string.IsNullOrWhiteSpace(globalRaw) &&
            int.TryParse(globalRaw.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var globalMb) &&
            globalMb >= 512)
        {
            return globalMb;
        }

        return 4096;
    }

    [RelayCommand]
    private void ExecuteCrashFix(Ecl.Minecraft.Diagnostics.CrashFixSuggestion? suggestion)
    {
        if (suggestion is null)
        {
            return;
        }

        var instanceId = SelectedSession?.Manifest.InstanceId;
        var hasInstance = !string.IsNullOrWhiteSpace(instanceId);

        switch (suggestion.Kind)
        {
            case Ecl.Minecraft.Diagnostics.CrashFixActionKind.IncreaseMemory:
                {
                    if (!int.TryParse(suggestion.TargetValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var targetMb))
                    {
                        targetMb = Math.Clamp(ResolveSessionMemoryMb(instanceId) + 2048, 4096, 16384);
                    }

                    targetMb = Math.Clamp(targetMb, 1024, 65536);
                    var key = hasInstance ? "instance.java.memoryMb" : "java.memoryMb";
                    var scope = hasInstance ? instanceId : null;
                    if (_settings.TrySetRaw(key, targetMb.ToString(System.Globalization.CultureInfo.InvariantCulture), scope, out var error))
                    {
                        CrashFixFeedback = hasInstance
                            ? $"已将该实例最大内存调整为 {targetMb} MB，请重新启动游戏。"
                            : $"已将全局最大内存调整为 {targetMb} MB，请重新启动游戏。";
                        _logger.LogInformation("崩溃诊断一键修复：已将 {Key}（作用域：{Scope}）调整为 {MemoryMb} MB。", key, scope ?? "global", targetMb);
                    }
                    else
                    {
                        CrashFixFeedback = $"内存设置写入失败：{error ?? "未知错误"}";
                        _logger.LogWarning("崩溃诊断一键修复内存写入失败：{Error}", error);
                    }

                    break;
                }

            case Ecl.Minecraft.Diagnostics.CrashFixActionKind.SwitchJava:
                if (hasInstance && OpenInstanceRuntimeSettings is not null)
                {
                    OpenInstanceRuntimeSettings(instanceId!);
                    CrashFixFeedback = "已打开实例工作区，请在 Java 卡片中切换兼容运行时。";
                }
                else
                {
                    OpenJavaSettings?.Invoke();
                    CrashFixFeedback = "已打开全局 Java 管理设置。";
                }

                _logger.LogInformation("崩溃诊断一键修复：引导切换 Java（目标：Java {Target}，实例：{Instance}）。", suggestion.TargetValue ?? "auto", instanceId ?? "global");
                break;

            case Ecl.Minecraft.Diagnostics.CrashFixActionKind.OpenModsBisect:
                if (hasInstance && OpenInstanceModsBisect is not null)
                {
                    OpenInstanceModsBisect(instanceId!);
                    CrashFixFeedback = "已打开实例模组页，可点击「二分排错」定位冲突模组。";
                    _logger.LogInformation("崩溃诊断一键修复：打开实例 {Instance} 模组页执行二分排错。", instanceId);
                }
                else
                {
                    CrashFixFeedback = "无法定位目标实例，请手动打开对应实例的模组页。";
                }

                break;

            case Ecl.Minecraft.Diagnostics.CrashFixActionKind.InstallMissingDependency:
                if (hasInstance && OpenDependencySearch is not null)
                {
                    OpenDependencySearch(instanceId!, suggestion.TargetValue);
                    CrashFixFeedback = string.IsNullOrWhiteSpace(suggestion.TargetValue)
                        ? "已打开下载中心模组浏览页。"
                        : $"已在下载中心搜索缺失前置：{suggestion.TargetValue}";
                    _logger.LogInformation("崩溃诊断一键修复：搜索实例 {Instance} 的缺失前置 {Dependency}。", instanceId, suggestion.TargetValue ?? "(unknown)");
                }
                else
                {
                    CrashFixFeedback = "无法定位目标实例，请手动前往下载中心安装前置模组。";
                }

                break;

            case Ecl.Minecraft.Diagnostics.CrashFixActionKind.CheckGraphicsDriver:
                if (hasInstance && OpenInstanceShaders is not null)
                {
                    OpenInstanceShaders(instanceId!);
                    CrashFixFeedback = "已打开实例光影包页，可尝试关闭光影或更新显卡驱动后重试。";
                }
                else if (hasInstance && OpenInstanceRuntimeSettings is not null)
                {
                    OpenInstanceRuntimeSettings(instanceId!);
                    CrashFixFeedback = "已打开实例工作区，请检查显卡驱动与渲染设置。";
                }

                _logger.LogInformation("崩溃诊断一键修复：引导检查实例 {Instance} 的显卡/光影设置。", instanceId ?? "global");
                break;
        }
    }

    private void RebuildVisibleLines()
    {
        Lines.Clear();
        foreach (var line in _allLines)
        {
            if (MatchesFilters(line))
            {
                Lines.Add(line);
            }
        }

        OnPropertyChanged(nameof(CanLoadOlder));
        OnPropertyChanged(nameof(CanClearDisplay));
    }

    private bool MatchesFilters(LogLineViewModel line)
    {
        if (OnlyWarningsAndErrors && !line.IsWarning && !line.IsError)
        {
            return false;
        }

        var allowed = line.Level switch
        {
            Microsoft.Extensions.Logging.LogLevel.Trace => FilterTrace,
            Microsoft.Extensions.Logging.LogLevel.Debug => FilterDebug,
            Microsoft.Extensions.Logging.LogLevel.Information => FilterInfo,
            Microsoft.Extensions.Logging.LogLevel.Warning => FilterWarn,
            Microsoft.Extensions.Logging.LogLevel.Error => FilterError,
            Microsoft.Extensions.Logging.LogLevel.Critical => FilterFatal,
            // 无法解析级别的行不被丢弃：用户仍然能看到原始文本。
            _ => true,
        };
        if (!allowed)
        {
            return false;
        }

        if (SelectedTimeFilter is { Range: { } range } &&
            line.Timestamp is { } timestamp &&
            DateTimeOffset.Now - timestamp > range)
        {
            return false;
        }

        var thread = ThreadFilter.Trim();
        if (thread.Length > 0 &&
            !line.Thread.Contains(thread, StringComparison.OrdinalIgnoreCase) &&
            !line.Logger.Contains(thread, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private void UpdateLoadedRangeText()
    {
        LoadedRangeText = _allLines.Count == 0
            ? string.Empty
            : _localizer.Get("logs.range", _allLines[0].DisplayNumber, _allLines[^1].DisplayNumber, _allLines.Count);
    }

    [RelayCommand]
    private void ToggleFollow()
    {
        Follow = !Follow;
        if (Follow)
        {
            HasNewLines = false;
            _ = DrainPendingAsync();
            RequestScrollToEnd();
        }
    }

    [RelayCommand]
    private void ToggleWrap() => AutoWrap = !AutoWrap;

    /// <summary>F-09 S4：切换“启动失败后自动打开日志”。只改导航偏好，不影响采集。</summary>
    [RelayCommand]
    private void ToggleAutoOpenOnFailure() => AutoOpenOnFailure = !AutoOpenOnFailure;

    [RelayCommand]
    private void ToggleSessionList()
    {
        IsSessionListOpen = !IsSessionListOpen;
        OnPropertyChanged(nameof(ShowSessionSplitter));
    }

    [RelayCommand]
    private void ClearFilters()
    {
        _suppressFilterRefresh = true;
        try
        {
            OnlyWarningsAndErrors = false;
            FilterTrace = true;
            FilterDebug = true;
            FilterInfo = true;
            FilterWarn = true;
            FilterError = true;
            FilterFatal = true;
            ThreadFilter = string.Empty;
            MetadataSearch = string.Empty;
            SelectedStateFilter = StateFilterOptions[0];
            SelectedTimeFilter = TimeFilterOptions[0];
            SelectedInstanceFilter = InstanceFilterOptions[0];
            _instanceFocusId = null;
            _instanceFocusName = null;
            SetInstanceFocus(string.Empty);
        }
        finally
        {
            _suppressFilterRefresh = false;
        }

        ApplySessionFilter();
        RebuildVisibleLines();
        OnPropertyChanged(nameof(EmptySessionsText));
        OnPropertyChanged(nameof(CanDeleteSelectedSession));
        OnPropertyChanged(nameof(HasDeletableSessions));
    }

    [RelayCommand]
    private async Task SearchAsync() => await ReapplySearchAsync().ConfigureAwait(true);

    /// <summary>
    /// 重新计算命中。小集合同步完成（保持低延迟与确定性），大集合移出 UI 线程并支持取消；
    /// 新查询到来时旧查询被取消，旧结果不会写回（logs.md §6.2）。
    /// </summary>
    private async Task ReapplySearchAsync()
    {
        var version = ++_searchVersion;
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;

        // 只清除上一轮命中标记（O(命中数)），不要每次追加都遍历全部已加载行。
        foreach (var line in _matches)
        {
            line.IsMatch = false;
            line.IsCurrentMatch = false;
        }

        _matches.Clear();
        _currentMatchIndex = -1;

        var query = SearchText.Trim();
        if (query.Length == 0)
        {
            SearchStatus = string.Empty;
            return;
        }

        Func<string, bool> predicate;
        if (SearchUseRegex)
        {
            Regex regex;
            try
            {
                regex = new Regex(
                    query,
                    SearchCaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase,
                    TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException exception)
            {
                SearchStatus = _localizer.Get("logs.search.invalid", exception.Message);
                return;
            }

            predicate = text =>
            {
                try
                {
                    return regex.IsMatch(text);
                }
                catch (RegexMatchTimeoutException)
                {
                    return false;
                }
            };
        }
        else
        {
            var comparison = SearchCaseSensitive
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;
            predicate = text => text.Contains(query, comparison);
        }

        var snapshot = _allLines.ToArray();
        LogLineViewModel[] hits;
        if (snapshot.Length <= SynchronousSearchThreshold)
        {
            hits = snapshot
                .Where(line => MatchesFilters(line) && predicate(line.Raw))
                .ToArray();
        }
        else
        {
            var cancellation = new CancellationTokenSource();
            _searchCancellation = cancellation;
            try
            {
                hits = await Task.Run(
                    () =>
                    {
                        var result = new List<LogLineViewModel>();
                        foreach (var line in snapshot)
                        {
                            cancellation.Token.ThrowIfCancellationRequested();
                            if (MatchesFilters(line) && predicate(line.Raw))
                            {
                                result.Add(line);
                            }
                        }

                        return result.ToArray();
                    },
                    cancellation.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (version != _searchVersion || _disposed)
        {
            return;
        }

        foreach (var line in hits)
        {
            line.IsMatch = true;
        }

        _matches.AddRange(hits);
        SearchStatus = _matches.Count == 0
            ? _localizer.Get("logs.search.none")
            : HasOlderLines || _maxLines < MaxLines
                ? _localizer.Get("logs.search.atLeast", _matches.Count)
                : _localizer.Get("logs.search.count", _matches.Count);

        if (_matches.Count > 0)
        {
            SelectMatch(0);
        }
    }

    [RelayCommand]
    private void NextMatch() => MoveMatch(1);

    [RelayCommand]
    private void PreviousMatch() => MoveMatch(-1);

    private void MoveMatch(int direction)
    {
        if (_matches.Count == 0)
        {
            return;
        }

        var next = _currentMatchIndex < 0
            ? (direction > 0 ? 0 : _matches.Count - 1)
            : (_currentMatchIndex + direction + _matches.Count) % _matches.Count;
        SelectMatch(next);
    }

    private void SelectMatch(int index)
    {
        if (index < 0 || index >= _matches.Count)
        {
            return;
        }

        if (_currentMatchIndex >= 0 && _currentMatchIndex < _matches.Count)
        {
            _matches[_currentMatchIndex].IsCurrentMatch = false;
        }

        _currentMatchIndex = index;
        var line = _matches[index];
        line.IsCurrentMatch = true;
        SelectedLine = line;
        OnPropertyChanged(nameof(SearchStatus));
        RequestScrollToLine(line);
    }

    [RelayCommand]
    private async Task LoadOlderAsync()
    {
        if (!CanLoadOlder || SelectedSession is not { } row || SelectedSource is not { } source)
        {
            return;
        }

        var cancellationToken = _sourceCancellation.Token;
        try
        {
            // 证据同样按真实字节偏移分页；重新读取末尾会重复追加同一段内容。
            var chunk = source.IsEvidence
                ? await _reader.ReadEvidenceBeforeAsync(
                    row.Session,
                    _evidenceArtifact!,
                    _sourceWindowStart,
                    InitialChunkBytes, cancellationToken)
                : await _reader.ReadBeforeAsync(row.Session, source.Kind, _sourceWindowStart, InitialChunkBytes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (chunk.Error is { } error)
            {
                StatusMessage = _localizer.Get("logs.readError", error);
                return;
            }

            var createdAt = row.Manifest.CreatedAtUtc;
            var prepended = await Task.Run(() => chunk.Lines
                .Select(raw => LogLineParser.Parse(raw, createdAt))
                .Select(parsed => new LogLineViewModel(0, parsed))
                .ToList(), cancellationToken).ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            if (chunk.Lines.Count == 0)
            {
                HasOlderLines = false;
                return;
            }

            _sourceWindowStart = chunk.StartOffset;
            HasOlderLines = chunk.HasMoreBefore;
            if (source.IsEvidence)
            {
                HasNewerLines = chunk.HasMoreAfter;
            }

            var capacity = Math.Max(0, _maxLines - _allLines.Count);
            if (prepended.Count > capacity)
            {
                prepended.RemoveRange(0, prepended.Count - capacity);
                HasOlderLines = true;
            }

            _allLines.InsertRange(0, prepended);
            RenumberLines();
            RebuildVisibleLines();
            await ReapplySearchAsync().ConfigureAwait(true);
            UpdateLoadedRangeText();
            StatusMessage = _localizer.Get("logs.loadedOlder", prepended.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            StatusMessage = _localizer.Get("logs.readError", exception.Message);
        }
    }

    /// <summary>证据向更新方向继续读取（从开头锚点读起时，调用栈在末尾）。</summary>
    [RelayCommand]
    private async Task LoadNewerAsync()
    {
        if (!CanLoadNewer ||
            SelectedSession is not { } row ||
            SelectedSource is not { IsEvidence: true } source ||
            _evidenceArtifact is not { } artifact)
        {
            return;
        }

        var cancellationToken = _sourceCancellation.Token;
        try
        {
            var chunk = await _reader
                .ReadEvidenceAfterAsync(row.Session, artifact, _sourceOffset, InitialChunkBytes, cancellationToken)
                .ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            if (chunk.Error is { } error)
            {
                StatusMessage = _localizer.Get("logs.readError", error);
                return;
            }

            if (chunk.Lines.Count == 0)
            {
                HasNewerLines = false;
                return;
            }

            _sourceOffset = chunk.EndOffset;
            HasNewerLines = chunk.HasMoreAfter;
            var beforeCount = _allLines.Count;
            await AppendLinesAsync(chunk.Lines, initial: false, cancellationToken).ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            // 证据分页不是实时日志：“有新日志”提示与跟随暂停无关。
            HasNewLines = false;
            UpdateLoadedRangeText();
            RequestScrollToEnd();
            // 显示上限已经裁掉刚读到的内容时，不要把上限说明改写成“已加载 N 行”。
            if (beforeCount + chunk.Lines.Count <= _maxLines)
            {
                StatusMessage = _localizer.Get("logs.loadedNewer", chunk.Lines.Count);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            StatusMessage = _localizer.Get("logs.readError", exception.Message);
        }
    }

    /// <summary>证据直接跳到开头：崩溃报告的关键信息在第一屏，不必逐段向更早翻阅。</summary>
    [RelayCommand]
    private Task JumpEvidenceToHeadAsync() => JumpEvidenceAsync(SessionEvidenceAnchor.Head);

    /// <summary>证据直接跳到末尾：长调用栈的尾部仍可一次到达。</summary>
    [RelayCommand]
    private Task JumpEvidenceToTailAsync() => JumpEvidenceAsync(SessionEvidenceAnchor.Tail);

    private async Task JumpEvidenceAsync(SessionEvidenceAnchor anchor)
    {
        if (IsEvidenceHead == (anchor == SessionEvidenceAnchor.Head) &&
            _allLines.Count > 0 &&
            !HasOlderLines &&
            !HasNewerLines)
        {
            // 已经完整显示整份证据：重复读取没有必要。
            return;
        }

        if (SelectedSession is not { } row ||
            SelectedSource is not { IsEvidence: true } source ||
            SelectedEvidence is not { IsReadable: true } evidence)
        {
            return;
        }

        await LoadEvidenceWindowAsync(row, source, evidence, anchor).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PreviewEvidenceAsync(LogEvidenceRowViewModel? evidence)
    {
        if (evidence is null ||
            SelectedSession is not { } row ||
            SelectedSource is not { IsEvidence: true } source)
        {
            return;
        }

        SelectedEvidence = evidence;
        if (!evidence.IsReadable)
        {
            StatusMessage = _localizer.Get("logs.evidence.unreadable", evidence.KindText);
            return;
        }

        await LoadEvidenceWindowAsync(row, source, evidence, DefaultEvidenceAnchor(evidence.Artifact))
            .ConfigureAwait(true);
    }

    [RelayCommand]
    private void CopySessionId(LogSessionRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(row.Id);
            StatusMessage = _localizer.Get("logs.copiedSessionId", row.Id);
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or System.Threading.ThreadStateException)
        {
            StatusMessage = _localizer.Get("logs.clipboardFailed", exception.Message);
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (SelectedSession is not { } row)
        {
            return;
        }

        OpenSessionFolder(row);
    }

    [RelayCommand]
    private void OpenSessionFolder(LogSessionRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (!Directory.Exists(row.DirectoryPath))
        {
            StatusMessage = _localizer.Get("logs.folderUnavailable");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(row.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            StatusMessage = _localizer.Get("logs.folderFailed", exception.Message);
        }
    }

    [RelayCommand]
    private void DiagnoseSession()
    {
        if (SelectedSession is not { } row)
        {
            return;
        }

        OpenDiagnosis?.Invoke(row.Manifest.InstanceId, row.Id);
    }

    /// <summary>
    /// 清空当前阅读器中已显示的日志行（不删除磁盘日志文件）；
    /// 保留当前读取偏移，正在运行中的会话后续新产生的日志仍会继续追加显示。
    /// </summary>
    [RelayCommand]
    private void ClearDisplay()
    {
        if (!CanClearDisplay)
        {
            return;
        }

        _allLines.Clear();
        Lines.Clear();
        _matches.Clear();
        _currentMatchIndex = -1;
        SearchStatus = string.Empty;
        HasOlderLines = false;
        HasNewerLines = false;
        HasNewLines = false;
        LoadedRangeText = string.Empty;
        UpdateLineSelection([]);
        OnPropertyChanged(nameof(CanLoadOlder));
        OnPropertyChanged(nameof(CanLoadNewer));
        OnPropertyChanged(nameof(CanClearDisplay));
        StatusMessage = _localizer.Get("logs.clearedDisplay");
    }

    /// <summary>删除单个已结束的日志会话（磁盘目录与会话列表条目一并清理）。</summary>
    [RelayCommand]
    private async Task DeleteSessionAsync(LogSessionRowViewModel? target)
    {
        var row = target ?? SelectedSession;
        if (row is null)
        {
            return;
        }

        if (!IsSessionDeletable(row))
        {
            StatusMessage = _localizer.Get("logs.deleteSession.runningForbidden");
            return;
        }

        var confirmed = _dialogService.Confirm(
            _localizer.Get("logs.deleteSession.confirmTitle"),
            _localizer.Get("logs.deleteSession.confirmMessage", row.Title));
        if (!confirmed)
        {
            return;
        }

        var result = await Task.Run(() => _sessions.DeleteSession(row.Id)).ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }

        if (!result.IsSuccess)
        {
            StatusMessage = result.Error?.Message ?? _localizer.Get("logs.deleteSession.runningForbidden");
            return;
        }

        var wasSelected = ReferenceEquals(SelectedSession, row);
        _rows.Remove(row);
        Sessions.Remove(row);
        SessionsView.Refresh();
        RebuildInstanceFilterOptions();

        if (wasSelected)
        {
            SelectedSession = SessionsView.Cast<LogSessionRowViewModel>().FirstOrDefault();
            if (SelectedSession is null)
            {
                ClearLoadedLines();
            }
        }

        OnPropertyChanged(nameof(EmptySessionsText));
        OnPropertyChanged(nameof(CanDeleteSelectedSession));
        OnPropertyChanged(nameof(HasDeletableSessions));
        StatusMessage = _localizer.Get("logs.deleteSession.deleted", row.Title);
    }

    /// <summary>一键清空所有已结束的历史日志会话（自动跳过仍在运行中的会话）。</summary>
    [RelayCommand]
    private async Task ClearFinishedSessionsAsync()
    {
        var targets = _rows.Where(IsSessionDeletable).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        var confirmed = _dialogService.Confirm(
            _localizer.Get("logs.clearHistory.confirmTitle"),
            _localizer.Get("logs.clearHistory.confirmMessage", targets.Count));
        if (!confirmed)
        {
            return;
        }

        var deletedRows = new List<LogSessionRowViewModel>();
        foreach (var row in targets)
        {
            var result = await Task.Run(() => _sessions.DeleteSession(row.Id)).ConfigureAwait(true);
            if (result.IsSuccess)
            {
                deletedRows.Add(row);
            }
        }

        if (_disposed)
        {
            return;
        }

        foreach (var row in deletedRows)
        {
            _rows.Remove(row);
            Sessions.Remove(row);
        }

        SessionsView.Refresh();
        RebuildInstanceFilterOptions();

        if (SelectedSession is not null && !_rows.Contains(SelectedSession))
        {
            SelectedSession = SessionsView.Cast<LogSessionRowViewModel>().FirstOrDefault();
            if (SelectedSession is null)
            {
                ClearLoadedLines();
            }
        }

        OnPropertyChanged(nameof(EmptySessionsText));
        OnPropertyChanged(nameof(CanDeleteSelectedSession));
        OnPropertyChanged(nameof(HasDeletableSessions));
        StatusMessage = _localizer.Get("logs.clearHistory.cleared", deletedRows.Count);
    }

    private static bool IsSessionDeletable(LogSessionRowViewModel row) =>
        row.Manifest.State is not (
            GameSessionState.Preparing or
            GameSessionState.Starting or
            GameSessionState.Running or
            GameSessionState.GameExitedDraining);

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (SelectedSession is not { } row)
        {
            return;
        }

        await ExportSessionCoreAsync(row);
    }

    [RelayCommand]
    private async Task ExportSessionAsync(LogSessionRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        await ExportSessionCoreAsync(row);
    }

    private async Task ExportSessionCoreAsync(LogSessionRowViewModel row)
    {
        if (IsBusy)
        {
            return;
        }

        var defaultPath = Path.Combine(_paths.LogsDirectory, "diagnostics", $"ecl-session-{row.Id}.zip");
        var dialog = new LogExportDialogViewModel(
            row,
            Evidence,
            defaultPath,
            _localizer);
        var accepted = await ShowExportDialogAsync(row, dialog);
        if (!accepted)
        {
            return;
        }

        await RunExportAsync(row, defaultPath, new SessionExportOptions { Redact = dialog.Redact });
    }

    private async Task<bool> ShowExportDialogAsync(LogSessionRowViewModel row, LogExportDialogViewModel dialog)
    {
        try
        {
            var result = await _dialogs.ShowAsync(new DialogRequest
            {
                Title = _localizer.Get("logs.export.title"),
                Content = dialog,
                InitialFocus = DialogInitialFocus.Primary,
                Severity = DialogSeverity.Warning,
                MinWidth = 480,
                MaxWidth = 680,
                MinHeight = 360,
                MaxHeight = 620,
            });
            return result.IsPrimary;
        }
        catch (DialogHostUnavailableException)
        {
            // 宿主尚未附加时回退到兼容确认；仍显示范围与隐私提示，不静默导出。
            return _dialogService.Confirm(
                _localizer.Get("logs.export.title"),
                _localizer.Get("logs.export.fallbackConfirm", row.Id, dialog.OutputPath));
        }
    }

    private async Task RunExportAsync(
        LogSessionRowViewModel row,
        string outputPath,
        SessionExportOptions options)
    {
        IsBusy = true;
        using var cancellation = new CancellationTokenSource();
        using var operation = _operations.Begin(new OperationStart
        {
            Kind = OperationKind.Export,
            Title = _localizer.Get("logs.export.taskTitle", row.InstanceName),
            StageId = "session-export",
            Source = "ECL",
            CanCancel = true,
            CanRetry = false,
        });
        _operations.AttachControl(operation.Id, new OperationControl(cancellation));
        operation.Report(new OperationProgressUpdate
        {
            StageId = "session-export",
            StageText = _localizer.Get("logs.export.running"),
            CurrentItem = row.Id,
        });

        try
        {
            var result = await _exporter.ExportAsync(row.Id, outputPath, options, cancellation.Token);
            if (result.IsSuccess)
            {
                var exported = result.Value!;
                operation.Complete(new OperationProgressUpdate
                {
                    StageId = "session-export",
                    StageText = _localizer.Get("logs.export.completed"),
                });
                StatusMessage = exported.Missing.Count == 0
                    ? _localizer.Get("logs.export.success", exported.OutputPath)
                    : _localizer.Get("logs.export.successWithMissing", exported.OutputPath, exported.Missing.Count);
            }
            else
            {
                operation.Fail(new OperationError(
                    OperationErrorKind.LocalIO,
                    result.Error?.Code ?? "session.export.failed",
                    result.Error?.Message ?? _localizer.Get("logs.export.failed", string.Empty)));
                StatusMessage = _localizer.Get("logs.export.failed", result.Error?.Message ?? string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            operation.Cancel();
            StatusMessage = _localizer.Get("logs.export.cancelled");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            operation.Fail(new OperationError(
                OperationErrorKind.LocalIO,
                "session.export.failed",
                exception.Message));
            StatusMessage = _localizer.Get("logs.export.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CopyLine(LogLineViewModel? line)
    {
        if (line is null)
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(line.CopyText);
            StatusMessage = _localizer.Get("logs.copiedLines", 1);
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or System.Threading.ThreadStateException)
        {
            StatusMessage = _localizer.Get("logs.clipboardFailed", exception.Message);
        }
    }

    [RelayCommand]
    private void CopyLines()
    {
        var text = SelectionCopyText();
        if (text.Length == 0)
        {
            StatusMessage = _localizer.Get("logs.selectionHint");
            return;
        }

        CopyToClipboard(text, SelectedLines().Count);
    }

    /// <summary>F-09 S8：复制当前可见范围（过滤/搜索后的视图范围），不改动原始日志。</summary>
    [RelayCommand]
    private void CopyVisibleLines()
    {
        if (Lines.Count == 0)
        {
            StatusMessage = _localizer.Get("logs.selectionHint");
            return;
        }

        CopyToClipboard(VisibleCopyText(), Lines.Count);
    }

    /// <summary>多选取中的原始文本（按显示顺序）；没有多选时退回当前单行。</summary>
    public string SelectionCopyText() =>
        string.Join(Environment.NewLine, SelectedLines().Select(line => line.CopyText));

    /// <summary>当前可见范围的原始文本（按显示顺序）。</summary>
    public string VisibleCopyText() =>
        string.Join(Environment.NewLine, Lines.Select(line => line.CopyText));

    /// <summary>
    /// F-09 S8：视图的多选结果。WPF <c>SelectedItems</c> 不可直接绑定，由视图的
    /// <c>SelectionChanged</c> 推进来；单选仍更新 <see cref="SelectedLine"/> 以保持既有语义。
    /// </summary>
    public void UpdateLineSelection(IReadOnlyList<LogLineViewModel> lines)
    {
        _selectedLines.Clear();
        _selectedLines.AddRange(lines);
        SelectedLineCount = _selectedLines.Count;
        SelectedLine = _selectedLines.Count > 0 ? _selectedLines[^1] : null;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CopySelectedText));
    }

    /// <summary>多选结果按显示顺序返回；没有多选时退回当前单行。</summary>
    private List<LogLineViewModel> SelectedLines()
    {
        if (_selectedLines.Count > 0)
        {
            return _selectedLines.OrderBy(line => line.DisplayNumber).ToList();
        }

        return SelectedLine is { } line ? [line] : [];
    }

    private void CopyToClipboard(string text, int count)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            StatusMessage = _localizer.Get("logs.copiedLines", count);
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or System.Threading.ThreadStateException)
        {
            StatusMessage = _localizer.Get("logs.clipboardFailed", exception.Message);
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _ = PollAsync();
    }

    /// <summary>测试与定时器共用的增量轮询入口。</summary>
    public async Task PollAsync()
    {
        if (_disposed || _polling || !_sourceLoad.IsCompleted || SelectedSession is not { } row)
        {
            return;
        }

        _polling = true;
        try
        {
            var current = await Task.Run(() => _sessions.Get(row.Id)).ConfigureAwait(true);
            if (!IsCurrentSession(row))
            {
                return;
            }

            if (current is null)
            {
                SetTargetUnavailable(_localizer.Get("logs.targetUnavailable", row.Id));
                SelectedSession = null;
                return;
            }

            var manifestChanged = current.Manifest.UpdatedAtUtc != row.Manifest.UpdatedAtUtc ||
                                  current.Manifest.State != row.Manifest.State;
            if (manifestChanged)
            {
                row.Refresh(current.Manifest, current.DirectoryPath);
                OnPropertyChanged(nameof(CanDeleteSelectedSession));
                OnPropertyChanged(nameof(HasDeletableSessions));
                SessionSummary = $"{row.InstanceName} · {row.StartedText} · {row.StateText}";
                UpdateInspector(row);
            }

            // 来源可用性会随文件状态变化（隔离日志开始写入、stdout 产生输出、退出后登记证据），
            // 这些变化不改 manifest，必须按文件状态刷新，不能停在进入页面时的快照。
            await RefreshSourceStateAsync(row, forceEvidence: manifestChanged);
            if (!_sourceLoad.IsCompleted)
            {
                // 选中的来源刚被替换，正文正在重新读取；此时按偏移增量读取会重复追加整份文件。
                return;
            }

            if (SelectedSource is not { IsAvailable: true, IsEvidence: false } source)
            {
                return;
            }

            await DrainPendingAsync();
            if (IsCurrent(row, source))
            {
                UpdateStallHint(row, source);
            }
        }
        finally
        {
            _polling = false;
        }
    }

    /// <summary>
    /// F-09 S5：运行期停滞提示。只用两个信号：来源文件的最后写入时间（证据）与该会话已运行较久。
    /// 静默本身不是卡死证据（加载、暂停、GC 都会静默），因此提示必须带不确定性；
    /// 控制台模式没有 stdout/stderr 采集时更要说清“静默不代表无输出”。
    /// </summary>
    private void UpdateStallHint(LogSessionRowViewModel row, LogSourceViewModel source)
    {
        var manifest = row.Manifest;
        if (manifest.State is not (GameSessionState.Running or GameSessionState.Starting))
        {
            SetStallHint(string.Empty);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var startedAt = manifest.ProcessStartedAtUtc ?? manifest.CreatedAtUtc;
        if (now - startedAt < HomeLaunchPresentation.LongRunningAfter)
        {
            SetStallHint(string.Empty);
            return;
        }

        // 来源状态来自最近一次轮询描述，不在 UI 线程上再做一次磁盘探测（性能交接 §4）。
        var info = _sourceStates.FirstOrDefault(item => item.Kind == source.Kind);

        var consoleMode = string.Equals(manifest.CaptureMode, SessionCaptureModes.Console, StringComparison.Ordinal);
        if (consoleMode && info is not { Availability: SessionSourceAvailability.Available })
        {
            // 没有进程输出采集：静默不代表进程没有输出，不能把空洞说成“无输出”。
            SetStallHint(_localizer.Get("logs.stall.captureGap"));
            return;
        }

        if (info?.LastWriteTimeUtc is not { } lastWrite)
        {
            SetStallHint(string.Empty);
            return;
        }

        var silentFor = now - lastWrite;
        if (silentFor < HomeLaunchPresentation.SilentOutputAfter)
        {
            SetStallHint(string.Empty);
            return;
        }

        var seconds = (int)silentFor.TotalSeconds;
        if (consoleMode)
        {
            SetStallHint(_localizer.Get("logs.stall.captureGap"));
            return;
        }

        SetStallHint(manifest.ProcessId is null
            ? _localizer.Get("logs.stall.unverified", seconds)
            : _localizer.Get("logs.stall.silent", seconds));
    }

    private void SetStallHint(string hint)
    {
        if (string.Equals(StallHint, hint, StringComparison.Ordinal))
        {
            return;
        }

        StallHint = hint;
        OnPropertyChanged(nameof(HasStallHint));
    }

    #region 显示偏好（F-09 S4/S8）

    private void LoadDisplayPreferences()
    {
        _loadingDisplayPreferences = true;
        try
        {
            AutoWrap = ReadPreference(LogDisplayKeys.AutoWrap, defaultValue: false);
            Follow = ReadPreference(LogDisplayKeys.Follow, defaultValue: true);
            OnlyWarningsAndErrors = ReadPreference(LogDisplayKeys.OnlyWarningsAndErrors, defaultValue: false);
            AutoOpenOnFailure = ReadPreference(LogDisplayKeys.AutoOpenOnFailure, defaultValue: false);

            var hidden = ParseHiddenLevels(_settings.GetRawString(LogDisplayKeys.HiddenLevels));
            FilterTrace = !hidden.Contains(Microsoft.Extensions.Logging.LogLevel.Trace);
            FilterDebug = !hidden.Contains(Microsoft.Extensions.Logging.LogLevel.Debug);
            FilterInfo = !hidden.Contains(Microsoft.Extensions.Logging.LogLevel.Information);
            FilterWarn = !hidden.Contains(Microsoft.Extensions.Logging.LogLevel.Warning);
            FilterError = !hidden.Contains(Microsoft.Extensions.Logging.LogLevel.Error);
            FilterFatal = !hidden.Contains(Microsoft.Extensions.Logging.LogLevel.Critical);
        }
        finally
        {
            _loadingDisplayPreferences = false;
        }
    }

    /// <summary>未显式保存时使用页面默认值：不把“从未设置”解释成 false。</summary>
    private bool ReadPreference(string key, bool defaultValue) =>
        _settings.GetSource(key) == SettingsValueSource.Default
            ? defaultValue
            : _settings.Get<bool>(key);

    private void SavePreference(string key, bool value)
    {
        if (_loadingDisplayPreferences)
        {
            return;
        }

        try
        {
            _settings.TrySetRaw(key, value ? "true" : "false", null, out _);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "保存日志显示偏好失败：{Key}", key);
        }
    }

    private void SaveHiddenLevels()
    {
        if (_loadingDisplayPreferences)
        {
            return;
        }

        var hidden = new List<string>();
        if (!FilterTrace)
        {
            hidden.Add(nameof(Microsoft.Extensions.Logging.LogLevel.Trace));
        }

        if (!FilterDebug)
        {
            hidden.Add(nameof(Microsoft.Extensions.Logging.LogLevel.Debug));
        }

        if (!FilterInfo)
        {
            hidden.Add(nameof(Microsoft.Extensions.Logging.LogLevel.Information));
        }

        if (!FilterWarn)
        {
            hidden.Add(nameof(Microsoft.Extensions.Logging.LogLevel.Warning));
        }

        if (!FilterError)
        {
            hidden.Add(nameof(Microsoft.Extensions.Logging.LogLevel.Error));
        }

        if (!FilterFatal)
        {
            hidden.Add(nameof(Microsoft.Extensions.Logging.LogLevel.Critical));
        }

        try
        {
            _settings.TrySetRaw(
                LogDisplayKeys.HiddenLevels,
                string.Join(LogDisplayKeys.HiddenLevelsSeparator, hidden),
                null,
                out _);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "保存日志显示偏好失败：{Key}", LogDisplayKeys.HiddenLevels);
        }
    }

    /// <summary>未知级别名被忽略：旧配置或手工编辑不得让过滤器失效。</summary>
    private static HashSet<Microsoft.Extensions.Logging.LogLevel> ParseHiddenLevels(string? raw)
    {
        var hidden = new HashSet<Microsoft.Extensions.Logging.LogLevel>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return hidden;
        }

        foreach (var part in raw.Split(
                     LogDisplayKeys.HiddenLevelsSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<Microsoft.Extensions.Logging.LogLevel>(part, ignoreCase: true, out var level) &&
                Enum.IsDefined(level))
            {
                hidden.Add(level);
            }
        }

        return hidden;
    }

    partial void OnAutoWrapChanged(bool value)
    {
        SavePreference(LogDisplayKeys.AutoWrap, value);
        OnPropertyChanged(nameof(WrapText));
    }

    partial void OnFollowChanged(bool value)
    {
        SavePreference(LogDisplayKeys.Follow, value);
        OnPropertyChanged(nameof(FollowText));
        OnPropertyChanged(nameof(FollowsTail));
    }

    partial void OnHasOlderLinesChanged(bool value) => OnPropertyChanged(nameof(CanLoadOlder));

    partial void OnHasNewerLinesChanged(bool value) => OnPropertyChanged(nameof(CanLoadNewer));

    partial void OnAutoOpenOnFailureChanged(bool value)
    {
        SavePreference(LogDisplayKeys.AutoOpenOnFailure, value);
        OnPropertyChanged(nameof(AutoOpenText));
    }

    partial void OnSelectedLineCountChanged(int value) => OnPropertyChanged(nameof(CopySelectedText));

    #endregion

    private async Task DrainPendingAsync()
    {
        if (_disposed || _draining || !_sourceLoad.IsCompleted || SelectedSession is not { } row ||
            SelectedSource is not { IsAvailable: true, IsEvidence: false } source)
        {
            return;
        }

        var cancellationToken = _sourceCancellation.Token;
        _draining = true;
        try
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var chunk = await _reader.ReadFromAsync(row.Session, source.Kind, _sourceOffset, PollChunkBytes, cancellationToken);
                if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
                {
                    return;
                }

                if (chunk.Error is not null)
                {
                    SetSourceWarning(chunk.Error);
                    return;
                }

                if (_sourceOffset > 0 && chunk.StartOffset == 0 && chunk.EndOffset < _sourceOffset)
                {
                    // 文件被截断/轮转：重建视图而不是把新内容拼到旧偏移后。
                    HasOlderLines = false;
                    _sourceWindowStart = 0;
                    ClearLoadedLines();
                    await LoadSourceAsync(source);
                    if (IsCurrent(row, source))
                    {
                        StatusMessage = _localizer.Get("logs.rotated");
                    }
                    return;
                }

                if (chunk.Lines.Count > 0)
                {
                    _sourceOffset = chunk.EndOffset;
                    await AppendLinesAsync(chunk.Lines, initial: false, cancellationToken).ConfigureAwait(true);
                }
                else
                {
                    _sourceOffset = chunk.EndOffset;
                }

                if (cancellationToken.IsCancellationRequested || !chunk.HasMoreAfter)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (cancellationToken.IsCancellationRequested || !IsCurrent(row, source))
            {
                return;
            }

            SetSourceWarning(exception.Message);
        }
        finally
        {
            _draining = false;
        }
    }

    private void OnPressureChanged(object? sender, MemoryPressureLevel level)
    {
        switch (level)
        {
            case MemoryPressureLevel.Critical:
                _maxLines = 400;
                _timer.Interval = TimeSpan.FromSeconds(4);
                TrimToLimit();
                break;
            case MemoryPressureLevel.Elevated:
                _maxLines = 800;
                _timer.Interval = TimeSpan.FromSeconds(2);
                TrimToLimit();
                break;
            case MemoryPressureLevel.Recovery:
                _maxLines = 1200;
                _timer.Interval = TimeSpan.FromSeconds(2);
                TrimToLimit();
                break;
            default:
                _maxLines = MaxLines;
                _timer.Interval = TimeSpan.FromSeconds(1);
                break;
        }
    }

    private void TrimToLimit()
    {
        if (_allLines.Count <= _maxLines)
        {
            return;
        }

        var excess = _allLines.Count - _maxLines;
        var keepHead = IsEvidenceHead;
        var removed = keepHead
            ? new HashSet<LogLineViewModel>(_allLines.Skip(_maxLines))
            : new HashSet<LogLineViewModel>(_allLines.Take(excess));
        if (keepHead)
        {
            _allLines.RemoveRange(_maxLines, excess);
        }
        else
        {
            _allLines.RemoveRange(0, excess);
        }

        for (var index = Lines.Count - 1; index >= 0; index--)
        {
            if (removed.Contains(Lines[index]))
            {
                Lines.RemoveAt(index);
            }
        }

        if (keepHead)
        {
            HasNewerLines = true;
        }
        else
        {
            HasOlderLines = false;
        }

        RenumberLines();
        _ = ReapplySearchAsync();
        UpdateLoadedRangeText();
        StatusMessage = keepHead
            ? _localizer.Get("logs.trimmedHead", _allLines.Count)
            : _localizer.Get("logs.trimmed", _allLines.Count);
    }

    private void SetTargetUnavailable(string message)
    {
        TargetUnavailableMessage = message;
        OnPropertyChanged(nameof(HasTargetUnavailable));
    }

    private void SetInstanceFocus(string message)
    {
        InstanceFocusMessage = message;
        OnPropertyChanged(nameof(HasInstanceFocus));
        OnPropertyChanged(nameof(EmptySessionsText));
        OnPropertyChanged(nameof(CanDeleteSelectedSession));
        OnPropertyChanged(nameof(HasDeletableSessions));
    }

    private void SetSourceWarning(string message)
    {
        SourceWarning = message;
        HasSourceWarning = !string.IsNullOrWhiteSpace(message);
    }

    public InspectorSelectionContext? BuildInspectorContext()
    {
        if (SelectedSession is not { } row)
        {
            return null;
        }

        var manifest = row.Manifest;
        var fields = new List<InspectorSelectionField>
        {
            new(_localizer.Get("logs.inspector.sessionId"), manifest.SessionId),
            new(_localizer.Get("logs.inspector.instance"), $"{row.InstanceName} ({manifest.InstanceId ?? _localizer.Get("logs.unknown")})"),
            new(_localizer.Get("logs.inspector.state"), row.StateText),
            new(_localizer.Get("logs.inspector.created"), manifest.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")),
            new(_localizer.Get("logs.inspector.updated"), manifest.UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")),
            new(_localizer.Get("logs.inspector.duration"), FormatDuration(manifest)),
            new(_localizer.Get("logs.inspector.pid"), manifest.ProcessId?.ToString() ?? _localizer.Get("logs.unknown")),
            new(_localizer.Get("logs.inspector.processStarted"), manifest.ProcessStartedAtUtc is { } started
                ? started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : _localizer.Get("logs.unknown")),
            new(_localizer.Get("logs.inspector.version"), $"{manifest.MinecraftVersion ?? _localizer.Get("logs.unknown")} · {manifest.Loader ?? _localizer.Get("logs.unknownLoader")}"),
            new(_localizer.Get("logs.inspector.java"), manifest.JavaVersion ?? _localizer.Get("logs.unknown")),
            new(_localizer.Get("logs.inspector.javaPath"), string.IsNullOrWhiteSpace(manifest.JavaPath)
                ? _localizer.Get("logs.unknown")
                : Path.GetFileName(manifest.JavaPath)),
            new(_localizer.Get("logs.inspector.exitCode"), manifest.ExitCode?.ToString() ?? _localizer.Get("logs.unknown")),
            new(_localizer.Get("logs.inspector.isolation"), DescribeIsolation(manifest)),
            new(_localizer.Get("logs.inspector.evidenceCount"), manifest.Artifacts.Count.ToString()),
        };

        AddCaptureFields(manifest, fields);

        AddLaunchStageFields(manifest.SessionId, fields);

        if (SessionCaptureStatus.DegradedReason(manifest) is { } degradedReason)
        {
            fields.Add(new(_localizer.Get("logs.inspector.captureDegraded"), degradedReason));
        }

        if (SessionCaptureStatus.FaultOrNull(manifest) is { } captureFault)
        {
            fields.Add(new(_localizer.Get("logs.inspector.captureFault"), captureFault));
        }

        foreach (var warning in manifest.Warnings)
        {
            fields.Add(new(_localizer.Get("logs.inspector.warning"), DescribeWarning(warning)));
        }

        foreach (var evidence in Evidence)
        {
            fields.Add(new(
                $"{evidence.KindText} · {evidence.OwnershipText}",
                $"{evidence.Summary}{(evidence.HasWarning ? $" · {evidence.WarningText}" : string.Empty)}"));
        }

        var missing = new List<string>();
        foreach (var kind in new[]
                 {
                     SessionArtifactKinds.GameLog,
                     SessionArtifactKinds.ClientCrashReport,
                     SessionArtifactKinds.ServerCrashReport,
                     SessionArtifactKinds.JvmFatalError,
                 })
        {
            if (!manifest.Artifacts.Any(artifact => string.Equals(artifact.Kind, kind, StringComparison.Ordinal)))
            {
                missing.Add(_localizer.Get("logs.evidence.kind." + kind));
            }
        }

        fields.Add(new(
            _localizer.Get("logs.inspector.diagnostics"),
            missing.Count == 0
                ? _localizer.Get("logs.inspector.evidenceComplete")
                : _localizer.Get("logs.inspector.evidenceMissing", string.Join(_localizer.Get("logs.listSeparator"), missing))));

        return new InspectorSelectionContext(
            row.InstanceName,
            $"{row.StateText} · {manifest.MinecraftVersion ?? _localizer.Get("logs.unknownVersion")}",
            fields);
    }

    /// <summary>
    /// F-09 S3/S9：采集方式与字节计量。没有记录过计量时只显示采集方式（若已知），
    /// 不把 0 字节显示成“采集完成”。
    /// </summary>
    private void AddCaptureFields(SessionManifest manifest, List<InspectorSelectionField> fields)
    {
        if (!string.Equals(manifest.CaptureMode, SessionCaptureModes.Unknown, StringComparison.Ordinal))
        {
            fields.Add(new(_localizer.Get("logs.inspector.captureMode"), DescribeCaptureMode(manifest.CaptureMode)));
        }

        if (manifest.CaptureAccountedAtUtc is null)
        {
            return;
        }

        fields.Add(new(
            _localizer.Get("logs.inspector.captureWritten"),
            _localizer.Get("logs.capture.bytes", manifest.CaptureWrittenBytes)));
        fields.Add(new(
            _localizer.Get("logs.inspector.captureDropped"),
            _localizer.Get("logs.capture.bytes", manifest.CaptureDroppedBytes)));
    }

    private string DescribeCaptureMode(string mode) => mode switch
    {
        SessionCaptureModes.LogHost => _localizer.Get("logs.capture.mode.loghost"),
        SessionCaptureModes.Redirect => _localizer.Get("logs.capture.mode.redirect"),
        SessionCaptureModes.Console => _localizer.Get("logs.capture.mode.console"),
        _ => _localizer.Get("logs.capture.mode.unknown"),
    };

    /// <summary>
    /// F-09 S2：启动阶段事实来自会话 journal，不属于面板状态。没有阶段事件的旧会话
    /// 不显示这一组字段（不伪造“0 步”）。
    /// </summary>
    private void AddLaunchStageFields(string sessionId, List<InspectorSelectionField> fields)
    {
        var stages = _sessions.ReadEvents(sessionId)
            .Where(entry => !string.IsNullOrWhiteSpace(entry.StepId))
            .ToArray();
        if (stages.Length == 0)
        {
            return;
        }

        var completed = stages
            .Where(entry => string.Equals(entry.Phase, LaunchStageEvent.PhaseCompleted, StringComparison.Ordinal))
            .ToArray();
        var failed = completed
            .Where(entry => string.Equals(entry.Status, "Failed", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        fields.Add(new(
            _localizer.Get("logs.inspector.launchStages"),
            _localizer.Get("logs.inspector.launchStagesSummary", completed.Length, failed.Length)));

        var slowest = completed
            .Where(entry => entry.DurationMs is not null)
            .OrderByDescending(entry => entry.DurationMs)
            .FirstOrDefault();
        if (slowest is not null)
        {
            fields.Add(new(
                _localizer.Get("logs.inspector.launchSlowest"),
                $"{slowest.StepId} · {slowest.DurationMs} ms"));
        }

        if (failed.Length > 0)
        {
            fields.Add(new(
                _localizer.Get("logs.inspector.launchFailed"),
                string.Join(_localizer.Get("logs.listSeparator"), failed.Select(entry => entry.StepId))));
        }
    }

    private string DescribeIsolation(SessionManifest manifest)
    {
        var text = _localizer.Get("logs.isolation." + manifest.LogIsolation);
        return string.IsNullOrWhiteSpace(manifest.LogConfigFingerprint)
            ? text
            : $"{text} · {_localizer.Get("logs.inspector.fingerprint")} {manifest.LogConfigFingerprint[..Math.Min(12, manifest.LogConfigFingerprint.Length)]}";
    }

    private string DescribeWarning(string warning)
    {
        if (warning.StartsWith("session.", StringComparison.Ordinal))
        {
            return _localizer.Get("logs.warning." + warning);
        }

        return warning;
    }

    private string FormatDuration(SessionManifest manifest)
    {
        var end = manifest.State is
            GameSessionState.CaptureCompleted or
            GameSessionState.CaptureIncomplete or
            GameSessionState.Interrupted
            ? manifest.UpdatedAtUtc
            : DateTimeOffset.UtcNow;
        var duration = end - manifest.CreatedAtUtc;
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private void UpdateInspector(LogSessionRowViewModel row)
    {
        if (!ReferenceEquals(row, SelectedSession))
        {
            return;
        }

        SetInspectorSelection(BuildInspectorContext());
    }

    private void SetInspectorSelection(InspectorSelectionContext? context) =>
        InspectorSelectionChanged?.Invoke(this, context);

    private static string FormatBytes(long bytes) => Ecl.App.Services.StorageSizeFormatter.FormatBytes(bytes);

    private void RequestScrollToEnd() => ScrollToEndRequested?.Invoke(this, EventArgs.Empty);

    private void RequestScrollToStart() => ScrollToStartRequested?.Invoke(this, EventArgs.Empty);

    private void RequestScrollToLine(LogLineViewModel line) => ScrollToLineRequested?.Invoke(this, line);

    /// <summary>视图订阅：跟随模式或恢复跟随时滚动到最新行。</summary>
    public event EventHandler? ScrollToEndRequested;

    /// <summary>视图订阅：按开头阅读证据时滚动到第一行。</summary>
    public event EventHandler? ScrollToStartRequested;

    /// <summary>视图订阅：搜索命中导航时滚动到指定行。</summary>
    public event EventHandler<LogLineViewModel>? ScrollToLineRequested;

    public void SetNarrow(bool narrow)
    {
        if (IsNarrow == narrow)
        {
            return;
        }

        IsNarrow = narrow;
        OnPropertyChanged(nameof(PageSubtitle));
        OnPropertyChanged(nameof(ShowSessionSplitter));
        if (narrow)
        {
            IsSessionListOpen = false;
        }
    }

    /// <summary>
    /// 来源页签需要约 400px 才不会再折行堆高。页面变窄时改用单行选择器，
    /// 让工具栏与来源选择器保持在同一行，而不是把正文挤成一条缝。
    /// </summary>
    public void SetCompactSources(bool compact) => IsCompactSources = compact || IsNarrow;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _sourceCancellation.Cancel();
        _sourceCancellation.Dispose();
        _pressure.LevelChanged -= OnPressureChanged;
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;
        _filterDebounce?.Cancel();
        _filterDebounce?.Dispose();
        _filterDebounce = null;
        _allLines.Clear();
        if (_timer.Dispatcher.CheckAccess())
        {
            Lines.Clear();
            Evidence.Clear();
            Sources.Clear();
            Sessions.Clear();
        }
    }
}
