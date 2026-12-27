// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Http;
using System.Text;
using System.Text.Json;
using Ecl.Auth;
using Ecl.Core;
using Ecl.Download;
using Ecl.Minecraft.Engine.Files;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.Instances;

namespace Ecl.Additions;

/// <summary>宿主代扩展发起网络请求时的可验证策略；Broker 与具体网关都会执行同一限制。</summary>
public static class AdditionNetworkPolicy
{
    public const int MaxRequestContentBytes = 64 * 1024;
    public const int MaxResponseBytes = 512 * 1024;
    public const int MaxHeaderCount = 16;
    public const int MaxHeaderValueLength = 1024;
    public const int RequestTimeoutSeconds = 15;

    public static readonly IReadOnlySet<string> AllowedMethods =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "POST" };

    public static readonly IReadOnlySet<string> AllowedRequestHeaders =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Accept",
            "Accept-Language",
            "Content-Type",
            "User-Agent",
            "Cache-Control",
            "If-None-Match",
            "If-Modified-Since",
        };

    public static bool IsAllowedHeader(string name, string value) =>
        AllowedRequestHeaders.Contains(name) &&
        value.Length <= MaxHeaderValueLength &&
        value.IndexOfAny(['\r', '\n', '\0']) < 0;
}

public sealed record AdditionHttpRequest(
    string Method,
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    byte[]? Content);

public sealed record AdditionHttpResponse(
    bool Success,
    int StatusCode,
    string? ContentType,
    byte[]? Content,
    string? Location,
    string? ErrorCode,
    string? ErrorMessage);

public interface IAdditionNetworkGateway
{
    Task<AdditionHttpResponse> SendAsync(AdditionHttpRequest request, CancellationToken cancellationToken = default);
}

public sealed record AdditionInstanceSummary(
    string Id,
    string Name,
    string GameVersion,
    string Loader,
    string? LoaderVersion);

public interface IAdditionInstanceGateway
{
    Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(CancellationToken cancellationToken = default);

    Task<Result<byte[]>> ReadFileAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default);

    Task<Result> WriteFileAsync(
        string instanceId,
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default);
}

/// <summary>Data Addition 数据读取网关：只返回经安装清单逐文件哈希校验的只读数据。</summary>
public interface IAdditionDataGateway
{
    Task<Result<byte[]>> ReadFileAsync(
        AdditionId additionId,
        string relativePath,
        CancellationToken cancellationToken = default);
}

/// <summary>受控凭据代理：只接受白名单操作并返回脱敏结果，绝不返回原始凭据。</summary>
public interface IAdditionCredentialGateway
{
    Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string operation,
        string? payloadJson,
        CancellationToken cancellationToken = default);
}

public static class AdditionCredentialOperations
{
    public const string AccountSummary = "account.summary";
}

/// <summary>隔离运行时父进程可注入的受控领域网关集合；缺失网关的能力请求一律 fail-closed。</summary>
public sealed record AdditionRuntimeGateways(
    IAdditionNetworkGateway? Network = null,
    IAdditionInstanceGateway? Instances = null,
    IAdditionCredentialGateway? Credentials = null,
    IAdditionDataGateway? Data = null);

/// <summary>
/// 使用既有下载代理配置的 HTTPS 网关。不跟随跳转（避免静默跳到未声明来源），
/// 不附带任何用户凭据；响应体与时长都有上限。
/// </summary>
public sealed class HostManagedNetworkGateway(IHttpClientProvider httpClientProvider) : IAdditionNetworkGateway
{
    public async Task<AdditionHttpResponse> SendAsync(
        AdditionHttpRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var client = httpClientProvider.CreateUpdateClient();
        using var message = new HttpRequestMessage(new HttpMethod(request.Method.ToUpperInvariant()), request.Url);
        if (request.Content is not null)
        {
            message.Content = new ByteArrayContent(request.Content);
        }

        foreach (var (name, value) in request.Headers)
        {
            if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase) && message.Content is not null)
            {
                message.Content.Headers.TryAddWithoutValidation(name, value);
            }
            else
            {
                message.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(AdditionNetworkPolicy.RequestTimeoutSeconds));
        try
        {
            using var response = await client
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > AdditionNetworkPolicy.MaxResponseBytes)
            {
                return new AdditionHttpResponse(
                    false,
                    0,
                    null,
                    null,
                    null,
                    "additions.network_response_too_large",
                    "远程响应超出大小上限。");
            }

            var content = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
            if (content is null)
            {
                return new AdditionHttpResponse(
                    false,
                    0,
                    null,
                    null,
                    null,
                    "additions.network_response_too_large",
                    "远程响应超出大小上限。");
            }

            return new AdditionHttpResponse(
                true,
                (int)response.StatusCode,
                response.Content.Headers.ContentType?.ToString(),
                content,
                response.Headers.Location?.OriginalString,
                null,
                null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AdditionHttpResponse(
                false,
                0,
                null,
                null,
                null,
                "additions.network_timeout",
                "远程请求超时。");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return new AdditionHttpResponse(
                false,
                0,
                null,
                null,
                null,
                "additions.network_request_failed",
                $"远程请求失败：{exception.Message}");
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > AdditionNetworkPolicy.MaxResponseBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }
}

/// <summary>
/// 实例访问网关：读取经实例文件引擎规范化并限制在实例目录；写入必须通过实例事务服务，
/// 由既有并发锁、快照与恢复机制负责，不直接写实例文件（ADR 0045/0047/0048/0055）。
/// </summary>
public sealed class HostManagedInstanceGateway(
    IInstanceService instances,
    InstanceFileAccessService fileAccess,
    IInstanceTransactionService transactions) : IAdditionInstanceGateway
{
    public async Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var records = await instances.GetInstancesAsync(cancellationToken).ConfigureAwait(false);
            return Result<IReadOnlyList<AdditionInstanceSummary>>.Ok(records
                .Select(record => new AdditionInstanceSummary(
                    record.Id,
                    record.Name,
                    record.GameVersion,
                    record.Loader,
                    record.LoaderVersion))
                .ToArray());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Result<IReadOnlyList<AdditionInstanceSummary>>.Fail(
                "additions.instance_list_failed",
                "读取受管理实例列表失败。",
                exception.Message);
        }
    }

    public async Task<Result<byte[]>> ReadFileAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result<byte[]>.Fail("additions.instance_id_invalid", "实例 ID 无效。");
        }

        var opened = await fileAccess.OpenAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (!opened.IsSuccess)
        {
            return Result<byte[]>.Fail(opened.Error!);
        }

        try
        {
            return await opened.Value!
                .ReadBytesAsync(relativePath, AdditionRuntimeProtocol.MaxDataBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InstancePathException exception)
        {
            return Result<byte[]>.Fail("additions.instance_path_invalid", exception.Message);
        }
    }

    public async Task<Result> WriteFileAsync(
        string instanceId,
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result.Fail("additions.instance_id_invalid", "实例 ID 无效。");
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return Result.Fail("additions.instance_path_invalid", "实例文件相对路径不能为空。");
        }

        if (content.Length > AdditionRuntimeProtocol.MaxDataBytes)
        {
            return Result.Fail("additions.instance_content_too_large", "实例文件内容超出写入上限。");
        }

        var plan = new InstanceChangePlan(
            [InstanceChangeOperation.WriteBytes(relativePath, content)],
            "Addition 受控写入");
        var result = await transactions.ExecuteAsync(instanceId, plan, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? Result.Ok()
            : Result.Fail(result.Error!.Code, result.Error.Message, result.Error.Detail);
    }
}

/// <summary>
/// 受控凭据代理的 Phase 0 实现：只支持脱敏的当前账户摘要；不提供任何返回 Access Token、
/// Refresh Token、Client Token 或密码的方法。后续认证操作必须各自定义白名单与最小权限。
/// </summary>
public sealed class HostManagedCredentialGateway(IAccountService accounts) : IAdditionCredentialGateway
{
    public async Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string operation,
        string? payloadJson,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(operation, AdditionCredentialOperations.AccountSummary, StringComparison.Ordinal))
        {
            return Result<string>.Fail(
                "additions.credential_operation_denied",
                $"凭据代理不支持操作：{operation}");
        }

        if (!string.IsNullOrWhiteSpace(payloadJson) &&
            !string.Equals(payloadJson.Trim(), "{}", StringComparison.Ordinal))
        {
            return Result<string>.Fail(
                "additions.credential_payload_invalid",
                "该凭据代理操作不接受参数。");
        }

        try
        {
            var account = await accounts.GetDefaultAccountAsync(cancellationToken).ConfigureAwait(false);
            if (account is null)
            {
                return Result<string>.Fail("additions.credential_no_account", "当前没有默认账户。");
            }

            // 只显式序列化脱敏字段；即使 Account 记录携带临时令牌，也绝不进入结果。
            var sanitized = JsonSerializer.Serialize(new
            {
                id = account.Id,
                name = account.Name,
                type = account.Type.ToString(),
                uuid = account.Uuid,
            });
            return Result<string>.Ok(sanitized);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Result<string>.Fail("additions.credential_proxy_failed", "凭据代理操作失败。", exception.Message);
        }
    }
}
