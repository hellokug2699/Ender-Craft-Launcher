// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core;

namespace Ecl.Additions;

/// <summary>ADR 0060 多 Addition 视觉预览组合模式（A=Schematic, B=ResourcePack, C=Shader, D=MapArt）。</summary>
public enum PreviewCompositionMode
{
    SchematicOnly,
    ResourcePackOnly,
    ShaderOnly,
    SchematicWithResourcePack,
    SchematicWithShader,
    SchematicWithResourcePackAndShader,
    MapArtWithSchematic,
    ResourcePackWithShader,
}

/// <summary>组合预览会话请求参数。</summary>
public sealed record PreviewCompositionRequest(
    PreviewCompositionMode Mode,
    string? TargetMinecraftVersion = null,
    string? ResourcePackReference = null,
    string? ShaderPackReference = null,
    string? SchematicReference = null,
    string? MapArtReference = null);

/// <summary>组合预览会话中单个参与 Addition 的核验快照。</summary>
public sealed record PreviewCompositionParticipant(
    AdditionId AdditionId,
    string Role,
    bool Installed,
    bool Enabled,
    bool RequiredCapabilitiesGranted,
    string? Version);

/// <summary>由 Core 协调的统一视觉预览组合会话（ADR 0060 §4–§8）。</summary>
public sealed record PreviewCompositionSession(
    string SessionId,
    PreviewCompositionMode Mode,
    string TargetMinecraftVersion,
    string CacheEpoch,
    IReadOnlyList<PreviewCompositionParticipant> Participants,
    PreviewCompositionMode? FallbackMode,
    bool IsCompositionActive,
    IReadOnlyList<string> Warnings);

/// <summary>
/// ADR 0060 多 Addition 视觉预览组合协调器：
/// 校验参与扩展的安装/启用/必需能力状态、明确拒绝产品边界外的 B+C 模式，
/// 并在任一参与扩展不可用时计算安全回退模式与缓存失效代次，不产生 Addition 间直接依赖。
/// </summary>
public sealed class PreviewCompositionCoordinator
{
    public static readonly AdditionId SchematicPreviewId = AdditionId.Parse("ecl.schematic-preview");
    public static readonly AdditionId ResourcePackStudioId = AdditionId.Parse("ecl.resource-pack-studio");
    public static readonly AdditionId ShaderStudioId = AdditionId.Parse("ecl.shader-studio");
    public static readonly AdditionId MapArtStudioId = AdditionId.Parse("ecl.map-art-studio");

    private readonly AdditionStateStore _stateStore;
    private readonly AdditionCapabilityManager _capabilityManager;
    private readonly Dictionary<string, PreviewCompositionSession> _sessions = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public PreviewCompositionCoordinator(
        AdditionStateStore stateStore,
        AdditionCapabilityManager capabilityManager)
    {
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(capabilityManager);
        _stateStore = stateStore;
        _capabilityManager = capabilityManager;
    }

    public Result<PreviewCompositionSession> CreateSession(PreviewCompositionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ADR 0060 §2：B+C 缺乏具有代表性的场景主体，不列入受支持产品组合模式。
        if (request.Mode == PreviewCompositionMode.ResourcePackWithShader)
        {
            return Result<PreviewCompositionSession>.Fail(
                "preview.composition.bc_unsupported",
                "Resource Pack Studio 与 Shader Studio（B+C）不属于受支持的独立组合预览模式；请使用独立模式 B / C，或结合投影结构使用 A+B+C（ADR 0060 §2）。");
        }

        var load = _stateStore.Load();
        if (load.IsCorrupt)
        {
            return Result<PreviewCompositionSession>.Fail(
                "additions.state_corrupt",
                "扩展安装状态损坏，无法建立组合预览会话。",
                load.Error);
        }

        var requiredParticipants = ResolveRequiredParticipants(request.Mode);
        var participants = new List<PreviewCompositionParticipant>(requiredParticipants.Length);
        var missing = new List<string>();
        foreach (var (additionId, role) in requiredParticipants)
        {
            var record = load.Document.Additions.FirstOrDefault(item => item.Id == additionId);
            if (record is null)
            {
                participants.Add(new PreviewCompositionParticipant(additionId, role, false, false, false, null));
                missing.Add($"{additionId.Value}（未安装）");
                continue;
            }

            var states = _capabilityManager.GetStates(record);
            var requiredGranted = states.IsSuccess &&
                                  states.Value!.All(state => !state.Declaration.Required || state.Granted);
            participants.Add(new PreviewCompositionParticipant(
                additionId,
                role,
                true,
                record.Enabled,
                requiredGranted,
                record.Version.ToString()));

            if (!record.Enabled)
            {
                missing.Add($"{additionId.Value}（已禁用）");
            }
            else if (!requiredGranted)
            {
                missing.Add($"{additionId.Value}（缺少必需能力授权）");
            }
        }

        if (missing.Count > 0)
        {
            return Result<PreviewCompositionSession>.Fail(
                "preview.composition.participant_unavailable",
                $"组合预览缺少可用扩展：{string.Join("、", missing)}；宿主不会静默安装或自动授权。");
        }

        var targetVersion = string.IsNullOrWhiteSpace(request.TargetMinecraftVersion)
            ? "unverified"
            : request.TargetMinecraftVersion.Trim();
        var warnings = new List<string>();
        if (targetVersion == "unverified")
        {
            warnings.Add("preview.version.unverified");
        }

        var session = new PreviewCompositionSession(
            Guid.NewGuid().ToString("N"),
            request.Mode,
            targetVersion,
            ComputeCacheEpoch(request, participants),
            participants,
            ResolveFallbackMode(request.Mode),
            IsCompositionActive: true,
            warnings);

        lock (_gate)
        {
            _sessions[session.SessionId] = session;
        }

        return Result<PreviewCompositionSession>.Ok(session);
    }

    public Result<PreviewCompositionSession> InvalidateCache(string sessionId, string reason)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Result<PreviewCompositionSession>.Fail("preview.session_invalid", "预览会话 ID 不能为空。");
        }

        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var existing))
            {
                return Result<PreviewCompositionSession>.Fail("preview.session_not_found", "找不到指定的预览组合会话。");
            }

            var updated = existing with
            {
                CacheEpoch = Guid.NewGuid().ToString("N"),
                Warnings = [.. existing.Warnings, $"cache.invalidated:{(string.IsNullOrWhiteSpace(reason) ? "manual" : reason.Trim())}"],
            };
            _sessions[sessionId] = updated;
            return Result<PreviewCompositionSession>.Ok(updated);
        }
    }

    public Result<PreviewCompositionSession> HandleParticipantFailure(string sessionId, AdditionId failedAddition)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var existing))
            {
                return Result<PreviewCompositionSession>.Fail("preview.session_not_found", "找不到指定的预览组合会话。");
            }

            var fallback = ResolveFallbackAfterFailure(existing.Mode, failedAddition);
            var updated = existing with
            {
                IsCompositionActive = false,
                FallbackMode = fallback,
                Warnings = [.. existing.Warnings, $"participant.failed:{failedAddition.Value}"],
            };
            _sessions[sessionId] = updated;
            return Result<PreviewCompositionSession>.Ok(updated);
        }
    }

    public bool CloseSession(string sessionId)
    {
        lock (_gate)
        {
            return _sessions.Remove(sessionId);
        }
    }

    public IReadOnlyList<PreviewCompositionSession> ListActiveSessions()
    {
        lock (_gate)
        {
            return _sessions.Values.ToArray();
        }
    }

    private static (AdditionId Id, string Role)[] ResolveRequiredParticipants(PreviewCompositionMode mode) =>
        mode switch
        {
            PreviewCompositionMode.SchematicOnly => [(SchematicPreviewId, "A")],
            PreviewCompositionMode.ResourcePackOnly => [(ResourcePackStudioId, "B")],
            PreviewCompositionMode.ShaderOnly => [(ShaderStudioId, "C")],
            PreviewCompositionMode.SchematicWithResourcePack => [(SchematicPreviewId, "A"), (ResourcePackStudioId, "B")],
            PreviewCompositionMode.SchematicWithShader => [(SchematicPreviewId, "A"), (ShaderStudioId, "C")],
            PreviewCompositionMode.SchematicWithResourcePackAndShader =>
                [(SchematicPreviewId, "A"), (ResourcePackStudioId, "B"), (ShaderStudioId, "C")],
            PreviewCompositionMode.MapArtWithSchematic => [(MapArtStudioId, "D"), (SchematicPreviewId, "A")],
            _ => [],
        };

    private static PreviewCompositionMode? ResolveFallbackMode(PreviewCompositionMode mode) =>
        mode switch
        {
            PreviewCompositionMode.SchematicWithResourcePack => PreviewCompositionMode.SchematicOnly,
            PreviewCompositionMode.SchematicWithShader => PreviewCompositionMode.SchematicOnly,
            PreviewCompositionMode.SchematicWithResourcePackAndShader => PreviewCompositionMode.SchematicOnly,
            PreviewCompositionMode.MapArtWithSchematic => null,
            _ => null,
        };

    private static PreviewCompositionMode? ResolveFallbackAfterFailure(PreviewCompositionMode mode, AdditionId failed) =>
        mode switch
        {
            PreviewCompositionMode.SchematicWithResourcePack when failed == ResourcePackStudioId => PreviewCompositionMode.SchematicOnly,
            PreviewCompositionMode.SchematicWithResourcePack when failed == SchematicPreviewId => PreviewCompositionMode.ResourcePackOnly,
            PreviewCompositionMode.SchematicWithShader when failed == ShaderStudioId => PreviewCompositionMode.SchematicOnly,
            PreviewCompositionMode.SchematicWithShader when failed == SchematicPreviewId => PreviewCompositionMode.ShaderOnly,
            PreviewCompositionMode.SchematicWithResourcePackAndShader when failed == ShaderStudioId => PreviewCompositionMode.SchematicWithResourcePack,
            PreviewCompositionMode.SchematicWithResourcePackAndShader when failed == ResourcePackStudioId => PreviewCompositionMode.SchematicWithShader,
            PreviewCompositionMode.SchematicWithResourcePackAndShader when failed == SchematicPreviewId => null,
            PreviewCompositionMode.MapArtWithSchematic when failed == SchematicPreviewId => null,
            _ => null,
        };

    private static string ComputeCacheEpoch(
        PreviewCompositionRequest request,
        IReadOnlyList<PreviewCompositionParticipant> participants)
    {
        var key = string.Join(
            '|',
            request.Mode,
            request.TargetMinecraftVersion ?? string.Empty,
            request.SchematicReference ?? string.Empty,
            request.ResourcePackReference ?? string.Empty,
            request.ShaderPackReference ?? string.Empty,
            request.MapArtReference ?? string.Empty,
            string.Join(',', participants.Select(item => $"{item.AdditionId.Value}:{item.Version}")));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16];
    }
}
