// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Services;
using Ecl.Core.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.App.Shell;

/// <summary>
/// 全局顶部栏「流体云」音乐播放器胶囊与展开控制浮层 ViewModel：
/// 在全部页面可见，实时同步 <see cref="ICoreAudioPlaybackService"/> 播放进度、音量与状态，
/// 支持一键播放/暂停、停止、音量调节及直达完整音乐播放器扩展页。
/// </summary>
public sealed partial class MusicCloudViewModel : ObservableObject, IDisposable
{
    public const string MusicPlayerAdditionId = "ecl.music-player";

    private readonly ICoreAudioPlaybackService? _audio;
    private readonly IAdditionsService? _additions;
    private readonly ILocalizer _localizer;
    private readonly ILogger<MusicCloudViewModel> _logger;
    private readonly SynchronizationContext? _ownerContext;
    private bool _updatingVolumeFromSnapshot;
    private bool _updatingProgressFromSnapshot;
    private long _durationMs;
    private bool _disposed;

    public MusicCloudViewModel(
        ILocalizer localizer,
        ICoreAudioPlaybackService? audio = null,
        IAdditionsService? additions = null,
        ILogger<MusicCloudViewModel>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(localizer);

        _localizer = localizer;
        _audio = audio;
        _additions = additions;
        _logger = logger ?? NullLogger<MusicCloudViewModel>.Instance;
        _ownerContext = SynchronizationContext.Current;

        if (_audio is not null)
        {
            _audio.StateChanged += OnAudioStateChanged;
        }

        if (_additions is not null)
        {
            _additions.StateChanged += OnAdditionsStateChanged;
        }

        RefreshInstallationState();
        ApplySnapshot(_audio?.GetSnapshot() ?? new CoreAudioPlaybackSnapshot("stopped", null, 0.8, 0, 0, false));
    }

    public Action? OpenMusicPlayer { get; set; }

    public Action? OpenAdditionsManagement { get; set; }

    [ObservableProperty]
    private bool _isInstalled;

    [ObservableProperty]
    private bool _isPopoverOpen;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private bool _hasTrack;

    [ObservableProperty]
    private string _trackTitle = string.Empty;

    [ObservableProperty]
    private string _pillText = string.Empty;

    [ObservableProperty]
    private string _stateBadgeText = string.Empty;

    [ObservableProperty]
    private string _timeText = "00:00 / 00:00";

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private double _volumePercent = 80;

    [ObservableProperty]
    private string _statusHint = string.Empty;

    [ObservableProperty]
    private bool _canPrevious;

    [ObservableProperty]
    private bool _canNext;

    [ObservableProperty]
    private string _queueBadgeText = string.Empty;

    public bool IsActivePlayback => IsPlaying || IsPaused;

    /// <summary>仅当已安装音乐播放器扩展或正在播放时显示顶栏流体云胶囊，保持主标题栏清爽。</summary>
    public bool IsCloudVisible => IsInstalled || IsActivePlayback;

    public bool CanStop => IsPlaying || IsPaused;

    public bool CanSeek => HasTrack && _durationMs > 0;

    public bool HasQueueBadge => !string.IsNullOrWhiteSpace(QueueBadgeText);

    public string PlayPauseSymbol => IsPlaying ? "⏸" : "▶";

    public string PlayPauseLabel => IsPlaying
        ? _localizer.Get("music.cloud.pause")
        : _localizer.Get("music.cloud.play");

    public string VolumeText => $"{(int)Math.Round(VolumePercent)}%";

    partial void OnProgressPercentChanged(double value)
    {
        if (_updatingProgressFromSnapshot || _audio is null || !CanSeek)
        {
            return;
        }

        var targetMs = (long)Math.Clamp(Math.Round(_durationMs * Math.Clamp(value, 0, 100) / 100.0), 0, _durationMs);
        TimeText = $"{FormatDuration(targetMs)} / {FormatDuration(_durationMs)}";
        _ = _audio.SeekAsync(targetMs);
    }

    partial void OnVolumePercentChanged(double value)
    {
        OnPropertyChanged(nameof(VolumeText));
        if (_updatingVolumeFromSnapshot || _audio is null)
        {
            return;
        }

        var normalized = Math.Clamp(value / 100.0, 0.0, 1.0);
        _ = _audio.SetVolumeAsync(normalized);
    }

    [RelayCommand]
    private async Task PreviousTrackAsync()
    {
        if (_audio is null || !CanPrevious)
        {
            return;
        }

        var switched = await _audio.PreviousTrackAsync().ConfigureAwait(true);
        if (switched.IsSuccess)
        {
            ApplySnapshot(switched.Value!);
        }
        else
        {
            _logger.LogWarning("流体云切换上一曲失败：{Error}", switched.Error?.Message);
        }
    }

    [RelayCommand]
    private async Task NextTrackAsync()
    {
        if (_audio is null || !CanNext)
        {
            return;
        }

        var switched = await _audio.NextTrackAsync().ConfigureAwait(true);
        if (switched.IsSuccess)
        {
            ApplySnapshot(switched.Value!);
        }
        else
        {
            _logger.LogWarning("流体云切换下一曲失败：{Error}", switched.Error?.Message);
        }
    }

    [RelayCommand]
    private void TogglePopover() => IsPopoverOpen = !IsPopoverOpen;

    [RelayCommand]
    private async Task TogglePlayPauseAsync()
    {
        if (_audio is null)
        {
            OpenPlayerPage();
            return;
        }

        if (IsPlaying)
        {
            var paused = await _audio.QuickPauseAsync().ConfigureAwait(true);
            if (paused.IsSuccess)
            {
                ApplySnapshot(paused.Value!);
            }
            else
            {
                _logger.LogWarning("流体云暂停播放失败：{Error}", paused.Error?.Message);
            }

            return;
        }

        if (HasTrack)
        {
            var resumed = await _audio.QuickResumeAsync().ConfigureAwait(true);
            if (resumed.IsSuccess)
            {
                ApplySnapshot(resumed.Value!);
            }
            else
            {
                _logger.LogWarning("流体云恢复播放失败：{Error}", resumed.Error?.Message);
            }

            return;
        }

        OpenPlayerPage();
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        if (_audio is null)
        {
            return;
        }

        var stopped = await _audio.QuickStopAsync().ConfigureAwait(true);
        if (stopped.IsSuccess)
        {
            ApplySnapshot(stopped.Value!);
        }
        else
        {
            _logger.LogWarning("流体云停止播放失败：{Error}", stopped.Error?.Message);
        }
    }

    [RelayCommand]
    private void OpenPlayerPage()
    {
        IsPopoverOpen = false;
        OpenMusicPlayer?.Invoke();
    }

    [RelayCommand]
    private void OpenExtensions()
    {
        IsPopoverOpen = false;
        OpenAdditionsManagement?.Invoke();
    }

    public void RefreshInstallationState()
    {
        var installed = false;
        if (_additions is not null)
        {
            try
            {
                var load = _additions.LoadState();
                installed = !load.IsCorrupt &&
                            load.Document.Additions.Any(item =>
                                string.Equals(item.Id.Value, MusicPlayerAdditionId, StringComparison.Ordinal) &&
                                item.Enabled);
            }
            catch (Exception)
            {
                installed = false;
            }
        }

        IsInstalled = installed;
        OnPropertyChanged(nameof(IsCloudVisible));
        UpdateStateBadge();
        UpdateStatusHint();
    }

    private void OnAudioStateChanged(object? sender, CoreAudioPlaybackSnapshot snapshot) =>
        RunOnOwnerContext(() => ApplySnapshot(snapshot));

    private void OnAdditionsStateChanged(object? sender, EventArgs e) =>
        RunOnOwnerContext(RefreshInstallationState);

    private void ApplySnapshot(CoreAudioPlaybackSnapshot snapshot)
    {
        IsPlaying = string.Equals(snapshot.State, "playing", StringComparison.OrdinalIgnoreCase);
        IsPaused = string.Equals(snapshot.State, "paused", StringComparison.OrdinalIgnoreCase);
        HasTrack = snapshot.HasTrack;

        var title = string.IsNullOrWhiteSpace(snapshot.TrackTitle)
            ? _localizer.Get("music.cloud.idleTitle")
            : snapshot.TrackTitle.Trim();
        TrackTitle = title;

        UpdateStateBadge();

        PillText = IsPlaying || IsPaused
            ? title
            : _localizer.Get("music.cloud.pillIdle");

        var durationMs = Math.Max(0, snapshot.DurationMs);
        _durationMs = durationMs;
        var positionMs = Math.Clamp(snapshot.PositionMs, 0, durationMs > 0 ? durationMs : long.MaxValue);
        _updatingProgressFromSnapshot = true;
        try
        {
            ProgressPercent = durationMs > 0 ? Math.Clamp(positionMs * 100.0 / durationMs, 0, 100) : 0;
        }
        finally
        {
            _updatingProgressFromSnapshot = false;
        }

        TimeText = $"{FormatDuration(positionMs)} / {FormatDuration(durationMs)}";
        CanPrevious = snapshot.CanPrevious;
        CanNext = snapshot.CanNext;
        QueueBadgeText = snapshot.QueueCount > 1 && snapshot.QueueIndex >= 0
            ? $"{snapshot.QueueIndex + 1} / {snapshot.QueueCount}"
            : string.Empty;

        _updatingVolumeFromSnapshot = true;
        try
        {
            VolumePercent = Math.Clamp(Math.Round(snapshot.Volume * 100.0), 0, 100);
        }
        finally
        {
            _updatingVolumeFromSnapshot = false;
        }

        UpdateStatusHint();
        OnPropertyChanged(nameof(IsActivePlayback));
        OnPropertyChanged(nameof(IsCloudVisible));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CanSeek));
        OnPropertyChanged(nameof(HasQueueBadge));
        OnPropertyChanged(nameof(PlayPauseSymbol));
        OnPropertyChanged(nameof(PlayPauseLabel));
    }

    private void UpdateStateBadge()
    {
        StateBadgeText = IsPlaying
            ? _localizer.Get("music.cloud.state.playing")
            : IsPaused
                ? _localizer.Get("music.cloud.state.paused")
                : IsInstalled
                    ? _localizer.Get("music.cloud.state.stopped")
                    : _localizer.Get("music.cloud.state.notInstalled");
    }

    private void UpdateStatusHint()
    {
        StatusHint = IsInstalled
            ? HasTrack
                ? _localizer.Get("music.cloud.hint.active")
                : _localizer.Get("music.cloud.hint.readyNoTrack")
            : _localizer.Get("music.cloud.hint.notInstalled");
    }

    private static string FormatDuration(long milliseconds)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}"
            : $"{span.Minutes:D2}:{span.Seconds:D2}";
    }

    private void RunOnOwnerContext(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (_ownerContext is null || ReferenceEquals(SynchronizationContext.Current, _ownerContext))
        {
            action();
            return;
        }

        _ownerContext.Post(_ =>
        {
            if (!_disposed)
            {
                action();
            }
        }, null);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_audio is not null)
        {
            _audio.StateChanged -= OnAudioStateChanged;
        }

        if (_additions is not null)
        {
            _additions.StateChanged -= OnAdditionsStateChanged;
        }
    }
}
