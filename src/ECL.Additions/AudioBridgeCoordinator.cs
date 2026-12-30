// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Core;
using Ecl.Minecraft.Launch;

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

    /// <summary>支持多 Java 变体与 Minecraft 版本/加载器适配档案的扩展配置入口。</summary>
    Task<Result<string>> ExecuteWithMetadataAsync(
        AdditionId caller,
        string action,
        string? instanceId,
        string? agentJarAbsolutePath,
        string? expectedAgentSha256,
        double? musicVolume,
        string? variantId,
        string? minecraftVersion,
        string? loader,
        string? adapterProfile,
        int? minJavaMajor,
        string? fallbackUniversalJarPath = null,
        string? fallbackUniversalSha256 = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(caller, action, instanceId, agentJarAbsolutePath, expectedAgentSha256, musicVolume, cancellationToken);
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
    double TargetMusicVolume,
    string VariantId = "aba-universal-mr",
    string? MinecraftVersion = null,
    string? Loader = null,
    string? AdapterProfile = null,
    int MinJavaMajor = 8)
{
    public string BuildJvmAgentArgument() =>
        HostManagedAudioBridgeGateway.FormatJvmAgentArgument(
            AgentJarPath,
            Port,
            SessionToken,
            InstanceId,
            MinecraftVersion,
            Loader,
            AdapterProfile,
            VariantId);
}

/// <summary>
/// 宿主侧 Minecraft Audio Bridge 协调器（ADR 0067 §3–§7）：
/// 为每个显式授权的实例绑定独立本地回环控制端口与随机令牌，校验 Agent JAR 完整性，
/// 支持 Java 8 / 17 / 21 / 25 多目标变体与 Minecraft 版本/加载器适配档案，
/// 并在游戏启动前进行 Java 字节码版本防呆检查与二次 SHA-256 校验。
/// </summary>
public sealed class HostManagedAudioBridgeGateway
    : IAdditionAudioBridgeGateway, IAudioBridgeLaunchArgumentProvider, IAsyncDisposable
{
    private readonly Dictionary<string, InstanceBridgeChannel> _channels = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string action,
        string? instanceId,
        string? agentJarAbsolutePath,
        string? expectedAgentSha256,
        double? musicVolume,
        CancellationToken cancellationToken = default) =>
        ExecuteWithMetadataAsync(
            caller,
            action,
            instanceId,
            agentJarAbsolutePath,
            expectedAgentSha256,
            musicVolume,
            variantId: null,
            minecraftVersion: null,
            loader: null,
            adapterProfile: null,
            minJavaMajor: null,
            fallbackUniversalJarPath: null,
            fallbackUniversalSha256: null,
            cancellationToken: cancellationToken);

    public async Task<Result<string>> ExecuteWithMetadataAsync(
        AdditionId caller,
        string action,
        string? instanceId,
        string? agentJarAbsolutePath,
        string? expectedAgentSha256,
        double? musicVolume,
        string? variantId,
        string? minecraftVersion,
        string? loader,
        string? adapterProfile,
        int? minJavaMajor,
        string? fallbackUniversalJarPath = null,
        string? fallbackUniversalSha256 = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = action?.Trim().ToLowerInvariant() ?? string.Empty;
        switch (normalized)
        {
            case "configure":
                return await ConfigureInstanceAsync(
                    instanceId,
                    agentJarAbsolutePath,
                    expectedAgentSha256,
                    variantId,
                    minecraftVersion,
                    loader,
                    adapterProfile,
                    minJavaMajor,
                    fallbackUniversalJarPath,
                    fallbackUniversalSha256,
                    cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// 启动流水线调用入口：执行启动前二次 SHA-256 完整性校验与 Java 字节码主版本兼容性门禁。
    /// 若目标实例实际启动的 Java 低于所配 ABA 变体要求，自动回退到已校验的 Universal Multi-Release JAR，
    /// 或安全跳过注入并输出警告，绝不引发 UnsupportedClassVersionError。
    /// </summary>
    public AudioBridgeLaunchResolution ResolveForLaunch(
        string instanceId,
        string gameVersion,
        string loader,
        int? launchJavaMajor)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return new AudioBridgeLaunchResolution(false);
        }

        InstanceBridgeChannel? channel;
        lock (_gate)
        {
            _channels.TryGetValue(instanceId.Trim(), out channel);
        }

        if (channel is null)
        {
            return new AudioBridgeLaunchResolution(false);
        }

        var selectedJar = channel.AgentJarPath;
        var selectedSha = channel.AgentSha256;
        var selectedVariant = channel.VariantId;
        var selectedMinJava = channel.MinJavaMajor;
        string? warning = null;

        if (launchJavaMajor is > 0 && launchJavaMajor.Value < selectedMinJava)
        {
            if (!string.IsNullOrWhiteSpace(channel.FallbackUniversalJarPath) &&
                !string.IsNullOrWhiteSpace(channel.FallbackUniversalSha256) &&
                launchJavaMajor.Value >= 8 &&
                VerifyJarSha256(channel.FallbackUniversalJarPath, channel.FallbackUniversalSha256))
            {
                selectedJar = channel.FallbackUniversalJarPath;
                selectedSha = channel.FallbackUniversalSha256;
                selectedVariant = AudioBridgeRecommendationEngine.UniversalMultiReleaseVariantId;
                selectedMinJava = 8;
                warning = $"实例实际启动 Java {launchJavaMajor.Value} 低于已配 ABA 变体 {channel.VariantId}（需 Java {channel.MinJavaMajor}+），已自动回退到 Universal Multi-Release 变体。";
            }
            else
            {
                return new AudioBridgeLaunchResolution(
                    false,
                    VariantId: channel.VariantId,
                    AdapterProfile: channel.AdapterProfile,
                    MinJavaMajor: channel.MinJavaMajor,
                    WarningMessage: $"实例实际启动 Java {launchJavaMajor.Value} 低于已配 ABA 变体 {channel.VariantId}（需 Java {channel.MinJavaMajor}+），已安全跳过注入以避免游戏崩溃。");
            }
        }

        if (!VerifyJarSha256(selectedJar, selectedSha))
        {
            return new AudioBridgeLaunchResolution(
                false,
                VariantId: selectedVariant,
                AdapterProfile: channel.AdapterProfile,
                MinJavaMajor: selectedMinJava,
                WarningMessage: "启动前复核 Audio Bridge Agent JAR 完整性失败，已拒绝注入；本次游戏仍可正常启动。");
        }

        var effectiveMc = string.IsNullOrWhiteSpace(channel.MinecraftVersion) ? gameVersion : channel.MinecraftVersion;
        var effectiveLoader = string.IsNullOrWhiteSpace(channel.Loader) ? loader : channel.Loader;
        var effectiveProfile = string.IsNullOrWhiteSpace(channel.AdapterProfile)
            ? AudioBridgeRecommendationEngine.ResolveAdapterProfile(effectiveMc, effectiveLoader).ProfileId
            : channel.AdapterProfile;

        var jvmArg = FormatJvmAgentArgument(
            selectedJar,
            channel.Port,
            channel.SessionToken,
            channel.InstanceId,
            effectiveMc,
            effectiveLoader,
            effectiveProfile,
            selectedVariant);

        return new AudioBridgeLaunchResolution(
            true,
            jvmArg,
            selectedVariant,
            effectiveProfile,
            selectedMinJava,
            warning);
    }

    public static string FormatJvmAgentArgument(
        string agentJarPath,
        int port,
        string sessionToken,
        string instanceId,
        string? minecraftVersion,
        string? loader,
        string? adapterProfile,
        string? variantId)
    {
        var sb = new StringBuilder();
        sb.Append("-javaagent:");
        sb.Append(agentJarPath);
        sb.Append("=port=");
        sb.Append(port.ToString(CultureInfo.InvariantCulture));
        sb.Append(";token=");
        sb.Append(sessionToken);
        sb.Append(";instance=");
        sb.Append(SanitizeAgentArgValue(instanceId));

        if (!string.IsNullOrWhiteSpace(minecraftVersion))
        {
            sb.Append(";mc=");
            sb.Append(SanitizeAgentArgValue(minecraftVersion));
        }

        if (!string.IsNullOrWhiteSpace(loader))
        {
            sb.Append(";loader=");
            sb.Append(SanitizeAgentArgValue(loader));
        }

        if (!string.IsNullOrWhiteSpace(adapterProfile))
        {
            sb.Append(";profile=");
            sb.Append(SanitizeAgentArgValue(adapterProfile));
        }

        if (!string.IsNullOrWhiteSpace(variantId))
        {
            sb.Append(";variant=");
            sb.Append(SanitizeAgentArgValue(variantId));
        }

        return sb.ToString();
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
        string? variantId,
        string? minecraftVersion,
        string? loader,
        string? adapterProfile,
        int? minJavaMajor,
        string? fallbackUniversalJarPath,
        string? fallbackUniversalSha256,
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
        var effectiveVariant = string.IsNullOrWhiteSpace(variantId)
            ? AudioBridgeRecommendationEngine.UniversalMultiReleaseVariantId
            : variantId.Trim();
        var effectiveMinJava = minJavaMajor is >= 8 and <= 30 ? minJavaMajor.Value : 8;
        var effectiveProfile = string.IsNullOrWhiteSpace(adapterProfile) && !string.IsNullOrWhiteSpace(minecraftVersion)
            ? AudioBridgeRecommendationEngine.ResolveAdapterProfile(minecraftVersion, loader).ProfileId
            : adapterProfile?.Trim();

        InstanceBridgeChannel? old = null;
        var channel = new InstanceBridgeChannel(
            normalizedInstance,
            Path.GetFullPath(agentJarAbsolutePath),
            actualSha,
            effectiveVariant,
            minecraftVersion?.Trim(),
            loader?.Trim(),
            effectiveProfile,
            effectiveMinJava,
            string.IsNullOrWhiteSpace(fallbackUniversalJarPath) ? null : Path.GetFullPath(fallbackUniversalJarPath),
            fallbackUniversalSha256?.Trim());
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
                variantId = channel.VariantId,
                minJavaMajor = channel.MinJavaMajor,
                minecraftVersion = channel.MinecraftVersion,
                loader = channel.Loader,
                adapterProfile = channel.AdapterProfile,
                agentSha256 = actualSha,
                connected = channel.Connected,
                targetMusicVolume = channel.TargetMusicVolume,
                note = $"已为实例选定 {channel.VariantId}（最低 Java {channel.MinJavaMajor}+）；下次启动该实例时注入经完整性校验的 Audio Bridge Java Agent，不附加到已运行进程。",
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
                        variantId = item.VariantId,
                        minJavaMajor = item.MinJavaMajor,
                        minecraftVersion = item.MinecraftVersion,
                        loader = item.Loader,
                        adapterProfile = item.AdapterProfile,
                        connected = item.Connected,
                        reportedStatus = item.ReportedStatus,
                        targetMusicVolume = item.TargetMusicVolume,
                        agentSha256 = item.AgentSha256,
                    }).ToArray(),
                },
                AdditionRuntimeProtocol.JsonOptions);
        }
    }

    private static bool VerifyJarSha256(string path, string expectedSha256)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || string.IsNullOrWhiteSpace(expectedSha256))
            {
                return false;
            }

            var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string SanitizeAgentArgValue(string value) =>
        value.Trim().Replace(";", "_", StringComparison.Ordinal).Replace("=", "_", StringComparison.Ordinal);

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

        public InstanceBridgeChannel(
            string instanceId,
            string agentJarPath,
            string agentSha256,
            string variantId,
            string? minecraftVersion,
            string? loader,
            string? adapterProfile,
            int minJavaMajor,
            string? fallbackUniversalJarPath,
            string? fallbackUniversalSha256)
        {
            InstanceId = instanceId;
            AgentJarPath = agentJarPath;
            AgentSha256 = agentSha256;
            VariantId = variantId;
            MinecraftVersion = minecraftVersion;
            Loader = loader;
            AdapterProfile = adapterProfile;
            MinJavaMajor = minJavaMajor;
            FallbackUniversalJarPath = fallbackUniversalJarPath;
            FallbackUniversalSha256 = fallbackUniversalSha256;
            SessionToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _listener = new TcpListener(IPAddress.Loopback, 0);
        }

        public string InstanceId { get; }

        public string AgentJarPath { get; }

        public string AgentSha256 { get; }

        public string VariantId { get; }

        public string? MinecraftVersion { get; }

        public string? Loader { get; }

        public string? AdapterProfile { get; }

        public int MinJavaMajor { get; }

        public string? FallbackUniversalJarPath { get; }

        public string? FallbackUniversalSha256 { get; }

        public string SessionToken { get; }

        public int Port { get; private set; }

        public bool Connected { get; private set; }

        public string ReportedStatus { get; private set; } = "waiting_for_game";

        public double TargetMusicVolume { get; private set; } = 1.0;

        public string BuildJvmArgument() =>
            FormatJvmAgentArgument(
                AgentJarPath,
                Port,
                SessionToken,
                InstanceId,
                MinecraftVersion,
                Loader,
                AdapterProfile,
                VariantId);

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
            await Task.Delay(80).ConfigureAwait(false);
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
