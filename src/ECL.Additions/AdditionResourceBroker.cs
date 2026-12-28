// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.Additions;

/// <summary>
/// 受控资源访问入口（ADR 0055 §11）：隔离 Addition 宿主进程只能通过它读写自己的数据目录。
/// 每次调用都重新读取安装与授权记录，并检查调用者身份、能力授予、目标路径与大小限制；
/// 撤销授权后后续调用立即被拒绝。此入口不是操作系统沙箱，扩展仍与 ECL 以同一用户权限运行。
/// </summary>
public sealed class AdditionResourceBroker(
    AdditionStateStore stateStore,
    AdditionCapabilityManager capabilityManager,
    string additionsRoot,
    AdditionRuntimeGateways? gateways = null)
{
    public const long MaxSelfDataFileBytes = AdditionRuntimeProtocol.MaxDataBytes;
    public const int MaxReadBytes = AdditionRuntimeProtocol.MaxDataBytes;
    public const int MaxCredentialPayloadBytes = 16 * 1024;
    public const int MaxProfilerPayloadBytes = 16 * 1024;
    public const int MaxGitHubPayloadBytes = 32 * 1024;
    public const int MaxLogSessionBytes = HostManagedLogSessionGateway.MaxBytes;
    public const int MaxHeaderTotalBytes = 4096;
    public const int MaxInstanceStreamChunkBytes = 256 * 1024;
    public const long MaxInstanceStreamFileBytes = 256L * 1024 * 1024;
    public const int MaxDirectoryEntries = 2000;
    public const int MaxWorkspaceFileBytes = 16 * 1024 * 1024;
    public const long MaxWorkspaceTotalBytes = 64L * 1024 * 1024;
    public const int MaxExposedDocumentBytes = AdditionRuntimeProtocol.MaxDataBytes;

    public string AdditionsRoot { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(additionsRoot));

    private readonly AdditionRuntimeGateways _gateways = gateways ?? new AdditionRuntimeGateways();

    public async Task<AdditionHttpResponse> SendHttpAsync(
        AdditionId id,
        AdditionHttpRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var method = (request.Method ?? string.Empty).Trim().ToUpperInvariant();
        if (!AdditionNetworkPolicy.AllowedMethods.Contains(method))
        {
            return HttpFail("additions.network_method_denied", $"不允许的网络方法：{request.Method}");
        }

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.HostNameType == UriHostNameType.Unknown)
        {
            return HttpFail("additions.network_url_invalid", "网络请求必须使用不含用户信息的 HTTPS 绝对地址。");
        }

        var headers = request.Headers ?? new Dictionary<string, string>();
        if (headers.Count > AdditionNetworkPolicy.MaxHeaderCount)
        {
            return HttpFail("additions.network_header_denied", "网络请求头数量超出上限。");
        }

        var totalHeaderBytes = 0;
        foreach (var (name, value) in headers)
        {
            if (!AdditionNetworkPolicy.IsAllowedHeader(name, value))
            {
                return HttpFail("additions.network_header_denied", $"不允许的网络请求头：{name}");
            }

            totalHeaderBytes += name.Length + value.Length;
        }

        if (totalHeaderBytes > MaxHeaderTotalBytes)
        {
            return HttpFail("additions.network_header_denied", "网络请求头总大小超出上限。");
        }

        var content = request.Content ?? [];
        if (content.Length > AdditionNetworkPolicy.MaxRequestContentBytes)
        {
            return HttpFail("additions.network_request_too_large", "网络请求体超出上限。");
        }

        var authorized = Authorize(id, AdditionCapabilityCatalog.NetworkHttpRequest, AdditionCapabilityOperations.Network, out var declaration);
        if (!authorized.IsSuccess)
        {
            return HttpFail(authorized.Error!);
        }

        if (!AdditionCapabilityCatalog.IsOriginAllowed(declaration!, uri))
        {
            return HttpFail(new EclError(
                "additions.capability_target_denied",
                $"目标来源未在授权清单中：{AdditionCapabilityCatalog.NormalizeHttpsOrigin(uri)}"));
        }

        if (_gateways.Network is not { } gateway)
        {
            return HttpFail(new EclError("additions.gateway_unavailable", "宿主未提供网络网关。"));
        }

        var normalized = request with { Method = method, Content = content.Length == 0 ? null : content };
        var response = await gateway.SendAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (response.Success && response.Content is { Length: > AdditionNetworkPolicy.MaxResponseBytes })
        {
            return HttpFail("additions.network_response_too_large", "远程响应超出大小上限。");
        }

        return response;
    }

    public async Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListInstancesAsync(
        AdditionId id,
        CancellationToken cancellationToken = default)
    {
        var authorized = Authorize(id, AdditionCapabilityCatalog.InstanceMetadataRead, AdditionCapabilityOperations.Read, out _);
        if (!authorized.IsSuccess)
        {
            return Result<IReadOnlyList<AdditionInstanceSummary>>.Fail(authorized.Error!);
        }

        if (_gateways.Instances is not { } gateway)
        {
            return Result<IReadOnlyList<AdditionInstanceSummary>>.Fail("additions.gateway_unavailable", "宿主未提供实例网关。");
        }

        return await gateway.ListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AdditionHostDataResult> ReadInstanceFileAsync(
        AdditionId id,
        string? instanceId,
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId) || !UpdatePathSafety.TryNormalizeRelativePath(relativePath, out var normalized))
        {
            return new AdditionHostDataResult(false, "additions.instance_path_invalid", "实例 ID 或文件相对路径无效。");
        }

        var authorized = Authorize(id, AdditionCapabilityCatalog.InstanceFilesRead, AdditionCapabilityOperations.Read, out _);
        if (!authorized.IsSuccess)
        {
            return Fail(authorized.Error!);
        }

        if (_gateways.Instances is not { } gateway)
        {
            return new AdditionHostDataResult(false, "additions.gateway_unavailable", "宿主未提供实例网关。");
        }

        var read = await gateway.ReadFileAsync(instanceId!, normalized, cancellationToken).ConfigureAwait(false);
        if (!read.IsSuccess)
        {
            return Fail(read.Error!);
        }

        return read.Value!.Length > MaxReadBytes
            ? new AdditionHostDataResult(false, "additions.data_too_large", "实例文件超出读取上限。")
            : new AdditionHostDataResult(true, Content: read.Value);
    }

    /// <summary>
    /// 读取 ECL 管理的游戏日志会话来源：每次复核能力授权、实例与会话绑定、来源类型与大小上限；
    /// 正文与归属元数据均由宿主网关读取，扩展不能获得文件路径或写入能力。
    /// </summary>
    public async Task<AdditionHostLogSessionResult> ReadLogSessionAsync(
        AdditionId id,
        string? instanceId,
        string? sessionId,
        string? sourceKind,
        string? artifactId,
        int requestedMaxBytes,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return LogSessionFailure("log_sessions.session_not_found", "实例 ID 无效。");
        }

        if (string.IsNullOrWhiteSpace(sessionId) || !Ecl.Sessions.GameSessionStore.IsSafeSessionId(sessionId))
        {
            return LogSessionFailure("log_sessions.session_not_found", "会话 ID 无效。");
        }

        var normalizedSource = sourceKind?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalizedSource.Length == 0 || normalizedSource.Length > 32)
        {
            return LogSessionFailure("log_sessions.source_invalid", "会话日志来源类型无效。");
        }

        if (artifactId is not null && (artifactId.Length == 0 || artifactId.Length > 128))
        {
            return LogSessionFailure("log_sessions.source_invalid", "会话证据标识无效。");
        }

        var authorized = Authorize(id, AdditionCapabilityCatalog.InstanceLogSessionRead, AdditionCapabilityOperations.Read, out _);
        if (!authorized.IsSuccess)
        {
            return LogSessionFailure(authorized.Error!);
        }

        if (_gateways.LogSessions is not { } gateway)
        {
            return LogSessionFailure("additions.gateway_unavailable", "宿主未提供日志会话网关。");
        }

        var maxBytes = requestedMaxBytes <= 0
            ? MaxLogSessionBytes
            : Math.Clamp(requestedMaxBytes, 1, MaxLogSessionBytes);
        var result = await gateway
            .ReadAsync(id, instanceId!, sessionId!, normalizedSource, artifactId, maxBytes, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return LogSessionFailure(result.Error!);
        }

        var value = result.Value!;
        if (value.Content.Length > MaxLogSessionBytes)
        {
            return LogSessionFailure("log_sessions.content_too_large", "会话日志内容超出读取上限。");
        }

        return new AdditionHostLogSessionResult(
            true,
            Content: value.Content,
            Metadata: new AdditionLogSessionMetadata(
                value.SourceKind,
                value.Ownership,
                value.LogIsolation,
                value.CaptureMode,
                value.Truncated,
                value.TotalBytes,
                value.ArtifactKind,
                value.SourceName,
                value.Warnings));
    }

    public async Task<AdditionHostOperationResult> WriteInstanceFileAsync(
        AdditionId id,
        string? instanceId,
        string? relativePath,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!AppPaths.IsValidInstanceId(instanceId) || !UpdatePathSafety.TryNormalizeRelativePath(relativePath, out var normalized))
        {
            return OperationFail("additions.instance_path_invalid", "实例 ID 或文件相对路径无效。");
        }

        if (content.Length > MaxSelfDataFileBytes)
        {
            return OperationFail("additions.instance_content_too_large", "实例文件内容超出写入上限。");
        }

        var authorized = Authorize(
            id,
            AdditionCapabilityCatalog.InstanceFilesWrite,
            AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create,
            out _);
        if (!authorized.IsSuccess)
        {
            return OperationFail(authorized.Error!);
        }

        if (_gateways.Instances is not { } gateway)
        {
            return OperationFail("additions.gateway_unavailable", "宿主未提供实例网关。");
        }

        var written = await gateway.WriteFileAsync(instanceId!, normalized, content, cancellationToken).ConfigureAwait(false);
        return written.IsSuccess
            ? new AdditionHostOperationResult(true)
            : OperationFail(written.Error!);
    }

    /// <summary>
    /// 读取能力声明 targets 中列明的 Data Addition 文件：调用方能力授权、目标白名单与数据包
    /// 安装/启用/schema/逐文件哈希校验全部通过后才返回内容。
    /// </summary>
    public async Task<AdditionHostDataResult> ReadAdditionDataAsync(
        AdditionId id,
        string? additionId,
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        if (!AdditionId.TryParse(additionId?.Trim(), out var target))
        {
            return new AdditionHostDataResult(false, "additions.data_target_invalid", "数据扩展 ID 无效。");
        }

        if (!UpdatePathSafety.TryNormalizeRelativePath(relativePath, out var normalized))
        {
            return new AdditionHostDataResult(false, "additions.data_path_invalid", "数据文件相对路径无效或越界。");
        }

        var authorized = Authorize(
            id,
            AdditionCapabilityCatalog.AdditionsDataRead,
            AdditionCapabilityOperations.Read,
            out var declaration);
        if (!authorized.IsSuccess)
        {
            return Fail(authorized.Error!);
        }

        if (declaration is null || !AdditionCapabilityCatalog.IsAdditionTargetAllowed(declaration, target))
        {
            return new AdditionHostDataResult(
                false,
                "additions.capability_target_denied",
                $"数据扩展未在授权目标清单中：{target.Value}");
        }

        if (_gateways.Data is not { } gateway)
        {
            return new AdditionHostDataResult(false, "additions.gateway_unavailable", "宿主未提供数据扩展读取网关。");
        }

        var read = await gateway.ReadFileAsync(target, normalized, cancellationToken).ConfigureAwait(false);
        if (!read.IsSuccess)
        {
            return Fail(read.Error!);
        }

        return read.Value!.Length > MaxReadBytes
            ? new AdditionHostDataResult(false, "additions.data_too_large", "数据扩展文件超出读取上限。")
            : new AdditionHostDataResult(true, Content: read.Value);
    }

    /// <summary>
    /// 实时 Profiler 会话控制：每次调用检查能力授权、目标 backend 白名单与参数边界；
    /// 实际会话生命周期、输出隔离由宿主 Profiler 网关负责。
    /// </summary>
    public async Task<AdditionHostOperationResult> ExecuteProfilerOperationAsync(
        AdditionId id,
        string? operation,
        string? payloadJson,
        CancellationToken cancellationToken = default)
    {
        var op = operation?.Trim().ToLowerInvariant() ?? string.Empty;
        if (op is not ("backends" or "start" or "stop" or "get"))
        {
            return OperationFail("profiler.unknown_operation", $"不支持的 Profiler 会话操作：{operation}");
        }

        if (payloadJson is not null && Encoding.UTF8.GetByteCount(payloadJson) > MaxProfilerPayloadBytes)
        {
            return OperationFail("additions.profiler_payload_too_large", "Profiler 会话参数超出上限。");
        }

        var required = op == "backends" ? AdditionCapabilityOperations.Read : AdditionCapabilityOperations.Execute;
        var authorized = Authorize(id, AdditionCapabilityCatalog.ProfilerSession, required, out var declaration);
        if (!authorized.IsSuccess)
        {
            return OperationFail(authorized.Error!);
        }

        if (op == "start")
        {
            string? backendId = null;
            if (!string.IsNullOrWhiteSpace(payloadJson))
            {
                try
                {
                    using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
                    if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        document.RootElement.TryGetProperty("backendId", out var backendElement) &&
                        backendElement.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        backendId = backendElement.GetString();
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                    return OperationFail("profiler.payload_invalid", "实时分析请求不是有效的 JSON。");
                }
            }

            if (!AdditionCapabilityCatalog.IsProfilerBackendAllowed(declaration!, backendId))
            {
                return OperationFail(
                    "additions.capability_target_denied",
                    $"Profiler backend 未在授权目标清单中：{backendId ?? "(missing)"}");
            }
        }

        if (_gateways.Profiler is not { } gateway)
        {
            return OperationFail("additions.gateway_unavailable", "宿主未提供实时 Profiler 网关。");
        }

        var result = await gateway
            .ExecuteAsync(id, op, payloadJson, declaration!, cancellationToken)
            .ConfigureAwait(false);
        return result.IsSuccess
            ? new AdditionHostOperationResult(true, result.Value)
            : OperationFail(result.Error!);
    }

    public async Task<AdditionHostDataResult> ReadProfilerOutputAsync(
        AdditionId id,
        string? sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) ||
            sessionId.Length > 80 ||
            !sessionId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            return new AdditionHostDataResult(false, "profiler.session_invalid", "会话 ID 无效。");
        }

        if (offset < 0 || length < 1 || length > 256 * 1024)
        {
            return new AdditionHostDataResult(false, "profiler.read_invalid", "Profiler 输出分块参数无效。");
        }

        var authorized = Authorize(id, AdditionCapabilityCatalog.ProfilerSession, AdditionCapabilityOperations.Read, out _);
        if (!authorized.IsSuccess)
        {
            return Fail(authorized.Error!);
        }

        if (_gateways.Profiler is not { } gateway)
        {
            return new AdditionHostDataResult(false, "additions.gateway_unavailable", "宿主未提供实时 Profiler 网关。");
        }

        var result = await gateway
            .ReadOutputAsync(id, sessionId, offset, length, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Fail(result.Error!);
        }

        return result.Value!.Length > 256 * 1024
            ? new AdditionHostDataResult(false, "additions.data_too_large", "Profiler 输出分块超出上限。")
            : new AdditionHostDataResult(true, Content: result.Value);
    }

    public async Task<AdditionHostOperationResult> ExecuteCredentialOperationAsync(
        AdditionId id,
        string? operation,
        string? payloadJson,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(operation) ||
            operation.Length > 64 ||
            !operation.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_'))
        {
            return OperationFail("additions.credential_operation_invalid", "凭据代理操作名称无效。");
        }

        if (payloadJson is not null && Encoding.UTF8.GetByteCount(payloadJson) > MaxCredentialPayloadBytes)
        {
            return OperationFail("additions.credential_payload_too_large", "凭据代理参数超出上限。");
        }

        var authorized = Authorize(
            id,
            AdditionCapabilityCatalog.CredentialProxyRequest,
            AdditionCapabilityOperations.Execute,
            out _);
        if (!authorized.IsSuccess)
        {
            return OperationFail(authorized.Error!);
        }

        if (_gateways.Credentials is not { } gateway)
        {
            return OperationFail("additions.gateway_unavailable", "宿主未提供凭据代理网关。");
        }

        var result = await gateway.ExecuteAsync(id, operation, payloadJson, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? new AdditionHostOperationResult(true, result.Value)
            : OperationFail(result.Error!);
    }

    /// <summary>
    /// GitHub 项目操作：只开放固定仓库的账户摘要、Discussions 读取、Issue 创建/评论与作者/维护者可执行的编辑、关闭。
    /// 读写使用不同能力与操作位；令牌由宿主 GitHub 网关持有，绝不返回给扩展。
    /// </summary>
    public async Task<AdditionHostOperationResult> ExecuteGitHubOperationAsync(
        AdditionId id,
        string? operation,
        string? payloadJson,
        CancellationToken cancellationToken = default)
    {
        var op = operation?.Trim().ToLowerInvariant() ?? string.Empty;
        string capabilityId;
        AdditionCapabilityOperations required;
        switch (op)
        {
            case "account":
            case "discussions":
                capabilityId = AdditionCapabilityCatalog.GitHubAuthorizedRead;
                required = AdditionCapabilityOperations.Read;
                break;

            case "create-issue":
            case "create-comment":
                capabilityId = AdditionCapabilityCatalog.GitHubAuthorizedWrite;
                required = AdditionCapabilityOperations.Create;
                break;

            case "update-issue":
            case "close-issue":
                capabilityId = AdditionCapabilityCatalog.GitHubAuthorizedWrite;
                required = AdditionCapabilityOperations.Write;
                break;

            default:
                return OperationFail("github.unknown_operation", $"不支持的 GitHub 项目操作：{operation}");
        }

        if (payloadJson is not null && Encoding.UTF8.GetByteCount(payloadJson) > MaxGitHubPayloadBytes)
        {
            return OperationFail("additions.github_payload_too_large", "GitHub 项目操作请求超出大小上限。");
        }

        var authorized = Authorize(id, capabilityId, required, out _);
        if (!authorized.IsSuccess)
        {
            return OperationFail(authorized.Error!);
        }

        if (_gateways.GitHub is not { } gateway)
        {
            return OperationFail("additions.gateway_unavailable", "宿主未提供 GitHub 项目网关。");
        }

        var result = await gateway.ExecuteAsync(id, op, payloadJson, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? new AdditionHostOperationResult(true, result.Value)
            : OperationFail(result.Error!);
    }

    /// <summary>
    /// 分块读取实例文件片段：每次复核能力授权、路径边界、偏移与单次分块上限；
    /// 真实文件访问由实例网关经实例引擎边界执行，不向扩展返回路径。
    /// </summary>
    public async Task<AdditionHostFileSliceResult> ReadInstanceFileSliceAsync(
        AdditionId id,
        string? instanceId,
        string? relativePath,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId) ||
            !UpdatePathSafety.TryNormalizeRelativePath(relativePath, out var normalized))
        {
            return FileSliceFailure("additions.instance_path_invalid", "实例 ID 或文件相对路径无效。");
        }

        if (offset < 0 || length < 1 || length > MaxInstanceStreamChunkBytes)
        {
            return FileSliceFailure(
                "additions.instance_stream_invalid",
                $"分块读取参数无效：length 必须在 1–{MaxInstanceStreamChunkBytes} 字节之间。");
        }

        var authorized = Authorize(id, AdditionCapabilityCatalog.InstanceFilesStreamRead, AdditionCapabilityOperations.Read, out _);
        if (!authorized.IsSuccess)
        {
            return FileSliceFailure(authorized.Error!);
        }

        if (_gateways.Instances is not { } gateway)
        {
            return FileSliceFailure("additions.gateway_unavailable", "宿主未提供实例网关。");
        }

        var range = await gateway.ReadFileRangeAsync(instanceId!, normalized, offset, length, cancellationToken).ConfigureAwait(false);
        if (!range.IsSuccess)
        {
            return FileSliceFailure(range.Error!);
        }

        var value = range.Value!;
        if (value.Content.Length > MaxInstanceStreamChunkBytes)
        {
            return FileSliceFailure("additions.instance_stream_too_large", "分块内容超出单次读取上限。");
        }

        return new AdditionHostFileSliceResult(
            true,
            value.Content,
            value.TotalBytes,
            value.Offset,
            value.Offset + value.Content.Length < value.TotalBytes,
            value.ModifiedAtUtc);
    }

    /// <summary>有界列举实例目录：只返回相对路径与元数据，超过上限时显式标记录被截断。</summary>
    public async Task<AdditionHostDirectoryListResult> ListInstanceDirectoryAsync(
        AdditionId id,
        string? instanceId,
        string? relativePath,
        int maxEntries,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return DirectoryFailure("additions.instance_id_invalid", "实例 ID 无效。");
        }

        if (!TryNormalizeDirectoryPath(relativePath, out var normalized))
        {
            return DirectoryFailure("additions.instance_path_invalid", "实例目录相对路径无效或越界。");
        }

        var authorized = Authorize(id, AdditionCapabilityCatalog.InstanceFilesList, AdditionCapabilityOperations.Read, out _);
        if (!authorized.IsSuccess)
        {
            return DirectoryFailure(authorized.Error!);
        }

        if (_gateways.Instances is not { } gateway)
        {
            return DirectoryFailure("additions.gateway_unavailable", "宿主未提供实例网关。");
        }

        var listing = await gateway
            .ListDirectoryAsync(instanceId!, normalized, NormalizeEntryLimit(maxEntries), cancellationToken)
            .ConfigureAwait(false);
        if (!listing.IsSuccess)
        {
            return DirectoryFailure(listing.Error!);
        }

        var value = listing.Value!;
        var entries = value.Entries
            .Select(item => new AdditionHostDirectoryEntry(
                item.Name,
                item.RelativePath,
                item.IsDirectory,
                item.Size,
                item.ModifiedAtUtc,
                item.TypeId,
                item.IsLink))
            .ToArray();
        return new AdditionHostDirectoryListResult(true, entries, value.Truncated);
    }

    /// <summary>读取扩展隔离临时工作区的文件片段；工作区根目录与其他扩展、扩展数据目录和实例彼此隔离。</summary>
    public async Task<AdditionHostFileSliceResult> ReadTempWorkspaceFileAsync(
        AdditionId id,
        string? relativePath,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
    {
        var resolved = ResolveWorkspace(id, relativePath, AdditionCapabilityOperations.Read);
        if (!resolved.IsSuccess)
        {
            return FileSliceFailure(resolved.Error!);
        }

        if (offset < 0 || length < 0 || length > MaxReadBytes)
        {
            return FileSliceFailure("additions.workspace_slice_invalid", $"工作区读取参数无效（length 范围 0–{MaxReadBytes}）。");
        }

        var (path, _, _) = resolved.Value;
        try
        {
            if (!File.Exists(path))
            {
                return FileSliceFailure("additions.workspace_not_found", "工作区文件不存在。");
            }

            var info = new FileInfo(path);
            if (offset > info.Length)
            {
                return FileSliceFailure("additions.workspace_slice_invalid", "工作区读取偏移超出文件范围。");
            }

            var wanted = length == 0 ? MaxReadBytes : length;
            var toRead = (int)Math.Min(wanted, info.Length - offset);
            var buffer = new byte[toRead];
            var read = 0;
            if (toRead > 0)
            {
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    useAsync: true);
                stream.Seek(offset, SeekOrigin.Begin);
                while (read < toRead)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(read, toRead - read), cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }

                    read += count;
                }
            }

            var content = read == buffer.Length ? buffer : buffer[..read];
            return new AdditionHostFileSliceResult(
                true,
                content,
                info.Length,
                offset,
                offset + content.Length < info.Length,
                new DateTimeOffset(info.LastWriteTimeUtc));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return FileSliceFailure("additions.workspace_read_failed", $"读取工作区文件失败：{exception.Message}");
        }
    }

    /// <summary>写入扩展隔离临时工作区（覆盖或追加）；单次内容、单文件与工作区总量均受限。</summary>
    public async Task<AdditionHostOperationResult> WriteTempWorkspaceFileAsync(
        AdditionId id,
        string? relativePath,
        byte[] content,
        bool append = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length > MaxReadBytes)
        {
            return OperationFail("additions.workspace_content_too_large", $"单次写入上限为 {MaxReadBytes} 字节。");
        }

        var resolved = ResolveWorkspace(id, relativePath, AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create);
        if (!resolved.IsSuccess)
        {
            return OperationFail(resolved.Error!);
        }

        var (path, directory, root) = resolved.Value;
        if (Directory.Exists(path))
        {
            return OperationFail("additions.workspace_path_invalid", "目标路径是目录，不能作为文件写入。");
        }

        var existingLength = File.Exists(path) ? new FileInfo(path).Length : 0;
        var newLength = (append ? existingLength : 0) + content.Length;
        if (newLength > MaxWorkspaceFileBytes)
        {
            return OperationFail("additions.workspace_file_too_large", $"单个工作区文件上限为 {MaxWorkspaceFileBytes} 字节。");
        }

        var total = ComputeDirectoryBytes(root, path) + newLength;
        if (total > MaxWorkspaceTotalBytes)
        {
            return OperationFail("additions.workspace_quota_exceeded", $"工作区总量上限为 {MaxWorkspaceTotalBytes} 字节。");
        }

        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            if (append)
            {
                await using var stream = new FileStream(
                    path,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true);
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await File.WriteAllBytesAsync(temporary, content, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
            }

            return new AdditionHostOperationResult(true);
        }
        catch (OperationCanceledException)
        {
            TryDelete(temporary);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return OperationFail("additions.workspace_write_failed", $"写入工作区文件失败：{exception.Message}");
        }
    }

    /// <summary>删除扩展隔离临时工作区中的单个文件，并清理变空的子目录（不越过工作区根目录）。</summary>
    public Task<AdditionHostOperationResult> DeleteTempWorkspaceFileAsync(
        AdditionId id,
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        var resolved = ResolveWorkspace(id, relativePath, AdditionCapabilityOperations.Delete);
        if (!resolved.IsSuccess)
        {
            return Task.FromResult(OperationFail(resolved.Error!));
        }

        var (path, directory, root) = resolved.Value;
        try
        {
            if (Directory.Exists(path))
            {
                return Task.FromResult(OperationFail("additions.workspace_delete_denied", "只能删除工作区中的文件，不能删除目录。"));
            }

            if (!File.Exists(path))
            {
                return Task.FromResult(OperationFail("additions.workspace_not_found", "工作区文件不存在。"));
            }

            File.Delete(path);
            PruneEmptyDirectories(root, directory);
            return Task.FromResult(new AdditionHostOperationResult(true));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(OperationFail("additions.workspace_delete_failed", $"删除工作区文件失败：{exception.Message}"));
        }
    }

    /// <summary>有界列举扩展隔离临时工作区的目录子项；根目录尚不存在时返回空列表而不是错误。</summary>
    public Task<AdditionHostDirectoryListResult> ListTempWorkspaceDirectoryAsync(
        AdditionId id,
        string? relativePath,
        int maxEntries,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeDirectoryPath(relativePath, out var normalized))
        {
            return Task.FromResult(DirectoryFailure("additions.workspace_path_invalid", "工作区目录相对路径无效或越界。"));
        }

        var load = stateStore.Load();
        if (load.IsCorrupt)
        {
            return Task.FromResult(DirectoryFailure("additions.state_corrupt", "扩展状态文件损坏，拒绝资源访问。"));
        }

        var installed = load.Document.Additions.FirstOrDefault(item => item.Id == id);
        if (installed is null)
        {
            return Task.FromResult(DirectoryFailure("additions.not_installed", $"扩展 {id.Value} 未安装。"));
        }

        var authorized = capabilityManager.AuthorizeCapability(installed, AdditionCapabilityCatalog.TempWorkspaceRead, AdditionCapabilityOperations.Read);
        if (!authorized.IsSuccess)
        {
            return Task.FromResult(DirectoryFailure(authorized.Error!));
        }

        var root = Path.GetFullPath(Path.Combine(AdditionsRoot, "workspaces", id.Value));
        var directory = normalized.Length == 0
            ? root
            : Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!UpdatePathSafety.IsContainedIn(root, directory))
        {
            return Task.FromResult(DirectoryFailure("additions.workspace_path_invalid", "工作区目录越界。"));
        }

        if (!Directory.Exists(directory))
        {
            return normalized.Length == 0 || !Directory.Exists(root)
                ? Task.FromResult(new AdditionHostDirectoryListResult(true, []))
                : Task.FromResult(DirectoryFailure("additions.workspace_not_found", "工作区目录不存在。"));
        }

        var limit = NormalizeEntryLimit(maxEntries);
        var entries = new List<AdditionHostDirectoryEntry>();
        var truncated = false;
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entries.Count >= limit)
                {
                    truncated = true;
                    break;
                }

                try
                {
                    var attributes = File.GetAttributes(path);
                    var isDirectory = (attributes & FileAttributes.Directory) != 0;
                    var isLink = (attributes & FileAttributes.ReparsePoint) != 0;
                    var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                    var name = Path.GetFileName(path);
                    long? size = isDirectory ? null : new FileInfo(path).Length;
                    var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
                    var typeId = isDirectory
                        ? "inode/directory"
                        : Ecl.Minecraft.Engine.Files.FileTypeRegistry.Detect(name, ReadOnlySpan<byte>.Empty).Id;
                    entries.Add(new AdditionHostDirectoryEntry(name, relative, isDirectory, size, modified, typeId, isLink));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // 单个不可访问条目不应让整个目录列举失败。
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(DirectoryFailure("additions.workspace_list_failed", $"列举工作区目录失败：{exception.Message}"));
        }

        entries.Sort((left, right) =>
        {
            var byDirectory = right.IsDirectory.CompareTo(left.IsDirectory);
            return byDirectory != 0
                ? byDirectory
                : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        });
        return Task.FromResult(new AdditionHostDirectoryListResult(true, entries, truncated));
    }

    /// <summary>
    /// 通过宿主 Document Service 执行可编辑文档会话操作（ADR 0055 §11）。只允许写扩展自有数据目录或隔离临时工作区：
    /// 不接受绝对路径、不跨扩展操作会话、不暴露实例文件路径；实例文件写入仍必须走实例事务边界。
    /// </summary>
    public async Task<AdditionHostDocumentResult> ExecuteDocumentOperationAsync(
        AdditionId id,
        AdditionDocumentArgument? request,
        byte[]? content,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Action))
        {
            return DocumentFail("documents.action_invalid", "文档会话操作无效。");
        }

        var action = request.Action.Trim().ToLowerInvariant();
        if (action is not ("open" or "read" or "content" or "update" or "save" or "revert" or "close" or "list-recoverable" or "recover"))
        {
            return DocumentFail("documents.action_invalid", $"不支持的文档会话操作：{request.Action}");
        }

        var required = action == "open" ? AdditionCapabilityOperations.Create : AdditionCapabilityOperations.Write;
        var authorized = Authorize(id, AdditionCapabilityCatalog.DocumentEdit, required, out _);
        if (!authorized.IsSuccess)
        {
            return DocumentFail(authorized.Error!);
        }

        if (_gateways.Documents is not { } documents)
        {
            return DocumentFail("additions.gateway_unavailable", "宿主未提供文档服务。");
        }

        var owner = DocumentOwner(id);
        switch (action)
        {
            case "open":
                {
                    var scope = NormalizeDocumentScope(request.Scope);
                    if (scope is null)
                    {
                        return DocumentFail("documents.scope_invalid", "文档作用域必须是 self-data 或 workspace。");
                    }

                    if (!UpdatePathSafety.TryNormalizeRelativePath(request.RelativePath, out var relative))
                    {
                        return DocumentFail("documents.path_invalid", "文档相对路径无效或越界。");
                    }

                    var read = RequireScopeCapability(id, scope, AdditionCapabilityOperations.Read);
                    if (!read.IsSuccess)
                    {
                        return DocumentFail(read.Error!);
                    }

                    var target = ResolveDocumentPath(id, scope, relative);
                    if (!target.IsSuccess)
                    {
                        return DocumentFail(target.Error!);
                    }

                    var info = new FileInfo(target.Value!);
                    if (!info.Exists)
                    {
                        return DocumentFail("documents.not_found", "文档不存在。");
                    }

                    if (info.Length > MaxExposedDocumentBytes)
                    {
                        return DocumentFail("documents.too_large", $"扩展文档会话上限为 {MaxExposedDocumentBytes} 字节。");
                    }

                    var opened = await documents.OpenAsync(target.Value!, owner, scope, cancellationToken).ConfigureAwait(false);
                    return opened.IsSuccess ? DocumentSessionOk(opened.Value!) : DocumentFail(opened.Error!);
                }

            case "list-recoverable":
                {
                    var listed = await documents.ListRecoverableAsync(owner, cancellationToken).ConfigureAwait(false);
                    if (!listed.IsSuccess)
                    {
                        return DocumentFail(listed.Error!);
                    }

                    return new AdditionHostDocumentResult(
                        true,
                        System.Text.Json.JsonSerializer.Serialize(listed.Value!, AdditionRuntimeProtocol.JsonOptions));
                }

            case "recover":
                {
                    if (!IsSafeDocumentSessionId(request.SessionId))
                    {
                        return DocumentFail("documents.session_invalid", "会话 ID 无效。");
                    }

                    var listed = await documents.ListRecoverableAsync(owner, cancellationToken).ConfigureAwait(false);
                    if (!listed.IsSuccess)
                    {
                        return DocumentFail(listed.Error!);
                    }

                    var draft = listed.Value!.FirstOrDefault(item =>
                        string.Equals(item.SessionId, request.SessionId, StringComparison.Ordinal));
                    if (draft is null)
                    {
                        return DocumentFail("documents.recovery_missing", "找不到该文档的恢复草稿。");
                    }

                    var draftScope = NormalizeDocumentScope(draft.Scope);
                    if (draftScope is null)
                    {
                        return DocumentFail("documents.recovery_corrupt", "恢复草稿缺少有效作用域。");
                    }

                    var write = RequireScopeCapability(
                        id,
                        draftScope,
                        AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create);
                    if (!write.IsSuccess)
                    {
                        return DocumentFail(write.Error!);
                    }

                    var recovered = await documents
                        .RecoverAsync(request.SessionId!, owner, ScopeRoot(id, draftScope), cancellationToken)
                        .ConfigureAwait(false);
                    return recovered.IsSuccess ? DocumentSessionOk(recovered.Value!) : DocumentFail(recovered.Error!);
                }

            default:
                {
                    if (!IsSafeDocumentSessionId(request.SessionId))
                    {
                        return DocumentFail("documents.session_invalid", "会话 ID 无效。");
                    }

                    var current = await documents.ReadAsync(request.SessionId!, cancellationToken).ConfigureAwait(false);
                    if (!current.IsSuccess)
                    {
                        return DocumentFail(current.Error!);
                    }

                    var session = current.Value!;
                    var scope = NormalizeDocumentScope(session.Scope);
                    if (!string.Equals(session.Owner, owner, StringComparison.Ordinal) || scope is null)
                    {
                        return DocumentFail("documents.session_denied", "文档会话不属于当前扩展。");
                    }

                    switch (action)
                    {
                        case "read":
                            return DocumentSessionOk(session);

                        case "content":
                            {
                                var read = RequireScopeCapability(id, scope, AdditionCapabilityOperations.Read);
                                if (!read.IsSuccess)
                                {
                                    return DocumentFail(read.Error!);
                                }

                                if (request.Offset < 0 || request.Length < 1 || request.Length > MaxExposedDocumentBytes)
                                {
                                    return DocumentFail(
                                        "documents.slice_invalid",
                                        $"文档内容分块参数无效（length 范围 1–{MaxExposedDocumentBytes}）。");
                                }

                                var slice = await documents
                                    .ReadContentAsync(session.SessionId, request.Offset, request.Length, cancellationToken)
                                    .ConfigureAwait(false);
                                if (!slice.IsSuccess)
                                {
                                    return DocumentFail(slice.Error!);
                                }

                                var value = slice.Value!;
                                var meta = new
                                {
                                    revision = value.Revision,
                                    totalBytes = value.TotalBytes,
                                    offset = request.Offset,
                                    hasMore = request.Offset + value.Content.Length < value.TotalBytes,
                                    isDirty = value.IsDirty,
                                };
                                return new AdditionHostDocumentResult(
                                    true,
                                    System.Text.Json.JsonSerializer.Serialize(meta, AdditionRuntimeProtocol.JsonOptions),
                                    value.Content);
                            }

                        case "update":
                            {
                                var write = RequireScopeCapability(
                                    id,
                                    scope,
                                    AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create);
                                if (!write.IsSuccess)
                                {
                                    return DocumentFail(write.Error!);
                                }

                                if (content is null)
                                {
                                    return DocumentFail("documents.content_missing", "更新文档需要内容。");
                                }

                                if (content.Length > MaxExposedDocumentBytes)
                                {
                                    return DocumentFail("documents.too_large", $"扩展文档会话上限为 {MaxExposedDocumentBytes} 字节。");
                                }

                                var updated = await documents.UpdateAsync(session.SessionId, content, cancellationToken).ConfigureAwait(false);
                                return updated.IsSuccess ? DocumentSessionOk(updated.Value!) : DocumentFail(updated.Error!);
                            }

                        case "save":
                            {
                                var write = RequireScopeCapability(
                                    id,
                                    scope,
                                    AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create);
                                if (!write.IsSuccess)
                                {
                                    return DocumentFail(write.Error!);
                                }

                                var saved = await documents
                                    .SaveAsync(session.SessionId, request.ExpectedRevision, cancellationToken)
                                    .ConfigureAwait(false);
                                return saved.IsSuccess ? DocumentSessionOk(saved.Value!) : DocumentFail(saved.Error!);
                            }

                        case "revert":
                            {
                                var read = RequireScopeCapability(id, scope, AdditionCapabilityOperations.Read);
                                if (!read.IsSuccess)
                                {
                                    return DocumentFail(read.Error!);
                                }

                                var reverted = await documents.RevertAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
                                return reverted.IsSuccess ? DocumentSessionOk(reverted.Value!) : DocumentFail(reverted.Error!);
                            }

                        default:
                            {
                                var closed = await documents
                                    .CloseAsync(session.SessionId, request.DiscardChanges, cancellationToken)
                                    .ConfigureAwait(false);
                                return closed.IsSuccess
                                    ? new AdditionHostDocumentResult(true, "{}")
                                    : DocumentFail(closed.Error!);
                            }
                    }
                }
        }
    }

    /// <summary>读取当前或指定账户的只读外观摘要与皮肤 PNG；不包含任何凭据字段。</summary>
    public async Task<AdditionHostOperationResult> ReadAccountAppearanceAsync(
        AdditionId id,
        string? accountId,
        CancellationToken cancellationToken = default)
    {
        if (accountId is not null && (accountId.Length > 128 || accountId.Contains('\0')))
        {
            return OperationFail("additions.appearance_argument_invalid", "账户标识无效。");
        }

        var authorized = Authorize(id, AdditionCapabilityCatalog.AccountAppearanceRead, AdditionCapabilityOperations.Read, out _);
        if (!authorized.IsSuccess)
        {
            return OperationFail(authorized.Error!);
        }

        if (_gateways.Appearance is not { } gateway)
        {
            return OperationFail("additions.gateway_unavailable", "宿主未提供账户外观网关。");
        }

        var result = await gateway.ReadAsync(id, string.IsNullOrWhiteSpace(accountId) ? null : accountId.Trim(), cancellationToken)
            .ConfigureAwait(false);
        return result.IsSuccess
            ? new AdditionHostOperationResult(true, result.Value)
            : OperationFail(result.Error!);
    }

    private Result<InstalledAddition> Authorize(
        AdditionId id,
        string capabilityId,
        AdditionCapabilityOperations operation,
        out AdditionCapabilityDeclaration? declaration)
    {
        declaration = null;
        var load = stateStore.Load();
        if (load.IsCorrupt)
        {
            return Result<InstalledAddition>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，拒绝资源访问。",
                load.Error);
        }

        var installed = load.Document.Additions.FirstOrDefault(item => item.Id == id);
        if (installed is null)
        {
            return Result<InstalledAddition>.Fail("additions.not_installed", $"扩展 {id.Value} 未安装。");
        }

        declaration = installed.Capabilities.FirstOrDefault(item => item.Id == capabilityId);
        var authorized = capabilityManager.AuthorizeCapability(installed, capabilityId, operation);
        return authorized.IsSuccess
            ? Result<InstalledAddition>.Ok(installed)
            : Result<InstalledAddition>.Fail(authorized.Error!);
    }

    private static AdditionHttpResponse HttpFail(EclError error) =>
        new(false, 0, null, null, null, error.Code, error.Message + (string.IsNullOrWhiteSpace(error.Detail) ? string.Empty : $"：{error.Detail}"));

    private static AdditionHttpResponse HttpFail(string code, string message) =>
        new(false, 0, null, null, null, code, message);

    private static AdditionHostLogSessionResult LogSessionFailure(EclError error) =>
        new(false, error.Code, error.Message);

    private static AdditionHostLogSessionResult LogSessionFailure(string code, string message) =>
        new(false, code, message);

    private static AdditionHostOperationResult OperationFail(EclError error) =>
        new(false, null, error.Code, error.Message + (string.IsNullOrWhiteSpace(error.Detail) ? string.Empty : $"：{error.Detail}"));

    private static AdditionHostOperationResult OperationFail(string code, string message) =>
        new(false, null, code, message);

    public async Task<AdditionHostDataResult> ReadSelfDataAsync(
        AdditionId id,
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        var resolved = Resolve(id, relativePath, AdditionCapabilityOperations.Read);
        if (!resolved.IsSuccess)
        {
            return Fail(resolved.Error!);
        }

        var (path, _) = resolved.Value;
        try
        {
            if (!File.Exists(path))
            {
                return new AdditionHostDataResult(false, "additions.data_missing", "扩展数据文件不存在。");
            }

            if (new FileInfo(path).Length > MaxReadBytes)
            {
                return new AdditionHostDataResult(false, "additions.data_too_large", "扩展数据文件超出读取上限。");
            }

            var content = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return new AdditionHostDataResult(true, Content: content);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new AdditionHostDataResult(false, "additions.data_unreadable", $"读取扩展数据失败：{exception.Message}");
        }
    }

    public async Task<AdditionHostDataResult> WriteSelfDataAsync(
        AdditionId id,
        string? relativePath,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length > MaxSelfDataFileBytes)
        {
            return new AdditionHostDataResult(false, "additions.data_too_large", "扩展数据超出写入上限。");
        }

        var resolved = Resolve(id, relativePath, AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create);
        if (!resolved.IsSuccess)
        {
            return Fail(resolved.Error!);
        }

        var (path, directory) = resolved.Value;
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(temporary, content, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
            return new AdditionHostDataResult(true);
        }
        catch (OperationCanceledException)
        {
            TryDelete(temporary);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return new AdditionHostDataResult(false, "additions.data_write_failed", $"写入扩展数据失败：{exception.Message}");
        }
    }

    /// <summary>
    /// 解析扩展隔离临时工作区的文件路径：能力授权、安装记录、路径边界与目录归属均在每次调用复核。
    /// 工作区根为 additions/workspaces/&lt;addition-id&gt;/，与扩展数据目录和其他扩展隔离。
    /// </summary>
    private Result<(string Path, string Directory, string Root)> ResolveWorkspace(
        AdditionId id,
        string? relativePath,
        AdditionCapabilityOperations operation)
    {
        if (!UpdatePathSafety.TryNormalizeRelativePath(relativePath, out var normalized))
        {
            return Result<(string, string, string)>.Fail(
                "additions.workspace_path_invalid",
                "工作区文件路径无效或越界。");
        }

        var load = stateStore.Load();
        if (load.IsCorrupt)
        {
            return Result<(string, string, string)>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，拒绝资源访问。",
                load.Error);
        }

        var installed = load.Document.Additions.FirstOrDefault(item => item.Id == id);
        if (installed is null)
        {
            return Result<(string, string, string)>.Fail(
                "additions.not_installed",
                $"扩展 {id.Value} 未安装。");
        }

        var capabilityId = operation == AdditionCapabilityOperations.Read
            ? AdditionCapabilityCatalog.TempWorkspaceRead
            : AdditionCapabilityCatalog.TempWorkspaceWrite;
        var authorized = capabilityManager.AuthorizeCapability(installed, capabilityId, operation);
        if (!authorized.IsSuccess)
        {
            return Result<(string, string, string)>.Fail(authorized.Error!);
        }

        var root = Path.GetFullPath(Path.Combine(AdditionsRoot, "workspaces", id.Value));
        var path = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!UpdatePathSafety.IsContainedIn(root, path))
        {
            return Result<(string, string, string)>.Fail(
                "additions.workspace_path_invalid",
                "工作区文件路径越界。",
                normalized);
        }

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory) || !UpdatePathSafety.IsContainedIn(root, directory))
        {
            return Result<(string, string, string)>.Fail(
                "additions.workspace_path_invalid",
                "工作区文件目录越界。",
                normalized);
        }

        return Result<(string, string, string)>.Ok((path, directory, root));
    }

    private static bool TryNormalizeDirectoryPath(string? relativePath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return true;
        }

        return UpdatePathSafety.TryNormalizeRelativePath(relativePath, out normalized);
    }

    private static int NormalizeEntryLimit(int maxEntries) =>
        maxEntries <= 0 ? MaxDirectoryEntries : Math.Clamp(maxEntries, 1, MaxDirectoryEntries);

    private static long ComputeDirectoryBytes(string root, string excludePath)
    {
        if (!Directory.Exists(root))
        {
            return 0;
        }

        long total = 0;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
            };
            var fullExclude = Path.GetFullPath(excludePath);
            foreach (var file in Directory.EnumerateFiles(root, "*", options))
            {
                if (string.Equals(Path.GetFullPath(file), fullExclude, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return total;
    }

    private static void PruneEmptyDirectories(string root, string directory)
    {
        var current = directory;
        while (!string.IsNullOrEmpty(current) &&
               UpdatePathSafety.IsContainedIn(root, current) &&
               !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(current)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
                {
                    return;
                }

                Directory.Delete(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return;
            }

            current = Path.GetDirectoryName(current);
        }
    }

    private static string DocumentOwner(AdditionId id) => $"addition:{id.Value}";

    private static string? NormalizeDocumentScope(string? scope)
    {
        var normalized = scope?.Trim().ToLowerInvariant();
        return normalized is "self-data" or "workspace" ? normalized : null;
    }

    private static bool IsSafeDocumentSessionId(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) &&
        sessionId.Length <= 64 &&
        sessionId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private string ScopeRoot(AdditionId id, string scope) => scope == "workspace"
        ? Path.GetFullPath(Path.Combine(AdditionsRoot, "workspaces", id.Value))
        : Path.GetFullPath(Path.Combine(AdditionsRoot, "data", id.Value));

    private Result<string> ResolveDocumentPath(AdditionId id, string scope, string normalizedRelativePath)
    {
        var root = ScopeRoot(id, scope);
        var full = Path.GetFullPath(Path.Combine(root, normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        return UpdatePathSafety.IsContainedIn(root, full)
            ? Result<string>.Ok(full)
            : Result<string>.Fail("documents.path_invalid", "文档路径越界。");
    }

    private Result RequireScopeCapability(AdditionId id, string scope, AdditionCapabilityOperations operation)
    {
        var write = (operation & (AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create | AdditionCapabilityOperations.Delete)) != 0;
        var capabilityId = scope == "workspace"
            ? (write ? AdditionCapabilityCatalog.TempWorkspaceWrite : AdditionCapabilityCatalog.TempWorkspaceRead)
            : (write ? AdditionCapabilityCatalog.SelfDataWrite : AdditionCapabilityCatalog.SelfDataRead);
        var authorized = Authorize(id, capabilityId, operation, out _);
        return authorized.IsSuccess ? Result.Ok() : Result.Fail(authorized.Error!);
    }

    private static AdditionHostFileSliceResult FileSliceFailure(EclError error) =>
        new(false, ErrorCode: error.Code, ErrorMessage: error.Message);

    private static AdditionHostFileSliceResult FileSliceFailure(string code, string message) =>
        new(false, ErrorCode: code, ErrorMessage: message);

    private static AdditionHostDirectoryListResult DirectoryFailure(EclError error) =>
        new(false, [], ErrorCode: error.Code, ErrorMessage: error.Message);

    private static AdditionHostDirectoryListResult DirectoryFailure(string code, string message) =>
        new(false, [], ErrorCode: code, ErrorMessage: message);

    private static AdditionHostDocumentResult DocumentFail(EclError error) =>
        new(false, ErrorCode: error.Code, ErrorMessage: error.Message);

    private static AdditionHostDocumentResult DocumentFail(string code, string message) =>
        new(false, ErrorCode: code, ErrorMessage: message);

    private static AdditionHostDocumentResult DocumentSessionOk(AdditionDocumentSession session) =>
        new(true, PayloadJson: System.Text.Json.JsonSerializer.Serialize(session, AdditionRuntimeProtocol.JsonOptions));

    private Result<(string Path, string Directory)> Resolve(
        AdditionId id,
        string? relativePath,
        AdditionCapabilityOperations operation)
    {
        if (!UpdatePathSafety.TryNormalizeRelativePath(relativePath, out var normalized))
        {
            return Result<(string, string)>.Fail(
                "additions.data_path_invalid",
                "扩展数据路径无效或越界。");
        }

        var load = stateStore.Load();
        if (load.IsCorrupt)
        {
            return Result<(string, string)>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，拒绝资源访问。",
                load.Error);
        }

        var installed = load.Document.Additions.FirstOrDefault(item => item.Id == id);
        if (installed is null)
        {
            return Result<(string, string)>.Fail(
                "additions.not_installed",
                $"扩展 {id.Value} 未安装。");
        }

        var capabilityId = operation == AdditionCapabilityOperations.Read
            ? AdditionCapabilityCatalog.SelfDataRead
            : AdditionCapabilityCatalog.SelfDataWrite;
        var authorized = capabilityManager.AuthorizeCapability(installed, capabilityId, operation);
        if (!authorized.IsSuccess)
        {
            return Result<(string, string)>.Fail(authorized.Error!);
        }

        var dataRoot = Path.GetFullPath(Path.Combine(AdditionsRoot, "data", id.Value));
        var path = Path.GetFullPath(Path.Combine(dataRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!UpdatePathSafety.IsContainedIn(dataRoot, path))
        {
            return Result<(string, string)>.Fail(
                "additions.data_path_invalid",
                "扩展数据路径越界。",
                normalized);
        }

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory) || !UpdatePathSafety.IsContainedIn(dataRoot, directory))
        {
            return Result<(string, string)>.Fail(
                "additions.data_path_invalid",
                "扩展数据目录越界。",
                normalized);
        }

        return Result<(string, string)>.Ok((path, directory));
    }

    private static AdditionHostDataResult Fail(EclError error) =>
        new(false, error.Code, error.Message);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
