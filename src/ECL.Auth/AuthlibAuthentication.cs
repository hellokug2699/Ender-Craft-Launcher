// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecl.Core;

namespace Ecl.Auth;

/// <summary>Yggdrasil 认证结果：令牌 + 玩家档案。令牌只留在内存与安全凭据存储中。</summary>
public sealed record AuthlibSession
{
    public required string AccessToken { get; init; }

    public required string ClientToken { get; init; }

    public required string PlayerName { get; init; }

    /// <summary>已规范化为带连字符的 UUID。</summary>
    public required string Uuid { get; init; }

    /// <summary>服务器返回的可用角色数量，用于诊断“有账号但没有角色”。</summary>
    public int AvailableProfiles { get; init; }
}

/// <summary>
/// Authlib-Injector / Yggdrasil 认证 API 客户端。
/// <para>
/// 只负责协议本身；账号持久化与凭据加密分别由 <see cref="IAccountService"/> 和
/// <see cref="ISecureCredentialStore"/> 处理。密码只在登录调用中出现，不会被保存。
/// </para>
/// </summary>
public interface IAuthlibAuthenticationService
{
    Task<Result<AuthServerMetadata>> FetchMetadataAsync(string url, CancellationToken cancellationToken = default);

    Task<Result<AuthlibSession>> AuthenticateAsync(
        AuthServer server,
        string username,
        string password,
        CancellationToken cancellationToken = default);

    /// <summary>校验现有令牌是否仍然有效。</summary>
    Task<Result<bool>> ValidateAsync(AuthServer server, string accessToken, string clientToken, CancellationToken cancellationToken = default);

    /// <summary>用现有令牌换新令牌；返回新的会话（服务器有权拒绝并要求重新登录）。</summary>
    Task<Result<AuthlibSession>> RefreshAsync(
        AuthServer server,
        string accessToken,
        string clientToken,
        CancellationToken cancellationToken = default,
        string? expectedPlayerName = null,
        string? expectedUuid = null);
}

public sealed class AuthlibAuthenticationService : IAuthlibAuthenticationService
{
    /// <summary>认证会携带密码或令牌，因此非本机地址必须使用 HTTPS。</summary>
    public const string HttpsRequiredMessage = "认证服务器地址必须是 HTTPS 绝对地址（localhost 可使用 HTTP）。";

    private readonly HttpClient _httpClient;

    public AuthlibAuthenticationService(HttpMessageHandler? handler = null)
    {
        // 认证请求绝不跟随重定向，避免密码/令牌被 307/308 转发到其它主机；同时避免默认 100s 长等待。
        _httpClient = handler is null
            ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) }
            : new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    public async Task<Result<AuthServerMetadata>> FetchMetadataAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeUrl(url, out var normalized))
        {
            return Result<AuthServerMetadata>.Fail("authserver.invalid_url", HttpsRequiredMessage);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, normalized);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return MapMetadataFailure(response);
            }

            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseMetadata(normalized, payload);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is TaskCanceledException or TimeoutException)
        {
            return Result<AuthServerMetadata>.Fail("authserver.timeout", "认证服务器没有响应（连接超时），请检查服务器状态或网络后重试。");
        }
        catch (HttpRequestException exception)
        {
            return MapNetworkException<AuthServerMetadata>(exception);
        }
        catch (JsonException)
        {
            return Result<AuthServerMetadata>.Fail("authserver.invalid_metadata", "该地址没有返回有效的 Authlib-Injector 元数据。");
        }
    }

    public async Task<Result<AuthlibSession>> AuthenticateAsync(
        AuthServer server,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return Result<AuthlibSession>.Fail("auth.thirdparty_credentials_required", "请输入用户名与密码。");
        }

        var clientToken = Guid.NewGuid().ToString("N");
        var request = new AuthenticateRequest
        {
            Username = username.Trim(),
            Password = password,
            ClientToken = clientToken,
            Agent = new AgentRequest(),
            RequestUser = false,
        };

        var result = await PostJsonAsync<AuthenticateExchange>(server, "authserver/authenticate", request, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<AuthlibSession>.Fail(result.Error!);
        }

        var exchange = result.Value!;
        var profile = exchange.SelectedProfile;
        if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
        {
            return Result<AuthlibSession>.Fail(
                "auth.thirdparty_no_profile",
                "认证成功，但该账号没有可用的 Minecraft 角色（Profile）。");
        }

        return Result<AuthlibSession>.Ok(new AuthlibSession
        {
            AccessToken = exchange.AccessToken,
            ClientToken = string.IsNullOrWhiteSpace(exchange.ClientToken) ? clientToken : exchange.ClientToken,
            PlayerName = profile.Name,
            Uuid = NormalizeUuid(profile.Id),
            AvailableProfiles = exchange.AvailableProfiles?.Count ?? 0,
        });
    }

    public async Task<Result<bool>> ValidateAsync(
        AuthServer server,
        string accessToken,
        string clientToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return Result<bool>.Ok(false);
        }

        if (!TryNormalizeUrl(server.Url, out var baseUrl))
        {
            return Result<bool>.Fail("authserver.insecure_url", HttpsRequiredMessage);
        }

        try
        {
            using var content = JsonContent.Create(new TokenRequest { AccessToken = accessToken, ClientToken = clientToken });
            using var response = await _httpClient
                .PostAsync($"{baseUrl}/authserver/validate", content, cancellationToken)
                .ConfigureAwait(false);

            // Yggdrasil 规范：204/200 表示令牌有效，403 表示无效。响应体为空，不能按 JSON 解析。
            if (response.IsSuccessStatusCode)
            {
                return Result<bool>.Ok(true);
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
            {
                return Result<bool>.Ok(false);
            }

            return Result<bool>.Fail("authserver.unreachable", $"认证服务器返回 HTTP {(int)response.StatusCode}。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is TaskCanceledException or TimeoutException)
        {
            return Result<bool>.Fail("authserver.timeout", "认证服务器没有响应（连接超时），请检查服务器状态或网络后重试。");
        }
        catch (HttpRequestException exception)
        {
            return MapNetworkException<bool>(exception);
        }
    }

    public async Task<Result<AuthlibSession>> RefreshAsync(
        AuthServer server,
        string accessToken,
        string clientToken,
        CancellationToken cancellationToken = default,
        string? expectedPlayerName = null,
        string? expectedUuid = null)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return Result<AuthlibSession>.Fail("authserver.invalid_token", "登录凭据已失效，请重新登录。");
        }

        var result = await PostJsonAsync<AuthenticateExchange>(
            server,
            "authserver/refresh",
            new RefreshRequest
            {
                AccessToken = accessToken,
                ClientToken = clientToken,
                RequestUser = true,
            },
            cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<AuthlibSession>.Fail(result.Error!);
        }

        var exchange = result.Value!;
        if (string.IsNullOrWhiteSpace(exchange.AccessToken))
        {
            return Result<AuthlibSession>.Fail(
                "auth.thirdparty_invalid_response",
                "令牌刷新响应缺少新的 access token，请重新登录。");
        }

        var profile = exchange.SelectedProfile;
        var playerName = !string.IsNullOrWhiteSpace(profile?.Name) ? profile.Name : expectedPlayerName;
        var uuid = !string.IsNullOrWhiteSpace(profile?.Id) ? NormalizeUuid(profile.Id) : expectedUuid;
        if (string.IsNullOrWhiteSpace(playerName) || string.IsNullOrWhiteSpace(uuid))
        {
            return Result<AuthlibSession>.Fail(
                "auth.thirdparty_no_profile",
                "令牌刷新响应未包含角色信息，且当前账户没有可沿用的角色身份。");
        }

        return Result<AuthlibSession>.Ok(new AuthlibSession
        {
            AccessToken = exchange.AccessToken,
            ClientToken = string.IsNullOrWhiteSpace(exchange.ClientToken)
                ? clientToken ?? string.Empty
                : exchange.ClientToken,
            PlayerName = playerName,
            Uuid = uuid,
            AvailableProfiles = exchange.AvailableProfiles?.Count ?? 0,
        });
    }

    public static Result<AuthServerMetadata> ParseMetadata(string normalizedUrl, string payload)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return Result<AuthServerMetadata>.Fail(
                "authserver.invalid_metadata",
                "该地址没有返回 Authlib-Injector 元数据，请填写认证服务器的 API 根地址。");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Result<AuthServerMetadata>.Fail("authserver.invalid_metadata", "认证服务器元数据格式不正确。");
            }

            root.TryGetProperty("meta", out var meta);
            root.TryGetProperty("skinDomains", out var skinDomains);

            if (meta.ValueKind != JsonValueKind.Object && skinDomains.ValueKind != JsonValueKind.Array)
            {
                return Result<AuthServerMetadata>.Fail(
                    "authserver.invalid_metadata",
                    "该地址不像是 Authlib-Injector 认证服务器（缺少 meta 与 skinDomains）。");
            }

            var serverName = ReadString(meta, "serverName");
            if (string.IsNullOrWhiteSpace(serverName))
            {
                serverName = new Uri(normalizedUrl).Host;
            }

            // 部分实现把注册链接与首页链接放在 meta.links。
            string? registerUrl = null;
            string? homepageUrl = null;
            if (meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("links", out var links) &&
                links.ValueKind == JsonValueKind.Object)
            {
                registerUrl = ReadString(links, "register");
                homepageUrl = ReadString(links, "homepage");
            }

            var domains = new List<string>();
            if (skinDomains.ValueKind == JsonValueKind.Array)
            {
                foreach (var domain in skinDomains.EnumerateArray())
                {
                    if (domain.ValueKind == JsonValueKind.String && domain.GetString() is { Length: > 0 } value)
                    {
                        domains.Add(value);
                    }
                }
            }

            return Result<AuthServerMetadata>.Ok(new AuthServerMetadata
            {
                Url = normalizedUrl,
                ServerName = serverName.Trim(),
                ImplementationName = ReadString(meta, "implementationName"),
                ImplementationVersion = ReadString(meta, "implementationVersion"),
                RegisterUrl = registerUrl,
                HomepageUrl = homepageUrl,
                SkinDomains = domains,
            });
        }
    }

    public static string NormalizeUuid(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 32 && value.All(Uri.IsHexDigit))
        {
            return $"{value[..8]}-{value[8..12]}-{value[12..16]}-{value[16..20]}-{value[20..]}";
        }

        return value;
    }

    public static bool TryNormalizeUrl(string? url, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            (uri.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(uri)))
        {
            return false;
        }

        normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }

    private static bool IsLoopbackHost(Uri uri) =>
        uri.IsLoopback ||
        string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private async Task<Result<T>> PostJsonAsync<T>(
        AuthServer server,
        string relativePath,
        object payload,
        CancellationToken cancellationToken,
        bool treatForbiddenAsResult = false)
    {
        if (!TryNormalizeUrl(server.Url, out var baseUrl))
        {
            return Result<T>.Fail("authserver.insecure_url", HttpsRequiredMessage);
        }

        try
        {
            using var content = JsonContent.Create(payload);
            using var response = await _httpClient
                .PostAsync($"{baseUrl}/{relativePath}", content, cancellationToken)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                var value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken).ConfigureAwait(false);
                return value is null
                    ? Result<T>.Fail("auth.thirdparty_invalid_response", "认证服务器返回了空响应。")
                    : Result<T>.Ok(value);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return MapFailure<T>(response.StatusCode, body, treatForbiddenAsResult);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is TaskCanceledException or TimeoutException)
        {
            return Result<T>.Fail("authserver.timeout", "认证服务器没有响应（连接超时），请检查服务器状态或网络后重试。");
        }
        catch (HttpRequestException exception)
        {
            return MapNetworkException<T>(exception);
        }
        catch (JsonException)
        {
            return Result<T>.Fail("auth.thirdparty_invalid_response", "认证服务器返回了无法解析的响应。");
        }
    }

    private static Result<AuthServerMetadata> MapMetadataFailure(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (status is 301 or 302 or 303 or 307 or 308)
        {
            var hint = response.Headers.TryGetValues("X-Authlib-Injector-API-Location", out var values)
                ? values.FirstOrDefault()?.Trim()
                : null;
            var message = string.IsNullOrWhiteSpace(hint)
                ? $"认证服务器返回重定向（HTTP {status}），请填写实际的 Yggdrasil API 根地址（而非皮肤站网页首页）。"
                : $"认证服务器返回重定向（HTTP {status}），检测到 API 位置头：{hint}，请填写该地址后重试。";
            return Result<AuthServerMetadata>.Fail("authserver.redirected", message);
        }

        return response.StatusCode switch
        {
            HttpStatusCode.NotFound => Result<AuthServerMetadata>.Fail(
                "authserver.invalid_metadata",
                "认证服务器地址无效（HTTP 404），请确认填写的是认证服务器的 API 根地址。"),
            HttpStatusCode.TooManyRequests => Result<AuthServerMetadata>.Fail(
                "authserver.rate_limited",
                "认证服务器请求过于频繁，已暂时限流，请稍后再试。"),
            HttpStatusCode.Forbidden => Result<AuthServerMetadata>.Fail(
                "authserver.access_denied",
                "认证服务器拒绝响应（HTTP 403，可能正在维护或受站点防护拦截）。"),
            _ when status >= 500 => Result<AuthServerMetadata>.Fail(
                "authserver.maintenance",
                $"认证服务器正在维护中或暂时不可用（HTTP {status}），请稍后再试。"),
            _ => Result<AuthServerMetadata>.Fail(
                "authserver.unreachable",
                $"认证服务器返回 HTTP {status}，请确认地址是认证服务器的 API 根地址。"),
        };
    }

    private static Result<T> MapNetworkException<T>(HttpRequestException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is System.Security.Authentication.AuthenticationException or IOException ||
                current.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("TLS", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("EOF", StringComparison.OrdinalIgnoreCase))
            {
                return Result<T>.Fail(
                    "authserver.network_unstable",
                    "与认证服务器的连接不稳定或 TLS 握手中断，请检查网络或代理后重试。");
            }
        }

        return Result<T>.Fail(
            "authserver.unreachable",
            "无法连接认证服务器（网络不可达或服务器拒绝连接），请检查地址与网络后重试。");
    }

    internal static Result<T> MapFailure<T>(HttpStatusCode statusCode, string body, bool treatForbiddenAsResult = false)
    {
        var parsedJson = false;
        string? error = null;
        string? message = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                parsedJson = true;
                error = ReadString(root, "error");
                message = ReadString(root, "errorMessage") ?? ReadString(root, "message");
            }
        }
        catch (JsonException)
        {
            // 非 JSON 错误体（如 HTML 维护页/WAF 拦截）：只保留状态码。
        }

        if (treatForbiddenAsResult &&
            (statusCode == HttpStatusCode.Forbidden ||
             (statusCode == HttpStatusCode.BadRequest && string.Equals(error, "ForbiddenOperationException", StringComparison.Ordinal))))
        {
            var tokenDetail = message ?? error ?? $"HTTP {(int)statusCode}";
            return Result<T>.Fail("authserver.invalid_token", $"认证失败：{tokenDetail}");
        }

        var numericStatus = (int)statusCode;
        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            return Result<T>.Fail("authserver.rate_limited", "登录请求过于频繁，请稍后再试。");
        }

        if (numericStatus >= 500)
        {
            return Result<T>.Fail(
                "authserver.maintenance",
                $"认证服务器正在维护中或服务异常（HTTP {numericStatus}），请稍后再试。");
        }

        if (statusCode == HttpStatusCode.NotFound)
        {
            return Result<T>.Fail(
                "authserver.invalid_url",
                "认证接口不存在（HTTP 404），请确认填写的是有效的 Yggdrasil API 根地址。");
        }

        if (statusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            if (!parsedJson)
            {
                return Result<T>.Fail(
                    "authserver.access_denied",
                    $"认证服务器拒绝响应（HTTP {numericStatus}，可能正在维护或受站点防护拦截）。");
            }

            // 不回显服务器返回的细节之外的内容：不会包含密码或令牌。
            var detail = message ?? error ?? $"HTTP {numericStatus}";
            var combined = $"{error} {message}";
            if (ContainsAny(combined, "banned", "suspended", "disabled", "blocked", "frozen", "封禁", "停用", "冻结"))
            {
                return Result<T>.Fail("auth.thirdparty_banned", $"该账户已被认证服务器封禁或停用：{detail}");
            }

            if (ContainsAny(combined, "too many", "rate limit", "try again later", "频繁"))
            {
                return Result<T>.Fail("authserver.rate_limited", $"登录尝试过于频繁，请稍后再试：{detail}");
            }

            if (ContainsAny(combined, "invalid credentials", "invalid username or password", "wrong password", "user not found", "密码错误", "用户名或密码", "邮箱或密码"))
            {
                return Result<T>.Fail("auth.thirdparty_invalid_credentials", $"用户名或密码无效（{detail}）");
            }

            return Result<T>.Fail("auth.thirdparty_rejected", $"认证失败：{detail}");
        }

        var fallbackDetail = message ?? error ?? $"HTTP {numericStatus}";
        return Result<T>.Fail("authserver.unreachable", $"认证失败：{fallbackDetail}");
    }

    private static bool ContainsAny(string text, params string[] terms)
    {
        foreach (var term in terms)
        {
            if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed record AgentRequest
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = "Minecraft";

        [JsonPropertyName("version")]
        public int Version { get; init; } = 1;
    }

    private sealed record AuthenticateRequest
    {
        [JsonPropertyName("username")]
        public required string Username { get; init; }

        [JsonPropertyName("password")]
        public required string Password { get; init; }

        [JsonPropertyName("clientToken")]
        public required string ClientToken { get; init; }

        [JsonPropertyName("agent")]
        public required AgentRequest Agent { get; init; }

        [JsonPropertyName("requestUser")]
        public bool RequestUser { get; init; }
    }

    private sealed record TokenRequest
    {
        [JsonPropertyName("accessToken")]
        public required string AccessToken { get; init; }

        [JsonPropertyName("clientToken")]
        public string? ClientToken { get; init; }
    }

    private sealed record RefreshRequest
    {
        [JsonPropertyName("accessToken")]
        public required string AccessToken { get; init; }

        [JsonPropertyName("clientToken")]
        public required string ClientToken { get; init; }

        [JsonPropertyName("requestUser")]
        public bool RequestUser { get; init; }
    }

    private sealed record AuthenticateExchange
    {
        [JsonPropertyName("accessToken")]
        public string AccessToken { get; init; } = string.Empty;

        [JsonPropertyName("clientToken")]
        public string? ClientToken { get; init; }

        [JsonPropertyName("selectedProfile")]
        public ProfilePayload? SelectedProfile { get; init; }

        [JsonPropertyName("availableProfiles")]
        public List<ProfilePayload>? AvailableProfiles { get; init; }
    }

    private sealed record ProfilePayload
    {
        [JsonPropertyName("id")]
        public string Id { get; init; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;
    }
}
