// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.ViewModels;
using Ecl.Core.Localization;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.Install;
using Microsoft.Extensions.Logging;

namespace Ecl.App.Services.Downloads;

/// <summary>全局下载任务类型。</summary>
public enum DownloadTaskKind
{
    Instance,
    Content,
}

/// <summary>单个下载任务的生命周期状态。</summary>
public enum DownloadTaskStatus
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>全局「下载任务」入口的边缘颜色与状态。</summary>
public enum DownloadEntryBadgeState
{
    /// <summary>自启动以来没有下载任务，不显示入口。</summary>
    Hidden,

    /// <summary>正在下载且目前无失败项（黄色进度边缘）。</summary>
    Running,

    /// <summary>全部任务均已完成且无失败项（绿色边缘）。</summary>
    Completed,

    /// <summary>存在至少一项失败/取消任务（红色边缘，同时继续推进活动下载的总进度）。</summary>
    HasFailure,
}

/// <summary>
/// 单个实例下载任务的详细页 ViewModel：完全独立于其它并发实例下载，
/// 继承原有实例版本下载页的 5 项组件状态线、总进度条、阶段文案、错误详情与取消能力。
/// </summary>
public sealed partial class InstanceDownloadDetailViewModel : ObservableObject
{
    private readonly ILocalizer _localizer;

    public InstanceDownloadDetailViewModel(
        DownloadTaskItem ownerTask,
        string instanceName,
        string gameVersion,
        string loaderDisplayText,
        bool isModpackMode,
        string? modpackName,
        string? modpackVersion,
        ILocalizer localizer)
    {
        OwnerTask = ownerTask;
        InstanceName = instanceName;
        GameVersion = gameVersion;
        LoaderDisplayText = loaderDisplayText;
        IsModpackMode = isModpackMode;
        ModpackName = modpackName ?? string.Empty;
        ModpackVersion = modpackVersion ?? string.Empty;
        _localizer = localizer;

        GameItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.GameItem,
            localizer.Get("downloads.deploy.item.game"),
            localizer);
        LoaderItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.LoaderItem,
            localizer.Get("downloads.deploy.item.loader"),
            localizer);
        FabricApiItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.FabricApiItem,
            localizer.Get("downloads.deploy.item.fabricApi"),
            localizer);
        OptiFineItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.OptiFineItem,
            localizer.Get("downloads.deploy.item.optifine"),
            localizer);
        ModpackItem = new DeploymentItemViewModel(
            InstanceDeploymentPresentation.ModpackItem,
            localizer.Get("downloads.deploy.item.modpack"),
            localizer);

        GameItem.MarkNotSelected();
        LoaderItem.MarkNotSelected();
        FabricApiItem.MarkNotSelected();
        OptiFineItem.MarkNotSelected();
        ModpackItem.MarkNotSelected();
    }

    public DownloadTaskItem OwnerTask { get; }

    public string InstanceName { get; }

    public string GameVersion { get; }

    public string LoaderDisplayText { get; }

    public bool IsModpackMode { get; }

    public string ModpackName { get; }

    public string ModpackVersion { get; }

    public string SummaryLine => $"{GameVersion} · {LoaderDisplayText}";

    public DeploymentItemViewModel GameItem { get; }

    public DeploymentItemViewModel LoaderItem { get; }

    public DeploymentItemViewModel FabricApiItem { get; }

    public DeploymentItemViewModel OptiFineItem { get; }

    public DeploymentItemViewModel ModpackItem { get; }

    public IReadOnlyList<DeploymentItemViewModel> DownloadItems =>
        [ModpackItem, GameItem, LoaderItem, FabricApiItem, OptiFineItem];

    public Action<string>? OpenCreatedInstance { get; set; }

    [ObservableProperty]
    private InstanceDeploymentState _deploymentState = InstanceDeploymentState.Deploying;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _progressIndeterminate = true;

    [ObservableProperty]
    private string _progressPercentText = string.Empty;

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private bool _showErrorInfo;

    [ObservableProperty]
    private string? _createdInstanceId;

    public string DeploymentStateText =>
        InstanceDeploymentPresentation.DescribeState(DeploymentState, _localizer);

    public bool CanCancel => OwnerTask.CanCancel;

    public bool CanOpenInstance =>
        DeploymentState == InstanceDeploymentState.Succeeded &&
        !string.IsNullOrWhiteSpace(CreatedInstanceId) &&
        OpenCreatedInstance is not null;

    [RelayCommand]
    private void CancelDownload()
    {
        OwnerTask.CancelCommand.Execute(null);
        NotifyTaskStateChanged();
    }

    [RelayCommand]
    private void OpenInstanceWorkspace()
    {
        if (CanOpenInstance && CreatedInstanceId is not null)
        {
            OpenCreatedInstance?.Invoke(CreatedInstanceId);
        }
    }

    public void ApplyInstallProgress(InstallProgress update)
    {
        ProgressIndeterminate = update.IsIndeterminate && update.Stage != InstallStage.Completed;
        var percent = update.IsTotalBytesKnown && update.TotalBytes > 0
            ? Math.Clamp(update.CompletedBytes * 100d / update.TotalBytes, 0, 100)
            : update.Percent;
        ProgressValue = percent;
        ProgressPercentText = (update.IsTotalBytesKnown && update.TotalBytes > 0) || update.TotalFiles > 0
            ? $"{percent:F0}%"
            : string.Empty;
        var msg = string.IsNullOrWhiteSpace(update.CurrentFileCategory)
            ? update.Message
            : $"{update.Message} · {update.CurrentFileCategory}";
        ProgressText = update.TotalFiles > 0
            ? $"{msg} ({update.CompletedFiles}/{update.TotalFiles})"
            : msg;
        StatusMessage = ProgressText;
        ApplyStage(update.Stage);
        OwnerTask.UpdateProgress(ProgressValue, ProgressIndeterminate, ProgressPercentText, ProgressText);
    }

    public void ApplyModpackProgress(ContentProgress update)
    {
        var hasBytes = update.TotalBytes > 0;
        ProgressIndeterminate = !hasBytes && update.TotalFiles <= 0;
        ProgressValue = hasBytes
            ? Math.Clamp(update.CompletedBytes * 100d / update.TotalBytes, 0, 100)
            : update.TotalFiles > 0
                ? Math.Clamp(update.CompletedFiles * 100d / update.TotalFiles, 0, 100)
                : 0;
        ProgressPercentText = hasBytes
            ? $"{ProgressValue:0}%"
            : string.Empty;
        ProgressText = update.TotalFiles > 0
            ? $"{update.Message} ({update.CompletedFiles}/{update.TotalFiles})"
            : update.Message;
        StatusMessage = ProgressText;
        ModpackItem.MarkDownloading();
        // 整合包导入阶段按总进度的前半段反映，进入游戏/加载器安装后再过渡到 100%。
        OwnerTask.UpdateProgress(ProgressValue * 0.5, ProgressIndeterminate, ProgressPercentText, ProgressText);
    }

    public void MarkSucceeded(string instanceId, string message)
    {
        CreatedInstanceId = instanceId;
        foreach (var item in DownloadItems)
        {
            if (item.IsIncluded)
            {
                item.MarkCompleted();
            }
        }

        ProgressIndeterminate = false;
        ProgressValue = 100;
        ProgressPercentText = "100%";
        ProgressText = _localizer.Get("downloads.deploy.succeeded");
        StatusMessage = message;
        DeploymentState = InstanceDeploymentState.Succeeded;
        ShowErrorInfo = false;
        ErrorText = string.Empty;
        OwnerTask.MarkSucceeded(message);
        NotifyTaskStateChanged();
    }

    public void MarkFailed(string message, bool cancelled = false)
    {
        MarkStageFailure();
        foreach (var item in DownloadItems)
        {
            if (item.Status == DeploymentItemStatus.Queued)
            {
                item.Reset();
            }
        }

        ProgressIndeterminate = false;
        DeploymentState = InstanceDeploymentState.Failed;
        StatusMessage = message;
        ErrorText = message;
        ShowErrorInfo = true;
        ProgressText = message;
        if (cancelled)
        {
            OwnerTask.MarkCancelled(message);
        }
        else
        {
            OwnerTask.MarkFailed(message);
        }

        NotifyTaskStateChanged();
    }

    public void NotifyTaskStateChanged()
    {
        OnPropertyChanged(nameof(DeploymentStateText));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanOpenInstance));
    }

    private void ApplyStage(InstallStage stage)
    {
        if (stage == InstallStage.Completed)
        {
            foreach (var item in DownloadItems)
            {
                if (item.IsIncluded)
                {
                    item.MarkCompleted();
                }
            }

            return;
        }

        var order = InstanceDeploymentPresentation.StageOrder(stage);
        var itemsForStage = InstanceDeploymentPresentation.ItemsForStage(stage);
        foreach (var item in DownloadItems)
        {
            if (!item.IsIncluded)
            {
                continue;
            }

            if (itemsForStage.Contains(item.Key, StringComparer.Ordinal))
            {
                item.MarkDownloading();
                continue;
            }

            if (order > InstanceDeploymentPresentation.LastStageOrder(item.Key))
            {
                item.MarkCompleted();
            }
        }
    }

    private void MarkStageFailure()
    {
        var active = DownloadItems.FirstOrDefault(item => item.Status == DeploymentItemStatus.Downloading)
                     ?? DownloadItems.FirstOrDefault(item => item.Status == DeploymentItemStatus.Queued);
        active?.MarkFailed();
    }
}

/// <summary>「下载任务」窗口中的单条任务板块（模组/资源包或实例）。</summary>
public sealed partial class DownloadTaskItem : ObservableObject
{
    private readonly DownloadTaskManager _manager;
    private readonly CancellationTokenSource? _cancellation;
    private readonly Action<DownloadTaskItem>? _openDetail;

    internal DownloadTaskItem(
        DownloadTaskManager manager,
        DownloadTaskKind kind,
        string title,
        string subtitle,
        string versionText,
        string loaderText,
        CancellationTokenSource? cancellation,
        Action<DownloadTaskItem>? openDetail)
    {
        _manager = manager;
        _cancellation = cancellation;
        _openDetail = openDetail;

        TaskId = Guid.NewGuid();
        CreatedAtUtc = DateTimeOffset.UtcNow;
        Kind = kind;
        Title = title;
        Subtitle = subtitle;
        VersionText = versionText;
        LoaderText = loaderText;
    }

    public Guid TaskId { get; }

    public DateTimeOffset CreatedAtUtc { get; }

    public DownloadTaskKind Kind { get; }

    public string Title { get; }

    public string Subtitle { get; }

    public string VersionText { get; }

    public string LoaderText { get; }

    public bool IsInstanceTask => Kind == DownloadTaskKind.Instance;

    public bool IsContentTask => Kind == DownloadTaskKind.Content;

    public InstanceDownloadDetailViewModel? InstanceDetail { get; internal set; }

    [ObservableProperty]
    private DownloadTaskStatus _status = DownloadTaskStatus.Running;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _isProgressIndeterminate = true;

    [ObservableProperty]
    private string _progressPercentText = string.Empty;

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    private string _errorText = string.Empty;

    public bool IsRunning => Status == DownloadTaskStatus.Running;

    public bool IsSucceeded => Status == DownloadTaskStatus.Succeeded;

    public bool IsFailed => Status is DownloadTaskStatus.Failed or DownloadTaskStatus.Cancelled;

    public bool CanCancel => IsRunning && _cancellation is not null && !_cancellation.IsCancellationRequested;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    /// <summary>任务失败或取消后触发的重试委托（由发起方绑定）。</summary>
    public Action? RetryAction { get; set; }

    /// <summary>任务失败后切换下载源并重试的委托。</summary>
    public Action? SwitchMirrorRetryAction { get; set; }

    public bool CanRetry => IsFailed && RetryAction is not null;

    public bool CanSwitchMirrorRetry => IsFailed && SwitchMirrorRetryAction is not null;

    [RelayCommand]
    private void Retry()
    {
        if (CanRetry)
        {
            RetryAction?.Invoke();
        }
    }

    [RelayCommand]
    private void SwitchMirrorRetry()
    {
        if (CanSwitchMirrorRetry)
        {
            SwitchMirrorRetryAction?.Invoke();
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!CanCancel || _cancellation is null)
        {
            return;
        }

        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        OnPropertyChanged(nameof(CanCancel));
        InstanceDetail?.NotifyTaskStateChanged();
    }

    [RelayCommand]
    private void OpenDetail()
    {
        if (IsInstanceTask)
        {
            _openDetail?.Invoke(this);
        }
    }

    public void UpdateProgress(double percent, bool indeterminate, string percentText, string text)
    {
        Dispatch(() =>
        {
            if (Status != DownloadTaskStatus.Running)
            {
                return;
            }

            ProgressValue = Math.Clamp(percent, 0, 100);
            IsProgressIndeterminate = indeterminate;
            ProgressPercentText = percentText;
            ProgressText = text;
            _manager.RecalculateSummary();
        });
    }

    public void ApplyContentProgress(ContentProgress update)
    {
        var hasBytes = update.TotalBytes > 0;
        var indeterminate = !hasBytes && update.TotalFiles <= 0;
        var percent = hasBytes
            ? Math.Clamp(update.CompletedBytes * 100d / update.TotalBytes, 0, 100)
            : update.TotalFiles > 0
                ? Math.Clamp(update.CompletedFiles * 100d / update.TotalFiles, 0, 100)
                : 0;
        var percentText = hasBytes || update.TotalFiles > 0 ? $"{percent:0}%" : string.Empty;
        var text = hasBytes
            ? $"{update.Message} · {percent:0}%"
            : update.TotalFiles > 0
                ? $"{update.Message} · {update.CompletedFiles}/{update.TotalFiles}"
                : update.Message;
        UpdateProgress(percent, indeterminate, percentText, text);
    }

    public void MarkSucceeded(string message)
    {
        Dispatch(() =>
        {
            Status = DownloadTaskStatus.Succeeded;
            ProgressValue = 100;
            IsProgressIndeterminate = false;
            ProgressPercentText = "100%";
            ProgressText = message;
            ErrorText = string.Empty;
            NotifyStatusChanged();
            _manager.LogTaskEvent(LogLevel.Information, "下载任务已完成：{Title}（{Message}）", Title, message);
            _manager.RecalculateSummary();
        });
    }

    public void MarkFailed(string message)
    {
        Dispatch(() =>
        {
            Status = DownloadTaskStatus.Failed;
            IsProgressIndeterminate = false;
            ProgressText = message;
            ErrorText = message;
            NotifyStatusChanged();
            _manager.LogTaskEvent(LogLevel.Warning, "下载任务失败：{Title}（{Message}）", Title, message);
            _manager.RecalculateSummary();
        });
    }

    public void MarkCancelled(string message)
    {
        Dispatch(() =>
        {
            Status = DownloadTaskStatus.Cancelled;
            IsProgressIndeterminate = false;
            ProgressText = message;
            ErrorText = message;
            NotifyStatusChanged();
            _manager.LogTaskEvent(LogLevel.Information, "下载任务已取消：{Title}", Title);
            _manager.RecalculateSummary();
        });
    }

    private void NotifyStatusChanged()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsSucceeded));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanSwitchMirrorRetry));
        InstanceDetail?.NotifyTaskStateChanged();
    }

    private void Dispatch(Action action) => _manager.RunOnOwnerContext(action);
}

/// <summary>全局并发下载任务管理器（跨所有页面共享，应用生命周期内保留已完成记录直至下次启动或手动清除）。</summary>
public interface IDownloadTaskManager
{
    ObservableCollection<DownloadTaskItem> Tasks { get; }

    bool HasAnyTasks { get; }

    int RunningCount { get; }

    int FailedCount { get; }

    int CompletedCount { get; }

    DownloadEntryBadgeState EntryState { get; }

    string EntryLabel { get; }

    double AggregateProgress { get; }

    bool IsAggregateIndeterminate { get; }

    bool CanClearHistory { get; }

    Action<DownloadTaskItem>? OpenInstanceDetail { get; set; }

    Action? OpenTasksWindow { get; set; }

    DownloadTaskItem RegisterContentTask(
        string title,
        string versionText,
        string targetSummary,
        CancellationTokenSource cancellation);

    DownloadTaskItem RegisterInstanceTask(
        string instanceName,
        string gameVersion,
        string loaderDisplayText,
        bool isModpackMode,
        string? modpackName,
        string? modpackVersion,
        CancellationTokenSource cancellation);

    bool IsInstanceNameDownloading(string instanceName);

    void ClearCompletedHistory();
}

public sealed partial class DownloadTaskManager : ObservableObject, IDownloadTaskManager
{
    private readonly ILocalizer _localizer;
    private readonly ILogger<DownloadTaskManager>? _logger;
    private readonly SynchronizationContext? _ownerContext;

    public DownloadTaskManager(ILocalizer localizer, ILogger<DownloadTaskManager>? logger = null)
    {
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _logger = logger;
        _ownerContext = SynchronizationContext.Current;
    }

    internal void LogTaskEvent(LogLevel level, string message, params object?[] args)
    {
        if (_logger is not null)
        {
            _logger.Log(level, message, args);
        }
    }

    public ObservableCollection<DownloadTaskItem> Tasks { get; } = [];

    public Action<DownloadTaskItem>? OpenInstanceDetail { get; set; }

    public Action? OpenTasksWindow { get; set; }

    [ObservableProperty]
    private bool _hasAnyTasks;

    [ObservableProperty]
    private int _runningCount;

    [ObservableProperty]
    private int _failedCount;

    [ObservableProperty]
    private int _completedCount;

    [ObservableProperty]
    private DownloadEntryBadgeState _entryState = DownloadEntryBadgeState.Hidden;

    [ObservableProperty]
    private string _entryLabel = string.Empty;

    [ObservableProperty]
    private double _aggregateProgress;

    [ObservableProperty]
    private bool _isAggregateIndeterminate;

    [ObservableProperty]
    private bool _canClearHistory;

    public DownloadTaskItem RegisterContentTask(
        string title,
        string versionText,
        string targetSummary,
        CancellationTokenSource cancellation)
    {
        var subtitle = string.IsNullOrWhiteSpace(targetSummary)
            ? versionText
            : $"{versionText} · {targetSummary}";
        var item = new DownloadTaskItem(
            this,
            DownloadTaskKind.Content,
            title,
            subtitle,
            versionText,
            string.Empty,
            cancellation,
            openDetail: null);
        item.ProgressText = _localizer.Get("downloads.deploy.status.queued");
        InsertTaskAtTop(item);
        LogTaskEvent(LogLevel.Information, "已加入下载任务：{Title}（{Subtitle}）", title, subtitle);
        return item;
    }

    public DownloadTaskItem RegisterInstanceTask(
        string instanceName,
        string gameVersion,
        string loaderDisplayText,
        bool isModpackMode,
        string? modpackName,
        string? modpackVersion,
        CancellationTokenSource cancellation)
    {
        var subtitle = $"{gameVersion} · {loaderDisplayText}";
        var item = new DownloadTaskItem(
            this,
            DownloadTaskKind.Instance,
            instanceName,
            subtitle,
            gameVersion,
            loaderDisplayText,
            cancellation,
            task => OpenInstanceDetail?.Invoke(task));

        item.InstanceDetail = new InstanceDownloadDetailViewModel(
            item,
            instanceName,
            gameVersion,
            loaderDisplayText,
            isModpackMode,
            modpackName,
            modpackVersion,
            _localizer);
        item.ProgressText = _localizer.Get("downloads.deploy.preparing");
        InsertTaskAtTop(item);
        LogTaskEvent(LogLevel.Information, "已加入实例部署任务：{Instance}（{Version} · {Loader}）", instanceName, gameVersion, loaderDisplayText);
        return item;
    }

    public bool IsInstanceNameDownloading(string instanceName) =>
        !string.IsNullOrWhiteSpace(instanceName) &&
        Tasks.Any(t =>
            t.Kind == DownloadTaskKind.Instance &&
            t.IsRunning &&
            string.Equals(t.Title, instanceName.Trim(), StringComparison.OrdinalIgnoreCase));

    [RelayCommand]
    public void ClearCompletedHistory()
    {
        Dispatch(() =>
        {
            for (var i = Tasks.Count - 1; i >= 0; i--)
            {
                if (!Tasks[i].IsRunning)
                {
                    Tasks.RemoveAt(i);
                }
            }

            RecalculateSummary();
        });
    }

    [RelayCommand]
    private void OpenWindow() => OpenTasksWindow?.Invoke();

    internal void RecalculateSummary()
    {
        var total = Tasks.Count;
        var running = 0;
        var failed = 0;
        var completed = 0;
        double runningProgressSum = 0;
        var allRunningIndeterminate = true;

        foreach (var task in Tasks)
        {
            switch (task.Status)
            {
                case DownloadTaskStatus.Running:
                    running++;
                    runningProgressSum += Math.Clamp(task.ProgressValue, 0, 100);
                    if (!task.IsProgressIndeterminate || task.ProgressValue > 0)
                    {
                        allRunningIndeterminate = false;
                    }

                    break;
                case DownloadTaskStatus.Succeeded:
                    completed++;
                    break;
                case DownloadTaskStatus.Failed:
                case DownloadTaskStatus.Cancelled:
                    failed++;
                    break;
            }
        }

        HasAnyTasks = total > 0;
        RunningCount = running;
        FailedCount = failed;
        CompletedCount = completed;
        CanClearHistory = completed > 0 || failed > 0;

        if (total == 0)
        {
            EntryState = DownloadEntryBadgeState.Hidden;
            EntryLabel = string.Empty;
            AggregateProgress = 0;
            IsAggregateIndeterminate = false;
            return;
        }

        // 只要存在失败项，边缘切换红色并提示「有失败的下载任务」，但正在下载的总进度仍照常推进。
        if (failed > 0)
        {
            EntryState = DownloadEntryBadgeState.HasFailure;
            EntryLabel = _localizer.Get("downloads.tasks.entry.hasFailure");
            AggregateProgress = running > 0 ? runningProgressSum / running : 100;
            IsAggregateIndeterminate = running > 0 && allRunningIndeterminate;
            return;
        }

        if (running > 0)
        {
            EntryState = DownloadEntryBadgeState.Running;
            EntryLabel = _localizer.Get("downloads.tasks.entry.running", running);
            AggregateProgress = runningProgressSum / running;
            IsAggregateIndeterminate = allRunningIndeterminate;
            return;
        }

        EntryState = DownloadEntryBadgeState.Completed;
        EntryLabel = _localizer.Get("downloads.tasks.entry.allCompleted");
        AggregateProgress = 100;
        IsAggregateIndeterminate = false;
    }

    internal void RunOnOwnerContext(Action action)
    {
        if (_ownerContext is not null && !ReferenceEquals(SynchronizationContext.Current, _ownerContext))
        {
            _ownerContext.Post(_ => action(), null);
            return;
        }

        action();
    }

    private void InsertTaskAtTop(DownloadTaskItem item)
    {
        RunOnOwnerContext(() =>
        {
            Tasks.Insert(0, item);
            RecalculateSummary();
        });
    }

    private void Dispatch(Action action) => RunOnOwnerContext(action);
}
