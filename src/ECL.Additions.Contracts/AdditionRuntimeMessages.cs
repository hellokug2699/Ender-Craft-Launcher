// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;

namespace Ecl.Additions;

public sealed class AdditionRuntimeHelloMessage
{
    public string Type { get; init; } = AdditionRuntimeProtocol.HandshakeMessageType;

    public string Token { get; init; } = string.Empty;

    public string RuntimeId { get; init; } = string.Empty;

    public string AdditionId { get; init; } = string.Empty;

    public string AdditionVersion { get; init; } = string.Empty;

    public int ProtocolVersion { get; init; }

    public string CoreApiVersion { get; init; } = string.Empty;
}

public sealed class AdditionRuntimeHelloAckMessage
{
    public string Type { get; init; } = AdditionRuntimeProtocol.HandshakeAckMessageType;

    public bool Accepted { get; init; }

    public int ProtocolVersion { get; init; }

    public string CoreApiVersion { get; init; } = string.Empty;

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }
}

public sealed class AdditionRuntimeHostRequestMessage
{
    public string Type { get; init; } = AdditionRuntimeProtocol.HostRequestMessageType;

    public string RequestId { get; init; } = string.Empty;

    public string Operation { get; init; } = string.Empty;

    public string? Path { get; init; }

    public string? ContentBase64 { get; init; }

    public string? ArgumentJson { get; init; }
}

public sealed class AdditionRuntimeHostResponseMessage
{
    public string Type { get; init; } = AdditionRuntimeProtocol.HostResponseMessageType;

    public string RequestId { get; init; } = string.Empty;

    public bool Success { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public string? ContentBase64 { get; init; }

    public string? Payload { get; init; }
}

public sealed class AdditionRuntimeCommandMessage
{
    public string Type { get; init; } = AdditionRuntimeProtocol.CommandMessageType;

    public string RequestId { get; init; } = string.Empty;

    public string Command { get; init; } = string.Empty;

    public string? Payload { get; init; }
}

public sealed class AdditionRuntimeCommandResponseMessage
{
    public string Type { get; init; } = AdditionRuntimeProtocol.CommandResponseMessageType;

    public string RequestId { get; init; } = string.Empty;

    public bool Success { get; init; }

    public string? Payload { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }
}

public sealed class AdditionRuntimeEventMessage
{
    public string Type { get; init; } = AdditionRuntimeProtocol.EventMessageType;

    public string Topic { get; init; } = string.Empty;

    public string? PayloadJson { get; init; }

    public string? Source { get; init; }

    public DateTimeOffset PublishedAt { get; init; }
}

public sealed record AdditionHttpRequestArgument(
    string Method,
    string Url,
    Dictionary<string, string>? Headers = null);

public sealed record AdditionInstanceArgument(string InstanceId);

public sealed record AdditionInstanceFileSliceArgument(string InstanceId, long Offset, int Length);

public sealed record AdditionInstanceDirectoryArgument(string InstanceId, string? RelativePath = null, int MaxEntries = 0);

public sealed record AdditionWorkspaceArgument(
    string? RelativePath = null,
    long Offset = 0,
    int Length = 0,
    bool Append = false,
    int MaxEntries = 0);

public sealed record AdditionDocumentArgument(
    string Action,
    string? Scope = null,
    string? RelativePath = null,
    string? SessionId = null,
    int ExpectedRevision = 0,
    bool DiscardChanges = false,
    long Offset = 0,
    int Length = 0);

public sealed record AdditionAppearanceArgument(string? AccountId = null);

public sealed record AdditionFileImportArgument(
    string? Title = null,
    IReadOnlyList<string>? AllowedExtensions = null,
    int MaxBytes = 0);

public sealed record AdditionArchiveArgument(
    string Action,
    string SourceScope,
    string? InstanceId = null,
    string? RelativePath = null,
    string? EntryPath = null,
    long Offset = 0,
    int Length = 0);

public sealed record AdditionInstanceCommitArgument(
    string Action,
    string? InstanceId = null,
    string? RelativePath = null,
    string? StagedRelativePath = null,
    string? ExpectedStagedSha256 = null);

public sealed record AdditionEventArgument(
    string Action,
    string? Topic = null,
    string? TopicPrefix = null,
    string? SubscriptionId = null,
    int Capacity = 64,
    string? PayloadJson = null);

public sealed record AdditionFileExportArgument(
    string Action,
    string WorkspaceRelativePath,
    string? SuggestedFileName = null,
    string? Title = null,
    string? ExpectedSourceSha256 = null,
    bool ConfirmDestructiveReplace = false);

public sealed record AdditionAudioPlaybackArgument(
    string Action,
    string? SourceScope = null,
    string? RelativePath = null,
    double? Volume = null,
    long? PositionMs = null,
    string? TrackTitle = null);

public sealed record AdditionAudioBridgeArgument(
    string Action,
    string? InstanceId = null,
    string? AgentRelativePath = null,
    string? AgentSha256 = null,
    double? MusicVolume = null,
    string? VariantId = null,
    string? MinecraftVersion = null,
    string? Loader = null,
    string? AdapterProfile = null,
    int? MinJavaMajor = null);

public sealed record AdditionDirectoryListingPayload(
    IReadOnlyList<AdditionHostDirectoryEntry> Entries,
    bool Truncated);

public sealed record AdditionLogSessionArgument(string InstanceId, string SessionId, string SourceKind, string? ArtifactId = null, int MaxBytes = 0);

public sealed record AdditionDataArgument(string AdditionId);

public sealed record AdditionCredentialArgument(string Operation, string? PayloadJson = null);

public sealed record AdditionProfilerArgument(string Operation, string? PayloadJson = null);

public sealed record AdditionProfilerReadArgument(string SessionId, long Offset, int Length);

public sealed record AdditionGitHubArgument(string Operation, string? PayloadJson = null);

public sealed record AdditionHttpResponseMetadata(
    int StatusCode,
    string? ContentType = null,
    string? Location = null);

/// <summary>按帧内 type 字段分派到严格 DTO，避免反序列化时静默忽略未知字段。</summary>
public static class AdditionRuntimeFrame
{
    public static string ReadType(ReadOnlySpan<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(body.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("IPC 帧缺少 type 字段。");
            }

            return type.GetString() ?? throw new InvalidDataException("IPC 帧 type 为空。");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("IPC 帧不是有效的 JSON。", exception);
        }
    }

    public static T Deserialize<T>(ReadOnlySpan<byte> body)
        where T : class
    {
        try
        {
            return AdditionRuntimeProtocol.Deserialize<T>(body);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("IPC 帧字段无效或包含未知字段。", exception);
        }
    }
}
