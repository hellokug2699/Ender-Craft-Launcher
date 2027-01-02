// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Threading;
using Ecl.Additions;
using Ecl.Core;

namespace Ecl.App.Services;

/// <summary>Core 权威音频播放状态快照（ADR 0067 §2）。</summary>
public sealed record CoreAudioPlaybackSnapshot(
    string State,
    string? TrackTitle,
    double Volume,
    long PositionMs,
    long DurationMs,
    bool HasTrack,
    bool CanPrevious = false,
    bool CanNext = false,
    int QueueCount = 0,
    int QueueIndex = -1);

/// <summary>Core 托管音频服务：可在扩展 UI 不可见时直接响应播放/暂停/停止/拖动进度/切歌。</summary>
public interface ICoreAudioPlaybackService : IAdditionAudioPlaybackGateway
{
    event EventHandler<CoreAudioPlaybackSnapshot>? StateChanged;

    CoreAudioPlaybackSnapshot GetSnapshot();

    Task<Result<CoreAudioPlaybackSnapshot>> QuickPauseAsync(CancellationToken cancellationToken = default);

    Task<Result<CoreAudioPlaybackSnapshot>> QuickResumeAsync(CancellationToken cancellationToken = default);

    Task<Result<CoreAudioPlaybackSnapshot>> QuickStopAsync(CancellationToken cancellationToken = default);

    Task<Result<CoreAudioPlaybackSnapshot>> SetVolumeAsync(double volume, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot()));

    Task<Result<CoreAudioPlaybackSnapshot>> SeekAsync(long positionMs, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot()));

    Task<Result<CoreAudioPlaybackSnapshot>> NextTrackAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot()));

    Task<Result<CoreAudioPlaybackSnapshot>> PreviousTrackAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot()));
}

/// <summary>
/// Windows WPF Core 音频播放宿主（ADR 0067 §2）：
/// 在 UI Dispatcher 持有 MediaPlayer 实例，并在播放/暂停/停止切换时自动协调
/// <see cref="HostManagedAudioBridgeGateway"/> 将已授权实例的 Minecraft MUSIC 分类设为 0.0 / 1.0。
/// </summary>
public sealed class HostManagedAudioPlaybackGateway : ICoreAudioPlaybackService, IDisposable
{
    private const int MaxQueueSize = 100;
    private readonly Dispatcher _dispatcher;
    private readonly HostManagedAudioBridgeGateway? _bridge;
    private readonly object _gate = new();
    private readonly List<(string Path, string Title)> _queue = [];
    private MediaPlayer? _player;
    private DispatcherTimer? _positionTimer;
    private string _state = "stopped";
    private string? _trackPath;
    private string? _trackTitle;
    private double _volume = 0.8;
    private long _positionMs;
    private long _durationMs;
    private int _queueIndex = -1;

    public HostManagedAudioPlaybackGateway(
        Dispatcher dispatcher,
        HostManagedAudioBridgeGateway? bridge = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        _bridge = bridge;
    }

    public event EventHandler<CoreAudioPlaybackSnapshot>? StateChanged;

    public CoreAudioPlaybackSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var canPrev = _queueIndex > 0 && _queue.Count > 1;
            var canNext = _queueIndex >= 0 && _queueIndex + 1 < _queue.Count;
            return new CoreAudioPlaybackSnapshot(
                _state,
                _trackTitle,
                _volume,
                _positionMs,
                _durationMs,
                !string.IsNullOrWhiteSpace(_trackPath),
                canPrev,
                canNext,
                _queue.Count,
                _queueIndex);
        }
    }

    public async Task<Result<CoreAudioPlaybackSnapshot>> QuickPauseAsync(CancellationToken cancellationToken = default)
    {
        var result = await ExecuteInternalAsync("pause", null, null, null, null, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot()) : Result<CoreAudioPlaybackSnapshot>.Fail(result.Error!);
    }

    public async Task<Result<CoreAudioPlaybackSnapshot>> QuickResumeAsync(CancellationToken cancellationToken = default)
    {
        var result = await ExecuteInternalAsync("play", null, null, null, null, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot()) : Result<CoreAudioPlaybackSnapshot>.Fail(result.Error!);
    }

    public async Task<Result<CoreAudioPlaybackSnapshot>> QuickStopAsync(CancellationToken cancellationToken = default)
    {
        var result = await ExecuteInternalAsync("stop", null, null, null, null, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot()) : Result<CoreAudioPlaybackSnapshot>.Fail(result.Error!);
    }

    public async Task<Result<CoreAudioPlaybackSnapshot>> SetVolumeAsync(double volume, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteInternalAsync("volume", null, volume, null, null, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot()) : Result<CoreAudioPlaybackSnapshot>.Fail(result.Error!);
    }

    public async Task<Result<CoreAudioPlaybackSnapshot>> SeekAsync(long positionMs, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteInternalAsync("seek", null, null, Math.Max(0, positionMs), null, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot()) : Result<CoreAudioPlaybackSnapshot>.Fail(result.Error!);
    }

    public Task<Result<CoreAudioPlaybackSnapshot>> NextTrackAsync(CancellationToken cancellationToken = default) =>
        SwitchQueueTrackAsync(+1, cancellationToken);

    public Task<Result<CoreAudioPlaybackSnapshot>> PreviousTrackAsync(CancellationToken cancellationToken = default) =>
        SwitchQueueTrackAsync(-1, cancellationToken);

    private async Task<Result<CoreAudioPlaybackSnapshot>> SwitchQueueTrackAsync(int delta, CancellationToken cancellationToken)
    {
        (string Path, string Title)? target = null;
        lock (_gate)
        {
            var nextIndex = _queueIndex + delta;
            if (nextIndex >= 0 && nextIndex < _queue.Count)
            {
                _queueIndex = nextIndex;
                target = _queue[nextIndex];
            }
        }

        if (target is null)
        {
            return Result<CoreAudioPlaybackSnapshot>.Fail("audio.queue_boundary", "没有可切换的上一首或下一首曲目。");
        }

        var result = await ExecuteInternalAsync("play", target.Value.Path, null, null, target.Value.Title, cancellationToken)
            .ConfigureAwait(false);
        return result.IsSuccess
            ? Result<CoreAudioPlaybackSnapshot>.Ok(GetSnapshot())
            : Result<CoreAudioPlaybackSnapshot>.Fail(result.Error!);
    }

    public Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string action,
        string? resolvedAbsoluteAudioPath,
        double? volume,
        long? positionMs,
        string? trackTitle,
        CancellationToken cancellationToken = default) =>
        ExecuteInternalAsync(action, resolvedAbsoluteAudioPath, volume, positionMs, trackTitle, cancellationToken);

    private async Task<Result<string>> ExecuteInternalAsync(
        string action,
        string? resolvedAbsoluteAudioPath,
        double? volume,
        long? positionMs,
        string? trackTitle,
        CancellationToken cancellationToken)
    {
        var normalized = action?.Trim().ToLowerInvariant() ?? string.Empty;
        switch (normalized)
        {
            case "status":
                return Result<string>.Ok(Serialize(GetSnapshot()));

            case "load":
                if (string.IsNullOrWhiteSpace(resolvedAbsoluteAudioPath) || !File.Exists(resolvedAbsoluteAudioPath))
                {
                    return Result<string>.Fail("audio.file_not_found", "找不到要加载的音频文件。");
                }

                await InvokeOnDispatcherAsync(() =>
                {
                    EnsurePlayer();
                    _player!.Open(new Uri(Path.GetFullPath(resolvedAbsoluteAudioPath), UriKind.Absolute));
                    _player.Volume = _volume;
                }, cancellationToken).ConfigureAwait(false);

                var duration = TryProbeWavDurationMs(resolvedAbsoluteAudioPath);
                var normalizedPath = Path.GetFullPath(resolvedAbsoluteAudioPath);
                var resolvedTitle = string.IsNullOrWhiteSpace(trackTitle)
                    ? Path.GetFileName(resolvedAbsoluteAudioPath)
                    : trackTitle.Trim();
                lock (_gate)
                {
                    _trackPath = normalizedPath;
                    _trackTitle = resolvedTitle;
                    _durationMs = duration;
                    _positionMs = 0;
                    _state = "paused";

                    var existingIndex = _queue.FindIndex(item =>
                        string.Equals(item.Path, normalizedPath, StringComparison.OrdinalIgnoreCase));
                    if (existingIndex >= 0)
                    {
                        _queueIndex = existingIndex;
                        _queue[existingIndex] = (normalizedPath, resolvedTitle);
                    }
                    else
                    {
                        if (_queue.Count >= MaxQueueSize)
                        {
                            _queue.RemoveAt(0);
                        }

                        _queue.Add((normalizedPath, resolvedTitle));
                        _queueIndex = _queue.Count - 1;
                    }
                }

                NotifyAndSyncBridgeAsync(1.0);
                return Result<string>.Ok(Serialize(GetSnapshot()));

            case "play":
                if (!string.IsNullOrWhiteSpace(resolvedAbsoluteAudioPath))
                {
                    var loaded = await ExecuteInternalAsync("load", resolvedAbsoluteAudioPath, volume, null, trackTitle, cancellationToken)
                        .ConfigureAwait(false);
                    if (!loaded.IsSuccess)
                    {
                        return loaded;
                    }
                }

                if (string.IsNullOrWhiteSpace(_trackPath))
                {
                    return Result<string>.Fail("audio.no_track_loaded", "尚未加载可播放的音频曲目。");
                }

                await InvokeOnDispatcherAsync(() =>
                {
                    EnsurePlayer();
                    if (volume is { } v && !double.IsNaN(v))
                    {
                        _volume = Math.Clamp(v, 0.0, 1.0);
                        _player!.Volume = _volume;
                    }

                    _player!.Play();
                    StartPositionTimer();
                }, cancellationToken).ConfigureAwait(false);

                lock (_gate)
                {
                    _state = "playing";
                }

                // ADR 0067 §5：ECL 音乐正在播放时，已授权实例的 Minecraft MUSIC 分类设为 0.0。
                NotifyAndSyncBridgeAsync(0.0);
                return Result<string>.Ok(Serialize(GetSnapshot()));

            case "pause":
                await InvokeOnDispatcherAsync(() =>
                {
                    _player?.Pause();
                    StopPositionTimer();
                }, cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_state == "playing")
                    {
                        _state = "paused";
                    }
                }

                // ADR 0067 §5：暂停时设为 1.0。
                NotifyAndSyncBridgeAsync(1.0);
                return Result<string>.Ok(Serialize(GetSnapshot()));

            case "stop":
                await InvokeOnDispatcherAsync(() =>
                {
                    _player?.Stop();
                    StopPositionTimer();
                }, cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    _state = "stopped";
                    _positionMs = 0;
                }

                // ADR 0067 §5：停止或释放控制时设为 1.0。
                NotifyAndSyncBridgeAsync(1.0);
                return Result<string>.Ok(Serialize(GetSnapshot()));

            case "volume":
                if (volume is null || double.IsNaN(volume.Value) || double.IsInfinity(volume.Value))
                {
                    return Result<string>.Fail("audio.volume_invalid", "音量必须在 0.0 至 1.0 之间。");
                }

                var clamped = Math.Clamp(volume.Value, 0.0, 1.0);
                await InvokeOnDispatcherAsync(() =>
                {
                    if (_player is not null)
                    {
                        _player.Volume = clamped;
                    }
                }, cancellationToken).ConfigureAwait(false);

                lock (_gate)
                {
                    _volume = clamped;
                }

                RaiseStateChanged();
                return Result<string>.Ok(Serialize(GetSnapshot()));

            case "seek":
                if (positionMs is null or < 0)
                {
                    return Result<string>.Fail("audio.position_invalid", "跳转位置无效。");
                }

                var targetMs = positionMs.Value;
                await InvokeOnDispatcherAsync(() =>
                {
                    if (_player is not null)
                    {
                        _player.Position = TimeSpan.FromMilliseconds(targetMs);
                    }
                }, cancellationToken).ConfigureAwait(false);

                lock (_gate)
                {
                    _positionMs = targetMs;
                }

                RaiseStateChanged();
                return Result<string>.Ok(Serialize(GetSnapshot()));

            default:
                return Result<string>.Fail("audio.action_invalid", $"不支持的音频操作：{action}");
        }
    }

    private void EnsurePlayer()
    {
        if (_player is not null)
        {
            return;
        }

        _player = new MediaPlayer();
        _player.MediaEnded += (_, _) =>
        {
            StopPositionTimer();
            var hasNext = false;
            lock (_gate)
            {
                hasNext = _queueIndex >= 0 && _queueIndex + 1 < _queue.Count;
                if (!hasNext)
                {
                    _state = "stopped";
                    _positionMs = 0;
                }
            }

            if (hasNext)
            {
                _ = NextTrackAsync();
                return;
            }

            NotifyAndSyncBridgeAsync(1.0);
        };
    }

    private void StartPositionTimer()
    {
        if (_positionTimer is null)
        {
            _positionTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => PollPlayerPosition(), _dispatcher);
        }

        if (!_positionTimer.IsEnabled)
        {
            _positionTimer.Start();
        }
    }

    private void StopPositionTimer() => _positionTimer?.Stop();

    private void PollPlayerPosition()
    {
        if (_player is null)
        {
            return;
        }

        var posMs = (long)Math.Max(0, _player.Position.TotalMilliseconds);
        long? naturalMs = _player.NaturalDuration.HasTimeSpan
            ? (long)Math.Max(0, _player.NaturalDuration.TimeSpan.TotalMilliseconds)
            : null;
        var changed = false;
        lock (_gate)
        {
            if (_state != "playing")
            {
                return;
            }

            if (Math.Abs(_positionMs - posMs) >= 250)
            {
                _positionMs = posMs;
                changed = true;
            }

            if (naturalMs is > 0 && _durationMs != naturalMs.Value)
            {
                _durationMs = naturalMs.Value;
                changed = true;
            }
        }

        if (changed)
        {
            RaiseStateChanged();
        }
    }

    private async Task InvokeOnDispatcherAsync(Action action, CancellationToken cancellationToken)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            try
            {
                action();
            }
            catch (Exception)
            {
                // 无音频设备或测试宿主环境降级，不崩溃主进程。
            }

            return;
        }

        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    action();
                }
                catch (Exception)
                {
                }
            }, DispatcherPriority.Normal, cancellationToken).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void NotifyAndSyncBridgeAsync(double musicVolume)
    {
        RaiseStateChanged();
        if (_bridge is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _bridge.BroadcastMusicVolumeAsync(musicVolume).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            });
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, GetSnapshot());

    private static string Serialize(CoreAudioPlaybackSnapshot snapshot) =>
        JsonSerializer.Serialize(
            new
            {
                state = snapshot.State,
                trackTitle = snapshot.TrackTitle,
                volume = snapshot.Volume,
                positionMs = snapshot.PositionMs,
                durationMs = snapshot.DurationMs,
                hasTrack = snapshot.HasTrack,
            },
            AdditionRuntimeProtocol.JsonOptions);

    private static long TryProbeWavDurationMs(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[44];
            if (stream.Read(header) < 44)
            {
                return 0;
            }

            if (header[0] != 'R' || header[1] != 'I' || header[2] != 'F' || header[3] != 'F' ||
                header[8] != 'W' || header[9] != 'A' || header[10] != 'V' || header[11] != 'E')
            {
                return 0;
            }

            var byteRate = BitConverter.ToInt32(header[28..32]);
            if (byteRate <= 0)
            {
                return 0;
            }

            var dataBytes = Math.Max(0, stream.Length - 44);
            return (long)(dataBytes * 1000.0 / byteRate);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public void Dispose()
    {
        if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            try
            {
                _dispatcher.Invoke(() =>
                {
                    StopPositionTimer();
                    _positionTimer = null;
                    _player?.Stop();
                    _player?.Close();
                    _player = null;
                });
            }
            catch (Exception)
            {
            }
        }
    }
}
