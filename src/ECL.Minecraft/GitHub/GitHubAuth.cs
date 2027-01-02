// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Privacy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.Minecraft.GitHub;

/// <summary>
/// GitHub App 用户访问凭据。令牌与刷新令牌只能保存在受保护存储中，不得进入日志、普通配置或诊断附件。
/// </summary>
public sealed record GitHubStoredCredential(
    string AccessToken,
    string? RefreshToken = null,
    DateTimeOffset? AccessTokenExpiresAtUtc = null,
    DateTimeOffset? RefreshTokenExpiresAtUtc = null,
    string TokenType = "bearer");

/// <summary>GitHub App 凭据的受保护存储边界（生产实现使用 Windows DPAPI CurrentUser 范围）。</summary>
public interface IGitHubCredentialStore
{
    bool IsSupported { get; }

    Task<Result<GitHubStoredCredential?>> ReadAsync(CancellationToken cancellationToken = default);

    Task<Result> WriteAsync(GitHubStoredCredential credential, CancellationToken cancellationToken = default);

    Task<Result> ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Windows DPAPI（<c>CurrentUser</c>）保护的 GitHub App 凭据存储：
/// 密文写入 <c>config/github-app-credentials.dat</c>，原文只存在于内存；读取失败如实报错，不当作“未连接”。
/// 非 Windows 平台不支持，写入/读取返回显式错误。
/// </summary>
public sealed class WindowsDpapiGitHubCredentialStore : IGitHubCredentialStore
{
    private const string FileName = "github-app-credentials.dat";

    private static readonly byte[] Entropy = SHA256.HashData(
        Encoding.UTF8.GetBytes("EnderCraftLauncher.GitHubAppCredentials.v1"));

    private readonly string _path;
    private readonly ILogger<WindowsDpapiGitHubCredentialStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WindowsDpapiGitHubCredentialStore(
        IAppPaths paths,
        ILogger<WindowsDpapiGitHubCredentialStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _path = Path.Combine(paths.ConfigDirectory, FileName);
        _logger = logger ?? NullLogger<WindowsDpapiGitHubCredentialStore>.Instance;
    }

    public bool IsSupported => OperatingSystem.IsWindows();

    public async Task<Result<GitHubStoredCredential?>> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return Result<GitHubStoredCredential?>.Fail(
                "github.credentials_unsupported",
                "当前平台不支持受保护的 GitHub 凭据存储。");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                return Result<GitHubStoredCredential?>.Ok(null);
            }

            try
            {
                var encrypted = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
                var payload = Unprotect(encrypted);
                try
                {
                    var document = JsonSerializer.Deserialize<StoredCredentialDocument>(payload, EclJson.Default);
                    if (document is null || string.IsNullOrWhiteSpace(document.AccessToken))
                    {
                        return Result<GitHubStoredCredential?>.Fail(
                            "github.credentials_corrupt",
                            "受保护的 GitHub 凭据内容无效。");
                    }

                    return Result<GitHubStoredCredential?>.Ok(new GitHubStoredCredential(
                        document.AccessToken,
                        string.IsNullOrWhiteSpace(document.RefreshToken) ? null : document.RefreshToken,
                        document.AccessTokenExpiresAtUtc,
                        document.RefreshTokenExpiresAtUtc,
                        string.IsNullOrWhiteSpace(document.TokenType) ? "bearer" : document.TokenType));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(payload);
                }
            }
            catch (Exception exception) when (exception is
                CryptographicException or JsonException or IOException or UnauthorizedAccessException or Win32Exception)
            {
                _logger.LogWarning(exception, "读取受保护的 GitHub 凭据失败；不把损坏的存储当作空存储。");
                return Result<GitHubStoredCredential?>.Fail(
                    "github.credentials_read_failed",
                    "无法读取受保护的 GitHub 凭据。",
                    exception.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result> WriteAsync(GitHubStoredCredential credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (!IsSupported)
        {
            return Result.Fail("github.credentials_unsupported", "当前平台不支持受保护的 GitHub 凭据存储。");
        }

        if (string.IsNullOrWhiteSpace(credential.AccessToken))
        {
            return Result.Fail("github.credentials_invalid", "GitHub 访问令牌不能为空。");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var document = new StoredCredentialDocument
                {
                    AccessToken = credential.AccessToken,
                    RefreshToken = credential.RefreshToken,
                    AccessTokenExpiresAtUtc = credential.AccessTokenExpiresAtUtc,
                    RefreshTokenExpiresAtUtc = credential.RefreshTokenExpiresAtUtc,
                    TokenType = credential.TokenType,
                };
                var payload = JsonSerializer.SerializeToUtf8Bytes(document, EclJson.Default);
                var encrypted = Protect(payload);
                var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporary, encrypted, cancellationToken).ConfigureAwait(false);
                    File.Move(temporary, _path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporary))
                    {
                        File.Delete(temporary);
                    }
                }

                return Result.Ok();
            }
            catch (Exception exception) when (exception is
                CryptographicException or IOException or UnauthorizedAccessException or Win32Exception)
            {
                _logger.LogWarning(exception, "保存受保护的 GitHub 凭据失败。");
                return Result.Fail("github.credentials_save_failed", "无法保存受保护的 GitHub 凭据。", exception.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result> ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsSupported)
            {
                return Result.Fail("github.credentials_unsupported", "当前平台不支持受保护的 GitHub 凭据存储。");
            }

            try
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }

                return Result.Ok();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Result.Fail("github.credentials_clear_failed", "清除受保护的 GitHub 凭据失败。", exception.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static byte[] Protect(byte[] payload) => CryptProtectData(payload, Entropy);

    private static byte[] Unprotect(byte[] payload) => CryptUnprotectData(payload, Entropy);

    private static byte[] CryptProtectData(byte[] payload, byte[] entropy)
    {
        var input = CreateBlob(payload);
        var optionalEntropy = CreateBlob(entropy);
        try
        {
            if (!CryptProtectData(ref input, "ECL GitHub App credentials", ref optionalEntropy, IntPtr.Zero, IntPtr.Zero, 0, out var output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return CopyAndFree(output);
        }
        finally
        {
            FreeBlob(ref input);
            FreeBlob(ref optionalEntropy);
        }
    }

    private static byte[] CryptUnprotectData(byte[] payload, byte[] entropy)
    {
        var input = CreateBlob(payload);
        var optionalEntropy = CreateBlob(entropy);
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref optionalEntropy, IntPtr.Zero, IntPtr.Zero, 0, out var output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return CopyAndFree(output);
        }
        finally
        {
            FreeBlob(ref input);
            FreeBlob(ref optionalEntropy);
        }
    }

    private static DATA_BLOB CreateBlob(byte[] value)
    {
        var pointer = Marshal.AllocHGlobal(Math.Max(1, value.Length));
        if (value.Length > 0)
        {
            Marshal.Copy(value, 0, pointer, value.Length);
        }

        return new DATA_BLOB { cbData = value.Length, pbData = pointer };
    }

    private static byte[] CopyAndFree(DATA_BLOB blob)
    {
        try
        {
            var value = new byte[blob.cbData];
            Marshal.Copy(blob.pbData, value, 0, value.Length);
            return value;
        }
        finally
        {
            LocalFree(blob.pbData);
        }
    }

    private static void FreeBlob(ref DATA_BLOB blob)
    {
        if (blob.pbData == IntPtr.Zero)
        {
            return;
        }

        if (blob.cbData > 0)
        {
            var zero = new byte[blob.cbData];
            Marshal.Copy(zero, 0, blob.pbData, zero.Length);
        }

        Marshal.FreeHGlobal(blob.pbData);
        blob.pbData = IntPtr.Zero;
        blob.cbData = 0;
    }

    private sealed class StoredCredentialDocument
    {
        public string AccessToken { get; set; } = string.Empty;

        public string? RefreshToken { get; set; }

        public DateTimeOffset? AccessTokenExpiresAtUtc { get; set; }

        public DateTimeOffset? RefreshTokenExpiresAtUtc { get; set; }

        public string? TokenType { get; set; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

/// <summary>GitHub App 设备授权流程的公开状态；不包含设备码或用户访问令牌。</summary>
public sealed record GitHubDeviceAuthorization(
    string UserCode,
    string VerificationUri,
    int ExpiresInSeconds,
    int IntervalSeconds,
    DateTimeOffset ExpiresAtUtc);

public enum GitHubAuthorizationPollStatus
{
    Pending,
    SlowDown,
    Expired,
    Denied,
    Connected,
    Failed,
}

public sealed record GitHubAuthorizationPollResult(
    GitHubAuthorizationPollStatus Status,
    int? RetryAfterSeconds = null,
    string? Message = null);

/// <summary>宿主 GitHub App 授权服务的公开边界；令牌永远不通过此接口返回给 UI 或 Addition。</summary>
public interface IGitHubAuthService
{
    bool IsSupported { get; }

    string ClientId { get; }

    Task<Result<GitHubDeviceAuthorization>> StartDeviceAuthorizationAsync(CancellationToken cancellationToken = default);

    Task<Result<GitHubAuthorizationPollResult>> PollAuthorizationAsync(CancellationToken cancellationToken = default);

    Task<Result<bool>> IsConnectedAsync(CancellationToken cancellationToken = default);

    Task<Result> SignOutAsync(CancellationToken cancellationToken = default);

    /// <summary>返回当前有效的访问令牌；供宿主 GitHubApiClient 使用，不得暴露给 Addition 或 UI。</summary>
    Task<string?> GetValidAccessTokenAsync(CancellationToken cancellationToken = default);
}

/// <summary>GitHub App 设备流程 OAuth 端点（固定主机，不跟随跳转、不记录令牌）。</summary>
public static class GitHubAppDefaults
{
    public const string ClientId = "Iv23liNYkfytw9kJmxuR";
    public const string DeviceCodeEndpoint = "https://github.com/login/device/code";
    public const string AccessTokenEndpoint = "https://github.com/login/oauth/access_token";
    public const string DeviceFlowGrantType = "urn:ietf:params:oauth:grant-type:device_code";
    public const string OfflineAccessScope = "offline_access";
}

/// <summary>
/// GitHub App 设备流授权与令牌刷新服务（ADR 0049 §2/§9）。
/// - 设备码/用户码只保存在宿主内存；
/// - 用户访问令牌与刷新令牌写入 <see cref="IGitHubCredentialStore"/>（DPAPI），绝不写日志、不返回给 UI/Addition；
/// - 访问令牌临近过期（2 分钟内）时用刷新令牌续期，续期失败时清除失效凭据并回到“未授权”。
/// </summary>
public sealed class GitHubAppAuthService : IGitHubAuthService, IDisposable
{
    public const int MaxPollIntervalSeconds = 60;

    private static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(2);

    private readonly IGitHubCredentialStore _credentials;
    private readonly ILogger<GitHubAppAuthService> _logger;
    private readonly HttpClient _http;
    private readonly string _clientId;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ICrossBorderTransferPolicy? _crossBorderPolicy;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PendingDeviceFlow? _pending;

    public GitHubAppAuthService(
        IGitHubCredentialStore credentials,
        ILogger<GitHubAppAuthService>? logger = null,
        string? clientId = null,
        HttpMessageHandler? messageHandler = null,
        Func<DateTimeOffset>? utcNow = null,
        ICrossBorderTransferPolicy? crossBorderPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        _credentials = credentials;
        _logger = logger ?? NullLogger<GitHubAppAuthService>.Instance;
        _clientId = string.IsNullOrWhiteSpace(clientId) ? GitHubAppDefaults.ClientId : clientId.Trim();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _crossBorderPolicy = crossBorderPolicy;
        var handler = messageHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ECL-GitHubAuth/1.0");
    }

    public bool IsSupported => _credentials.IsSupported && IsValidClientId(_clientId);

    public string ClientId => _clientId;

    public async Task<Result<GitHubDeviceAuthorization>> StartDeviceAuthorizationAsync(
        CancellationToken cancellationToken = default)
    {
        if (_crossBorderPolicy?.IsRestricted == true)
        {
            return Result<GitHubDeviceAuthorization>.Fail(
                CrossBorderErrors.DeclinedCode,
                CrossBorderErrors.DeclinedMessage);
        }

        if (!_credentials.IsSupported)
        {
            return Result<GitHubDeviceAuthorization>.Fail(
                "github.auth_store_unsupported",
                "当前平台不支持受保护的 GitHub 凭据存储，无法连接 GitHub。");
        }

        if (!IsValidClientId(_clientId))
        {
            return Result<GitHubDeviceAuthorization>.Fail("github.auth_client_invalid", "GitHub App Client ID 无效。");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var url = $"{GitHubAppDefaults.DeviceCodeEndpoint}?client_id={Uri.EscapeDataString(_clientId)}&scope={Uri.EscapeDataString(GitHubAppDefaults.OfflineAccessScope)}";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                return Result<GitHubDeviceAuthorization>.Fail(response.Error!);
            }

            try
            {
                using var document = JsonDocument.Parse(response.Value!);
                var root = document.RootElement;
                var apiError = ReadString(root, "error");
                if (!string.IsNullOrWhiteSpace(apiError))
                {
                    return Result<GitHubDeviceAuthorization>.Fail(DeviceFlowError(apiError));
                }

                var deviceCode = ReadString(root, "device_code");
                var userCode = ReadString(root, "user_code");
                var verificationUri = ReadString(root, "verification_uri");
                if (string.IsNullOrWhiteSpace(deviceCode) ||
                    string.IsNullOrWhiteSpace(userCode) ||
                    !Uri.TryCreate(verificationUri, UriKind.Absolute, out var verification) ||
                    !string.Equals(verification.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(verification.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                {
                    return Result<GitHubDeviceAuthorization>.Fail(
                        "github.auth_invalid_response",
                        "GitHub 设备授权响应无效。");
                }

                var expiresIn = Math.Clamp(ReadInt(root, "expires_in") ?? 900, 60, 3600);
                var interval = Math.Clamp(ReadInt(root, "interval") ?? 5, 1, MaxPollIntervalSeconds);
                var now = _utcNow();
                _pending = new PendingDeviceFlow(deviceCode, verificationUri!, now.AddSeconds(expiresIn), interval);
                return Result<GitHubDeviceAuthorization>.Ok(new GitHubDeviceAuthorization(
                    userCode,
                    verificationUri!,
                    expiresIn,
                    interval,
                    _pending.ExpiresAtUtc));
            }
            catch (JsonException exception)
            {
                return Result<GitHubDeviceAuthorization>.Fail(
                    "github.auth_invalid_response",
                    "GitHub 设备授权响应无法解析。",
                    exception.Message);
            }
        }
        catch (HttpRequestException exception)
        {
            return Result<GitHubDeviceAuthorization>.Fail("github.unavailable", "无法连接 GitHub 授权服务。", exception.Message);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<GitHubDeviceAuthorization>.Fail("github.timeout", "GitHub 授权服务请求超时。");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result<GitHubAuthorizationPollResult>> PollAuthorizationAsync(
        CancellationToken cancellationToken = default)
    {
        if (_crossBorderPolicy?.IsRestricted == true)
        {
            return Result<GitHubAuthorizationPollResult>.Fail(
                CrossBorderErrors.DeclinedCode,
                CrossBorderErrors.DeclinedMessage);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_pending is not { } pending)
            {
                return Result<GitHubAuthorizationPollResult>.Fail(
                    "github.auth_not_started",
                    "尚未开始 GitHub 设备授权，请先点击“连接 GitHub”。");
            }

            var now = _utcNow();
            if (now >= pending.ExpiresAtUtc)
            {
                _pending = null;
                return Result<GitHubAuthorizationPollResult>.Ok(new GitHubAuthorizationPollResult(
                    GitHubAuthorizationPollStatus.Expired,
                    Message: "GitHub 设备授权码已过期，请重新开始授权。"));
            }

            if (pending.LastPollAtUtc is { } last && now - last < TimeSpan.FromSeconds(pending.IntervalSeconds))
            {
                var wait = (int)Math.Ceiling((TimeSpan.FromSeconds(pending.IntervalSeconds) - (now - last)).TotalSeconds);
                return Result<GitHubAuthorizationPollResult>.Ok(new GitHubAuthorizationPollResult(
                    GitHubAuthorizationPollStatus.Pending,
                    Math.Max(1, wait),
                    "请先在 GitHub 页面完成授权，然后等待提示后再次检查。"));
            }

            _pending = pending with { LastPollAtUtc = now };
            var url = $"{GitHubAppDefaults.AccessTokenEndpoint}?client_id={Uri.EscapeDataString(_clientId)}"
                + $"&device_code={Uri.EscapeDataString(pending.DeviceCode)}"
                + $"&grant_type={Uri.EscapeDataString(GitHubAppDefaults.DeviceFlowGrantType)}";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                return Result<GitHubAuthorizationPollResult>.Fail(response.Error!);
            }

            try
            {
                using var document = JsonDocument.Parse(response.Value!);
                var root = document.RootElement;
                var apiError = ReadString(root, "error");
                if (!string.IsNullOrWhiteSpace(apiError))
                {
                    return await HandlePollErrorAsync(pending, apiError, root, now).ConfigureAwait(false);
                }

                var accessToken = ReadString(root, "access_token");
                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    _pending = null;
                    return Result<GitHubAuthorizationPollResult>.Ok(new GitHubAuthorizationPollResult(
                        GitHubAuthorizationPollStatus.Failed,
                        Message: "GitHub 授权响应缺少访问令牌。"));
                }

                var credential = BuildCredential(root, accessToken!, now);
                var saved = await _credentials.WriteAsync(credential, cancellationToken).ConfigureAwait(false);
                if (!saved.IsSuccess)
                {
                    _pending = null;
                    return Result<GitHubAuthorizationPollResult>.Fail(saved.Error!);
                }

                _pending = null;
                _logger.LogInformation("GitHub 用户授权完成，凭据已写入受保护存储。");
                return Result<GitHubAuthorizationPollResult>.Ok(new GitHubAuthorizationPollResult(
                    GitHubAuthorizationPollStatus.Connected));
            }
            catch (JsonException exception)
            {
                return Result<GitHubAuthorizationPollResult>.Fail(
                    "github.auth_invalid_response",
                    "GitHub 授权响应无法解析。",
                    exception.Message);
            }
        }
        catch (HttpRequestException exception)
        {
            return Result<GitHubAuthorizationPollResult>.Fail("github.unavailable", "无法连接 GitHub 授权服务。", exception.Message);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<GitHubAuthorizationPollResult>.Fail("github.timeout", "GitHub 授权服务请求超时。");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result<bool>> IsConnectedAsync(CancellationToken cancellationToken = default)
    {
        var token = await GetValidAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        return Result<bool>.Ok(!string.IsNullOrWhiteSpace(token));
    }

    public async Task<Result> SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _pending = null;
            return await _credentials.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetValidAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        if (_crossBorderPolicy?.IsRestricted == true)
        {
            return null;
        }

        var loaded = await _credentials.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!loaded.IsSuccess)
        {
            _logger.LogWarning("读取 GitHub 凭据失败：{Code}", loaded.Error?.Code);
            return null;
        }

        var credential = loaded.Value;
        if (credential is null || string.IsNullOrWhiteSpace(credential.AccessToken))
        {
            return null;
        }

        var now = _utcNow();
        if (credential.AccessTokenExpiresAtUtc is not { } expiresAt || now < expiresAt - RefreshSkew)
        {
            return credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(credential.RefreshToken) ||
            credential.RefreshTokenExpiresAtUtc is { } refreshExpiresAt && now >= refreshExpiresAt)
        {
            return now < expiresAt ? credential.AccessToken : null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 另一个调用可能已经完成刷新，重新读取后再决定。
            var reloaded = await _credentials.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!reloaded.IsSuccess || reloaded.Value is null)
            {
                return null;
            }

            var latest = reloaded.Value;
            if (latest.AccessTokenExpiresAtUtc is not { } latestExpires || _utcNow() < latestExpires - RefreshSkew)
            {
                return latest.AccessToken;
            }

            if (string.IsNullOrWhiteSpace(latest.RefreshToken))
            {
                return _utcNow() < latestExpires ? latest.AccessToken : null;
            }

            return await RefreshLockedAsync(latest, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> RefreshLockedAsync(
        GitHubStoredCredential credential,
        CancellationToken cancellationToken)
    {
        var now = _utcNow();
        try
        {
            var url = $"{GitHubAppDefaults.AccessTokenEndpoint}?client_id={Uri.EscapeDataString(_clientId)}"
                + "&grant_type=refresh_token"
                + $"&refresh_token={Uri.EscapeDataString(credential.RefreshToken!)}";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                return credential.AccessTokenExpiresAtUtc is { } expires && now < expires
                    ? credential.AccessToken
                    : null;
            }

            using var document = JsonDocument.Parse(response.Value!);
            var root = document.RootElement;
            var apiError = ReadString(root, "error");
            if (!string.IsNullOrWhiteSpace(apiError))
            {
                if (apiError is "invalid_grant" or "bad_refresh_token" or "access_denied")
                {
                    _logger.LogInformation("GitHub 刷新令牌已失效，清除本地凭据并需要重新授权。");
                    await _credentials.ClearAsync(cancellationToken).ConfigureAwait(false);
                    return null;
                }

                return credential.AccessTokenExpiresAtUtc is { } stillValid && now < stillValid
                    ? credential.AccessToken
                    : null;
            }

            var accessToken = ReadString(root, "access_token");
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return null;
            }

            var refreshed = BuildCredential(root, accessToken!, now, credential.RefreshToken);
            var saved = await _credentials.WriteAsync(refreshed, cancellationToken).ConfigureAwait(false);
            if (!saved.IsSuccess)
            {
                _logger.LogWarning("保存刷新后的 GitHub 凭据失败：{Code}", saved.Error?.Code);
                return null;
            }

            return refreshed.AccessToken;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning("刷新 GitHub 访问令牌失败：{Type}", exception.GetType().Name);
            return credential.AccessTokenExpiresAtUtc is { } expires && now < expires
                ? credential.AccessToken
                : null;
        }
    }

    private async Task<Result<GitHubAuthorizationPollResult>> HandlePollErrorAsync(
        PendingDeviceFlow pending,
        string apiError,
        JsonElement root,
        DateTimeOffset now)
    {
        switch (apiError)
        {
            case "authorization_pending":
                return Result<GitHubAuthorizationPollResult>.Ok(new GitHubAuthorizationPollResult(
                    GitHubAuthorizationPollStatus.Pending,
                    pending.IntervalSeconds,
                    "等待你在 GitHub 页面输入设备码并批准授权。"));

            case "slow_down":
                var interval = Math.Clamp(ReadInt(root, "interval") ?? 5, pending.IntervalSeconds + 5, MaxPollIntervalSeconds);
                _pending = pending with { IntervalSeconds = interval };
                return Result<GitHubAuthorizationPollResult>.Ok(new GitHubAuthorizationPollResult(
                    GitHubAuthorizationPollStatus.SlowDown,
                    interval,
                    "GitHub 要求降低轮询频率；请按提示间隔后再检查。"));

            case "expired_token":
            case "bad_verification_code":
                _pending = null;
                return Result<GitHubAuthorizationPollResult>.Ok(new GitHubAuthorizationPollResult(
                    GitHubAuthorizationPollStatus.Expired,
                    Message: "GitHub 设备授权码已过期，请重新开始授权。"));

            case "access_denied":
                _pending = null;
                return Result<GitHubAuthorizationPollResult>.Ok(new GitHubAuthorizationPollResult(
                    GitHubAuthorizationPollStatus.Denied,
                    Message: "你已取消 GitHub 授权；可随时重新开始。"));

            case "device_flow_disabled":
                _pending = null;
                return Result<GitHubAuthorizationPollResult>.Fail(
                    "github.auth_device_flow_disabled",
                    "该 GitHub App 尚未启用设备流程（Device Flow）；请在 GitHub App 设置中启用后重试。");

            case "incorrect_client_credentials":
            case "incorrect_device_code":
            case "unsupported_grant_type":
                _pending = null;
                return Result<GitHubAuthorizationPollResult>.Fail(
                    "github.auth_failed",
                    $"GitHub 拒绝了授权请求（{apiError}），请重新开始或检查 GitHub App 配置。");

            default:
                _pending = null;
                return Result<GitHubAuthorizationPollResult>.Fail(
                    "github.auth_failed",
                    $"GitHub 授权失败（{Truncate(apiError, 64)}）。");
        }
    }

    private static GitHubStoredCredential BuildCredential(
        JsonElement root,
        string accessToken,
        DateTimeOffset now,
        string? fallbackRefreshToken = null)
    {
        var refreshToken = ReadString(root, "refresh_token");
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            refreshToken = fallbackRefreshToken;
        }

        var expiresIn = ReadInt(root, "expires_in");
        var refreshExpiresIn = ReadInt(root, "refresh_token_expires_in");
        return new GitHubStoredCredential(
            accessToken,
            refreshToken,
            expiresIn is > 0 ? now.AddSeconds(expiresIn.Value) : null,
            refreshExpiresIn is > 0 && !string.IsNullOrWhiteSpace(refreshToken) ? now.AddSeconds(refreshExpiresIn.Value) : null,
            ReadString(root, "token_type") ?? "bearer");
    }

    private async Task<Result<string?>> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is < 200 or >= 300)
            {
                return Result<string?>.Fail(
                    "github.auth_failed",
                    $"GitHub 授权服务返回 HTTP {(int)response.StatusCode}。");
            }

            return Result<string?>.Ok(content);
        }
        catch (HttpRequestException exception)
        {
            return Result<string?>.Fail("github.unavailable", "无法连接 GitHub 授权服务。", exception.Message);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<string?>.Fail("github.timeout", "GitHub 授权服务请求超时。");
        }
    }

    private static EclError DeviceFlowError(string apiError) => apiError switch
    {
        "device_flow_disabled" => new EclError(
            "github.auth_device_flow_disabled",
            "该 GitHub App 尚未启用设备流程（Device Flow）；请在 GitHub App 设置中启用后重试。"),
        "unauthorized_client" => new EclError(
            "github.auth_client_invalid",
            "GitHub App 的 Client ID 无效或设备流程不可用。"),
        _ => new EclError("github.auth_failed", $"GitHub 拒绝开始设备授权（{Truncate(apiError, 64)}）。"),
    };

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static int? ReadInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt32(out var value)
            ? value
            : null;

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static bool IsValidClientId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 8 or > 128)
        {
            return false;
        }

        return value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }

    private sealed record PendingDeviceFlow(
        string DeviceCode,
        string VerificationUri,
        DateTimeOffset ExpiresAtUtc,
        int IntervalSeconds,
        DateTimeOffset? LastPollAtUtc = null);
}

/// <summary>
/// 供宿主 GitHubApiClient 使用的令牌存储适配器：返回有效访问令牌（必要时自动刷新），
/// 不向调用方暴露刷新令牌；新增/清除只能通过 <see cref="IGitHubAuthService"/> 完成。
/// </summary>
public sealed class GitHubAuthTokenStore(IGitHubAuthService auth) : IGitHubTokenStore
{
    public Task<string?> GetTokenAsync(CancellationToken cancellationToken = default) =>
        auth.GetValidAccessTokenAsync(cancellationToken);

    public Task SetTokenAsync(string token, CancellationToken cancellationToken = default) =>
        Task.FromException(new NotSupportedException("GitHub App 令牌只能通过设备授权流程写入受保护存储。"));

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        var result = await auth.SignOutAsync(cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.Error?.Message ?? "清除 GitHub 凭据失败。");
        }
    }
}
