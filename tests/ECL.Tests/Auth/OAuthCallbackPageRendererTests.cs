// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core.Auth;
using Xunit;

namespace Ecl.Tests.Auth;

public sealed class OAuthCallbackPageRendererTests
{
    [Fact]
    public void MicrosoftSuccessPageIncludesEclBrandingDarkLightTokensAndThemeDiagnostics()
    {
        var html = OAuthCallbackPageRenderer.Render(new OAuthCallbackPageModel(
            OAuthCallbackProvider.Microsoft,
            OAuthCallbackStatus.Success,
            200,
            LoopbackHost: "localhost"));

        Assert.Contains("Ender Craft Launcher", html, StringComparison.Ordinal);
        Assert.Contains("Microsoft · Minecraft 正版授权", html, StringComparison.Ordinal);
        Assert.Contains("Microsoft 授权已完成，请返回 ECL", html, StringComparison.Ordinal);
        Assert.Contains("prefers-color-scheme: light", html, StringComparison.Ordinal);
        Assert.Contains("prefers-reduced-motion: reduce", html, StringComparison.Ordinal);
        Assert.Contains("data-set-theme=\"system\"", html, StringComparison.Ordinal);
        Assert.Contains("data-set-theme=\"light\"", html, StringComparison.Ordinal);
        Assert.Contains("data-set-theme=\"dark\"", html, StringComparison.Ordinal);
        Assert.Contains("连接与深浅色主题诊断", html, StringComparison.Ordinal);
        Assert.Contains("动效与无障碍诊断", html, StringComparison.Ordinal);
        Assert.Contains("#0F0E14", html, StringComparison.Ordinal);
        Assert.Contains("#F5F4F8", html, StringComparison.Ordinal);
        Assert.Contains("#A87EFF", html, StringComparison.Ordinal);
        Assert.Contains("#7046B8", html, StringComparison.Ordinal);
        Assert.DoesNotContain("不会在页面中展示", html, StringComparison.Ordinal);
        Assert.DoesNotContain("不加载任何外部", html, StringComparison.Ordinal);
    }

    [Fact]
    public void MicrosoftErrorPageEscapesUntrustedOAuthErrorFields()
    {
        var html = OAuthCallbackPageRenderer.Render(new OAuthCallbackPageModel(
            OAuthCallbackProvider.Microsoft,
            OAuthCallbackStatus.AuthError,
            200,
            ErrorCode: "access_denied",
            ErrorDescription: "<script>alert('xss')</script>",
            LoopbackHost: "127.0.0.1"));

        Assert.Contains("Microsoft · Minecraft 正版授权", html, StringComparison.Ordinal);
        Assert.Contains("你已取消本次 Microsoft 授权", html, StringComparison.Ordinal);
        Assert.Contains("access_denied", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>alert('xss')</script>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(&#39;xss&#39;)&lt;/script&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidRequestAndNotFoundPagesRenderDistinctWarningAndMutedStates()
    {
        var invalid = OAuthCallbackPageRenderer.Render(new OAuthCallbackPageModel(
            OAuthCallbackProvider.Microsoft,
            OAuthCallbackStatus.InvalidRequest,
            400,
            LoopbackHost: "localhost"));
        var notFound = OAuthCallbackPageRenderer.Render(new OAuthCallbackPageModel(
            OAuthCallbackProvider.Microsoft,
            OAuthCallbackStatus.NotFound,
            404,
            LoopbackHost: "localhost"));

        Assert.Contains("is-warning", invalid, StringComparison.Ordinal);
        Assert.Contains("HTTP 400", invalid, StringComparison.Ordinal);
        Assert.Contains("is-muted", notFound, StringComparison.Ordinal);
        Assert.Contains("HTTP 404", notFound, StringComparison.Ordinal);
    }
}
