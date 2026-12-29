// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.MusicPlayer;

/// <summary>
/// 隔离的 ECL Music Player 扩展模块（ADR 0067）：
/// 1. 维护本地音乐库索引与播放列表（存于 self-data，不修改用户原文件，卸载不删用户音乐）；
/// 2. 全部音频播放、暂停、停止、音量由 Core 音频服务权威托管（ecl.audio.playback），支持界面外快速暂停；
/// 3. 游戏内 MUSIC 音量自动控制（Playing=0.0 / Paused=1.0）仅在用户显式授权 ecl.minecraft.audio-bridge
///    并选定目标实例时启用；未授权/不兼容时安全降级为本地播放，不修改 options.txt。
/// </summary>
public sealed class MusicPlayerModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string AgentRelativePath = "agent/ecl-audio-bridge-agent.jar";
    private const string LibraryPath = "library.json";

    private double[] _lastWaveformPeaks = [0.2, 0.5, 0.75, 0.4, 0.9, 0.6, 0.3, 0.2];
    private long _lastDurationMs = 1000;
    private string _lastTrackLabel = "尚未加载音频";

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteCommandAsync(command, payload, context, cancellationToken).ConfigureAwait(false);
            return new AdditionModuleCommandResult(true, result);
        }
        catch (InvalidOperationException exception)
        {
            var sep = exception.Message.IndexOf(": ", StringComparison.Ordinal);
            var code = sep > 0 ? exception.Message[..sep] : "music.error";
            return new AdditionModuleCommandResult(false, ErrorCode: code, ErrorMessage: exception.Message);
        }
    }

    public async ValueTask<string?> ExecuteCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        return command switch
        {
            "ping" => "pong",
            "library.list" => await ListLibraryAsync(context, cancellationToken).ConfigureAwait(false),
            "library.import" => await ImportTrackAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "library.remove" => await RemoveTrackAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "playlist.upsert" => await UpsertPlaylistAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "playlist.delete" => await DeletePlaylistAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "playback.play" => await PlayTrackAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "playback.pause" => await ForwardPlaybackAsync("pause", null, null, null, null, context, cancellationToken).ConfigureAwait(false),
            "playback.stop" => await ForwardPlaybackAsync("stop", null, null, null, null, context, cancellationToken).ConfigureAwait(false),
            "playback.volume" => await SetVolumeAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "playback.status" => await ForwardPlaybackAsync("status", null, null, null, null, context, cancellationToken).ConfigureAwait(false),
            "aba.catalog" => await ListAbaCatalogAsync(context, cancellationToken).ConfigureAwait(false),
            "aba.recommend" => await RecommendAbaAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "bridge.configure" => await ConfigureBridgeAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "bridge.status" => await GetBridgeStatusAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "bridge.release" => await ReleaseBridgeAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiDocument(),
            _ => throw new InvalidOperationException($"未知的 Music Player 命令：{command}"),
        };
    }

    private static async Task<string> ListLibraryAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var lib = await LoadLibraryAsync(context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(lib, EclJson.Default);
    }

    private async Task<string> ImportTrackAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = string.IsNullOrWhiteSpace(payload)
            ? new TrackImportRequest()
            : JsonSerializer.Deserialize<TrackImportRequest>(payload, EclJson.Default) ?? new TrackImportRequest();

        string wsPath;
        string displayName;
        long size;
        string sha256;

        if (!string.IsNullOrWhiteSpace(req.WorkspaceRelativePath))
        {
            wsPath = req.WorkspaceRelativePath.Trim();
            displayName = string.IsNullOrWhiteSpace(req.Title) ? Path.GetFileNameWithoutExtension(wsPath) : req.Title.Trim();
            var probe = await context.ReadTempWorkspaceFileAsync(wsPath, 0, 256 * 1024, cancellationToken).ConfigureAwait(false);
            if (!probe.Success || probe.Content is null)
            {
                throw new InvalidOperationException($"{probe.ErrorCode ?? "music.import_failed"}: 无法读取工作区音频文件。");
            }

            size = probe.TotalBytes;
            sha256 = req.Sha256 ?? string.Empty;
            TryAnalyzeWavWaveform(probe.Content, out _lastWaveformPeaks, out _lastDurationMs);
        }
        else
        {
            var imported = await context.ImportUserFileAsync(
                new AdditionFileImportRequest("选择本地音乐文件", ["wav", "mp3", "wma", "m4a", "flac", "ogg"], 16 * 1024 * 1024),
                cancellationToken).ConfigureAwait(false);
            if (!imported.Success || string.IsNullOrWhiteSpace(imported.PayloadJson))
            {
                throw new InvalidOperationException($"{imported.ErrorCode ?? "music.import_cancelled"}: {imported.ErrorMessage ?? "未选择音乐文件。"}");
            }

            using var doc = JsonDocument.Parse(imported.PayloadJson);
            wsPath = doc.RootElement.GetProperty("relativePath").GetString()!;
            var suggested = doc.RootElement.TryGetProperty("displayName", out var dn) ? dn.GetString() : "Track";
            displayName = !string.IsNullOrWhiteSpace(req.Title) ? req.Title.Trim() : Path.GetFileNameWithoutExtension(suggested ?? "Track");
            size = doc.RootElement.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
            sha256 = doc.RootElement.TryGetProperty("sha256", out var sh) ? sh.GetString() ?? string.Empty : string.Empty;

            var probe = await context.ReadTempWorkspaceFileAsync(wsPath, 0, 256 * 1024, cancellationToken).ConfigureAwait(false);
            if (probe.Success && probe.Content is not null)
            {
                TryAnalyzeWavWaveform(probe.Content, out _lastWaveformPeaks, out _lastDurationMs);
            }
        }

        var lib = await LoadLibraryAsync(context, cancellationToken).ConfigureAwait(false);
        var track = new MusicTrack(
            Guid.NewGuid().ToString("N"),
            displayName,
            req.Artist?.Trim() ?? "本地曲目",
            wsPath,
            size,
            sha256,
            _lastDurationMs,
            DateTimeOffset.UtcNow);
        var updated = lib with { Tracks = [.. lib.Tracks, track] };
        await SaveLibraryAsync(context, updated, cancellationToken).ConfigureAwait(false);
        _lastTrackLabel = $"{track.Title} · {track.Artist}";

        return JsonSerializer.Serialize(new { track, totalTracks = updated.Tracks.Count }, EclJson.Default);
    }

    private static async Task<string> RemoveTrackAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<TrackIdRequest>(payload);
        var lib = await LoadLibraryAsync(context, cancellationToken).ConfigureAwait(false);
        var tracks = lib.Tracks.Where(t => !string.Equals(t.Id, req.TrackId, StringComparison.Ordinal)).ToArray();
        var playlists = lib.Playlists
            .Select(p => p with { TrackIds = p.TrackIds.Where(id => !string.Equals(id, req.TrackId, StringComparison.Ordinal)).ToArray() })
            .ToArray();
        await SaveLibraryAsync(context, lib with { Tracks = tracks, Playlists = playlists }, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { removedId = req.TrackId, remainingTracks = tracks.Length }, EclJson.Default);
    }

    private static async Task<string> UpsertPlaylistAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<PlaylistUpsertRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Name))
        {
            throw new InvalidOperationException("music.playlist_name_required: 播放列表名称不能为空。");
        }

        var lib = await LoadLibraryAsync(context, cancellationToken).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id.Trim();
        var playlist = new MusicPlaylist(id, req.Name.Trim(), req.TrackIds ?? []);
        var list = lib.Playlists.Where(p => !string.Equals(p.Id, id, StringComparison.Ordinal)).Append(playlist).ToArray();
        await SaveLibraryAsync(context, lib with { Playlists = list }, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { playlist }, EclJson.Default);
    }

    private static async Task<string> DeletePlaylistAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<PlaylistIdRequest>(payload);
        var lib = await LoadLibraryAsync(context, cancellationToken).ConfigureAwait(false);
        var list = lib.Playlists.Where(p => !string.Equals(p.Id, req.PlaylistId, StringComparison.Ordinal)).ToArray();
        await SaveLibraryAsync(context, lib with { Playlists = list }, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { deletedPlaylistId = req.PlaylistId }, EclJson.Default);
    }

    private async Task<string> PlayTrackAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = string.IsNullOrWhiteSpace(payload)
            ? new PlayRequest()
            : JsonSerializer.Deserialize<PlayRequest>(payload, EclJson.Default) ?? new PlayRequest();

        string? relativePath = null;
        string? trackTitle = null;
        if (!string.IsNullOrWhiteSpace(req.TrackId))
        {
            var lib = await LoadLibraryAsync(context, cancellationToken).ConfigureAwait(false);
            var track = lib.Tracks.FirstOrDefault(t => string.Equals(t.Id, req.TrackId, StringComparison.Ordinal))
                ?? throw new InvalidOperationException("music.track_not_found: 找不到指定曲目。");
            relativePath = track.WorkspaceRelativePath;
            trackTitle = track.Title;
            _lastTrackLabel = $"{track.Title} · {track.Artist}";
            _lastDurationMs = Math.Max(1000, track.DurationMs);
        }

        return await ForwardPlaybackAsync("play", "workspace", relativePath, req.Volume, trackTitle, context, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string> SetVolumeAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<VolumeRequest>(payload);
        return await ForwardPlaybackAsync("volume", null, null, req.Volume, null, context, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string> ForwardPlaybackAsync(
        string action,
        string? scope,
        string? relativePath,
        double? volume,
        string? title,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var res = await context.ExecuteAudioPlaybackAsync(
            new AdditionAudioPlaybackRequest(action, scope, relativePath, volume, null, title),
            cancellationToken).ConfigureAwait(false);
        if (!res.Success || string.IsNullOrWhiteSpace(res.PayloadJson))
        {
            throw new InvalidOperationException($"{res.ErrorCode ?? "audio.playback_failed"}: {res.ErrorMessage ?? "Core 音频播放请求失败。"}");
        }

        return res.PayloadJson;
    }

    private static async Task<string> ListAbaCatalogAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var res = await context.ExecuteAudioBridgeAsync(
            new AdditionAudioBridgeRequest("catalog"),
            cancellationToken).ConfigureAwait(false);
        if (res.Success && !string.IsNullOrWhiteSpace(res.PayloadJson))
        {
            return res.PayloadJson;
        }

        return JsonSerializer.Serialize(
            new { schemaVersion = 1, variants = AudioBridgeRecommendationEngine.BuiltInVariants },
            EclJson.Default);
    }

    private static async Task<string> RecommendAbaAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = string.IsNullOrWhiteSpace(payload)
            ? new AbaRecommendRequest()
            : JsonSerializer.Deserialize<AbaRecommendRequest>(payload, EclJson.Default) ?? new AbaRecommendRequest();

        var res = await context.ExecuteAudioBridgeAsync(
            new AdditionAudioBridgeRequest(
                "recommend",
                InstanceId: req.InstanceId,
                MinecraftVersion: req.GameVersion,
                Loader: req.Loader,
                MinJavaMajor: req.DetectedJavaMajor),
            cancellationToken).ConfigureAwait(false);
        if (res.Success && !string.IsNullOrWhiteSpace(res.PayloadJson))
        {
            return res.PayloadJson;
        }

        var local = AudioBridgeRecommendationEngine.Recommend(
            req.GameVersion,
            req.Loader,
            req.LoaderVersion,
            req.DetectedJavaMajor);
        return JsonSerializer.Serialize(local, EclJson.Default);
    }

    private static async Task<string> ConfigureBridgeAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<BridgeConfigureRequest>(payload);
        var res = await context.ExecuteAudioBridgeAsync(
            new AdditionAudioBridgeRequest(
                "configure",
                req.InstanceId,
                req.AgentRelativePath,
                req.AgentSha256,
                VariantId: req.VariantId,
                MinecraftVersion: req.GameVersion,
                Loader: req.Loader,
                AdapterProfile: req.AdapterProfile,
                MinJavaMajor: req.MinJavaMajor),
            cancellationToken).ConfigureAwait(false);
        if (!res.Success || string.IsNullOrWhiteSpace(res.PayloadJson))
        {
            // ADR 0067 §7：未授权或 Agent 校验失败时明确返回降级状态，不影响本地音乐播放。
            return JsonSerializer.Serialize(new
            {
                configured = false,
                degradedToLocalOnly = true,
                errorCode = res.ErrorCode,
                errorMessage = res.ErrorMessage,
                warning = "游戏内 BGM 自动控制不可用（可能出现多音源同时播放），本地音乐播放不受影响。",
            }, EclJson.Default);
        }

        return res.PayloadJson;
    }

    private static async Task<string> GetBridgeStatusAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        string? instanceId = null;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            var req = JsonSerializer.Deserialize<BridgeStatusRequest>(payload, EclJson.Default);
            instanceId = req?.InstanceId;
        }

        var res = await context.ExecuteAudioBridgeAsync(
            new AdditionAudioBridgeRequest("status", instanceId),
            cancellationToken).ConfigureAwait(false);
        if (!res.Success)
        {
            return JsonSerializer.Serialize(new
            {
                authorized = false,
                degradedToLocalOnly = true,
                errorCode = res.ErrorCode,
                note = "未授予游戏进程修改权限或桥接未启用；本地音乐播放仍可独立使用。",
            }, EclJson.Default);
        }

        return res.PayloadJson ?? "{\"configuredCount\":0,\"instances\":[]}";
    }

    private static async Task<string> ReleaseBridgeAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        string? instanceId = null;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            var req = JsonSerializer.Deserialize<BridgeStatusRequest>(payload, EclJson.Default);
            instanceId = req?.InstanceId;
        }

        var res = await context.ExecuteAudioBridgeAsync(
            new AdditionAudioBridgeRequest("release", instanceId),
            cancellationToken).ConfigureAwait(false);
        if (!res.Success)
        {
            throw new InvalidOperationException($"{res.ErrorCode ?? "audio_bridge.release_failed"}: {res.ErrorMessage}");
        }

        return res.PayloadJson ?? "{\"released\":0}";
    }

    private string BuildNativeUiDocument() =>
        JsonSerializer.Serialize(new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "ECL 音乐播放器",
            children = new object[]
            {
                new
                {
                    type = "text",
                    id = "music-note",
                    text = "Core 托管本地音乐播放；授权后仅对选定实例通过 Java Agent 控制 Minecraft MUSIC 分类音量（播放 0.0 / 暂停 1.0）。",
                },
                new
                {
                    type = "waveform",
                    id = "track-waveform",
                    peaks = _lastWaveformPeaks,
                    durationMs = Math.Max(1, _lastDurationMs),
                    positionMs = 0,
                    label = _lastTrackLabel,
                },
            },
        }, EclJson.Default);

    private static void TryAnalyzeWavWaveform(byte[] bytes, out double[] peaks, out long durationMs)
    {
        peaks = [0.2, 0.5, 0.75, 0.4, 0.9, 0.6, 0.3, 0.2];
        durationMs = 1000;
        if (bytes.Length < 44 ||
            bytes[0] != 'R' || bytes[1] != 'I' || bytes[2] != 'F' || bytes[3] != 'F' ||
            bytes[8] != 'W' || bytes[9] != 'A' || bytes[10] != 'V' || bytes[11] != 'E')
        {
            return;
        }

        var channels = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(22, 2));
        var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24, 4));
        var bitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(34, 2));
        if (channels <= 0 || sampleRate <= 0 || bitsPerSample != 16)
        {
            return;
        }

        var pcmBytes = bytes.Length - 44;
        var sampleCount = pcmBytes / 2;
        if (sampleCount < 4)
        {
            return;
        }

        durationMs = Math.Max(1, (long)(sampleCount / (double)(sampleRate * channels) * 1000.0));
        const int buckets = 48;
        var step = Math.Max(1, sampleCount / buckets);
        var computed = new double[buckets];
        for (var b = 0; b < buckets; b++)
        {
            var start = b * step;
            var end = Math.Min(sampleCount, start + step);
            double maxAbs = 0;
            for (var s = start; s < end; s++)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(44 + (s * 2), 2));
                var norm = Math.Abs(sample / 32768.0);
                if (norm > maxAbs)
                {
                    maxAbs = norm;
                }
            }

            computed[b] = Math.Round(Math.Clamp(maxAbs, 0.02, 1.0), 3);
        }

        peaks = computed;
    }

    private static async Task<MusicLibraryDocument> LoadLibraryAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var read = await context.ReadSelfDataAsync(LibraryPath, cancellationToken).ConfigureAwait(false);
        if (!read.Success || read.Content is null || read.Content.Length == 0)
        {
            return new MusicLibraryDocument(1, [], []);
        }

        try
        {
            return JsonSerializer.Deserialize<MusicLibraryDocument>(read.Content, EclJson.Default)
                   ?? new MusicLibraryDocument(1, [], []);
        }
        catch (JsonException)
        {
            return new MusicLibraryDocument(1, [], []);
        }
    }

    private static async Task SaveLibraryAsync(
        AdditionHostContext context,
        MusicLibraryDocument library,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(library, EclJson.Default));
        var write = await context.WriteSelfDataAsync(LibraryPath, bytes, cancellationToken).ConfigureAwait(false);
        if (!write.Success)
        {
            throw new InvalidOperationException($"{write.ErrorCode ?? "music.library_save_failed"}: {write.ErrorMessage}");
        }
    }

    private static T ParsePayload<T>(string? payload)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("music.payload_missing: 命令缺少 JSON 参数。");
        }

        return JsonSerializer.Deserialize<T>(payload, EclJson.Default)
               ?? throw new InvalidOperationException("music.payload_invalid: 命令参数无效。");
    }

    private sealed record TrackImportRequest(string? WorkspaceRelativePath = null, string? Title = null, string? Artist = null, string? Sha256 = null);

    private sealed record TrackIdRequest(string TrackId);

    private sealed record PlaylistUpsertRequest(string? Id, string Name, IReadOnlyList<string>? TrackIds = null);

    private sealed record PlaylistIdRequest(string PlaylistId);

    private sealed record PlayRequest(string? TrackId = null, double? Volume = null);

    private sealed record VolumeRequest(double Volume);

    private sealed record AbaRecommendRequest(
        string? InstanceId = null,
        string? GameVersion = null,
        string? Loader = null,
        string? LoaderVersion = null,
        int? DetectedJavaMajor = null);

    private sealed record BridgeConfigureRequest(
        string InstanceId,
        string? AgentRelativePath = null,
        string? AgentSha256 = null,
        string? VariantId = null,
        string? GameVersion = null,
        string? Loader = null,
        string? AdapterProfile = null,
        int? MinJavaMajor = null);

    private sealed record BridgeStatusRequest(string? InstanceId = null);

    private sealed record MusicTrack(
        string Id,
        string Title,
        string Artist,
        string WorkspaceRelativePath,
        long SizeBytes,
        string Sha256,
        long DurationMs,
        DateTimeOffset AddedAtUtc);

    private sealed record MusicPlaylist(string Id, string Name, IReadOnlyList<string> TrackIds);

    private sealed record MusicLibraryDocument(
        int SchemaVersion,
        IReadOnlyList<MusicTrack> Tracks,
        IReadOnlyList<MusicPlaylist> Playlists);
}
