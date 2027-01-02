// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Ecl.Core.Privacy;
using Microsoft.Extensions.Logging;

namespace Ecl.Auth;

/// <summary>账户当前外观的基础读取状态（ADR 0070）。</summary>
public enum AccountAppearanceState
{
    Loading,
    Available,
    Unavailable,
    Failed,
}

public enum AccountAppearanceSource
{
    Offline,
    Microsoft,
    ThirdParty,
}

public enum AccountSkinModel
{
    Unknown,
    Classic,
    Slim,
}

/// <summary>
/// Core 读取当前账户外观后的受控结果。只携带本次渲染所需的皮肤 PNG 与元数据，不包含令牌或远端响应原文。
/// </summary>
public sealed record AccountAppearance
{
    public required AccountAppearanceState State { get; init; }

    public required AccountAppearanceSource Source { get; init; }

    public AccountSkinModel Model { get; init; } = AccountSkinModel.Unknown;

    public byte[]? SkinPng { get; init; }

    /// <summary>稳定的 UI 映射码；不直接作为用户文案或日志内容。</summary>
    public string? ReasonCode { get; init; }

    public static AccountAppearance Available(
        AccountAppearanceSource source,
        byte[] skinPng,
        AccountSkinModel model) => new()
        {
            State = AccountAppearanceState.Available,
            Source = source,
            SkinPng = skinPng,
            Model = model,
        };

    public static AccountAppearance Unavailable(AccountAppearanceSource source, string reasonCode) => new()
    {
        State = AccountAppearanceState.Unavailable,
        Source = source,
        ReasonCode = reasonCode,
    };

    public static AccountAppearance Failed(AccountAppearanceSource source, string reasonCode) => new()
    {
        State = AccountAppearanceState.Failed,
        Source = source,
        ReasonCode = reasonCode,
    };
}

/// <summary>
/// 读取当前账户的 2D 外观。实现复用已有账户认证上下文，不建立独立登录，也不保存第二份长期令牌。
/// 读取失败只返回状态，不影响登录、实例管理与启动（ADR 0070）。
/// </summary>
public interface IAccountAppearanceService
{
    Task<AccountAppearance> GetCurrentAsync(Account account, CancellationToken cancellationToken = default);
}

/// <summary>
/// Microsoft 与第三方 Yggdrasil 当前皮肤的只读获取器。
///
/// 安全边界：
/// - Microsoft 只使用现有账户服务刷新后的 Minecraft token 请求官方 profile，并只接受 Mojang 材质主机；
/// - 第三方 profile 与材质均来自账户已登记的认证服务器；材质主机还必须属于该服务器的 skinDomains；
/// - 不跟随重定向，响应体按类型设置上限；仅接受 64×64 或 64×32 的 PNG 皮肤；
/// - 离线账户没有上游外观服务，明确返回不可用，不伪造皮肤。
/// </summary>
public sealed class AccountAppearanceService : IAccountAppearanceService
{
    private static readonly Uri MicrosoftProfileEndpoint = new("https://api.minecraftservices.com/minecraft/profile");
    private static readonly Uri MicrosoftTextureHost = new("https://textures.minecraft.net");
    private const int MaxJsonBytes = 256 * 1024;
    private const int MaxSkinBytes = 2 * 1024 * 1024;
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    private readonly IAccountService _accounts;
    private readonly IAuthServerService _authServers;
    private readonly ILogger<AccountAppearanceService>? _logger;
    private readonly HttpClient _httpClient;
    private readonly ICrossBorderTransferPolicy? _crossBorderPolicy;

    public AccountAppearanceService(
        IAccountService accounts,
        IAuthServerService authServers,
        ILogger<AccountAppearanceService>? logger = null,
        ICrossBorderTransferPolicy? crossBorderPolicy = null)
        : this(accounts, authServers, logger, CreateDefaultHttpClient(), crossBorderPolicy)
    {
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("EnderCraftLauncher/0.9.5");
        return client;
    }

    internal AccountAppearanceService(
        IAccountService accounts,
        IAuthServerService authServers,
        ILogger<AccountAppearanceService>? logger,
        HttpClient httpClient,
        ICrossBorderTransferPolicy? crossBorderPolicy = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _authServers = authServers ?? throw new ArgumentNullException(nameof(authServers));
        _logger = logger;
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _crossBorderPolicy = crossBorderPolicy;
    }

    public async Task<AccountAppearance> GetCurrentAsync(
        Account account,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var source = SourceOf(account.Type);
        if (account.Type == AccountType.Offline)
        {
            return AccountAppearance.Unavailable(source, "appearance.offline");
        }

        try
        {
            var loaded = await _accounts.GetAccountAsync(account.Id, cancellationToken).ConfigureAwait(false);
            if (loaded is null)
            {
                return AccountAppearance.Failed(source, "appearance.account_missing");
            }

            return loaded.Type switch
            {
                AccountType.Microsoft => await ReadMicrosoftAsync(loaded, cancellationToken).ConfigureAwait(false),
                AccountType.ThirdParty => await ReadThirdPartyAsync(loaded, cancellationToken).ConfigureAwait(false),
                _ => AccountAppearance.Unavailable(source, "appearance.offline"),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger?.LogWarning("读取账户 {AccountId} 当前外观失败：{Error}", account.Id, exception.GetType().Name);
            return AccountAppearance.Failed(source, "appearance.read_failed");
        }
    }

    private async Task<AccountAppearance> ReadMicrosoftAsync(Account account, CancellationToken cancellationToken)
    {
        const AccountAppearanceSource source = AccountAppearanceSource.Microsoft;
        if (_crossBorderPolicy?.IsRestricted == true)
        {
            return AccountAppearance.Unavailable(source, "appearance.cross_border_declined");
        }

        if (string.IsNullOrWhiteSpace(account.AccessToken))
        {
            return AccountAppearance.Failed(source, "appearance.credentials_missing");
        }

        var fresh = await _accounts.EnsureFreshAsync(
                account,
                new MicrosoftAuthenticationOptions { ClientId = MicrosoftClientIdentity.DefaultClientId },
                TimeSpan.FromMinutes(5),
                cancellationToken)
            .ConfigureAwait(false);
        if (!fresh.IsSuccess || string.IsNullOrWhiteSpace(fresh.Value?.AccessToken))
        {
            return AccountAppearance.Failed(source, "appearance.credentials_missing");
        }

        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, MicrosoftProfileEndpoint);
        profileRequest.Headers.Authorization = new("Bearer", fresh.Value!.AccessToken);
        var profilePayload = await ReadResponseAsync(profileRequest, MaxJsonBytes, cancellationToken).ConfigureAwait(false);
        if (profilePayload is null)
        {
            return AccountAppearance.Failed(source, "appearance.profile_unavailable");
        }

        if (!TryReadMicrosoftSkin(profilePayload, out var skinUrl, out var model))
        {
            return AccountAppearance.Unavailable(source, "appearance.no_skin");
        }

        if (!Uri.TryCreate(skinUrl, UriKind.Absolute, out var textureUri)
            || !string.Equals(textureUri.Host, MicrosoftTextureHost.Host, StringComparison.OrdinalIgnoreCase)
            || textureUri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(textureUri.UserInfo))
        {
            return AccountAppearance.Failed(source, "appearance.texture_url_rejected");
        }

        // Mojang profile 历史上返回 http 材质地址；官方主机支持 HTTPS，升级后再请求。
        var secureTexture = new UriBuilder(textureUri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
        var texture = await DownloadTextureAsync(secureTexture, MicrosoftTextureHost.Host, cancellationToken).ConfigureAwait(false);
        return texture is null
            ? AccountAppearance.Failed(source, "appearance.texture_unavailable")
            : AccountAppearance.Available(source, texture, model);
    }

    private async Task<AccountAppearance> ReadThirdPartyAsync(Account account, CancellationToken cancellationToken)
    {
        const AccountAppearanceSource source = AccountAppearanceSource.ThirdParty;
        if (string.IsNullOrWhiteSpace(account.AuthServerId))
        {
            return AccountAppearance.Failed(source, "appearance.server_missing");
        }

        var server = await _authServers.GetAsync(account.AuthServerId, cancellationToken).ConfigureAwait(false);
        if (server is null)
        {
            return AccountAppearance.Failed(source, "appearance.server_missing");
        }

        var skinDomains = server.SkinDomains;
        if (skinDomains is null)
        {
            // 旧账户文件没有保存 skinDomains：重新读取同一认证服务器的元数据，不猜测可信主机。
            var metadata = await _authServers.ValidateAsync(server.Url, cancellationToken).ConfigureAwait(false);
            if (!metadata.IsSuccess)
            {
                return AccountAppearance.Failed(source, "appearance.server_unavailable");
            }

            skinDomains = metadata.Value!.SkinDomains;
        }

        var effectiveSkinDomains = BuildEffectiveSkinDomains(server.Url, skinDomains);

        var profileId = account.Uuid.Replace("-", string.Empty, StringComparison.Ordinal);
        if (profileId.Length == 0)
        {
            return AccountAppearance.Failed(source, "appearance.invalid_profile");
        }

        var profileUri = new Uri(
            $"{server.Url.TrimEnd('/')}/sessionserver/session/minecraft/profile/{Uri.EscapeDataString(profileId)}");
        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, profileUri);
        var profilePayload = await ReadResponseAsync(profileRequest, MaxJsonBytes, allowRedirects: true, requiredHost: null, cancellationToken).ConfigureAwait(false);
        if (profilePayload is null)
        {
            return AccountAppearance.Failed(source, "appearance.profile_unavailable");
        }

        var parsed = TryReadThirdPartySkin(profilePayload);
        if (parsed.Outcome == TextureParseOutcome.NoSkin)
        {
            return AccountAppearance.Unavailable(source, "appearance.no_skin");
        }

        if (parsed.Outcome == TextureParseOutcome.Invalid)
        {
            return AccountAppearance.Failed(source, "appearance.invalid_profile");
        }

        var candidateUrl = UpgradeThirdPartyHttpIfTrusted(parsed.Url!, effectiveSkinDomains);
        if (!TryValidateThirdPartyTextureUrl(candidateUrl, effectiveSkinDomains, out var textureUri))
        {
            return AccountAppearance.Failed(source, "appearance.texture_url_rejected");
        }

        var texture = await DownloadTextureAsync(textureUri, requiredHost: null, cancellationToken).ConfigureAwait(false);
        return texture is null
            ? AccountAppearance.Failed(source, "appearance.texture_unavailable")
            : AccountAppearance.Available(source, texture, parsed.Model);
    }

    private async Task<byte[]?> ReadResponseAsync(
        HttpRequestMessage request,
        int limit,
        CancellationToken cancellationToken) =>
        await ReadResponseAsync(request, limit, allowRedirects: true, requiredHost: null, cancellationToken).ConfigureAwait(false);

    private async Task<byte[]?> ReadResponseAsync(
        HttpRequestMessage request,
        int limit,
        bool allowRedirects,
        string? requiredHost,
        CancellationToken cancellationToken)
    {
        const int maxRedirects = 3;
        var currentUri = request.RequestUri!;
        var authorization = request.Headers.Authorization;

        for (var attempt = 0; attempt <= 1; attempt++)
        {
            try
            {
                var uri = currentUri;
                var auth = authorization;
                for (var hop = 0; hop <= maxRedirects; hop++)
                {
                    using var hopRequest = new HttpRequestMessage(HttpMethod.Get, uri);
                    if (auth is not null)
                    {
                        hopRequest.Headers.Authorization = auth;
                    }

                    using var response = await _httpClient
                        .SendAsync(hopRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);

                    if (response.IsSuccessStatusCode)
                    {
                        return await ReadBoundedAsync(response.Content, limit, cancellationToken).ConfigureAwait(false);
                    }

                    if (!allowRedirects || !IsRedirect(response.StatusCode) || hop == maxRedirects)
                    {
                        return null;
                    }

                    var location = response.Headers.Location;
                    if (location is null)
                    {
                        return null;
                    }

                    var nextUri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    if (!string.IsNullOrEmpty(nextUri.UserInfo) ||
                        (nextUri.Scheme != Uri.UriSchemeHttps &&
                         !(nextUri.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(nextUri))))
                    {
                        return null;
                    }

                    if (requiredHost is not null &&
                        !string.Equals(nextUri.Host, requiredHost, StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }

                    if (!string.Equals(nextUri.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
                    {
                        auth = null;
                    }

                    uri = nextUri;
                }

                return null;
            }
            catch (HttpRequestException) when (attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static bool IsRedirect(System.Net.HttpStatusCode statusCode) =>
        (int)statusCode is 301 or 302 or 303 or 307 or 308;

    private async Task<byte[]?> DownloadTextureAsync(Uri textureUri, string? requiredHost, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, textureUri);
        var bytes = await ReadResponseAsync(request, MaxSkinBytes, allowRedirects: true, requiredHost, cancellationToken).ConfigureAwait(false);
        return bytes is not null && IsSupportedSkinPng(bytes) ? bytes : null;
    }

    private static IReadOnlyList<string> BuildEffectiveSkinDomains(string serverUrl, IReadOnlyList<string> skinDomains)
    {
        var merged = new List<string>(skinDomains.Count + 1);
        foreach (var domain in skinDomains)
        {
            if (!string.IsNullOrWhiteSpace(domain))
            {
                merged.Add(domain);
            }
        }

        if (Uri.TryCreate(serverUrl, UriKind.Absolute, out var serverUri) &&
            !string.IsNullOrWhiteSpace(serverUri.Host) &&
            !merged.Any(domain => HostMatchesDomain(serverUri.Host, domain)))
        {
            merged.Add(serverUri.Host);
        }

        return merged;
    }

    private static string UpgradeThirdPartyHttpIfTrusted(string rawUrl, IReadOnlyList<string> skinDomains)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var candidate) ||
            candidate.Scheme != Uri.UriSchemeHttp ||
            IsLoopbackHost(candidate) ||
            !string.IsNullOrEmpty(candidate.UserInfo))
        {
            return rawUrl;
        }

        if (!skinDomains.Any(domain => HostMatchesDomain(candidate.Host, domain)))
        {
            return rawUrl;
        }

        return new UriBuilder(candidate) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri;
    }

    private static async Task<byte[]?> ReadBoundedAsync(
        HttpContent content,
        int limit,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > int.MaxValue || content.Headers.ContentLength > limit)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }

    internal static bool TryReadMicrosoftSkin(byte[] payload, out string? url, out AccountSkinModel model)
    {
        url = null;
        model = AccountSkinModel.Unknown;
        using var document = JsonDocument.Parse(payload);
        if (!document.RootElement.TryGetProperty("skins", out var skins) || skins.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var skin in skins.EnumerateArray())
        {
            if (skin.ValueKind != JsonValueKind.Object
                || !skin.TryGetProperty("url", out var urlElement)
                || urlElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var state = ReadString(skin, "state");
            if (state is not null && !string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            url = urlElement.GetString();
            model = ParseModel(ReadString(skin, "variant"));
            return !string.IsNullOrWhiteSpace(url);
        }

        return false;
    }

    internal static (TextureParseOutcome Outcome, string? Url, AccountSkinModel Model) TryReadThirdPartySkin(byte[] payload)
    {
        try
        {
            using var profile = JsonDocument.Parse(payload);
            if (profile.RootElement.ValueKind != JsonValueKind.Object
                || !profile.RootElement.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Array)
            {
                return (TextureParseOutcome.NoSkin, null, AccountSkinModel.Unknown);
            }

            foreach (var property in properties.EnumerateArray())
            {
                if (property.ValueKind != JsonValueKind.Object
                    || !string.Equals(ReadString(property, "name"), "textures", StringComparison.Ordinal)
                    || ReadString(property, "value") is not { Length: > 0 } encoded)
                {
                    continue;
                }

                byte[] decoded;
                try
                {
                    decoded = Convert.FromBase64String(encoded);
                }
                catch (FormatException)
                {
                    return (TextureParseOutcome.Invalid, null, AccountSkinModel.Unknown);
                }

                if (decoded.Length > MaxJsonBytes)
                {
                    return (TextureParseOutcome.Invalid, null, AccountSkinModel.Unknown);
                }

                using var textures = JsonDocument.Parse(decoded);
                if (textures.RootElement.ValueKind != JsonValueKind.Object
                    || !textures.RootElement.TryGetProperty("textures", out var entries)
                    || entries.ValueKind != JsonValueKind.Object)
                {
                    return (TextureParseOutcome.NoSkin, null, AccountSkinModel.Unknown);
                }

                if (!entries.TryGetProperty("SKIN", out var skin) || skin.ValueKind != JsonValueKind.Object)
                {
                    return (TextureParseOutcome.NoSkin, null, AccountSkinModel.Unknown);
                }

                var url = ReadString(skin, "url");
                if (string.IsNullOrWhiteSpace(url))
                {
                    return (TextureParseOutcome.Invalid, null, AccountSkinModel.Unknown);
                }

                var model = AccountSkinModel.Unknown;
                if (skin.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
                {
                    model = ParseModel(ReadString(metadata, "model"));
                }

                return (TextureParseOutcome.Available, url, model);
            }

            return (TextureParseOutcome.NoSkin, null, AccountSkinModel.Unknown);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            return (TextureParseOutcome.Invalid, null, AccountSkinModel.Unknown);
        }
    }

    internal static bool TryValidateThirdPartyTextureUrl(
        string rawUrl,
        IReadOnlyList<string> skinDomains,
        out Uri textureUri)
    {
        textureUri = null!;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var candidate)
            || !string.IsNullOrEmpty(candidate.UserInfo)
            || candidate.Scheme is not ("http" or "https"))
        {
            return false;
        }

        if (candidate.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(candidate))
        {
            return false;
        }

        var allowed = skinDomains.Any(domain => HostMatchesDomain(candidate.Host, domain));
        if (!allowed)
        {
            return false;
        }

        textureUri = candidate;
        return true;
    }

    private static bool HostMatchesDomain(string host, string configuredDomain)
    {
        var domain = configuredDomain.Trim().TrimStart('*').TrimStart('.').TrimEnd('.');
        var colonIndex = domain.IndexOf(':');
        if (colonIndex > 0)
        {
            domain = domain[..colonIndex];
        }

        return domain.Length > 0
               && (string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)
                   || host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLoopbackHost(Uri uri) =>
        uri.IsLoopback
        || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSupportedSkinPng(byte[] data)
    {
        if (data.Length < 33 || !data.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
        {
            return false;
        }

        if (!data.AsSpan(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }

        var width = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4));
        return width is >= 64 and <= 1024
               && width % 64 == 0
               && (height == width || height == width / 2);
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static AccountSkinModel ParseModel(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "slim" => AccountSkinModel.Slim,
        "classic" => AccountSkinModel.Classic,
        _ => AccountSkinModel.Unknown,
    };

    private static AccountAppearanceSource SourceOf(AccountType type) => type switch
    {
        AccountType.Microsoft => AccountAppearanceSource.Microsoft,
        AccountType.ThirdParty => AccountAppearanceSource.ThirdParty,
        _ => AccountAppearanceSource.Offline,
    };

    internal enum TextureParseOutcome
    {
        Available,
        NoSkin,
        Invalid,
    }
}
