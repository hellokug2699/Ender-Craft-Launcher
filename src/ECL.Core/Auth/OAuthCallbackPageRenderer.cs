// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;

namespace Ecl.Core.Auth;

/// <summary>浏览器 OAuth 回调页对应的身份提供方。</summary>
public enum OAuthCallbackProvider
{
    Microsoft,
    GitHub,
}

/// <summary>浏览器 OAuth 回调页的状态语义。</summary>
public enum OAuthCallbackStatus
{
    Success,
    AuthError,
    InvalidRequest,
    NotFound,
}

/// <summary>
/// 浏览器回调页渲染参数。严禁传入授权码（code）、state、访问令牌或任何凭据；
/// 仅包含面向用户的非敏感状态、标准 OAuth 错误码与本机回环诊断信息。
/// </summary>
public sealed record OAuthCallbackPageModel(
    OAuthCallbackProvider Provider,
    OAuthCallbackStatus Status,
    int HttpStatusCode,
    string? ErrorCode = null,
    string? ErrorDescription = null,
    string? LoopbackHost = null,
    DateTimeOffset? TimestampUtc = null);

/// <summary>
/// ECL 统一浏览器 OAuth 回调页渲染器（供 Microsoft 正版登录与 GitHub 账户授权共用）：
/// 100% 离线自包含单文件 HTML/CSS/SVG，与 ECL 桌面端共享同一套 Dark/Light 语义色板，
/// 支持跟随系统深浅色（<c>prefers-color-scheme</c>）、页面内实时切换与主题/连接诊断抽屉。
/// </summary>
public static class OAuthCallbackPageRenderer
{
    public const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private static readonly SearchValues<char> HtmlEscapeChars = SearchValues.Create("&<>\"'");

    public static async Task WriteLoopbackResponseAsync(
        HttpListenerResponse response,
        OAuthCallbackPageModel model)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(model);

        var bytes = Encoding.UTF8.GetBytes(Render(model));
        response.StatusCode = model.HttpStatusCode;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        response.Headers["Pragma"] = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Content-Security-Policy"] = ContentSecurityPolicy;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    public static string Render(OAuthCallbackPageModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var providerTitle = model.Provider == OAuthCallbackProvider.GitHub
            ? "GitHub 账户授权"
            : "Microsoft 正版登录";
        var providerSub = model.Provider == OAuthCallbackProvider.GitHub
            ? "GitHub · ECL 项目协作授权"
            : "Microsoft · Minecraft 正版授权";
        var providerIconSvg = model.Provider == OAuthCallbackProvider.GitHub
            ? GitHubIconSvg
            : MicrosoftIconSvg;

        var (statusClass, statusBadge, headline, detail, statusIconSvg) = ResolvePresentation(model);
        var hostDisplay = string.IsNullOrWhiteSpace(model.LoopbackHost) ? "localhost" : model.LoopbackHost.Trim();
        var timestamp = (model.TimestampUtc ?? DateTimeOffset.UtcNow).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

        var safePageTitle = EncodeHtml($"{headline} · {providerTitle} — Ender Craft Launcher");
        var safeProviderTitle = EncodeHtml(providerTitle);
        var safeProviderSub = EncodeHtml(providerSub);
        var safeStatusBadge = EncodeHtml(statusBadge);
        var safeHeadline = EncodeHtml(headline);
        var safeDetail = EncodeHtml(detail);
        var safeHost = EncodeHtml(hostDisplay);
        var safeTimestamp = EncodeHtml(timestamp);
        var safeHttpCode = EncodeHtml($"HTTP {model.HttpStatusCode}");

        var errorRowHtml = string.Empty;
        if (!string.IsNullOrWhiteSpace(model.ErrorCode))
        {
            var safeCode = EncodeHtml(Truncate(model.ErrorCode.Trim(), 80));
            errorRowHtml = $"""
                <div class="diag-row">
                  <span class="diag-key">OAuth 错误码</span>
                  <code class="diag-val diag-code">{safeCode}</code>
                </div>
""";
        }

        var errorDescHtml = string.Empty;
        if (!string.IsNullOrWhiteSpace(model.ErrorDescription))
        {
            var safeDesc = EncodeHtml(Truncate(model.ErrorDescription.Trim(), 240));
            errorDescHtml = $"""
                <div class="diag-row">
                  <span class="diag-key">返回说明</span>
                  <span class="diag-val">{safeDesc}</span>
                </div>
""";
        }

        return $$"""
<!DOCTYPE html>
<html lang="zh-CN" data-theme="system">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <meta name="color-scheme" content="dark light" />
  <title>{{safePageTitle}}</title>
  <style>
    :root {
      --bg: #0F0E14;
      --bg-glow-1: rgba(168, 126, 255, 0.16);
      --bg-glow-2: rgba(75, 218, 159, 0.08);
      --surface: #17151F;
      --surface-alt: #1C1926;
      --surface-hover: #252131;
      --border: #2B2539;
      --border-soft: #221E2E;
      --border-strong: #3B3352;
      --text: #F3F2F7;
      --text-secondary: #A6A2B5;
      --text-muted: #938EA7;
      --accent: #A87EFF;
      --accent-hover: #B08BFF;
      --accent-soft: #271E3D;
      --accent-border: #3D2C63;
      --on-accent: #0F0A1A;
      --success: #4BDA9F;
      --success-soft: rgba(75, 218, 159, 0.13);
      --success-border: rgba(75, 218, 159, 0.36);
      --warning: #E9B949;
      --warning-soft: #33290F;
      --warning-border: #5C4A1F;
      --danger: #F4797F;
      --danger-soft: #2E1A21;
      --danger-border: #4E2731;
      --shadow: 0 24px 64px rgba(5, 3, 11, 0.58), 0 4px 16px rgba(5, 3, 11, 0.36);
    }

    @media (prefers-color-scheme: light) {
      :root[data-theme="system"] {
        --bg: #F5F4F8;
        --bg-glow-1: rgba(112, 70, 184, 0.11);
        --bg-glow-2: rgba(24, 122, 85, 0.06);
        --surface: #FFFFFF;
        --surface-alt: #F8F7FA;
        --surface-hover: #F0ECF7;
        --border: #DED9E8;
        --border-soft: #EAE7F0;
        --border-strong: #C9C1D8;
        --text: #292536;
        --text-secondary: #625C6F;
        --text-muted: #665F73;
        --accent: #7046B8;
        --accent-hover: #60399F;
        --accent-soft: #EEE7F8;
        --accent-border: #D4C4ED;
        --on-accent: #FFFFFF;
        --success: #187A55;
        --success-soft: rgba(24, 122, 85, 0.10);
        --success-border: rgba(24, 122, 85, 0.30);
        --warning: #8A5E00;
        --warning-soft: #FFF6DD;
        --warning-border: #E8CD8A;
        --danger: #C03A45;
        --danger-soft: #FDECEE;
        --danger-border: #F0C2C6;
        --shadow: 0 22px 54px rgba(46, 37, 69, 0.12), 0 4px 14px rgba(46, 37, 69, 0.06);
      }
    }

    :root[data-theme="light"] {
      --bg: #F5F4F8;
      --bg-glow-1: rgba(112, 70, 184, 0.11);
      --bg-glow-2: rgba(24, 122, 85, 0.06);
      --surface: #FFFFFF;
      --surface-alt: #F8F7FA;
      --surface-hover: #F0ECF7;
      --border: #DED9E8;
      --border-soft: #EAE7F0;
      --border-strong: #C9C1D8;
      --text: #292536;
      --text-secondary: #625C6F;
      --text-muted: #665F73;
      --accent: #7046B8;
      --accent-hover: #60399F;
      --accent-soft: #EEE7F8;
      --accent-border: #D4C4ED;
      --on-accent: #FFFFFF;
      --success: #187A55;
      --success-soft: rgba(24, 122, 85, 0.10);
      --success-border: rgba(24, 122, 85, 0.30);
      --warning: #8A5E00;
      --warning-soft: #FFF6DD;
      --warning-border: #E8CD8A;
      --danger: #C03A45;
      --danger-soft: #FDECEE;
      --danger-border: #F0C2C6;
      --shadow: 0 22px 54px rgba(46, 37, 69, 0.12), 0 4px 14px rgba(46, 37, 69, 0.06);
    }

    * { box-sizing: border-box; margin: 0; padding: 0; }

    body {
      min-height: 100vh;
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: 28px 20px;
      background-color: var(--bg);
      background-image:
        radial-gradient(640px circle at 20% 18%, var(--bg-glow-1), transparent 65%),
        radial-gradient(520px circle at 82% 82%, var(--bg-glow-2), transparent 65%);
      color: var(--text);
      font-family: "HarmonyOS Sans SC", "Segoe UI Variable", "Segoe UI", "Microsoft YaHei UI", system-ui, -apple-system, sans-serif;
      -webkit-font-smoothing: antialiased;
      transition: background-color 180ms ease, color 180ms ease;
    }

    .shell {
      width: 100%;
      max-width: 540px;
      animation: cardIn 240ms cubic-bezier(0.2, 0.8, 0.2, 1) both;
    }

    @keyframes cardIn {
      from { opacity: 0; transform: translateY(10px) scale(0.985); }
      to { opacity: 1; transform: translateY(0) scale(1); }
    }

    .topbar {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 12px;
      margin-bottom: 14px;
      padding: 0 4px;
    }

    .brand {
      display: flex;
      align-items: center;
      gap: 10px;
    }

    .brand-mark {
      width: 34px;
      height: 34px;
      border-radius: 10px;
      background: var(--accent-soft);
      border: 1px solid var(--accent-border);
      display: grid;
      place-items: center;
      flex-shrink: 0;
    }

    .brand-title {
      font-size: 14px;
      font-weight: 700;
      letter-spacing: 0.2px;
    }

    .brand-sub {
      font-size: 11px;
      color: var(--text-muted);
      margin-top: 1px;
    }

    .theme-switch {
      display: inline-flex;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 999px;
      padding: 3px;
      gap: 2px;
    }

    .theme-btn {
      border: none;
      background: transparent;
      color: var(--text-secondary);
      font: inherit;
      font-size: 11px;
      font-weight: 500;
      padding: 5px 10px;
      border-radius: 999px;
      cursor: pointer;
      transition: background-color 140ms ease, color 140ms ease;
    }

    .theme-btn:hover { color: var(--text); }
    .theme-btn.active {
      background: var(--accent-soft);
      color: var(--accent);
      font-weight: 600;
    }

    .card {
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 24px;
      padding: 30px 28px 26px;
      box-shadow: var(--shadow);
      transition: background-color 180ms ease, border-color 180ms ease;
    }

    .provider-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 10px;
      flex-wrap: wrap;
      margin-bottom: 22px;
    }

    .provider-pill {
      display: inline-flex;
      align-items: center;
      gap: 8px;
      padding: 6px 12px;
      border-radius: 999px;
      background: var(--surface-alt);
      border: 1px solid var(--border-soft);
      font-size: 12px;
      font-weight: 600;
      color: var(--text-secondary);
    }

    .status-pill {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      padding: 5px 11px;
      border-radius: 999px;
      font-size: 11px;
      font-weight: 600;
    }

    .status-pill::before {
      content: "";
      width: 7px;
      height: 7px;
      border-radius: 999px;
      background: currentColor;
    }

    .is-success .status-pill { background: var(--success-soft); color: var(--success); border: 1px solid var(--success-border); }
    .is-error .status-pill { background: var(--danger-soft); color: var(--danger); border: 1px solid var(--danger-border); }
    .is-warning .status-pill { background: var(--warning-soft); color: var(--warning); border: 1px solid var(--warning-border); }
    .is-muted .status-pill { background: var(--surface-alt); color: var(--text-secondary); border: 1px solid var(--border); }

    .hero {
      display: flex;
      align-items: flex-start;
      gap: 18px;
    }

    .status-ring {
      width: 56px;
      height: 56px;
      border-radius: 18px;
      display: grid;
      place-items: center;
      flex-shrink: 0;
    }

    .is-success .status-ring { background: var(--success-soft); border: 1px solid var(--success-border); color: var(--success); }
    .is-error .status-ring { background: var(--danger-soft); border: 1px solid var(--danger-border); color: var(--danger); }
    .is-warning .status-ring { background: var(--warning-soft); border: 1px solid var(--warning-border); color: var(--warning); }
    .is-muted .status-ring { background: var(--surface-alt); border: 1px solid var(--border); color: var(--text-muted); }

    h1 {
      font-size: 21px;
      font-weight: 700;
      line-height: 1.3;
      letter-spacing: -0.2px;
      margin-bottom: 8px;
    }

    .lead {
      font-size: 13.5px;
      line-height: 1.65;
      color: var(--text-secondary);
    }

    .actions {
      display: flex;
      align-items: center;
      gap: 10px;
      flex-wrap: wrap;
      margin-top: 24px;
    }

    .btn {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      gap: 8px;
      height: 40px;
      padding: 0 18px;
      border-radius: 12px;
      font: inherit;
      font-size: 13px;
      font-weight: 600;
      cursor: pointer;
      transition: background-color 140ms ease, border-color 140ms ease, transform 80ms ease;
    }

    .btn:active { transform: scale(0.985); }

    .btn-primary {
      background: var(--accent);
      color: var(--on-accent);
      border: 1px solid var(--accent);
    }

    .btn-primary:hover { background: var(--accent-hover); border-color: var(--accent-hover); }

    .btn-tonal {
      background: var(--accent-soft);
      color: var(--accent);
      border: 1px solid var(--accent-border);
    }

    .btn-tonal:hover { background: var(--surface-hover); }

    .close-hint {
      margin-top: 10px;
      font-size: 12px;
      color: var(--text-muted);
      display: none;
    }

    .close-hint.visible { display: block; }

    details.diagnostics {
      margin-top: 22px;
      border-top: 1px solid var(--border-soft);
      padding-top: 16px;
    }

    details.diagnostics summary {
      list-style: none;
      cursor: pointer;
      display: flex;
      align-items: center;
      justify-content: space-between;
      font-size: 12px;
      font-weight: 600;
      color: var(--text-secondary);
      user-select: none;
    }

    details.diagnostics summary::-webkit-details-marker { display: none; }
    details.diagnostics summary:hover { color: var(--text); }

    .diag-grid {
      margin-top: 12px;
      background: var(--surface-alt);
      border: 1px solid var(--border-soft);
      border-radius: 14px;
      padding: 12px 14px;
      display: grid;
      gap: 8px;
    }

    .diag-row {
      display: flex;
      align-items: baseline;
      justify-content: space-between;
      gap: 12px;
      font-size: 12px;
    }

    .diag-key { color: var(--text-muted); flex-shrink: 0; }
    .diag-val { color: var(--text); text-align: right; word-break: break-word; }
    .diag-code {
      font-family: Consolas, "Cascadia Mono", ui-monospace, monospace;
      font-size: 11.5px;
      padding: 2px 7px;
      border-radius: 6px;
      background: var(--surface-hover);
      border: 1px solid var(--border);
    }

    .footer {
      margin-top: 14px;
      text-align: center;
      font-size: 11px;
      color: var(--text-muted);
    }

    @media (max-width: 480px) {
      .card { padding: 24px 20px 20px; border-radius: 20px; }
      .hero { flex-direction: column; gap: 14px; }
      .topbar { flex-direction: column; align-items: flex-start; }
    }

    @media (prefers-reduced-motion: reduce) {
      .shell { animation: none; }
      body, .card, .theme-btn, .btn { transition: none; }
      .btn:active { transform: none; }
    }
  </style>
</head>
<body class="{{statusClass}}">
  <main class="shell">
    <header class="topbar">
      <div class="brand">
        <div class="brand-mark" aria-hidden="true">{{EclMarkSvg}}</div>
        <div>
          <div class="brand-title">Ender Craft Launcher</div>
          <div class="brand-sub">{{safeProviderTitle}}</div>
        </div>
      </div>
      <div class="theme-switch" role="group" aria-label="深浅色主题切换">
        <button type="button" class="theme-btn active" data-set-theme="system" aria-pressed="true">跟随系统</button>
        <button type="button" class="theme-btn" data-set-theme="light" aria-pressed="false">浅色</button>
        <button type="button" class="theme-btn" data-set-theme="dark" aria-pressed="false">深色</button>
      </div>
    </header>

    <section class="card">
      <div class="provider-row">
        <div class="provider-pill">
          {{providerIconSvg}}
          <span>{{safeProviderSub}}</span>
        </div>
        <span class="status-pill">{{safeStatusBadge}}</span>
      </div>

      <div class="hero">
        <div class="status-ring" aria-hidden="true">{{statusIconSvg}}</div>
        <div>
          <h1>{{safeHeadline}}</h1>
          <p class="lead">{{safeDetail}}</p>
        </div>
      </div>

      <div class="actions">
        <button type="button" class="btn btn-primary" id="closeBtn">关闭此页面</button>
        <button type="button" class="btn btn-tonal" id="toggleDiagBtn">查看诊断信息</button>
      </div>
      <p class="close-hint" id="closeHint">可直接关闭此浏览器标签页并返回 ECL。</p>

      <details class="diagnostics" id="diagDetails">
        <summary>
          <span>连接与深浅色主题诊断</span>
          <span id="diagThemeBadge">检测中…</span>
        </summary>
        <div class="diag-grid">
          <div class="diag-row">
            <span class="diag-key">授权服务</span>
            <span class="diag-val">{{safeProviderTitle}}</span>
          </div>
          <div class="diag-row">
            <span class="diag-key">回调状态</span>
            <code class="diag-val diag-code">{{safeHttpCode}} · {{safeStatusBadge}}</code>
          </div>
          <div class="diag-row">
            <span class="diag-key">本机回环主机</span>
            <code class="diag-val diag-code">{{safeHost}}</code>
          </div>
          <div class="diag-row">
            <span class="diag-key">接收时间</span>
            <span class="diag-val">{{safeTimestamp}}</span>
          </div>
          <div class="diag-row">
            <span class="diag-key">主题模式诊断</span>
            <span class="diag-val" id="diagThemeText">跟随系统</span>
          </div>
          <div class="diag-row">
            <span class="diag-key">动效与无障碍诊断</span>
            <span class="diag-val" id="diagA11yText">检测中…</span>
          </div>
{{errorRowHtml}}{{errorDescHtml}}
        </div>
      </details>
    </section>

    <footer class="footer">Ender Craft Launcher</footer>
  </main>

  <script>
    (function () {
      var root = document.documentElement;
      var mediaLight = window.matchMedia && window.matchMedia('(prefers-color-scheme: light)');
      var mediaDark = window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)');
      var mediaMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)');
      var mediaForced = window.matchMedia && window.matchMedia('(forced-colors: active)');
      var buttons = document.querySelectorAll('[data-set-theme]');
      var diagText = document.getElementById('diagThemeText');
      var diagA11y = document.getElementById('diagA11yText');
      var diagBadge = document.getElementById('diagThemeBadge');
      var diagDetails = document.getElementById('diagDetails');
      var closeBtn = document.getElementById('closeBtn');
      var closeHint = document.getElementById('closeHint');
      var toggleDiagBtn = document.getElementById('toggleDiagBtn');

      function updateThemeDiag(mode) {
        var sysLight = !!(mediaLight && mediaLight.matches);
        var sysDark = !!(mediaDark && mediaDark.matches);
        var effective = mode === 'system' ? (sysLight ? '浅色' : '深色') : (mode === 'light' ? '浅色' : '深色');
        var modeLabel = mode === 'system' ? '跟随系统' : (mode === 'light' ? '强制浅色' : '强制深色');
        var sysLabel = sysLight ? '浅色 (light)' : (sysDark ? '深色 (dark)' : '未声明（按 ECL 默认回退深色）');
        if (diagText) diagText.textContent = modeLabel + ' · 当前生效：' + effective + '（系统偏好：' + sysLabel + '）';
        if (diagBadge) diagBadge.textContent = effective + '模式';
        if (diagA11y) {
          var reduced = !!(mediaMotion && mediaMotion.matches);
          var forced = !!(mediaForced && mediaForced.matches);
          diagA11y.textContent = (reduced ? '减少动画已启用' : '标准动效') + ' · ' + (forced ? '高对比度强制色' : '标准对比度');
        }
      }

      function applyTheme(mode) {
        root.setAttribute('data-theme', mode);
        buttons.forEach(function (b) {
          var active = b.getAttribute('data-set-theme') === mode;
          b.classList.toggle('active', active);
          b.setAttribute('aria-pressed', active ? 'true' : 'false');
        });
        updateThemeDiag(mode);
      }

      buttons.forEach(function (btn) {
        btn.addEventListener('click', function () {
          applyTheme(btn.getAttribute('data-set-theme') || 'system');
        });
      });

      [mediaLight, mediaDark, mediaMotion, mediaForced].forEach(function (mq) {
        if (mq && mq.addEventListener) {
          mq.addEventListener('change', function () {
            updateThemeDiag(root.getAttribute('data-theme') || 'system');
          });
        }
      });

      if (closeBtn) {
        closeBtn.addEventListener('click', function () {
          window.close();
          if (closeHint) closeHint.classList.add('visible');
        });
      }

      if (toggleDiagBtn && diagDetails) {
        toggleDiagBtn.addEventListener('click', function () {
          diagDetails.open = !diagDetails.open;
        });
      }

      applyTheme('system');
    })();
  </script>
</body>
</html>
""";
    }

    private static (string CssClass, string Badge, string Headline, string Detail, string IconSvg) ResolvePresentation(
        OAuthCallbackPageModel model)
    {
        var providerName = model.Provider == OAuthCallbackProvider.GitHub ? "GitHub" : "Microsoft";
        return model.Status switch
        {
            OAuthCallbackStatus.Success => (
                "is-success",
                "授权成功",
                $"{providerName} 授权已完成，请返回 ECL",
                $"ECL 已收到来自 {providerName} 的授权回调，正在应用账户连接。现在可以安全关闭此浏览器标签页。",
                SuccessIconSvg),
            OAuthCallbackStatus.AuthError => (
                "is-error",
                "授权未完成",
                $"{providerName} 授权未完成",
                DescribeOAuthError(model.ErrorCode, providerName),
                ErrorIconSvg),
            OAuthCallbackStatus.InvalidRequest => (
                "is-warning",
                "参数不完整",
                "回调请求缺少授权参数",
                "当前地址未包含有效的授权参数。ECL 仍在等待正常登录回调，请回到原登录页面继续操作或重新发起登录。",
                WarningIconSvg),
            _ => (
                "is-muted",
                "路径无效",
                "未找到对应的回调路径",
                "此本机地址仅用于接收 ECL 的单次登录回调，请关闭该标签页并返回启动器。",
                MutedIconSvg),
        };
    }

    private static string DescribeOAuthError(string? errorCode, string providerName) =>
        errorCode?.Trim().ToLowerInvariant() switch
        {
            "access_denied" => $"你已取消本次 {providerName} 授权。如需登录，请返回 ECL 重新发起登录流程。",
            "temporarily_unavailable" or "server_error" => $"{providerName} 授权服务暂时不可用，请稍后返回 ECL 重试。",
            "invalid_scope" or "unauthorized_client" => $"当前授权范围或客户端配置与 {providerName} 要求不匹配，请返回 ECL 查看详情。",
            _ => $"登录回调返回了错误状态，请返回 ECL 查看详细原因并按提示重试。",
        };

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    private static string EncodeHtml(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var firstEscape = value.AsSpan().IndexOfAny(HtmlEscapeChars);
        if (firstEscape < 0)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length + 16);
        sb.Append(value, 0, firstEscape);
        for (var i = firstEscape; i < value.Length; i++)
        {
            var ch = value[i];
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&#39;"); break;
                default: sb.Append(ch); break;
            }
        }

        return sb.ToString();
    }

    private const string EclMarkSvg = """
<svg width="22" height="22" viewBox="0 0 256 256" fill="none" xmlns="http://www.w3.org/2000/svg">
  <rect width="256" height="256" rx="44" fill="#120A24"/>
  <path d="M48 78L128 34L208 78V178L128 222L48 178V78Z" fill="#27104B" stroke="#C98BFF" stroke-width="6"/>
  <path d="M64 88L128 52L192 88V168L128 204L64 168V88Z" fill="#0A0613" stroke="#8B35FF" stroke-width="5"/>
  <circle cx="128" cy="128" r="54" stroke="#D9B3FF" stroke-width="5"/>
  <circle cx="128" cy="128" r="34" stroke="#8A2BFF" stroke-width="5"/>
  <path d="M118 114H140L148 128L140 142H118L110 128L118 114Z" fill="#CFA1FF"/>
  <path d="M124 120H136L140 128L136 136H124L120 128L124 120Z" fill="#8A2BFF"/>
  <path d="M30 168C78 214 178 208 224 92" stroke="#E3C5FF" stroke-width="6" stroke-linecap="round"/>
</svg>
""";

    private const string MicrosoftIconSvg = """
<svg width="15" height="15" viewBox="0 0 21 21" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
  <rect x="1" y="1" width="9" height="9" rx="1.5" fill="#F25022"/>
  <rect x="11" y="1" width="9" height="9" rx="1.5" fill="#7FBA00"/>
  <rect x="1" y="11" width="9" height="9" rx="1.5" fill="#00A4EF"/>
  <rect x="11" y="11" width="9" height="9" rx="1.5" fill="#FFB900"/>
</svg>
""";

    private const string GitHubIconSvg = """
<svg width="16" height="16" viewBox="0 0 24 24" fill="currentColor" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
  <path fill-rule="evenodd" clip-rule="evenodd" d="M12 2C6.477 2 2 6.589 2 12.248c0 4.527 2.865 8.368 6.839 9.723.5.094.682-.222.682-.493 0-.243-.009-.887-.014-1.741-2.782.619-3.369-1.374-3.369-1.374-.455-1.184-1.11-1.499-1.11-1.499-.908-.636.069-.623.069-.623 1.004.072 1.532 1.056 1.532 1.056.892 1.566 2.341 1.114 2.91.852.091-.662.349-1.114.635-1.37-2.221-.259-4.555-1.138-4.555-5.066 0-1.119.39-2.034 1.03-2.751-.103-.259-.446-1.304.098-2.717 0 0 .84-.276 2.75 1.051A9.38 9.38 0 0 1 12 6.844c.85.004 1.705.118 2.504.346 1.909-1.327 2.748-1.051 2.748-1.051.546 1.413.203 2.458.1 2.717.641.717 1.028 1.632 1.028 2.751 0 3.938-2.338 4.804-4.566 5.058.359.317.678.941.678 1.897 0 1.369-.012 2.473-.012 2.81 0 .273.18.591.688.491C19.138 20.612 22 16.773 22 12.248 22 6.589 17.523 2 12 2Z"/>
</svg>
""";

    private const string SuccessIconSvg = """
<svg width="28" height="28" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">
  <path d="M20 6L9 17l-5-5"/>
</svg>
""";

    private const string ErrorIconSvg = """
<svg width="28" height="28" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">
  <circle cx="12" cy="12" r="9"/>
  <path d="M15 9l-6 6M9 9l6 6"/>
</svg>
""";

    private const string WarningIconSvg = """
<svg width="28" height="28" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">
  <path d="M12 9v4M12 17h.01"/>
  <path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/>
</svg>
""";

    private const string MutedIconSvg = """
<svg width="28" height="28" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">
  <circle cx="12" cy="12" r="9"/>
  <path d="M12 8v4M12 16h.01"/>
</svg>
""";
}
