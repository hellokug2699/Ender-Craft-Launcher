// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.Multiplayer;

/// <summary>可替换联机传输适配器契约（ADR 0057：会话领域模型不耦合具体 P2P/Relay 工具或 CLI）。</summary>
public interface IMultiplayerTransportAdapter
{
    string AdapterId { get; }
    string DisplayName { get; }
    bool SupportsDirectP2P { get; }
    TransportEndpoint PrepareEndpoint(string sessionId, int localGamePort);
    bool IsEndpointActive(string sessionId);
    void ReleaseEndpoint(string sessionId);
}

public sealed record TransportEndpoint(string AdapterId, string VirtualAddress, int Port, string Mode, DateTimeOffset ReadyAtUtc);

/// <summary>内置本地回环/契约验证传输适配器；未来 EasyTier 等实现只需替换此适配器。</summary>
public sealed class LocalLoopbackTransportAdapter : IMultiplayerTransportAdapter
{
    private readonly ConcurrentDictionary<string, int> _activePorts = new(StringComparer.Ordinal);

    public string AdapterId => "loopback-local";
    public string DisplayName => "本地回环验证适配器（可替换）";
    public bool SupportsDirectP2P => false;

    public TransportEndpoint PrepareEndpoint(string sessionId, int localGamePort)
    {
        var port = localGamePort is >= 1024 and <= 65535 ? localGamePort : 25565;
        _activePorts[sessionId] = port;
        return new TransportEndpoint(AdapterId, "127.0.0.1", port, "loopback-contract", DateTimeOffset.UtcNow);
    }

    public bool IsEndpointActive(string sessionId) => _activePorts.ContainsKey(sessionId);

    public void ReleaseEndpoint(string sessionId) => _activePorts.TryRemove(sessionId, out _);
}

/// <summary>真实局域网/本机 TCP 监听传输适配器：打开受管 <see cref="TcpListener"/> 并在关闭会话时释放套接字。</summary>
public sealed class LanTcpSessionTransportAdapter : IMultiplayerTransportAdapter
{
    private readonly ConcurrentDictionary<string, TcpListener> _listeners = new(StringComparer.Ordinal);

    public string AdapterId => "lan-tcp";
    public string DisplayName => "局域网 TCP 直连传输适配器";
    public bool SupportsDirectP2P => true;

    public TransportEndpoint PrepareEndpoint(string sessionId, int localGamePort)
    {
        ReleaseEndpoint(sessionId);
        var desiredPort = localGamePort is >= 1024 and <= 65535 ? localGamePort : 0;
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, desiredPort);
            listener.Start(backlog: 8);
        }
        catch (SocketException) when (desiredPort != 0)
        {
            listener?.Stop();
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(backlog: 8);
        }

        _listeners[sessionId] = listener;
        var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        return new TransportEndpoint(AdapterId, "127.0.0.1", boundPort, "lan-tcp-listener", DateTimeOffset.UtcNow);
    }

    public bool IsEndpointActive(string sessionId) =>
        _listeners.TryGetValue(sessionId, out var listener) && listener.Server.IsBound;

    public void ReleaseEndpoint(string sessionId)
    {
        if (_listeners.TryRemove(sessionId, out var listener))
        {
            try
            {
                listener.Stop();
            }
            catch
            {
            }
        }
    }
}

/// <summary>
/// 隔离的 ECL Multiplayer 扩展模块（ADR 0057）：
/// 专注私人会话联机——无公共大厅、无服务器目录、无自动匹配、无独立聊天/语音社交功能。
/// 提供会话状态机、可撤销有时效随机邀请令牌、有界不可信对端清单解析、5 类模组差异分类
/// 及与 Publisher Trust Database / Security Center 的协同接口。
/// </summary>
public sealed partial class MultiplayerModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string ModuleVersion = "1.1.0";
    public const int MaxPeerMods = 1024;
    public const int MaxModIdLength = 128;

    private readonly Dictionary<string, IMultiplayerTransportAdapter> _adapters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["loopback-local"] = new LocalLoopbackTransportAdapter(),
        ["lan-tcp"] = new LanTcpSessionTransportAdapter(),
    };

    private IMultiplayerTransportAdapter _transport;
    private readonly byte[] _inviteSigningKey = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, PrivateSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InviteTokenRecord> _invites = new(StringComparer.Ordinal);

    public MultiplayerModule()
    {
        _transport = _adapters["loopback-local"];
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Regex();

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask ShutdownAsync(CancellationToken cancellationToken)
    {
        foreach (var session in _sessions.Values)
        {
            ReleaseSessionEndpoint(session);
            session.State = "Closed";
        }

        _sessions.Clear();
        _invites.Clear();
        return ValueTask.CompletedTask;
    }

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
            var code = sep > 0 ? exception.Message[..sep] : "multiplayer.error";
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
            "status" => JsonSerializer.Serialize(new
            {
                additionId = context.Id.Value,
                moduleVersion = ModuleVersion,
                privateSessionOnly = true,
                publicLobbySupported = false,
                standaloneChatOrVoice = false,
                transportAdapter = new { _transport.AdapterId, _transport.DisplayName, _transport.SupportsDirectP2P },
                availableTransports = _adapters.Values.Select(a => new { a.AdapterId, a.DisplayName, a.SupportsDirectP2P }).ToArray(),
                activeSessions = _sessions.Values.Count(s => s.State != "Closed"),
                activeInvites = _invites.Values.Count(i => !i.Revoked && i.ExpiresAtUtc > DateTimeOffset.UtcNow),
            }, EclJson.Default),
            "transport.switch" => SwitchTransport(payload),
            "session.create" => await CreateSessionAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "invite.create" => CreateInvite(payload),
            "invite.revoke" => RevokeInvite(payload),
            "session.join" => JoinSession(payload),
            "session.heartbeat" => SessionHeartbeat(payload),
            "session.kick" => KickPeer(payload),
            "session.close" => CloseSession(payload),
            "mods.diff" => await AnalyzeModDiffAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiJson(),
            _ => throw new InvalidOperationException($"multiplayer.unknown_command: 未知的 ECL Multiplayer 命令：{command}"),
        };
    }

    private async Task<string> CreateSessionAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<CreateSessionRequest>(payload);
        var instanceId = string.IsNullOrWhiteSpace(req.InstanceId) ? "local-host" : req.InstanceId.Trim();
        var mcVersion = string.IsNullOrWhiteSpace(req.MinecraftVersion) ? "1.21.4" : req.MinecraftVersion.Trim();
        var loader = string.IsNullOrWhiteSpace(req.Loader) ? "fabric" : req.Loader.Trim().ToLowerInvariant();
        var port = req.LocalGamePort is >= 0 and <= 65535 ? req.LocalGamePort : 25565;
        var adapter = !string.IsNullOrWhiteSpace(req.TransportAdapterId) && _adapters.TryGetValue(req.TransportAdapterId.Trim(), out var chosen)
            ? chosen
            : _transport;

        var sessionId = "mp-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var session = new PrivateSession
        {
            SessionId = sessionId,
            HostInstanceId = instanceId,
            MinecraftVersion = mcVersion,
            Loader = loader,
            TransportAdapterId = adapter.AdapterId,
            State = "Preparing",
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        var endpoint = adapter.PrepareEndpoint(sessionId, port);
        session.Endpoint = endpoint;
        session.State = "NetworkReady";
        session.UpdatedAtUtc = DateTimeOffset.UtcNow;
        _sessions[sessionId] = session;

        var invite = CreateInviteInternal(session, req.InviteTtlMinutes <= 0 ? 30 : Math.Clamp(req.InviteTtlMinutes, 1, 240));
        await PersistSessionSnapshotAsync(session, context, cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            session,
            invite = new { invite.Token, invite.ExpiresAtUtc, invite.Revoked },
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private string CreateInvite(string? payload)
    {
        var req = ParsePayload<InviteCreateRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.SessionId) || !_sessions.TryGetValue(req.SessionId.Trim(), out var session))
        {
            throw new InvalidOperationException($"multiplayer.session_not_found: 找不到会话 {req.SessionId}。");
        }

        if (session.State == "Closed")
        {
            throw new InvalidOperationException("multiplayer.session_closed: 已关闭的会话无法生成邀请码。");
        }

        var ttl = req.TtlMinutes <= 0 ? 30 : Math.Clamp(req.TtlMinutes, 1, 240);
        var invite = CreateInviteInternal(session, ttl);
        return JsonSerializer.Serialize(new { invite.SessionId, invite.Token, invite.ExpiresAtUtc, invite.Revoked }, EclJson.Default);
    }

    private InviteTokenRecord CreateInviteInternal(PrivateSession session, int ttlMinutes)
    {
        var nonceHex = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var sigHex = ComputeInviteSignatureHex(session.SessionId, nonceHex);
        var token = $"eclmp_{nonceHex}.{sigHex}";
        var now = DateTimeOffset.UtcNow;
        var invite = new InviteTokenRecord
        {
            Token = token,
            SessionId = session.SessionId,
            NonceHex = nonceHex,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddMinutes(ttlMinutes),
            Revoked = false,
        };
        _invites[token] = invite;
        session.State = "InviteOpen";
        session.UpdatedAtUtc = now;
        return invite;
    }

    private string ComputeInviteSignatureHex(string sessionId, string nonceHex)
    {
        var mac = HMACSHA256.HashData(_inviteSigningKey, Encoding.UTF8.GetBytes($"{sessionId}:{nonceHex}"));
        return Convert.ToHexStringLower(mac.AsSpan(0, 8));
    }

    private bool VerifyInviteSignature(InviteTokenRecord invite)
    {
        var dot = invite.Token.LastIndexOf('.');
        if (dot <= 6 || dot >= invite.Token.Length - 1)
        {
            return false;
        }

        var providedSig = Encoding.ASCII.GetBytes(invite.Token[(dot + 1)..]);
        var expectedSig = Encoding.ASCII.GetBytes(ComputeInviteSignatureHex(invite.SessionId, invite.NonceHex));
        return providedSig.Length == expectedSig.Length && CryptographicOperations.FixedTimeEquals(providedSig, expectedSig);
    }

    private string SwitchTransport(string? payload)
    {
        var req = ParsePayload<SwitchTransportRequest>(payload);
        var adapterId = req.AdapterId?.Trim() ?? string.Empty;
        if (!_adapters.TryGetValue(adapterId, out var adapter))
        {
            throw new InvalidOperationException($"multiplayer.transport_unknown: 未知传输适配器：{req.AdapterId}（可选：{string.Join(", ", _adapters.Keys)}）。");
        }

        _transport = adapter;
        return JsonSerializer.Serialize(new
        {
            activeTransport = new { _transport.AdapterId, _transport.DisplayName, _transport.SupportsDirectP2P },
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private string RevokeInvite(string? payload)
    {
        var req = ParsePayload<InviteTokenRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Token) || !_invites.TryGetValue(req.Token.Trim(), out var invite))
        {
            throw new InvalidOperationException("multiplayer.invite_not_found: 找不到对应的邀请令牌。");
        }

        invite.Revoked = true;
        return JsonSerializer.Serialize(new { token = invite.Token, revoked = true, sessionId = invite.SessionId }, EclJson.Default);
    }

    private string JoinSession(string? payload)
    {
        var req = ParsePayload<JoinSessionRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Token) ||
            !_invites.TryGetValue(req.Token.Trim(), out var invite) ||
            !VerifyInviteSignature(invite))
        {
            throw new InvalidOperationException("multiplayer.invite_invalid: 邀请令牌无效。");
        }

        if (invite.Revoked)
        {
            throw new InvalidOperationException("multiplayer.invite_revoked: 邀请令牌已被房主撤销。");
        }

        if (invite.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            throw new InvalidOperationException("multiplayer.invite_expired: 邀请令牌已过期。");
        }

        if (!_sessions.TryGetValue(invite.SessionId, out var session) || session.State == "Closed")
        {
            throw new InvalidOperationException("multiplayer.session_closed: 目标会话已关闭。");
        }

        if (!string.IsNullOrWhiteSpace(req.ClientMinecraftVersion) &&
            !string.Equals(req.ClientMinecraftVersion.Trim(), session.MinecraftVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"multiplayer.version_mismatch: 客户端版本 {req.ClientMinecraftVersion} 与房主版本 {session.MinecraftVersion} 不一致。");
        }

        var peerName = string.IsNullOrWhiteSpace(req.PeerName) ? "guest-peer" : req.PeerName.Trim();
        if (!session.ConnectedPeers.Contains(peerName, StringComparer.Ordinal))
        {
            session.ConnectedPeers.Add(peerName);
        }

        session.PeerLastSeenUtc[peerName] = DateTimeOffset.UtcNow;
        session.State = "Connected";
        session.UpdatedAtUtc = DateTimeOffset.UtcNow;

        return JsonSerializer.Serialize(new
        {
            joined = true,
            sessionId = session.SessionId,
            state = session.State,
            hostEndpoint = session.Endpoint,
            connectedPeers = session.ConnectedPeers,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private string SessionHeartbeat(string? payload)
    {
        var req = ParsePayload<SessionHeartbeatRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.SessionId) || !_sessions.TryGetValue(req.SessionId.Trim(), out var session))
        {
            throw new InvalidOperationException($"multiplayer.session_not_found: 找不到会话 {req.SessionId}。");
        }

        var now = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(req.PeerName))
        {
            var peer = req.PeerName.Trim();
            if (!session.ConnectedPeers.Contains(peer, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"multiplayer.peer_not_in_session: 成员 {peer} 不在会话 {session.SessionId} 中。");
            }

            session.PeerLastSeenUtc[peer] = now;
        }

        session.UpdatedAtUtc = now;
        var adapter = _adapters.TryGetValue(session.TransportAdapterId, out var a) ? a : _transport;
        return JsonSerializer.Serialize(new
        {
            sessionId = session.SessionId,
            state = session.State,
            endpointActive = adapter.IsEndpointActive(session.SessionId),
            endpoint = session.Endpoint,
            peers = session.ConnectedPeers.Select(p => new
            {
                peerName = p,
                lastSeenUtc = session.PeerLastSeenUtc.GetValueOrDefault(p, session.UpdatedAtUtc),
                status = (now - session.PeerLastSeenUtc.GetValueOrDefault(p, session.UpdatedAtUtc)).TotalSeconds <= 60 ? "Online" : "Stale",
            }).ToArray(),
        }, EclJson.Default);
    }

    private string KickPeer(string? payload)
    {
        var req = ParsePayload<KickPeerRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.SessionId) || !_sessions.TryGetValue(req.SessionId.Trim(), out var session))
        {
            throw new InvalidOperationException($"multiplayer.session_not_found: 找不到会话 {req.SessionId}。");
        }

        var peer = req.PeerName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(peer) || !session.ConnectedPeers.Remove(peer))
        {
            throw new InvalidOperationException($"multiplayer.peer_not_in_session: 会话中不存在成员 {req.PeerName}。");
        }

        session.PeerLastSeenUtc.Remove(peer);
        session.UpdatedAtUtc = DateTimeOffset.UtcNow;
        if (session.ConnectedPeers.Count == 0 && session.State == "Connected")
        {
            session.State = "InviteOpen";
        }

        return JsonSerializer.Serialize(new
        {
            kicked = true,
            sessionId = session.SessionId,
            peerName = peer,
            reason = string.IsNullOrWhiteSpace(req.Reason) ? "房主移出" : req.Reason.Trim(),
            remainingPeers = session.ConnectedPeers,
            state = session.State,
        }, EclJson.Default);
    }

    private string CloseSession(string? payload)
    {
        var req = ParsePayload<SessionIdRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.SessionId) || !_sessions.TryGetValue(req.SessionId.Trim(), out var session))
        {
            throw new InvalidOperationException($"multiplayer.session_not_found: 找不到会话 {req.SessionId}。");
        }

        ReleaseSessionEndpoint(session);
        session.State = "Closed";
        session.UpdatedAtUtc = DateTimeOffset.UtcNow;
        foreach (var invite in _invites.Values.Where(i => i.SessionId == session.SessionId))
        {
            invite.Revoked = true;
        }

        return JsonSerializer.Serialize(new
        {
            closed = true,
            sessionId = session.SessionId,
            revokedInvites = _invites.Values.Count(i => i.SessionId == session.SessionId),
        }, EclJson.Default);
    }

    private void ReleaseSessionEndpoint(PrivateSession session)
    {
        if (_adapters.TryGetValue(session.TransportAdapterId, out var adapter))
        {
            adapter.ReleaseEndpoint(session.SessionId);
        }
        else
        {
            _transport.ReleaseEndpoint(session.SessionId);
        }
    }

    private static async Task<string> AnalyzeModDiffAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ModDiffRequest>(payload);
        var hostMods = ValidateUntrustedManifest(req.HostMods, "host");
        var localMods = ValidateUntrustedManifest(req.LocalMods, "local");

        // 可选读取 Publisher Trust Database（Data Addition）；未安装时不阻塞差异分析
        var trustedOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trustedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var revokedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trustDbAvailable = false;

        var sourcesRead = await context.ReadAdditionDataAsync("ecl.publisher-trust-database", "data/sources.json", cancellationToken)
            .ConfigureAwait(false);
        var projectsRead = await context.ReadAdditionDataAsync("ecl.publisher-trust-database", "data/projects.json", cancellationToken)
            .ConfigureAwait(false);
        if (sourcesRead.Success && sourcesRead.Content is { Length: > 0 })
        {
            trustDbAvailable = true;
            ExtractTrustedOrigins(sourcesRead.Content, trustedOrigins);
        }

        if (projectsRead.Success && projectsRead.Content is { Length: > 0 })
        {
            trustDbAvailable = true;
            ExtractProjectHashes(projectsRead.Content, trustedHashes, revokedHashes);
        }

        var localById = localMods.ToDictionary(m => m.ModId, StringComparer.OrdinalIgnoreCase);
        var hostById = hostMods.ToDictionary(m => m.ModId, StringComparer.OrdinalIgnoreCase);
        var diffs = new List<ModDiffItem>();

        foreach (var hostMod in hostMods)
        {
            if (localById.TryGetValue(hostMod.ModId, out var localMod))
            {
                if (!string.Equals(hostMod.Version, localMod.Version, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(hostMod.Sha256) && !string.IsNullOrWhiteSpace(localMod.Sha256) &&
                     !string.Equals(hostMod.Sha256, localMod.Sha256, StringComparison.OrdinalIgnoreCase)))
                {
                    diffs.Add(new ModDiffItem(
                        hostMod.ModId,
                        "ClassD_VersionMismatch",
                        localMod.Version,
                        hostMod.Version,
                        hostMod.Sha256,
                        RequiresSecurityScan: true,
                        TrustReference: ResolveTrustTag(hostMod, trustedOrigins, trustedHashes, revokedHashes),
                        ActionHint: $"本地版本 {localMod.Version} 与房主版本 {hostMod.Version} 不一致，需核对后再替换。"));
                }

                continue;
            }

            // 本地缺失：按 ADR 0057 A / B / C 三类划分
            var trustTag = ResolveTrustTag(hostMod, trustedOrigins, trustedHashes, revokedHashes);
            if (trustTag == "Revoked")
            {
                diffs.Add(new ModDiffItem(
                    hostMod.ModId,
                    "ClassC_MissingUnknown",
                    null,
                    hostMod.Version,
                    hostMod.Sha256,
                    RequiresSecurityScan: true,
                    TrustReference: "Revoked",
                    ActionHint: "该模组哈希在信任数据库中被标记为已撤销，禁止自动获取，请向房主核实。"));
                continue;
            }

            var hasKnownOrigin = !string.IsNullOrWhiteSpace(hostMod.SourceOrigin) &&
                                 (trustedOrigins.Contains(hostMod.SourceOrigin.TrimEnd('/')) ||
                                  hostMod.SourceOrigin.StartsWith("https://modrinth.com", StringComparison.OrdinalIgnoreCase) ||
                                  hostMod.SourceOrigin.StartsWith("https://cdn.modrinth.com", StringComparison.OrdinalIgnoreCase));
            var hasValidHash = !string.IsNullOrWhiteSpace(hostMod.Sha256) && Sha256Regex().IsMatch(hostMod.Sha256);

            if (hasKnownOrigin && hasValidHash && !string.IsNullOrWhiteSpace(hostMod.ProjectId))
            {
                diffs.Add(new ModDiffItem(
                    hostMod.ModId,
                    "ClassA_MissingTrustedSource",
                    null,
                    hostMod.Version,
                    hostMod.Sha256,
                    RequiresSecurityScan: true,
                    TrustReference: trustTag,
                    ActionHint: "存在公开来源与哈希摘要；下载后须经过安全中心扫描与用户确认（哈希匹配仍需安全检查）。"));
            }
            else if (!string.IsNullOrWhiteSpace(hostMod.ProjectId) || !string.IsNullOrWhiteSpace(hostMod.SourceOrigin))
            {
                diffs.Add(new ModDiffItem(
                    hostMod.ModId,
                    "ClassB_MissingManualOnly",
                    null,
                    hostMod.Version,
                    hostMod.Sha256,
                    RequiresSecurityScan: true,
                    TrustReference: trustTag,
                    ActionHint: "无直接校验下载来源，请手动从官方页面获取并由安全中心扫描后导入。"));
            }
            else
            {
                diffs.Add(new ModDiffItem(
                    hostMod.ModId,
                    "ClassC_MissingUnknown",
                    null,
                    hostMod.Version,
                    hostMod.Sha256,
                    RequiresSecurityScan: true,
                    TrustReference: "Unknown",
                    ActionHint: "缺少可核验来源与哈希，属于未知第三方模组，需高风险确认后手动处理。"));
            }
        }

        foreach (var localMod in localMods)
        {
            if (!hostById.ContainsKey(localMod.ModId))
            {
                var sideHint = string.Equals(localMod.Side, "client", StringComparison.OrdinalIgnoreCase)
                    ? "客户端侧附加模组，通常可按需保留。"
                    : "房主清单中未包含此模组，联机时可能需要临时停用。";
                diffs.Add(new ModDiffItem(
                    localMod.ModId,
                    "ClassE_ExtraLocalOrSide",
                    localMod.Version,
                    null,
                    localMod.Sha256,
                    RequiresSecurityScan: false,
                    TrustReference: "LocalInstalled",
                    ActionHint: sideHint));
            }
        }

        return JsonSerializer.Serialize(new
        {
            hostModCount = hostMods.Count,
            localModCount = localMods.Count,
            publisherTrustDatabaseAvailable = trustDbAvailable,
            securityCenterScanRequiredForAddedMods = true,
            summary = new
            {
                classA = diffs.Count(d => d.Category == "ClassA_MissingTrustedSource"),
                classB = diffs.Count(d => d.Category == "ClassB_MissingManualOnly"),
                classC = diffs.Count(d => d.Category == "ClassC_MissingUnknown"),
                classD = diffs.Count(d => d.Category == "ClassD_VersionMismatch"),
                classE = diffs.Count(d => d.Category == "ClassE_ExtraLocalOrSide"),
            },
            diffs,
        }, EclJson.Default);
    }

    private static List<PeerModEntry> ValidateUntrustedManifest(List<PeerModEntry>? raw, string side)
    {
        if (raw is null)
        {
            return [];
        }

        if (raw.Count > MaxPeerMods)
        {
            throw new InvalidOperationException($"multiplayer.manifest_too_large: {side} 模组清单条目数（{raw.Count}）超出安全上限（{MaxPeerMods}）。");
        }

        var list = new List<PeerModEntry>(raw.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            var id = item.ModId?.Trim() ?? string.Empty;
            if (id.Length is < 1 or > MaxModIdLength || id.Contains("..", StringComparison.Ordinal) || id.Contains('/') || id.Contains('\\'))
            {
                throw new InvalidOperationException($"multiplayer.manifest_entry_invalid: 非法的模组 ID：{item.ModId}");
            }

            if (!seen.Add(id))
            {
                continue;
            }

            var sha = item.Sha256?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(sha) && !Sha256Regex().IsMatch(sha))
            {
                throw new InvalidOperationException($"multiplayer.manifest_hash_invalid: 模组 {id} 的 SHA-256 格式无效。");
            }

            list.Add(item with
            {
                ModId = id,
                Version = (item.Version ?? "unknown").Trim(),
                Sha256 = sha,
                Side = string.IsNullOrWhiteSpace(item.Side) ? "both" : item.Side.Trim().ToLowerInvariant(),
            });
        }

        return list;
    }

    private static string ResolveTrustTag(
        PeerModEntry mod,
        HashSet<string> trustedOrigins,
        HashSet<string> trustedHashes,
        HashSet<string> revokedHashes)
    {
        if (!string.IsNullOrWhiteSpace(mod.Sha256) && revokedHashes.Contains(mod.Sha256))
        {
            return "Revoked";
        }

        if (!string.IsNullOrWhiteSpace(mod.Sha256) && trustedHashes.Contains(mod.Sha256))
        {
            return "VerifiedReferenceHash";
        }

        if (!string.IsNullOrWhiteSpace(mod.SourceOrigin) && trustedOrigins.Contains(mod.SourceOrigin.TrimEnd('/')))
        {
            return "KnownDistributionOrigin";
        }

        return "Unverified";
    }

    private static void ExtractTrustedOrigins(byte[] jsonBytes, HashSet<string> origins)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            if (!doc.RootElement.TryGetProperty("sources", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var item in arr.EnumerateArray())
            {
                var status = item.TryGetProperty("status", out var s) ? s.GetString() : null;
                var origin = item.TryGetProperty("origin", out var o) ? o.GetString() : null;
                if (!string.IsNullOrWhiteSpace(origin) &&
                    (string.Equals(status, "VerifiedReference", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(status, "CommunityReviewed", StringComparison.OrdinalIgnoreCase)))
                {
                    origins.Add(origin.Trim().TrimEnd('/'));
                }
            }
        }
        catch
        {
        }
    }

    private static void ExtractProjectHashes(byte[] jsonBytes, HashSet<string> trustedHashes, HashSet<string> revokedHashes)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            if (!doc.RootElement.TryGetProperty("projects", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var item in arr.EnumerateArray())
            {
                var status = item.TryGetProperty("status", out var s) ? s.GetString() : null;
                if (!item.TryGetProperty("knownHashes", out var hashes) || hashes.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var h in hashes.EnumerateArray())
                {
                    var val = h.GetString();
                    if (string.IsNullOrWhiteSpace(val))
                    {
                        continue;
                    }

                    if (string.Equals(status, "Revoked", StringComparison.OrdinalIgnoreCase))
                    {
                        revokedHashes.Add(val.Trim());
                    }
                    else if (string.Equals(status, "VerifiedReference", StringComparison.OrdinalIgnoreCase))
                    {
                        trustedHashes.Add(val.Trim());
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static async Task PersistSessionSnapshotAsync(
        PrivateSession session,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                session.SessionId,
                session.HostInstanceId,
                session.MinecraftVersion,
                session.Loader,
                session.State,
                session.UpdatedAtUtc,
            }, EclJson.Default));
            await context.WriteSelfDataAsync($"sessions/{session.SessionId}.json", bytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private string BuildNativeUiJson() => JsonSerializer.Serialize(BuildNativeUiObject(), EclJson.Default);

    private object BuildNativeUiObject()
    {
        var active = _sessions.Values.OrderByDescending(s => s.UpdatedAtUtc).FirstOrDefault();
        var text = active is null
            ? $"私人联机会话待命 · 传输适配器：{_transport.DisplayName}"
            : $"会话 {active.SessionId} · 状态 {active.State} · 版本 {active.MinecraftVersion} ({active.Loader}) · 已连成员 {active.ConnectedPeers.Count}";
        return new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "ECL Multiplayer",
            children = new object[]
            {
                new { type = "text", text },
            },
        };
    }

    private static T ParsePayload<T>(string? payload) where T : new()
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new T();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, EclJson.Default) ?? new T();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"multiplayer.payload_invalid: 请求参数 JSON 无效：{ex.Message}");
        }
    }

    private sealed class PrivateSession
    {
        public string SessionId { get; set; } = string.Empty;
        public string HostInstanceId { get; set; } = string.Empty;
        public string MinecraftVersion { get; set; } = string.Empty;
        public string Loader { get; set; } = string.Empty;
        public string TransportAdapterId { get; set; } = "loopback-local";
        public string State { get; set; } = string.Empty;
        public TransportEndpoint? Endpoint { get; set; }
        public List<string> ConnectedPeers { get; set; } = [];
        public Dictionary<string, DateTimeOffset> PeerLastSeenUtc { get; set; } = new(StringComparer.Ordinal);
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }

    private sealed class InviteTokenRecord
    {
        public string Token { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string NonceHex { get; set; } = string.Empty;
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset ExpiresAtUtc { get; set; }
        public bool Revoked { get; set; }
    }

    private sealed record PeerModEntry(string ModId, string Version, string? Sha256 = null, string? ProjectId = null, string? SourceOrigin = null, string? Side = null);

    private sealed record ModDiffItem(
        string ModId,
        string Category,
        string? LocalVersion,
        string? HostVersion,
        string? HostSha256,
        bool RequiresSecurityScan,
        string TrustReference,
        string ActionHint);

    private sealed class CreateSessionRequest
    {
        public string? InstanceId { get; set; }
        public string? MinecraftVersion { get; set; }
        public string? Loader { get; set; }
        public int LocalGamePort { get; set; } = 25565;
        public int InviteTtlMinutes { get; set; } = 30;
        public string? TransportAdapterId { get; set; }
    }

    private sealed class SwitchTransportRequest
    {
        public string? AdapterId { get; set; }
    }

    private sealed class SessionHeartbeatRequest
    {
        public string? SessionId { get; set; }
        public string? PeerName { get; set; }
    }

    private sealed class KickPeerRequest
    {
        public string? SessionId { get; set; }
        public string? PeerName { get; set; }
        public string? Reason { get; set; }
    }

    private sealed class InviteCreateRequest
    {
        public string? SessionId { get; set; }
        public int TtlMinutes { get; set; } = 30;
    }

    private sealed class InviteTokenRequest
    {
        public string? Token { get; set; }
    }

    private sealed class JoinSessionRequest
    {
        public string? Token { get; set; }
        public string? PeerName { get; set; }
        public string? ClientMinecraftVersion { get; set; }
    }

    private sealed class SessionIdRequest
    {
        public string? SessionId { get; set; }
    }

    private sealed class ModDiffRequest
    {
        public List<PeerModEntry>? HostMods { get; set; }
        public List<PeerModEntry>? LocalMods { get; set; }
    }
}
