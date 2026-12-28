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
