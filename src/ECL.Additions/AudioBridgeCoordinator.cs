// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Core;

namespace Ecl.Additions;

/// <summary>Core 托管音频播放网关（ADR 0067 §2）：权威播放状态与快速暂停由宿主持有。</summary>
public interface IAdditionAudioPlaybackGateway
{
    Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string action,
        string? resolvedAbsoluteAudioPath,
        double? volume,
        long? positionMs,
        string? trackTitle,
        CancellationToken cancellationToken = default);
}

/// <summary>受控文件导出与显式确认源文件替换网关（ADR 0068 §4）。</summary>
public interface IAdditionFileExportGateway
{
    Task<Result<string>> ExportAsync(
        AdditionId caller,
        string action,
        string workspaceFileAbsolutePath,
        string? suggestedFileName,
        string? title,
        string? expectedSourceSha256,
        bool confirmDestructiveReplace,
        CancellationToken cancellationToken = default);
}

/// <summary>Minecraft Java Agent 音量桥接网关（ADR 0067 §3–§6）。</summary>
public interface IAdditionAudioBridgeGateway
{
    Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string action,
        string? instanceId,
        string? agentJarAbsolutePath,
        string? expectedAgentSha256,
        double? musicVolume,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 实例级 Minecraft Audio Bridge 会话信息（仅对用户明确选择并授权的实例生成 JVM 参数）。
/// Agent 具有与目标游戏进程相同的操作系统权限，不属于完整 OS 沙箱（ADR 0067 §3/§6）。
/// </summary>
public sealed record AudioBridgeInstanceSession(
    string InstanceId,
    int Port,
    string SessionToken,
    string AgentJarPath,
    string AgentSha256,
    bool Connected,
    string? ReportedStatus,
    double TargetMusicVolume)
{
    public string BuildJvmAgentArgument() =>
        $"-javaagent:{AgentJarPath}=port={Port};token={SessionToken};instance={InstanceId}";
}

/// <summary>
/// 宿主侧 Minecraft Audio Bridge 协调器（ADR 0067 §3–§7）：
/// 为每个显式授权的实例绑定独立本地回环控制端口与随机令牌，校验 Agent JAR 完整性，
/// 仅发送最小音量控制命令（SET_MUSIC_VOLUME 0.0 / 1.0 / RESTORE / STATUS），
/// 不支持跨实例控制、不支持静默附加到已运行进程，也不提供任意命令执行。
/// </summary>
public sealed class HostManagedAudioBridgeGateway : IAdditionAudioBridgeGateway, IAsyncDisposable
{
    private readonly Dictionary<string, InstanceBridgeChannel> _channels = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public async Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string action,
        string? instanceId,
        string? agentJarAbsolutePath,
        string? expectedAgentSha256,
        double? musicVolume,
        CancellationToken cancellationToken = default)
    {
        var normalized = action?.Trim().ToLowerInvariant() ?? string.Empty;
        switch (normalized)
        {
            case "configure":
                return await ConfigureInstanceAsync(instanceId, agentJarAbsolutePath, expectedAgentSha256, cancellationToken)
                    .ConfigureAwait(false);
            case "status":
                return Result<string>.Ok(SerializeStatus(instanceId));
            case "set-volume":
                return await SetMusicVolumeAsync(instanceId, musicVolume, cancellationToken).ConfigureAwait(false);
            case "release":
                return await ReleaseInstanceAsync(instanceId).ConfigureAwait(false);
            default:
                return Result<string>.Fail("audio_bridge.action_invalid", $"不支持的 Audio Bridge 操作：{action}");
        }
    }

    /// <summary>由宿主在启动已授权实例前获取 `-javaagent:` 参数；未配置或校验失败时返回 null，不阻塞启动。</summary>
    public string? TryGetLaunchJvmArgument(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        lock (_gate)
        {
            return _channels.TryGetValue(instanceId, out var channel)
                ? channel.BuildJvmArgument()
                : null;
        }
    }

    /// <summary>供 Core 音频播放服务在播放/暂停/停止切换时向全部已配置实例同步 MUSIC 音量（0.0 / 1.0）。</summary>
    public async Task BroadcastMusicVolumeAsync(double musicVolume, CancellationToken cancellationToken = default)
    {
        var clamped = musicVolume <= 0.0 ? 0.0 : 1.0;
        InstanceBridgeChannel[] channels;
        lock (_gate)
        {
            channels = _channels.Values.ToArray();
        }

        foreach (var channel in channels)
        {
            await channel.SendVolumeAsync(clamped, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<Result<string>> ConfigureInstanceAsync(
        string? instanceId,
        string? agentJarAbsolutePath,
        string? expectedAgentSha256,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || !AppPaths.IsValidInstanceId(instanceId.Trim()))
        {
            return Result<string>.Fail("audio_bridge.instance_invalid", "必须指定有效的受管理实例 ID。");
        }

        if (string.IsNullOrWhiteSpace(agentJarAbsolutePath) || !File.Exists(agentJarAbsolutePath))
        {
            return Result<string>.Fail("audio_bridge.agent_missing", "找不到已安装的 Audio Bridge Java Agent 包，拒绝注入。");
        }

        if (string.IsNullOrWhiteSpace(expectedAgentSha256) || expectedAgentSha256.Trim().Length != 64)
        {
            return Result<string>.Fail("audio_bridge.agent_integrity_required", "缺少 Audio Bridge Agent 预期 SHA-256 摘要，拒绝注入。");
        }

        byte[] jarBytes;
        try
        {
            jarBytes = await File.ReadAllBytesAsync(agentJarAbsolutePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<string>.Fail("audio_bridge.agent_unreadable", "无法读取 Audio Bridge Agent 包。", exception.Message);
        }

        var actualSha = Convert.ToHexStringLower(SHA256.HashData(jarBytes));
        if (!string.Equals(actualSha, expectedAgentSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Fail(
                "audio_bridge.agent_integrity_failed",
                "Audio Bridge Agent SHA-256 校验失败，已拒绝注入；权限授权不能覆盖完整性校验失败。");
        }

        var normalizedInstance = instanceId.Trim();
        InstanceBridgeChannel? old = null;
        var channel = new InstanceBridgeChannel(normalizedInstance, Path.GetFullPath(agentJarAbsolutePath), actualSha);
        channel.StartListening();

        lock (_gate)
        {
            if (_channels.TryGetValue(normalizedInstance, out var existing))
            {
                old = existing;
            }

            _channels[normalizedInstance] = channel;
        }

        if (old is not null)
        {
            await old.DisposeAsync().ConfigureAwait(false);
        }

        return Result<string>.Ok(JsonSerializer.Serialize(
            new
            {
                configured = true,
                instanceId = normalizedInstance,
                port = channel.Port,
                agentSha256 = actualSha,
                connected = channel.Connected,
                targetMusicVolume = channel.TargetMusicVolume,
                note = "仅对已选定实例生效；下次启动该实例时注入经完整性校验的 Audio Bridge Java Agent，不附加到已运行进程。",
            },
            AdditionRuntimeProtocol.JsonOptions));
    }

    private async Task<Result<string>> SetMusicVolumeAsync(
        string? instanceId,
        double? musicVolume,
        CancellationToken cancellationToken)
    {
        if (musicVolume is null || double.IsNaN(musicVolume.Value) || double.IsInfinity(musicVolume.Value))
        {
            return Result<string>.Fail("audio_bridge.volume_invalid", "目标 MUSIC 音量必须是 0.0 或 1.0。");
        }

        var target = musicVolume.Value <= 0.0 ? 0.0 : 1.0;
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            await BroadcastMusicVolumeAsync(target, cancellationToken).ConfigureAwait(false);
            return Result<string>.Ok(SerializeStatus(null));
        }

        InstanceBridgeChannel? channel;
        lock (_gate)
        {
            _channels.TryGetValue(instanceId.Trim(), out channel);
        }

        if (channel is null)
        {
            return Result<string>.Fail("audio_bridge.instance_not_configured", "该实例未启用 Audio Bridge。");
        }

        await channel.SendVolumeAsync(target, cancellationToken).ConfigureAwait(false);
        return Result<string>.Ok(SerializeStatus(instanceId.Trim()));
    }

    private async Task<Result<string>> ReleaseInstanceAsync(string? instanceId)
    {
        List<InstanceBridgeChannel> toDispose = [];
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
            {
                toDispose.AddRange(_channels.Values);
                _channels.Clear();
            }
            else if (_channels.Remove(instanceId.Trim(), out var channel))
            {
                toDispose.Add(channel);
            }
        }

        foreach (var channel in toDispose)
        {
            await channel.SendRestoreAndDisposeAsync().ConfigureAwait(false);
        }

        return Result<string>.Ok(JsonSerializer.Serialize(
            new { released = toDispose.Count },
            AdditionRuntimeProtocol.JsonOptions));
    }

    private string SerializeStatus(string? instanceId)
    {
        lock (_gate)
        {
            var items = string.IsNullOrWhiteSpace(instanceId)
                ? _channels.Values.ToArray()
                : _channels.TryGetValue(instanceId.Trim(), out var single)
                    ? [single]
                    : Array.Empty<InstanceBridgeChannel>();

            return JsonSerializer.Serialize(
                new
                {
                    configuredCount = items.Length,
                    instances = items.Select(item => new
                    {
                        instanceId = item.InstanceId,
                        port = item.Port,
                        connected = item.Connected,
                        reportedStatus = item.ReportedStatus,
                        targetMusicVolume = item.TargetMusicVolume,
                        agentSha256 = item.AgentSha256,
                    }).ToArray(),
                },
                AdditionRuntimeProtocol.JsonOptions);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseInstanceAsync(null).ConfigureAwait(false);
    }

    private sealed class InstanceBridgeChannel : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly object _clientLock = new();
        private TcpClient? _client;
        private StreamWriter? _writer;
        private Task? _acceptTask;

        public InstanceBridgeChannel(string instanceId, string agentJarPath, string agentSha256)
        {
            InstanceId = instanceId;
            AgentJarPath = agentJarPath;
            AgentSha256 = agentSha256;
            SessionToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _listener = new TcpListener(IPAddress.Loopback, 0);
        }

        public string InstanceId { get; }

        public string AgentJarPath { get; }

        public string AgentSha256 { get; }

        public string SessionToken { get; }

        public int Port { get; private set; }

        public bool Connected { get; private set; }

        public string ReportedStatus { get; private set; } = "waiting_for_game";

        public double TargetMusicVolume { get; private set; } = 1.0;

        public string BuildJvmArgument() =>
            $"-javaagent:{AgentJarPath}=port={Port};token={SessionToken};instance={InstanceId}";

        public void StartListening()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        public async Task SendVolumeAsync(double musicVolume, CancellationToken cancellationToken)
        {
            TargetMusicVolume = musicVolume;
            var line = $"SET_MUSIC_VOLUME {musicVolume.ToString("0.0", CultureInfo.InvariantCulture)}";
            await SendLineAsync(line, cancellationToken).ConfigureAwait(false);
        }

        public async Task SendRestoreAndDisposeAsync()
        {
            TargetMusicVolume = 1.0;
            await SendLineAsync("RESTORE", CancellationToken.None).ConfigureAwait(false);
            await DisposeAsync().ConfigureAwait(false);
        }

        private async Task SendLineAsync(string line, CancellationToken cancellationToken)
        {
            StreamWriter? writer;
            lock (_clientLock)
            {
                writer = _writer;
            }

            if (writer is null)
            {
                return;
            }

            try
            {
                await writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
            {
                DisconnectClient();
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_lifetime.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_lifetime.Token).ConfigureAwait(false);
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                    using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var hello = await reader.ReadLineAsync(handshakeTimeout.Token).ConfigureAwait(false);
                    if (!string.Equals(hello, $"AUTH {SessionToken} {InstanceId}", StringComparison.Ordinal))
                    {
                        client.Dispose();
                        continue;
                    }

                    var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
                    lock (_clientLock)
                    {
                        _client?.Dispose();
                        _client = client;
                        _writer = writer;
                        Connected = true;
                        ReportedStatus = "connected";
                    }

                    await writer.WriteLineAsync($"SET_MUSIC_VOLUME {TargetMusicVolume.ToString("0.0", CultureInfo.InvariantCulture)}")
                        .ConfigureAwait(false);
                    await writer.FlushAsync().ConfigureAwait(false);

                    while (!_lifetime.IsCancellationRequested)
                    {
                        var statusLine = await reader.ReadLineAsync(_lifetime.Token).ConfigureAwait(false);
                        if (statusLine is null)
                        {
                            break;
                        }

                        if (statusLine.StartsWith("STATUS ", StringComparison.Ordinal))
                        {
                            ReportedStatus = statusLine[7..].Trim();
                        }
                    }

                    DisconnectClient();
                }
                catch (OperationCanceledException)
                {
                    client?.Dispose();
                    break;
                }
                catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
                {
                    client?.Dispose();
                    DisconnectClient();
                }
            }
        }

        private void DisconnectClient()
        {
            lock (_clientLock)
            {
                Connected = false;
                if (ReportedStatus == "connected")
                {
                    ReportedStatus = "disconnected";
                }

                try
                {
                    _writer?.Dispose();
                }
                catch (Exception)
                {
                }

                try
                {
                    _client?.Dispose();
                }
                catch (Exception)
                {
                }

                _writer = null;
                _client = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            try
            {
                _listener.Stop();
            }
            catch (Exception)
            {
            }

            DisconnectClient();
            if (_acceptTask is not null)
            {
                try
                {
                    await _acceptTask.ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            _lifetime.Dispose();
        }
    }
}
