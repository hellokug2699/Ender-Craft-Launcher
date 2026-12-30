// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text;
using Ecl.Core.Auth;

namespace Ecl.Minecraft.GitHub;

/// <summary>
/// GitHub 账户授权浏览器返回页辅助入口：与 Microsoft 正版登录共用
/// <see cref="OAuthCallbackPageRenderer"/>，保持完全一致的 ECL 视觉风格、
/// 深浅色主题跟随/手动切换、主题与连接诊断抽屉以及严格安全响应头。
/// </summary>
public static class GitHubOAuthCallbackPage
{
    public static string RenderSuccess(string loopbackHost = "localhost", DateTimeOffset? timestampUtc = null) =>
        OAuthCallbackPageRenderer.Render(new OAuthCallbackPageModel(
            OAuthCallbackProvider.GitHub,
            OAuthCallbackStatus.Success,
            200,
            LoopbackHost: loopbackHost,
            TimestampUtc: timestampUtc));

    public static string RenderError(
        string? errorCode,
        string? errorDescription = null,
        string loopbackHost = "localhost",
        DateTimeOffset? timestampUtc = null) =>
        OAuthCallbackPageRenderer.Render(new OAuthCallbackPageModel(
            OAuthCallbackProvider.GitHub,
            OAuthCallbackStatus.AuthError,
            200,
            ErrorCode: errorCode,
            ErrorDescription: errorDescription,
            LoopbackHost: loopbackHost,
            TimestampUtc: timestampUtc));

    public static string RenderInvalidRequest(string loopbackHost = "localhost", DateTimeOffset? timestampUtc = null) =>
        OAuthCallbackPageRenderer.Render(new OAuthCallbackPageModel(
            OAuthCallbackProvider.GitHub,
            OAuthCallbackStatus.InvalidRequest,
            400,
            LoopbackHost: loopbackHost,
            TimestampUtc: timestampUtc));

    public static async Task WriteLoopbackResponseAsync(
        HttpListenerResponse response,
        OAuthCallbackStatus status,
        int httpStatusCode,
        string? errorCode = null,
        string? errorDescription = null,
        string loopbackHost = "localhost")
    {
        ArgumentNullException.ThrowIfNull(response);
        var model = new OAuthCallbackPageModel(
            OAuthCallbackProvider.GitHub,
            status,
            httpStatusCode,
            ErrorCode: errorCode,
            ErrorDescription: errorDescription,
            LoopbackHost: loopbackHost);
        var bytes = Encoding.UTF8.GetBytes(OAuthCallbackPageRenderer.Render(model));
        response.StatusCode = httpStatusCode;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        response.Headers["Pragma"] = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Content-Security-Policy"] = OAuthCallbackPageRenderer.ContentSecurityPolicy;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }
}
