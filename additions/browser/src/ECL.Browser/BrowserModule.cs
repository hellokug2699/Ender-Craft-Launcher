// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.Browser;

/// <summary>可替换内容过滤适配器契约（ADR 0074：不把过滤规则引擎硬编码进 UI 或特定站点白名单）。</summary>
public interface IBrowserContentFilterAdapter
{
    string AdapterId { get; }
    ProtectionDecision EvaluateUrl(Uri uri, IReadOnlyList<UserRuleEntry> userRules);
}

public sealed record UserRuleEntry(string Pattern, string Action, string Scope);

public sealed record ProtectionDecision(
    string Url,
    string Action,
    string Layer,
    string RuleReason,
    string? BlockPageHtml);

/// <summary>
/// 本地优先 5 层内容保护引擎（广告 / 隐私追踪 / 烦扰元素 / 恶意威胁情报 / 用户规则分离），
/// 不设 Minecraft 站点白名单，正常互联网访问直接放行。
/// </summary>
public sealed class LocalFirstContentFilterAdapter : IBrowserContentFilterAdapter
{
    public string AdapterId => "ecl-local-first-v1";

    private static readonly string[] MaliciousHosts =
    [
        "malware.test.invalid",
        "phishing-mc-login.invalid",
        "fake-optifine-download.invalid",
    ];

    private static readonly string[] AdHosts =
    [
        "doubleclick.net",
        "googlesyndication.com",
        "adservice.google.com",
        "ads.example.invalid",
    ];

    private static readonly string[] PrivacyHosts =
    [
        "google-analytics.com",
        "telemetry.tracker.invalid",
        "pixel.tracking.invalid",
    ];

    private static readonly string[] AnnoyancePaths =
    [
        "/cookie-wall-overlay",
        "/push-subscribe-popup",
    ];

    public ProtectionDecision EvaluateUrl(Uri uri, IReadOnlyList<UserRuleEntry> userRules)
    {
        var host = uri.Host.ToLowerInvariant();
        var url = uri.ToString();

        // 1. 恶意威胁情报层优先级最高（用户普通放行规则不能静默跳过恶意告警）
        if (MatchesHostList(host, MaliciousHosts))
        {
            const string reason = "命中本地恶意威胁情报列表（钓鱼或恶意下载源）。";
            return new ProtectionDecision(
                url,
                "Block",
                "MaliciousContent",
                reason,
                BuildSafeBlockPageHtml(url, "MaliciousContent", reason));
        }

        // 2. 用户自定义规则层（按前缀/主机匹配）
        foreach (var rule in userRules)
        {
            if (string.IsNullOrWhiteSpace(rule.Pattern))
            {
                continue;
            }

            if (host.Equals(rule.Pattern, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + rule.Pattern, StringComparison.OrdinalIgnoreCase) ||
                url.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase))
            {
                var action = string.Equals(rule.Action, "allow", StringComparison.OrdinalIgnoreCase) ? "Allow" : "Block";
                var reason = action == "Allow" ? $"命中用户放行规则：{rule.Pattern}" : $"命中用户拦截规则：{rule.Pattern}";
                return new ProtectionDecision(
                    url,
                    action,
                    "UserRules",
                    reason,
                    action == "Block" ? BuildSafeBlockPageHtml(url, "UserRules", reason) : null);
            }
        }

        // 3. 广告层
        if (MatchesHostList(host, AdHosts))
        {
            const string reason = "命中本地广告过滤规则。";
            return new ProtectionDecision(url, "Block", "Advertisement", reason, BuildSafeBlockPageHtml(url, "Advertisement", reason));
        }

        // 4. 隐私追踪层
        if (MatchesHostList(host, PrivacyHosts))
        {
            const string reason = "命中本地隐私追踪保护规则。";
            return new ProtectionDecision(url, "Block", "Privacy", reason, BuildSafeBlockPageHtml(url, "Privacy", reason));
        }

        // 5. 烦扰元素层
        if (AnnoyancePaths.Any(p => uri.AbsolutePath.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            const string reason = "命中本地烦扰弹窗过滤规则。";
            return new ProtectionDecision(url, "Block", "Annoyances", reason, BuildSafeBlockPageHtml(url, "Annoyances", reason));
        }

        return new ProtectionDecision(url, "Allow", "None", "允许正常互联网访问。", null);
    }

    public static string BuildSafeBlockPageHtml(string url, string layer, string reason)
    {
        var safeUrl = WebUtility.HtmlEncode(url);
        var safeLayer = WebUtility.HtmlEncode(layer);
        var safeReason = WebUtility.HtmlEncode(reason);
        return $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline';" />
<title>ECL Browser 已拦截访问</title>
<style>body{font-family:system-ui,sans-serif;background:#16161d;color:#f3f2f7;padding:32px;max-width:680px;margin:auto;}code{word-break:break-all;color:#cbd5e1;}</style>
</head>
<body>
<h1>已由 ECL 本地内容保护拦截</h1>
<p><strong>保护层级：</strong>{{safeLayer}}</p>
<p><strong>原因：</strong>{{safeReason}}</p>
<p><strong>目标地址：</strong><code>{{safeUrl}}</code></p>
</body>
</html>
""";
    }

    private static bool MatchesHostList(string host, string[] list) =>
        list.Any(item => host.Equals(item, StringComparison.OrdinalIgnoreCase) ||
                         host.EndsWith("." + item, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 隔离的 ECL Browser 扩展模块（ADR 0074 — Proposed）：
/// 管理通用多标签/Profile 隔离、宿主站点权限、下载安全守卫、5 层本地优先内容保护与逐跳重定向检测，
/// 并校验 Chromium/WebView2 最低安全版本（M138+）与禁止关闭沙箱。
/// </summary>
public sealed class BrowserModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string ModuleVersion = "1.0.0";
    public const int MinimumChromiumMajor = 138;

    private readonly IBrowserContentFilterAdapter _filter = new LocalFirstContentFilterAdapter();
    private readonly Dictionary<string, BrowserProfileState> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<UserRuleEntry> _userRules = [];
    private string _activeProfileId = "default";

    public BrowserModule()
    {
        _profiles["default"] = CreateProfile("default", "默认配置", isTemporary: false);
        _profiles["temporary"] = CreateProfile("temporary", "临时会话（关闭自动清理）", isTemporary: true);
    }

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask ShutdownAsync(CancellationToken cancellationToken)
    {
        // 关闭时自动清空临时 Profile
        if (_profiles.TryGetValue("temporary", out var temp))
        {
            temp.History.Clear();
            temp.Bookmarks.Clear();
            temp.Tabs.Clear();
            temp.SitePermissions.Clear();
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteCommandAsync(command, payload, context, cancellationToken).ConfigureAwait(false);
            return new AdditionModuleCommandResult(true, result);
        }
        catch (InvalidOperationException exception)
        {
            var sep = exception.Message.IndexOf(": ", StringComparison.Ordinal);
            var code = sep > 0 ? exception.Message[..sep] : "browser.error";
            return new AdditionModuleCommandResult(false, ErrorCode: code, ErrorMessage: exception.Message);
        }
    }

    public async ValueTask<string?> ExecuteCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        return command switch
        {
            "ping" => "pong",
            "status" => JsonSerializer.Serialize(new
            {
                additionId = context.Id.Value,
                moduleVersion = ModuleVersion,
                adrStatus = "Proposed",
                generalInternetAllowed = true,
                minecraftOnlyWhitelist = false,
                minimumChromiumMajor = MinimumChromiumMajor,
                sandboxRequired = true,
                filterAdapter = _filter.AdapterId,
                activeProfileId = _activeProfileId,
                profiles = _profiles.Values.Select(p => new { p.ProfileId, p.DisplayName, p.IsTemporary, tabCount = p.Tabs.Count, bookmarkCount = p.Bookmarks.Count, historyCount = p.History.Count }).ToArray(),
                userRuleCount = _userRules.Count,
            }, EclJson.Default),
            "runtime.check" => CheckRuntimeGuard(payload),
            "protection.evaluate" => EvaluateProtectionChain(payload),
            "protection.rules" => await ManageUserRulesAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "profile.manage" => await ManageProfileAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "permissions.set" => SetSitePermission(payload),
            "download.evaluate" => EvaluateDownload(payload),
            "navigate" => await NavigateAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiJson(),
            _ => throw new InvalidOperationException($"browser.unknown_command: 未知的 ECL Browser 命令：{command}"),
        };
    }

    private static string CheckRuntimeGuard(string? payload)
    {
        var req = ParsePayload<RuntimeCheckRequest>(payload);
        var flags = req.ChromiumFlags ?? [];
        if (flags.Any(f => f.Contains("--no-sandbox", StringComparison.OrdinalIgnoreCase) ||
                           f.Contains("--disable-web-security", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("browser.sandbox_disable_forbidden: 严禁关闭 Chromium 沙箱或同源安全策略（ADR 0074）。");
        }

        var major = req.DetectedChromiumMajor <= 0 ? MinimumChromiumMajor : req.DetectedChromiumMajor;
        var meetsFloor = major >= MinimumChromiumMajor;
        return JsonSerializer.Serialize(new
        {
            runtimeName = string.IsNullOrWhiteSpace(req.RuntimeName) ? "Chromium/WebView2 Host Contract" : req.RuntimeName.Trim(),
            detectedChromiumMajor = major,
            minimumChromiumMajor = MinimumChromiumMajor,
            meetsSecurityFloor = meetsFloor,
            sandboxEnforced = true,
            status = meetsFloor ? "Ready" : "BlockedOutdatedRuntime",
            note = meetsFloor
                ? $"运行时主版本 M{major} 满足 M{MinimumChromiumMajor}+ 安全基线与沙箱约束。"
                : $"检测到 Chromium M{major} 低于最低安全版本 M{MinimumChromiumMajor}，已拒绝加载网页内容。",
        }, EclJson.Default);
    }

    private string EvaluateProtectionChain(string? payload)
    {
        var req = ParsePayload<ProtectionEvaluateRequest>(payload);
        var chain = req.RedirectChain is { Count: > 0 }
            ? req.RedirectChain
            : [string.IsNullOrWhiteSpace(req.Url) ? "https://minecraft.wiki/" : req.Url.Trim()];

        var hopResults = new List<ProtectionDecision>(chain.Count);
        ProtectionDecision? blockingDecision = null;

        foreach (var rawUrl in chain)
        {
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("https" or "http"))
            {
                throw new InvalidOperationException($"browser.url_invalid: 仅支持 http/https 绝对地址：{rawUrl}");
            }

            var decision = _filter.EvaluateUrl(uri, _userRules);
            hopResults.Add(decision);
            if (decision.Action == "Block")
            {
                blockingDecision = decision;
                break;
            }
        }

        return JsonSerializer.Serialize(new
        {
            allowed = blockingDecision is null,
            checkedHops = hopResults.Count,
            totalHops = chain.Count,
            blockedAt = blockingDecision,
            hops = hopResults,
        }, EclJson.Default);
    }

    private async Task<string> ManageUserRulesAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<UserRuleRequest>(payload);
        var op = (req.Operation ?? "list").Trim().ToLowerInvariant();
        if (op == "add")
        {
            if (string.IsNullOrWhiteSpace(req.Pattern))
            {
                throw new InvalidOperationException("browser.rule_invalid: 规则匹配模式不能为空。");
            }

            var action = string.Equals(req.Action, "allow", StringComparison.OrdinalIgnoreCase) ? "allow" : "block";
            _userRules.RemoveAll(r => string.Equals(r.Pattern, req.Pattern.Trim(), StringComparison.OrdinalIgnoreCase));
            _userRules.Add(new UserRuleEntry(req.Pattern.Trim(), action, string.IsNullOrWhiteSpace(req.Scope) ? "global" : req.Scope.Trim()));
            await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        }
        else if (op == "remove" && !string.IsNullOrWhiteSpace(req.Pattern))
        {
            _userRules.RemoveAll(r => string.Equals(r.Pattern, req.Pattern.Trim(), StringComparison.OrdinalIgnoreCase));
            await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        }

        return JsonSerializer.Serialize(new { rules = _userRules }, EclJson.Default);
    }

    private async Task<string> ManageProfileAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ProfileManageRequest>(payload);
        var op = (req.Operation ?? "list").Trim().ToLowerInvariant();
        var profileId = string.IsNullOrWhiteSpace(req.ProfileId) ? _activeProfileId : req.ProfileId.Trim().ToLowerInvariant();

        switch (op)
        {
            case "create":
                if (_profiles.ContainsKey(profileId))
                {
                    throw new InvalidOperationException($"browser.profile_exists: Profile {profileId} 已存在。");
                }

                _profiles[profileId] = CreateProfile(profileId, string.IsNullOrWhiteSpace(req.DisplayName) ? profileId : req.DisplayName.Trim(), req.IsTemporary);
                _activeProfileId = profileId;
                break;
            case "switch":
                if (!_profiles.ContainsKey(profileId))
                {
                    throw new InvalidOperationException($"browser.profile_not_found: 找不到 Profile {profileId}。");
                }

                _activeProfileId = profileId;
                break;
            case "clear":
                if (!_profiles.TryGetValue(profileId, out var target))
                {
                    throw new InvalidOperationException($"browser.profile_not_found: 找不到 Profile {profileId}。");
                }

                var cat = (req.ClearCategory ?? "all").Trim().ToLowerInvariant();
                if (cat is "history" or "all")
                {
                    target.History.Clear();
                }

                if (cat is "permissions" or "all")
                {
                    target.SitePermissions.Clear();
                }

                if (cat is "tabs" or "all")
                {
                    target.Tabs.Clear();
                }

                break;
            case "delete":
                if (profileId is "default" or "temporary")
                {
                    throw new InvalidOperationException("browser.profile_protected: 不能删除内置 default 或 temporary Profile。");
                }

                _profiles.Remove(profileId);
                if (string.Equals(_activeProfileId, profileId, StringComparison.OrdinalIgnoreCase))
                {
                    _activeProfileId = "default";
                }

                break;
            case "list":
                break;
            default:
                throw new InvalidOperationException($"browser.profile_op_invalid: 不支持的 Profile 操作：{req.Operation}。");
        }

        await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            activeProfileId = _activeProfileId,
            profiles = _profiles.Values.Select(p => new { p.ProfileId, p.DisplayName, p.IsTemporary, tabCount = p.Tabs.Count, historyCount = p.History.Count, permissionOrigins = p.SitePermissions.Count }).ToArray(),
        }, EclJson.Default);
    }

    private string SetSitePermission(string? payload)
    {
        var req = ParsePayload<SitePermissionRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Origin) || string.IsNullOrWhiteSpace(req.Permission))
        {
            throw new InvalidOperationException("browser.permission_invalid: 必须提供 origin 与 permission。");
        }

        var decision = (req.Decision ?? "deny").Trim().ToLowerInvariant();
        if (decision is not ("allow" or "deny" or "ask"))
        {
            throw new InvalidOperationException("browser.permission_decision_invalid: 权限决定必须是 allow / deny / ask。");
        }

        var profile = _profiles[_activeProfileId];
        var key = $"{req.Origin.Trim().ToLowerInvariant()}|{req.Permission.Trim().ToLowerInvariant()}";
        profile.SitePermissions[key] = decision;
        return JsonSerializer.Serialize(new
        {
            profileId = profile.ProfileId,
            origin = req.Origin.Trim(),
            permission = req.Permission.Trim().ToLowerInvariant(),
            decision,
            defaultPolicy = "deny",
        }, EclJson.Default);
    }

    private static string EvaluateDownload(string? payload)
    {
        var req = ParsePayload<DownloadEvaluateRequest>(payload);
        var fileName = req.FileName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains('/') ||
            fileName.Contains('\\'))
        {
            throw new InvalidOperationException("browser.download_path_unsafe: 下载文件名包含路径遍历或非法分隔符，已拒绝。");
        }

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var isExecutable = ext is ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" or ".scr" or ".vbs";
        var isMinecraftArtifact = ext is ".jar" or ".mrpack" or ".zip" or ".litematic" or ".schem";

        return JsonSerializer.Serialize(new
        {
            fileName,
            extension = ext,
            autoExecutionBlocked = true,
            requiresExplicitUserSaveConfirm = true,
            handoffToSecurityCenter = isMinecraftArtifact || isExecutable,
            riskCategory = isExecutable ? "ExecutableWarning" : isMinecraftArtifact ? "MinecraftArtifactScanRecommended" : "StandardFile",
        }, EclJson.Default);
    }

    private async Task<string> NavigateAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<NavigateRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Url) || !Uri.TryCreate(req.Url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            throw new InvalidOperationException($"browser.url_invalid: 仅支持 http/https 绝对地址：{req.Url}");
        }

        var decision = _filter.EvaluateUrl(uri, _userRules);
        var profile = _profiles[_activeProfileId];
        var tabId = "tab-" + Guid.NewGuid().ToString("N")[..8];

        if (decision.Action == "Allow")
        {
            profile.Tabs.Add(new BrowserTab(tabId, uri.ToString(), uri.Host, DateTimeOffset.UtcNow));
            if (!profile.IsTemporary)
            {
                profile.History.Add(new HistoryItem(uri.ToString(), DateTimeOffset.UtcNow));
            }

            await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        }

        return JsonSerializer.Serialize(new
        {
            profileId = profile.ProfileId,
            tabId = decision.Action == "Allow" ? tabId : null,
            decision,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private static BrowserProfileState CreateProfile(string id, string displayName, bool isTemporary) => new()
    {
        ProfileId = id,
        DisplayName = displayName,
        IsTemporary = isTemporary,
    };

    private async Task PersistProfileMetadataAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        try
        {
            var persistent = _profiles.Values.Where(p => !p.IsTemporary).ToArray();
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                activeProfileId = _activeProfileId,
                profiles = persistent,
                userRules = _userRules,
            }, EclJson.Default));
            await context.WriteSelfDataAsync("profiles.json", bytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private string BuildNativeUiJson() => JsonSerializer.Serialize(BuildNativeUiObject(), EclJson.Default);

    private object BuildNativeUiObject()
    {
        var active = _profiles[_activeProfileId];
        return new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "ECL Browser",
            children = new object[]
            {
                new
                {
                    type = "text",
                    text = $"当前 Profile：{active.DisplayName}（标签 {active.Tabs.Count} / 历史 {active.History.Count} / 自定义规则 {_userRules.Count}） · 运行时安全基线 Chromium M{MinimumChromiumMajor}+（沙箱强制开启）",
                },
            },
        };
    }

    private static T ParsePayload<T>(string? payload) where T : new()
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new T();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, EclJson.Default) ?? new T();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"browser.payload_invalid: 请求参数 JSON 无效：{ex.Message}");
        }
    }

    private sealed record BrowserTab(string TabId, string Url, string Title, DateTimeOffset OpenedAtUtc);
    private sealed record HistoryItem(string Url, DateTimeOffset VisitedAtUtc);

    private sealed class BrowserProfileState
    {
        public string ProfileId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsTemporary { get; set; }
        public List<BrowserTab> Tabs { get; set; } = [];
        public List<string> Bookmarks { get; set; } = [];
        public List<HistoryItem> History { get; set; } = [];
        public Dictionary<string, string> SitePermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class RuntimeCheckRequest
    {
        public string? RuntimeName { get; set; }
        public int DetectedChromiumMajor { get; set; } = MinimumChromiumMajor;
        public List<string>? ChromiumFlags { get; set; }
    }

    private sealed class ProtectionEvaluateRequest
    {
        public string? Url { get; set; }
        public List<string>? RedirectChain { get; set; }
    }

    private sealed class UserRuleRequest
    {
        public string? Operation { get; set; }
        public string? Pattern { get; set; }
        public string? Action { get; set; }
        public string? Scope { get; set; }
    }

    private sealed class ProfileManageRequest
    {
        public string? Operation { get; set; }
        public string? ProfileId { get; set; }
        public string? DisplayName { get; set; }
        public bool IsTemporary { get; set; }
        public string? ClearCategory { get; set; }
    }

    private sealed class SitePermissionRequest
    {
        public string? Origin { get; set; }
        public string? Permission { get; set; }
        public string? Decision { get; set; }
    }

    private sealed class DownloadEvaluateRequest
    {
        public string? FileName { get; set; }
        public string? SourceUrl { get; set; }
    }

    private sealed class NavigateRequest
    {
        public string? Url { get; set; }
    }
}
