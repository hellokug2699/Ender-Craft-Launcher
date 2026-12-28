// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ecl.Additions;

/// <summary>
/// 稳定且全局唯一的 Addition ID，例如 <c>ecl.vanilla-toolkit</c>。只允许小写字母、数字、
/// 点与连字符；它用于目录名与依赖引用，不接受路径分隔符（ADR 0032 §6）。
/// </summary>
public readonly partial struct AdditionId : IEquatable<AdditionId>
{
    public AdditionId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !IdRegex().IsMatch(value))
        {
            throw new ArgumentException($"Addition ID 无效：{value}", nameof(value));
        }

        Value = value;
    }

    public string Value { get; }

    public static bool TryParse([NotNullWhen(true)] string? value, out AdditionId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(value) || !IdRegex().IsMatch(value))
        {
            return false;
        }

        id = new AdditionId(value);
        return true;
    }

    public static AdditionId Parse(string value) =>
        TryParse(value, out var id) ? id : throw new FormatException($"Addition ID 无效：{value}");

    public bool Equals(AdditionId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is AdditionId other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    public static bool operator ==(AdditionId left, AdditionId right) => left.Equals(right);

    public static bool operator !=(AdditionId left, AdditionId right) => !left.Equals(right);

    public override string ToString() => Value ?? string.Empty;

    [GeneratedRegex("^[a-z0-9]+(?:[.-][a-z0-9]+)*$")]
    private static partial Regex IdRegex();
}

public enum AdditionType
{
    Feature,
    Data,
}

/// <summary>
/// Manifest / catalog 中声明的一项宿主能力。声明只引用宿主定义的稳定 Capability ID 和版本，
/// 不能自行定义权限语义；是否必需由扩展声明，实际是否授予由用户和宿主决定（ADR 0053）。
/// </summary>
public sealed record AdditionCapabilityDeclaration(
    string Id,
    string Version,
    bool Required,
    string? Purpose = null)
{
    /// <summary>能力所需的资源目标范围（例如 HTTPS 来源白名单）；具体合法性由宿主能力定义决定。</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];
}

/// <summary>宿主代扩展发起的 HTTPS 请求（ADR 0053 §8）。不携带或注入用户凭据。</summary>
public sealed record AdditionHostHttpRequest(
    string Method,
    string Url,
    IReadOnlyDictionary<string, string>? Headers = null,
    byte[]? Content = null);

public sealed record AdditionHostHttpResult(
    bool Success,
    int StatusCode = 0,
    string? ContentType = null,
    byte[]? Content = null,
    string? Location = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record AdditionHostInstanceSummary(
    string Id,
    string Name,
    string GameVersion,
    string Loader,
    string? LoaderVersion = null);

public sealed record AdditionHostInstanceListResult(
    bool Success,
    IReadOnlyList<AdditionHostInstanceSummary> Instances,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record AdditionHostOperationResult(
    bool Success,
    string? PayloadJson = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// 宿主提供给扩展的最低上下文。扩展不能获得启动器内部对象、ViewModel 或 UI 线程；
/// 所有受保护访问都通过宿主 API 转发到拥有权限检查与资源约束的进程。
/// </summary>
public interface IAdditionModule
{
    ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken);

    ValueTask ShutdownAsync(CancellationToken cancellationToken);
}

/// <summary>可选命令入口：用于在不绕过宿主 API 的前提下响应运行时命令。</summary>
public interface IAdditionModuleCommandHandler
{
    ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken);
}

public sealed record AdditionModuleCommandResult(
    bool Success,
    string? Payload = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record AdditionHostDataResult(
    bool Success,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    byte[]? Content = null);

/// <summary>会话日志读取的归属与完整性元数据；绝不包含文件系统路径。</summary>
public sealed record AdditionLogSessionMetadata(
    string SourceKind,
    string Ownership,
    string LogIsolation,
    string CaptureMode,
    bool Truncated,
    long TotalBytes,
    string? ArtifactKind,
    string? SourceName,
    IReadOnlyList<string> Warnings);

/// <summary>宿主受控的 ECL 会话日志/证据读取结果；内容窗口与元数据均经过 Broker 边界。</summary>
public sealed record AdditionHostLogSessionResult(
    bool Success,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    byte[]? Content = null,
    AdditionLogSessionMetadata? Metadata = null);

/// <summary>由运行时实现的最小宿主 API；隔离宿主进程只能通过 IPC 调用它。</summary>
public interface IAdditionHostOperations
{
    Task<AdditionHostDataResult> ReadSelfDataAsync(string relativePath, CancellationToken cancellationToken = default);

    Task<AdditionHostDataResult> WriteSelfDataAsync(
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default);

    Task<AdditionHostHttpResult> SendHttpAsync(AdditionHostHttpRequest request, CancellationToken cancellationToken = default);

    Task<AdditionHostInstanceListResult> ListManagedInstancesAsync(CancellationToken cancellationToken = default);

    Task<AdditionHostDataResult> ReadInstanceFileAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 读取 ECL 管理的游戏日志会话来源（game_log/stdout/stderr/shared_game_log/evidence）。
    /// sourceKind 与会话归属由宿主校验；只返回有界窗口、归属元数据与警告，不返回路径。
    /// </summary>
    Task<AdditionHostLogSessionResult> ReadLogSessionAsync(
        string instanceId,
        string sessionId,
        string sourceKind,
        string? artifactId,
        int maxBytes,
        CancellationToken cancellationToken = default);

    Task<AdditionHostOperationResult> WriteInstanceFileAsync(
        string instanceId,
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default);

    /// <summary>读取清单声明且已授权的 Data Addition 中的只读数据文件（经宿主逐文件哈希校验）。</summary>
    Task<AdditionHostDataResult> ReadAdditionDataAsync(
        string additionId,
        string relativePath,
        CancellationToken cancellationToken = default);

    Task<AdditionHostOperationResult> ExecuteCredentialOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default);

    /// <summary>执行宿主受控的实时 Profiler 会话操作（backends/start/stop/get）。</summary>
    Task<AdditionHostOperationResult> ExecuteProfilerOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default);

    /// <summary>分块读取实时 Profiler 会话产出的归一化证据（仅限该会话输出）。</summary>
    Task<AdditionHostDataResult> ReadProfilerOutputAsync(
        string sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 执行宿主受控的 GitHub 项目操作（account/discussions/create-issue/create-comment/update-issue/close-issue）。
    /// 固定仓库、用户令牌与写入权限校验全部由宿主完成，令牌不会返回给扩展。
    /// </summary>
    Task<AdditionHostOperationResult> ExecuteGitHubOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default);
}

public sealed class AdditionHostContext
{
    private readonly IAdditionHostOperations _operations;

    public AdditionHostContext(
        AdditionId id,
        string additionVersion,
        string coreApiVersion,
        string runtimeId,
        IAdditionHostOperations operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        Id = id;
        AdditionVersion = additionVersion;
        CoreApiVersion = coreApiVersion;
        RuntimeId = runtimeId;
        _operations = operations;
    }

    public AdditionId Id { get; }

    public string AdditionVersion { get; }

    public string CoreApiVersion { get; }

    public string RuntimeId { get; }

    public Task<AdditionHostDataResult> ReadSelfDataAsync(
        string relativePath,
        CancellationToken cancellationToken = default) =>
        _operations.ReadSelfDataAsync(relativePath, cancellationToken);

    public Task<AdditionHostDataResult> WriteSelfDataAsync(
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default) =>
        _operations.WriteSelfDataAsync(relativePath, content, cancellationToken);

    public Task<AdditionHostHttpResult> SendHttpAsync(
        AdditionHostHttpRequest request,
        CancellationToken cancellationToken = default) =>
        _operations.SendHttpAsync(request, cancellationToken);

    public Task<AdditionHostInstanceListResult> ListManagedInstancesAsync(CancellationToken cancellationToken = default) =>
        _operations.ListManagedInstancesAsync(cancellationToken);

    public Task<AdditionHostDataResult> ReadInstanceFileAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default) =>
        _operations.ReadInstanceFileAsync(instanceId, relativePath, cancellationToken);

    public Task<AdditionHostLogSessionResult> ReadLogSessionAsync(
        string instanceId,
        string sessionId,
        string sourceKind,
        string? artifactId,
        int maxBytes,
        CancellationToken cancellationToken = default) =>
        _operations.ReadLogSessionAsync(instanceId, sessionId, sourceKind, artifactId, maxBytes, cancellationToken);

    public Task<AdditionHostOperationResult> WriteInstanceFileAsync(
        string instanceId,
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default) =>
        _operations.WriteInstanceFileAsync(instanceId, relativePath, content, cancellationToken);

    public Task<AdditionHostDataResult> ReadAdditionDataAsync(
        string additionId,
        string relativePath,
        CancellationToken cancellationToken = default) =>
        _operations.ReadAdditionDataAsync(additionId, relativePath, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteCredentialOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteCredentialOperationAsync(operation, payloadJson, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteProfilerOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteProfilerOperationAsync(operation, payloadJson, cancellationToken);

    public Task<AdditionHostDataResult> ReadProfilerOutputAsync(
        string sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default) =>
        _operations.ReadProfilerOutputAsync(sessionId, offset, length, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteGitHubOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteGitHubOperationAsync(operation, payloadJson, cancellationToken);
}

/// <summary>
/// 隔离 Addition 宿主进程与 ECL 主进程之间的帧协议常量与编解码。
/// 帧格式：4 字节大端长度 + UTF-8 JSON；接收方必须在分配前拒绝超限帧。
/// </summary>
public static class AdditionRuntimeProtocol
{
    public const int CurrentVersion = 1;
    public const string HandshakeMessageType = "hello";
    public const string HandshakeAckMessageType = "helloAck";
    public const string HostRequestMessageType = "hostRequest";
    public const string HostResponseMessageType = "hostResponse";
    public const string CommandMessageType = "command";
    public const string CommandResponseMessageType = "commandResponse";
    public const string TokenEnvironmentVariable = "ECL_ADDITION_RUNTIME_TOKEN";

    public const int MaxFrameBytes = 2 * 1024 * 1024;
    public const int MaxDataBytes = 512 * 1024;
    public const int MaxCommandsPerSecond = 200;
    public const int MaxConcurrentHostRequests = 16;
    public const int CommandTimeoutSeconds = 10;
    public const int HandshakeTimeoutSeconds = 5;
    public const int ShutdownTimeoutSeconds = 3;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task WriteFrameAsync(Stream stream, object payload, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, payload.GetType(), JsonOptions);
        if (body.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"IPC 帧超出上限：{body.Length} 字节。");
        }

        var length = BitConverter.GetBytes(body.Length);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(length);
        }

        await stream.WriteAsync(length, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var lengthBytes = new byte[4];
        var read = await ReadExactAsync(stream, lengthBytes, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read != 4)
        {
            throw new InvalidDataException("IPC 帧头不完整。");
        }

        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(lengthBytes);
        }

        var length = BitConverter.ToInt32(lengthBytes, 0);
        if (length <= 0 || length > MaxFrameBytes)
        {
            throw new InvalidDataException($"IPC 帧长度无效：{length}。");
        }

        var body = new byte[length];
        if (await ReadExactAsync(stream, body, cancellationToken).ConfigureAwait(false) != length)
        {
            throw new InvalidDataException("IPC 帧正文不完整。");
        }

        return body;
    }

    public static T Deserialize<T>(ReadOnlySpan<byte> body)
        where T : class
    {
        var value = JsonSerializer.Deserialize<T>(body, JsonOptions);
        return value ?? throw new InvalidDataException("IPC 帧内容为空。");
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return offset;
            }

            offset += read;
        }

        return offset;
    }
}
