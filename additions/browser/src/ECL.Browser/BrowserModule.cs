// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.Browser;

/// <summary>可替换内容过滤适配器契约（ADR 0074：不把过滤规则引擎硬编码进 UI 或特定站点白名单）。</summary>
public interface IBrowserContentFilterAdapter
{
    string AdapterId { get; }

    ProtectionDecision EvaluateUrl(
        Uri uri,
        IReadOnlyList<UserRuleEntry> userRules,
        IReadOnlyList<ImportedFilterRule>? importedRules = null);
}

public sealed record UserRuleEntry(string Pattern, string Action, string Scope);

public sealed record ImportedFilterRule(string ListId, string Layer, string Pattern, bool IsException);

public sealed record FilterListMetadata(
    string ListId,
    string SourceName,
    string License,
    string Layer,
    int RuleCount,
    int SkippedCosmeticCount,
    string Sha256,
    DateTimeOffset ImportedAtUtc);

public sealed record ProtectionDecision(
    string Url,
    string Action,
    string Layer,
    string RuleReason,
    string? BlockPageHtml);

/// <summary>
/// 本地优先 5 层内容保护引擎（广告 / 隐私追踪 / 烦扰元素 / 恶意威胁情报 / 用户规则分离），
/// 支持 EasyList / AdGuard 常见网络过滤语法（<c>||domain^</c>、<c>@@||allow^</c>、<c>|prefix</c> 与通配符），
/// 不设 Minecraft 站点白名单，正常互联网访问直接放行。
/// </summary>
public sealed class LocalFirstContentFilterAdapter : IBrowserContentFilterAdapter
{
    public string AdapterId => "ecl-local-first-easylist-v2";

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

    public ProtectionDecision EvaluateUrl(
        Uri uri,
        IReadOnlyList<UserRuleEntry> userRules,
        IReadOnlyList<ImportedFilterRule>? importedRules = null)
    {
        var host = uri.Host.ToLowerInvariant();
        var url = uri.ToString();

        // 1. 恶意威胁情报层优先级最高且独立于广告/隐私过滤（普通放行规则不能静默跳过恶意告警）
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

        // 2. 用户自定义规则层（支持 EasyList 语法、例外 @@||...^ 与普通主机/子串匹配）
        foreach (var rule in userRules)
        {
            if (string.IsNullOrWhiteSpace(rule.Pattern))
            {
                continue;
            }

            var (normalizedPattern, isException) = ParseRuleModifiers(rule.Pattern);
            if (!MatchesPattern(uri, host, url, normalizedPattern))
            {
                continue;
            }

            var action = isException || string.Equals(rule.Action, "allow", StringComparison.OrdinalIgnoreCase)
                ? "Allow"
                : "Block";
            var reason = action == "Allow" ? $"命中用户放行规则：{rule.Pattern}" : $"命中用户拦截规则：{rule.Pattern}";
            return new ProtectionDecision(
                url,
                action,
                "UserRules",
                reason,
                action == "Block" ? BuildSafeBlockPageHtml(url, "UserRules", reason) : null);
        }

        // 3. 已导入规则列表的显式例外（@@）先于同层拦截生效
        if (importedRules is { Count: > 0 })
        {
            foreach (var ex in importedRules)
            {
                if (ex.IsException && MatchesPattern(uri, host, url, ex.Pattern))
                {
                    return new ProtectionDecision(url, "Allow", ex.Layer, $"命中规则列表 {ex.ListId} 例外放行：{ex.Pattern}", null);
                }
            }
        }

        // 4. 广告层（内置 + 导入列表）
        if (MatchesHostList(host, AdHosts))
        {
            const string reason = "命中本地广告过滤规则。";
            return new ProtectionDecision(url, "Block", "Advertisement", reason, BuildSafeBlockPageHtml(url, "Advertisement", reason));
        }

        if (TryMatchImportedLayer(uri, host, url, importedRules, "Advertisement", out var adRule))
        {
            var reason = $"命中规则列表 {adRule!.ListId} 广告过滤规则：{adRule.Pattern}";
            return new ProtectionDecision(url, "Block", "Advertisement", reason, BuildSafeBlockPageHtml(url, "Advertisement", reason));
        }

        // 5. 隐私追踪层（内置 + 导入列表）
        if (MatchesHostList(host, PrivacyHosts))
        {
            const string reason = "命中本地隐私追踪保护规则。";
            return new ProtectionDecision(url, "Block", "Privacy", reason, BuildSafeBlockPageHtml(url, "Privacy", reason));
        }

        if (TryMatchImportedLayer(uri, host, url, importedRules, "Privacy", out var privacyRule))
        {
            var reason = $"命中规则列表 {privacyRule!.ListId} 隐私追踪规则：{privacyRule.Pattern}";
            return new ProtectionDecision(url, "Block", "Privacy", reason, BuildSafeBlockPageHtml(url, "Privacy", reason));
        }

        // 6. 烦扰元素层（内置 + 导入列表）
        if (AnnoyancePaths.Any(p => uri.AbsolutePath.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            const string reason = "命中本地烦扰弹窗过滤规则。";
            return new ProtectionDecision(url, "Block", "Annoyances", reason, BuildSafeBlockPageHtml(url, "Annoyances", reason));
        }

        if (TryMatchImportedLayer(uri, host, url, importedRules, "Annoyances", out var annoyanceRule))
        {
            var reason = $"命中规则列表 {annoyanceRule!.ListId} 烦扰过滤规则：{annoyanceRule.Pattern}";
            return new ProtectionDecision(url, "Block", "Annoyances", reason, BuildSafeBlockPageHtml(url, "Annoyances", reason));
        }

        return new ProtectionDecision(url, "Allow", "None", "允许正常互联网访问。", null);
    }

    public static (List<ImportedFilterRule> Rules, int SkippedCosmeticCount) ParseEasyListRules(
        string listId,
        string layer,
        string rawText,
        int maxRules = 10000)
    {
        var rules = new List<ImportedFilterRule>();
        var skippedCosmetic = 0;

        using var reader = new StringReader(rawText);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null && rules.Count < maxRules)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '!' || (line[0] == '[' && line[^1] == ']'))
            {
                continue;
            }

            // 跳过 Cosmetic Filtering / Scriptlet 规则并统计数量（网络层仅执行网络请求判定）
            if (line.Contains("##", StringComparison.Ordinal) ||
                line.Contains("#@#", StringComparison.Ordinal) ||
                line.Contains("#?#", StringComparison.Ordinal))
            {
                skippedCosmetic++;
                continue;
            }

            // 去掉尾部的 $option 修饰符以便执行核心网络匹配
            var optionIdx = line.IndexOf('$');
            if (optionIdx > 0)
            {
                line = line[..optionIdx].Trim();
            }

            if (line.Length == 0)
            {
                continue;
            }

            var (normalized, isException) = ParseRuleModifiers(line);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                rules.Add(new ImportedFilterRule(listId, layer, normalized, isException));
            }
        }

        return (rules, skippedCosmetic);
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
<meta name="viewport" content="width=device-width, initial-scale=1" />
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline';" />
<title>ECL Browser · 已拦截访问</title>
<style>
:root{color-scheme:dark light;--bg:#121118;--card:#1c1a26;--border:#322f42;--text:#f2f0f7;--muted:#a8a3bc;--accent:#9e7bff;--danger:#f27285;--code-bg:#14121d;}
@media (prefers-color-scheme:light){ :root{--bg:#f6f4fb;--card:#ffffff;--border:#e2ddf0;--text:#1d1a26;--muted:#5e5872;--accent:#6b46d9;--danger:#c72c48;--code-bg:#f2eff9;} }
*{box-sizing:border-box;}
body{margin:0;min-height:100vh;display:grid;place-items:center;padding:24px;font-family:"HarmonyOS Sans SC","Segoe UI",system-ui,sans-serif;background:var(--bg);color:var(--text);}
.card{width:100%;max-width:680px;background:var(--card);border:1px solid var(--border);border-radius:16px;padding:28px 32px;box-shadow:0 16px 40px rgba(0,0,0,.18);}
.badge{display:inline-block;padding:4px 12px;border-radius:999px;font-size:12px;font-weight:600;letter-spacing:.04em;color:var(--danger);border:1px solid var(--danger);margin-bottom:14px;}
h1{margin:0 0 12px;font-size:22px;line-height:1.3;}
p{margin:8px 0;line-height:1.6;color:var(--muted);}
strong{color:var(--text);}
.url-box{margin-top:16px;padding:12px 14px;border-radius:10px;background:var(--code-bg);border:1px solid var(--border);}
code{word-break:break-all;font-family:ui-monospace,Consolas,monospace;font-size:13px;color:var(--accent);}
</style>
</head>
<body>
<main class="card">
<span class="badge">{{safeLayer}}</span>
<h1>已由 ECL 本地内容保护拦截</h1>
<p><strong>保护层级：</strong>{{safeLayer}}</p>
<p><strong>拦截原因：</strong>{{safeReason}}</p>
<div class="url-box"><strong>目标地址：</strong><br /><code>{{safeUrl}}</code></div>
</main>
</body>
</html>
""";
    }

    private static bool TryMatchImportedLayer(
        Uri uri,
        string host,
        string url,
        IReadOnlyList<ImportedFilterRule>? importedRules,
        string layer,
        out ImportedFilterRule? matched)
    {
        if (importedRules is { Count: > 0 })
        {
            foreach (var rule in importedRules)
            {
                if (!rule.IsException &&
                    string.Equals(rule.Layer, layer, StringComparison.OrdinalIgnoreCase) &&
                    MatchesPattern(uri, host, url, rule.Pattern))
                {
                    matched = rule;
                    return true;
                }
            }
        }

        matched = null;
        return false;
    }

    private static (string Normalized, bool IsException) ParseRuleModifiers(string rawPattern)
    {
        var p = rawPattern.Trim();
        var isException = false;
        if (p.StartsWith("@@", StringComparison.Ordinal))
        {
            isException = true;
            p = p[2..].Trim();
        }

        return (p, isException);
    }

    private static bool MatchesPattern(Uri uri, string host, string fullUrl, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        // EasyList 域名锚定：||example.com^ 或 ||example.com/ads
        if (pattern.StartsWith("||", StringComparison.Ordinal))
        {
            var body = pattern[2..];
            var requireSeparator = body.EndsWith('^');
            if (requireSeparator)
            {
                body = body[..^1];
            }

            var slashIdx = body.IndexOf('/');
            if (slashIdx < 0)
            {
                return host.Equals(body, StringComparison.OrdinalIgnoreCase) ||
                       host.EndsWith("." + body, StringComparison.OrdinalIgnoreCase);
            }

            var domainPart = body[..slashIdx];
            var pathPart = body[slashIdx..];
            var hostMatches = host.Equals(domainPart, StringComparison.OrdinalIgnoreCase) ||
                              host.EndsWith("." + domainPart, StringComparison.OrdinalIgnoreCase);
            return hostMatches && MatchesWildcard(uri.PathAndQuery, pathPart, prefixOnly: true);
        }

        // EasyList 开头锚定：|https://...
        if (pattern.StartsWith('|'))
        {
            return MatchesWildcard(fullUrl, pattern[1..], prefixOnly: true);
        }

        // 普通主机匹配或通配符/子串匹配
        if (!pattern.Contains('*') && !pattern.Contains('/'))
        {
            return host.Equals(pattern, StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith("." + pattern, StringComparison.OrdinalIgnoreCase) ||
                   fullUrl.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        }

        return MatchesWildcard(fullUrl, pattern, prefixOnly: false);
    }

    private static bool MatchesWildcard(string text, string pattern, bool prefixOnly)
    {
        var clean = pattern.TrimEnd('^');
        if (!clean.Contains('*'))
        {
            return prefixOnly
                ? text.StartsWith(clean, StringComparison.OrdinalIgnoreCase)
                : text.Contains(clean, StringComparison.OrdinalIgnoreCase);
        }

        var parts = clean.Split('*', StringSplitOptions.RemoveEmptyEntries);
        var pos = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var idx = text.IndexOf(parts[i], pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0 || (i == 0 && prefixOnly && idx != 0))
            {
                return false;
            }

            pos = idx + parts[i].Length;
        }

        return true;
    }

    private static bool MatchesHostList(string host, string[] list) =>
        list.Any(item => host.Equals(item, StringComparison.OrdinalIgnoreCase) ||
                         host.EndsWith("." + item, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 隔离的 ECL Browser 扩展模块（ADR 0074）：
/// 管理通用多标签与前进/后退导航、书签与阅读列表、Profile 隔离、宿主站点权限、
/// 下载暂存与安全导出、5 层本地优先内容保护（含 EasyList 规则列表导入与逐跳重定向检测），
/// 并自动探测本机 Chromium/WebView2 运行时版本与强制校验 M138+ 沙箱基线。
/// </summary>
public sealed class BrowserModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string ModuleVersion = "1.2.0";
    public const int MinimumChromiumMajor = 138;
    public const string BuiltInDefaultSearchEngineId = "bing";
    private const int MaxFilterListBytes = 512 * 1024;

    private static readonly SearchEngineDefinition[] BuiltInSearchEngines =
    [
        new("bing", "Bing（必应）", "https://www.bing.com/search?q={query}", IsBuiltIn: true),
        new("google", "Google", "https://www.google.com/search?q={query}", IsBuiltIn: true),
        new("duckduckgo", "DuckDuckGo", "https://duckduckgo.com/?q={query}", IsBuiltIn: true),
        new("startpage", "Startpage", "https://www.startpage.com/sp/search?query={query}", IsBuiltIn: true),
        new("baidu", "百度", "https://www.baidu.com/s?wd={query}", IsBuiltIn: true),
    ];

    private static readonly IReadOnlyDictionary<string, (string Label, string Template)> QuickSearchShortcuts =
        new Dictionary<string, (string Label, string Template)>(StringComparer.OrdinalIgnoreCase)
        {
            ["@mcw"] = ("Minecraft Wiki 中文站", "https://zh.minecraft.wiki/w/Special:Search?search={query}"),
            ["@wiki"] = ("Minecraft Wiki", "https://minecraft.wiki/w/Special:Search?search={query}"),
            ["@mod"] = ("Modrinth", "https://modrinth.com/mods?q={query}"),
        };

    private readonly IBrowserContentFilterAdapter _filter = new LocalFirstContentFilterAdapter();
    private readonly Dictionary<string, BrowserProfileState> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<UserRuleEntry> _userRules = [];
    private readonly List<ImportedFilterRule> _importedRules = [];
    private readonly Dictionary<string, FilterListMetadata> _filterLists = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SearchEngineDefinition> _searchEngines = new(StringComparer.OrdinalIgnoreCase);
    private string _activeProfileId = "default";
    private string _defaultSearchEngineId = BuiltInDefaultSearchEngineId;

    public BrowserModule()
    {
        _profiles["default"] = CreateProfile("default", "默认配置", isTemporary: false);
        _profiles["temporary"] = CreateProfile("temporary", "临时会话（关闭自动清理）", isTemporary: true);
        foreach (var engine in BuiltInSearchEngines)
        {
            _searchEngines[engine.EngineId] = engine;
        }
    }

    public async ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        try
        {
            var read = await context.ReadSelfDataAsync("profiles.json", cancellationToken).ConfigureAwait(false);
            if (!read.Success || read.Content is not { Length: > 0 })
            {
                return;
            }

            var persisted = JsonSerializer.Deserialize<PersistedBrowserState>(read.Content, EclJson.Default);
            if (persisted is null)
            {
                return;
            }

            if (persisted.Profiles is { Count: > 0 })
            {
                foreach (var profile in persisted.Profiles.Where(p => !p.IsTemporary && !string.IsNullOrWhiteSpace(p.ProfileId)))
                {
                    _profiles[profile.ProfileId] = profile;
                }
            }

            if (persisted.UserRules is { Count: > 0 })
            {
                _userRules.Clear();
                _userRules.AddRange(persisted.UserRules);
            }

            if (!string.IsNullOrWhiteSpace(persisted.ActiveProfileId) && _profiles.ContainsKey(persisted.ActiveProfileId))
            {
                _activeProfileId = persisted.ActiveProfileId;
            }

            if (persisted.CustomSearchEngines is { Count: > 0 })
            {
                foreach (var custom in persisted.CustomSearchEngines)
                {
                    if (!string.IsNullOrWhiteSpace(custom.EngineId) && !_searchEngines.ContainsKey(custom.EngineId))
                    {
                        _searchEngines[custom.EngineId] = custom with { IsBuiltIn = false };
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(persisted.DefaultSearchEngineId) && _searchEngines.ContainsKey(persisted.DefaultSearchEngineId))
            {
                _defaultSearchEngineId = persisted.DefaultSearchEngineId;
            }
        }
        catch
        {
        }
    }

    public ValueTask ShutdownAsync(CancellationToken cancellationToken)
    {
        if (_profiles.TryGetValue("temporary", out var temp))
        {
            temp.History.Clear();
            temp.Bookmarks.Clear();
            temp.ReadingList.Clear();
            temp.Tabs.Clear();
            temp.ActiveTabId = null;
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
                adrStatus = "Accepted",
                generalInternetAllowed = true,
                minecraftOnlyWhitelist = false,
                minimumChromiumMajor = MinimumChromiumMajor,
                sandboxRequired = true,
                filterAdapter = _filter.AdapterId,
                defaultSearchEngineId = _defaultSearchEngineId,
                defaultSearchEngineName = _searchEngines[_defaultSearchEngineId].DisplayName,
                searchEngineCount = _searchEngines.Count,
                activeProfileId = _activeProfileId,
                profiles = _profiles.Values.Select(p => new
                {
                    p.ProfileId,
                    p.DisplayName,
                    p.IsTemporary,
                    p.ActiveTabId,
                    tabCount = p.Tabs.Count,
                    bookmarkCount = p.Bookmarks.Count,
                    readingListCount = p.ReadingList.Count,
                    historyCount = p.History.Count,
                }).ToArray(),
                userRuleCount = _userRules.Count,
                importedFilterLists = _filterLists.Values.ToArray(),
            }, EclJson.Default),
            "runtime.check" => CheckRuntimeGuard(payload),
            "runtime.probe" => ProbeLocalChromiumRuntimes(),
            "protection.evaluate" => EvaluateProtectionChain(payload),
            "protection.rules" => await ManageUserRulesAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "protection.import-list" => await ImportFilterListAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "profile.manage" => await ManageProfileAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "tabs.manage" => await ManageTabsAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "bookmarks.manage" => await ManageBookmarksAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "permissions.set" => SetSitePermission(payload),
            "download.evaluate" => EvaluateDownload(payload),
            "download.commit" => await CommitDownloadAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "search.engine" => await ManageSearchEngineAsync(payload, context, cancellationToken).ConfigureAwait(false),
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

    private static string ProbeLocalChromiumRuntimes()
    {
        var detected = new List<DetectedBrowserRuntime>();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            ProbeWindowsWebView2(detected);
            ProbeWindowsExe(detected, "Microsoft Edge",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"));
            ProbeWindowsExe(detected, "Google Chrome",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"));
        }
        else
        {
            string[] unixCandidates =
            [
                "/usr/bin/chromium",
                "/usr/bin/chromium-browser",
                "/usr/bin/google-chrome",
                "/usr/bin/microsoft-edge",
            ];
            foreach (var path in unixCandidates)
            {
                if (File.Exists(path))
                {
                    detected.Add(new DetectedBrowserRuntime(Path.GetFileName(path), path, "system-installed", 0, false));
                }
            }
        }

        var best = detected
            .OrderByDescending(r => r.MeetsSecurityFloor)
            .ThenByDescending(r => r.MajorVersion)
            .FirstOrDefault();

        return JsonSerializer.Serialize(new
        {
            osPlatform = RuntimeInformation.OSDescription,
            minimumChromiumMajor = MinimumChromiumMajor,
            sandboxRequired = true,
            detectedCount = detected.Count,
            bestRuntime = best,
            meetsSecurityFloor = best?.MeetsSecurityFloor ?? false,
            detectedRuntimes = detected,
        }, EclJson.Default);
    }

    private static void ProbeWindowsWebView2(List<DetectedBrowserRuntime> detected)
    {
        string[] roots =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "EdgeWebView", "Application"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "EdgeWebView", "Application"),
        ];

        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (!Version.TryParse(name, out var ver))
                    {
                        continue;
                    }

                    var exe = Path.Combine(dir, "msedgewebview2.exe");
                    if (File.Exists(exe))
                    {
                        detected.Add(new DetectedBrowserRuntime(
                            "Microsoft Edge WebView2 Runtime",
                            Path.GetFileName(exe),
                            ver.ToString(),
                            ver.Major,
                            ver.Major >= MinimumChromiumMajor));
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static void ProbeWindowsExe(List<DetectedBrowserRuntime> detected, string displayName, params string[] paths)
    {
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var versionStr = info.ProductVersion ?? info.FileVersion ?? "0.0.0.0";
                var major = info.ProductMajorPart > 0 ? info.ProductMajorPart : info.FileMajorPart;
                detected.Add(new DetectedBrowserRuntime(
                    displayName,
                    Path.GetFileName(path),
                    versionStr,
                    major,
                    major >= MinimumChromiumMajor));
                break;
            }
            catch
            {
            }
        }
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

            var decision = _filter.EvaluateUrl(uri, _userRules, _importedRules);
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

    private async Task<string> ImportFilterListAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ImportFilterListRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.ListId) || string.IsNullOrWhiteSpace(req.RawText))
        {
            throw new InvalidOperationException("browser.filter_list_invalid: 必须提供 listId 与规则正文 rawText。");
        }

        var bytes = Encoding.UTF8.GetBytes(req.RawText);
        if (bytes.Length > MaxFilterListBytes)
        {
            throw new InvalidOperationException($"browser.filter_list_too_large: 规则列表超出单次导入上限（{MaxFilterListBytes} 字节）。");
        }

        var listId = req.ListId.Trim().ToLowerInvariant();
        var layer = NormalizeProtectionLayer(req.Layer);
        var (parsedRules, skippedCosmetic) = LocalFirstContentFilterAdapter.ParseEasyListRules(listId, layer, req.RawText);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));

        // 原子替换同一 listId 的规则，不干扰其他列表或恶意威胁情报
        _importedRules.RemoveAll(r => string.Equals(r.ListId, listId, StringComparison.OrdinalIgnoreCase));
        _importedRules.AddRange(parsedRules);

        var meta = new FilterListMetadata(
            listId,
            string.IsNullOrWhiteSpace(req.SourceName) ? listId : req.SourceName.Trim(),
            string.IsNullOrWhiteSpace(req.License) ? "Unspecified" : req.License.Trim(),
            layer,
            parsedRules.Count,
            skippedCosmetic,
            sha256,
            DateTimeOffset.UtcNow);
        _filterLists[listId] = meta;

        await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            imported = meta,
            totalImportedRules = _importedRules.Count,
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

                // 遵循 ADR 0074：清理历史/标签/权限时不误删用户书签与阅读列表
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
                    target.ActiveTabId = null;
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
            profiles = _profiles.Values.Select(p => new
            {
                p.ProfileId,
                p.DisplayName,
                p.IsTemporary,
                tabCount = p.Tabs.Count,
                bookmarkCount = p.Bookmarks.Count,
                readingListCount = p.ReadingList.Count,
                historyCount = p.History.Count,
                permissionOrigins = p.SitePermissions.Count,
            }).ToArray(),
        }, EclJson.Default);
    }

    private async Task<string> ManageTabsAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<TabManageRequest>(payload);
        var op = (req.Operation ?? "list").Trim().ToLowerInvariant();
        var profile = _profiles[_activeProfileId];
        ProtectionDecision? decision = null;

        switch (op)
        {
            case "list":
                break;
            case "open":
                var openUri = ResolveAddressOrSearch(req.Url, out _, out _);
                decision = _filter.EvaluateUrl(openUri, _userRules, _importedRules);
                if (decision.Action == "Allow")
                {
                    var tab = CreateTab(openUri);
                    profile.Tabs.Add(tab);
                    profile.ActiveTabId = tab.TabId;
                    RecordHistory(profile, openUri);
                }

                break;
            case "navigate":
                var navUri = ResolveAddressOrSearch(req.Url, out _, out _);
                decision = _filter.EvaluateUrl(navUri, _userRules, _importedRules);
                if (decision.Action == "Allow")
                {
                    var tab = ResolveTargetTab(profile, req.TabId);
                    if (tab is null)
                    {
                        tab = CreateTab(navUri);
                        profile.Tabs.Add(tab);
                    }
                    else
                    {
                        if (tab.HistoryIndex < tab.HistoryStack.Count - 1)
                        {
                            tab.HistoryStack.RemoveRange(tab.HistoryIndex + 1, tab.HistoryStack.Count - tab.HistoryIndex - 1);
                        }

                        tab.HistoryStack.Add(navUri.ToString());
                        tab.HistoryIndex = tab.HistoryStack.Count - 1;
                        tab.Url = navUri.ToString();
                        tab.Title = navUri.Host;
                    }

                    profile.ActiveTabId = tab.TabId;
                    RecordHistory(profile, navUri);
                }

                break;
            case "back":
                var backTab = ResolveTargetTab(profile, req.TabId)
                    ?? throw new InvalidOperationException("browser.tab_not_found: 当前没有可后退的标签页。");
                if (backTab.HistoryIndex <= 0)
                {
                    throw new InvalidOperationException("browser.tab_cannot_go_back: 当前标签页已位于历史栈起点。");
                }

                backTab.HistoryIndex--;
                backTab.Url = backTab.HistoryStack[backTab.HistoryIndex];
                backTab.Title = Uri.TryCreate(backTab.Url, UriKind.Absolute, out var backUri) ? backUri.Host : backTab.Url;
                break;
            case "forward":
                var fwdTab = ResolveTargetTab(profile, req.TabId)
                    ?? throw new InvalidOperationException("browser.tab_not_found: 当前没有可前进的标签页。");
                if (fwdTab.HistoryIndex >= fwdTab.HistoryStack.Count - 1)
                {
                    throw new InvalidOperationException("browser.tab_cannot_go_forward: 当前标签页已位于历史栈末尾。");
                }

                fwdTab.HistoryIndex++;
                fwdTab.Url = fwdTab.HistoryStack[fwdTab.HistoryIndex];
                fwdTab.Title = Uri.TryCreate(fwdTab.Url, UriKind.Absolute, out var fwdUri) ? fwdUri.Host : fwdTab.Url;
                break;
            case "activate":
                var actTab = ResolveTargetTab(profile, req.TabId)
                    ?? throw new InvalidOperationException($"browser.tab_not_found: 找不到标签页 {req.TabId}。");
                profile.ActiveTabId = actTab.TabId;
                break;
            case "close":
                var closeTab = ResolveTargetTab(profile, req.TabId)
                    ?? throw new InvalidOperationException($"browser.tab_not_found: 找不到标签页 {req.TabId}。");
                profile.Tabs.Remove(closeTab);
                if (string.Equals(profile.ActiveTabId, closeTab.TabId, StringComparison.OrdinalIgnoreCase))
                {
                    profile.ActiveTabId = profile.Tabs.LastOrDefault()?.TabId;
                }

                break;
            default:
                throw new InvalidOperationException($"browser.tab_op_invalid: 不支持的标签页操作：{req.Operation}。");
        }

        await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            profileId = profile.ProfileId,
            activeTabId = profile.ActiveTabId,
            decision,
            tabs = profile.Tabs.Select(t => new
            {
                t.TabId,
                t.Url,
                t.Title,
                t.OpenedAtUtc,
                canGoBack = t.HistoryIndex > 0,
                canGoForward = t.HistoryIndex < t.HistoryStack.Count - 1,
                historyDepth = t.HistoryStack.Count,
            }).ToArray(),
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private async Task<string> ManageBookmarksAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<BookmarkManageRequest>(payload);
        var op = (req.Operation ?? "list").Trim().ToLowerInvariant();
        var profile = _profiles[_activeProfileId];

        switch (op)
        {
            case "list":
                break;
            case "add":
                var uri = ParseHttpUri(req.Url);
                var title = string.IsNullOrWhiteSpace(req.Title) ? uri.Host : req.Title.Trim();
                var folder = string.IsNullOrWhiteSpace(req.Folder) ? "默认书签" : req.Folder.Trim();
                profile.Bookmarks.RemoveAll(b => string.Equals(b.Url, uri.ToString(), StringComparison.OrdinalIgnoreCase));
                profile.Bookmarks.Add(new BookmarkEntry(uri.ToString(), title, folder, DateTimeOffset.UtcNow));
                break;
            case "remove":
                if (string.IsNullOrWhiteSpace(req.Url))
                {
                    throw new InvalidOperationException("browser.bookmark_url_missing: 移除书签时必须提供 url。");
                }

                profile.Bookmarks.RemoveAll(b => string.Equals(b.Url, req.Url.Trim(), StringComparison.OrdinalIgnoreCase));
                break;
            case "reading-list.add":
                var rlUri = ParseHttpUri(req.Url);
                var rlTitle = string.IsNullOrWhiteSpace(req.Title) ? rlUri.Host : req.Title.Trim();
                profile.ReadingList.RemoveAll(r => string.Equals(r.Url, rlUri.ToString(), StringComparison.OrdinalIgnoreCase));
                profile.ReadingList.Add(new BookmarkEntry(rlUri.ToString(), rlTitle, "阅读列表", DateTimeOffset.UtcNow));
                break;
            case "reading-list.remove":
                if (string.IsNullOrWhiteSpace(req.Url))
                {
                    throw new InvalidOperationException("browser.bookmark_url_missing: 移除阅读列表条目时必须提供 url。");
                }

                profile.ReadingList.RemoveAll(r => string.Equals(r.Url, req.Url.Trim(), StringComparison.OrdinalIgnoreCase));
                break;
            default:
                throw new InvalidOperationException($"browser.bookmark_op_invalid: 不支持的书签操作：{req.Operation}。");
        }

        await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            profileId = profile.ProfileId,
            bookmarks = profile.Bookmarks,
            readingList = profile.ReadingList,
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
        var (fileName, ext, isExecutable, isMinecraftArtifact, riskCategory) = InspectDownloadFileName(req.FileName);

        return JsonSerializer.Serialize(new
        {
            fileName,
            extension = ext,
            autoExecutionBlocked = true,
            requiresExplicitUserSaveConfirm = true,
            handoffToSecurityCenter = isMinecraftArtifact || isExecutable,
            riskCategory,
        }, EclJson.Default);
    }

    private static async Task<string> CommitDownloadAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<DownloadCommitRequest>(payload);
        var (fileName, ext, isExecutable, isMinecraftArtifact, riskCategory) = InspectDownloadFileName(req.FileName);

        var bytes = !string.IsNullOrEmpty(req.ContentBase64)
            ? Convert.FromBase64String(req.ContentBase64)
            : Encoding.UTF8.GetBytes(req.ContentText ?? string.Empty);

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var stagedRelPath = $"downloads/{fileName}";
        var writeResult = await context.WriteTempWorkspaceFileAsync(stagedRelPath, bytes, append: false, cancellationToken).ConfigureAwait(false);
        if (!writeResult.Success)
        {
            throw new InvalidOperationException($"{writeResult.ErrorCode ?? "browser.download_stage_failed"}: {writeResult.ErrorMessage ?? "无法在临时工作区暂存下载文件。"}");
        }

        var exported = false;
        string? exportNote = null;
        if (req.ExportToUser)
        {
            var exportResult = await context.ExportWorkspaceFileAsync(
                new AdditionFileExportRequest(
                    "export",
                    stagedRelPath,
                    SuggestedFileName: fileName,
                    Title: "保存浏览器下载文件"),
                cancellationToken).ConfigureAwait(false);
            exported = exportResult.Success;
            exportNote = exportResult.Success
                ? "已通过宿主保存确认通道导出文件。"
                : $"{exportResult.ErrorCode}: {exportResult.ErrorMessage}";
        }

        return JsonSerializer.Serialize(new
        {
            fileName,
            extension = ext,
            sizeBytes = bytes.Length,
            sha256,
            stagedRelativePath = stagedRelPath,
            autoExecutionBlocked = true,
            handoffToSecurityCenter = isMinecraftArtifact || isExecutable,
            riskCategory,
            exported,
            exportNote,
        }, EclJson.Default);
    }

    private async Task<string> ManageSearchEngineAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<SearchEngineRequest>(payload);
        var op = (req.Operation ?? "list").Trim().ToLowerInvariant();
        string? resolvedUrl = null;
        string? resolvedKind = null;
        string? resolvedEngineId = null;

        switch (op)
        {
            case "list":
                break;
            case "set":
                var targetId = req.EngineId?.Trim().ToLowerInvariant() ?? string.Empty;
                if (!_searchEngines.ContainsKey(targetId))
                {
                    throw new InvalidOperationException($"browser.search_engine_not_found: 找不到搜索引擎 {req.EngineId}。");
                }

                _defaultSearchEngineId = targetId;
                await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
                break;
            case "add-custom":
                var customId = req.EngineId?.Trim().ToLowerInvariant() ?? string.Empty;
                var template = req.SearchUrlTemplate?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(customId) || customId.Length > 32)
                {
                    throw new InvalidOperationException("browser.search_engine_invalid: 自定义搜索引擎 ID 长度须为 1–32 字符。");
                }

                if (_searchEngines.TryGetValue(customId, out var existing) && existing.IsBuiltIn)
                {
                    throw new InvalidOperationException($"browser.search_engine_protected: 不能覆盖内置搜索引擎 {customId}。");
                }

                if (!template.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    !template.Contains("{query}", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("browser.search_template_invalid: 自定义搜索模板必须以 https:// 开头并包含 {query} 占位符。");
                }

                var sampleTest = template.Replace("{query}", "test", StringComparison.Ordinal);
                if (!Uri.TryCreate(sampleTest, UriKind.Absolute, out var validatedUri) || validatedUri.Scheme != "https")
                {
                    throw new InvalidOperationException("browser.search_template_invalid: 自定义搜索模板不是合法的 HTTPS URL。");
                }

                var label = string.IsNullOrWhiteSpace(req.DisplayName) ? customId : req.DisplayName.Trim();
                _searchEngines[customId] = new SearchEngineDefinition(customId, label, template, IsBuiltIn: false);
                if (req.SetAsDefault)
                {
                    _defaultSearchEngineId = customId;
                }

                await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
                break;
            case "remove-custom":
                var rmId = req.EngineId?.Trim().ToLowerInvariant() ?? string.Empty;
                if (!_searchEngines.TryGetValue(rmId, out var toRemove))
                {
                    throw new InvalidOperationException($"browser.search_engine_not_found: 找不到搜索引擎 {req.EngineId}。");
                }

                if (toRemove.IsBuiltIn)
                {
                    throw new InvalidOperationException($"browser.search_engine_protected: 不能移除内置搜索引擎 {rmId}。");
                }

                _searchEngines.Remove(rmId);
                if (string.Equals(_defaultSearchEngineId, rmId, StringComparison.OrdinalIgnoreCase))
                {
                    _defaultSearchEngineId = BuiltInDefaultSearchEngineId;
                }

                await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
                break;
            case "resolve":
                var uri = ResolveAddressOrSearch(req.Query, out resolvedKind, out resolvedEngineId);
                resolvedUrl = uri.AbsoluteUri;
                break;
            default:
                throw new InvalidOperationException($"browser.search_op_invalid: 不支持的搜索引擎操作：{req.Operation}。");
        }

        return JsonSerializer.Serialize(new
        {
            defaultSearchEngineId = _defaultSearchEngineId,
            defaultSearchEngine = _searchEngines[_defaultSearchEngineId],
            engines = _searchEngines.Values.OrderByDescending(e => e.IsBuiltIn).ThenBy(e => e.EngineId, StringComparer.Ordinal).ToArray(),
            shortcuts = QuickSearchShortcuts.Select(kv => new { prefix = kv.Key, label = kv.Value.Label, template = kv.Value.Template }).ToArray(),
            resolvedUrl,
            resolvedKind,
            resolvedEngineId,
        }, EclJson.Default);
    }

    private async Task<string> NavigateAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<NavigateRequest>(payload);
        var uri = ResolveAddressOrSearch(req.Url, out var resolvedKind, out var searchEngineId);

        var decision = _filter.EvaluateUrl(uri, _userRules, _importedRules);
        var profile = _profiles[_activeProfileId];
        string? tabId = null;

        if (decision.Action == "Allow")
        {
            var tab = CreateTab(uri);
            tabId = tab.TabId;
            profile.Tabs.Add(tab);
            profile.ActiveTabId = tab.TabId;
            RecordHistory(profile, uri);
            await PersistProfileMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        }

        return JsonSerializer.Serialize(new
        {
            profileId = profile.ProfileId,
            tabId,
            resolvedKind,
            searchEngineId,
            resolvedUrl = uri.AbsoluteUri,
            decision,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private Uri ResolveAddressOrSearch(string? rawInput, out string resolvedKind, out string? searchEngineId)
    {
        var input = rawInput?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new InvalidOperationException("browser.url_invalid: 请输入网页地址或搜索关键词。");
        }

        // 1. 显式快捷搜索前缀（@mcw / @wiki / @mod）
        var firstSpace = input.IndexOf(' ');
        if (firstSpace > 0 && QuickSearchShortcuts.TryGetValue(input[..firstSpace], out var shortcut))
        {
            var keyword = input[(firstSpace + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                resolvedKind = "shortcut-search";
                searchEngineId = input[..firstSpace].ToLowerInvariant();
                var target = shortcut.Template.Replace("{query}", Uri.EscapeDataString(keyword), StringComparison.Ordinal);
                return new Uri(target, UriKind.Absolute);
            }
        }

        // 2. 显式协议 URL：只放行 http/https，严禁 javascript:/file:/data:/ftp:
        if (input.Contains("://", StringComparison.Ordinal) ||
            input.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase))
        {
            var direct = ParseHttpUri(input);
            resolvedKind = "direct-url";
            searchEngineId = null;
            return direct;
        }

        // 3. 无空格且具备域名点号（如 minecraft.wiki 或 modrinth.com/mods）自动补全 https://
        if (!input.Any(char.IsWhiteSpace) && LooksLikeDomain(input) &&
            Uri.TryCreate("https://" + input, UriKind.Absolute, out var inferred) &&
            inferred.Scheme == "https")
        {
            resolvedKind = "inferred-https";
            searchEngineId = null;
            return inferred;
        }

        // 4. 其余关键词走默认搜索引擎（默认 Bing）
        var engine = _searchEngines[_defaultSearchEngineId];
        resolvedKind = "search-query";
        searchEngineId = engine.EngineId;
        var searchUrl = engine.SearchUrlTemplate.Replace("{query}", Uri.EscapeDataString(input), StringComparison.Ordinal);
        return new Uri(searchUrl, UriKind.Absolute);
    }

    private static bool LooksLikeDomain(string candidate)
    {
        var hostPart = candidate.Split(['/', '?', '#'], 2)[0];
        var dot = hostPart.LastIndexOf('.');
        if (dot <= 0 || dot >= hostPart.Length - 2)
        {
            return false;
        }

        var tld = hostPart[(dot + 1)..];
        return tld.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'));
    }

    private static (string FileName, string Ext, bool IsExecutable, bool IsMinecraftArtifact, string RiskCategory) InspectDownloadFileName(string? rawName)
    {
        var fileName = rawName?.Trim() ?? string.Empty;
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
        var riskCategory = isExecutable ? "ExecutableWarning" : isMinecraftArtifact ? "MinecraftArtifactScanRecommended" : "StandardFile";
        return (fileName, ext, isExecutable, isMinecraftArtifact, riskCategory);
    }

    private static Uri ParseHttpUri(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            throw new InvalidOperationException($"browser.url_invalid: 仅支持 http/https 绝对地址：{rawUrl}");
        }

        return uri;
    }

    private static string NormalizeProtectionLayer(string? layer) =>
        layer?.Trim().ToLowerInvariant() switch
        {
            "privacy" => "Privacy",
            "annoyances" => "Annoyances",
            _ => "Advertisement",
        };

    private static BrowserTab CreateTab(Uri uri) => new()
    {
        TabId = "tab-" + Guid.NewGuid().ToString("N")[..8],
        Url = uri.ToString(),
        Title = uri.Host,
        OpenedAtUtc = DateTimeOffset.UtcNow,
        HistoryStack = [uri.ToString()],
        HistoryIndex = 0,
    };

    private static BrowserTab? ResolveTargetTab(BrowserProfileState profile, string? requestedTabId)
    {
        if (!string.IsNullOrWhiteSpace(requestedTabId))
        {
            return profile.Tabs.FirstOrDefault(t => string.Equals(t.TabId, requestedTabId.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(profile.ActiveTabId))
        {
            return profile.Tabs.FirstOrDefault(t => string.Equals(t.TabId, profile.ActiveTabId, StringComparison.OrdinalIgnoreCase));
        }

        return profile.Tabs.LastOrDefault();
    }

    private static void RecordHistory(BrowserProfileState profile, Uri uri)
    {
        if (!profile.IsTemporary)
        {
            profile.History.Add(new HistoryItem(uri.ToString(), DateTimeOffset.UtcNow));
        }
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
            var persistent = _profiles.Values.Where(p => !p.IsTemporary).ToList();
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new PersistedBrowserState
            {
                ActiveProfileId = _profiles.TryGetValue(_activeProfileId, out var active) && active.IsTemporary ? "default" : _activeProfileId,
                DefaultSearchEngineId = _defaultSearchEngineId,
                CustomSearchEngines = _searchEngines.Values.Where(e => !e.IsBuiltIn).ToList(),
                Profiles = persistent,
                UserRules = _userRules,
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
                    text = $"当前 Profile：{active.DisplayName} · 默认搜索：{_searchEngines[_defaultSearchEngineId].DisplayName}（标签 {active.Tabs.Count} / 书签 {active.Bookmarks.Count} / 阅读列表 {active.ReadingList.Count} / 历史 {active.History.Count} / 规则 {_userRules.Count + _importedRules.Count}） · 运行时安全基线 Chromium M{MinimumChromiumMajor}+（沙箱强制开启）",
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

    private sealed record DetectedBrowserRuntime(string RuntimeName, string BinaryName, string Version, int MajorVersion, bool MeetsSecurityFloor);
    private sealed record SearchEngineDefinition(string EngineId, string DisplayName, string SearchUrlTemplate, bool IsBuiltIn);
    private sealed record BookmarkEntry(string Url, string Title, string Folder, DateTimeOffset SavedAtUtc);
    private sealed record HistoryItem(string Url, DateTimeOffset VisitedAtUtc);

    private sealed class BrowserTab
    {
        public string TabId { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public DateTimeOffset OpenedAtUtc { get; set; }
        public List<string> HistoryStack { get; set; } = [];
        public int HistoryIndex { get; set; }
    }

    private sealed class BrowserProfileState
    {
        public string ProfileId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsTemporary { get; set; }
        public string? ActiveTabId { get; set; }
        public List<BrowserTab> Tabs { get; set; } = [];
        public List<BookmarkEntry> Bookmarks { get; set; } = [];
        public List<BookmarkEntry> ReadingList { get; set; } = [];
        public List<HistoryItem> History { get; set; } = [];
        public Dictionary<string, string> SitePermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class PersistedBrowserState
    {
        public string? ActiveProfileId { get; set; }
        public string? DefaultSearchEngineId { get; set; }
        public List<SearchEngineDefinition>? CustomSearchEngines { get; set; }
        public List<BrowserProfileState>? Profiles { get; set; }
        public List<UserRuleEntry>? UserRules { get; set; }
    }

    private sealed class SearchEngineRequest
    {
        public string? Operation { get; set; }
        public string? EngineId { get; set; }
        public string? DisplayName { get; set; }
        public string? SearchUrlTemplate { get; set; }
        public bool SetAsDefault { get; set; }
        public string? Query { get; set; }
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

    private sealed class ImportFilterListRequest
    {
        public string? ListId { get; set; }
        public string? SourceName { get; set; }
        public string? License { get; set; }
        public string? Layer { get; set; }
        public string? RawText { get; set; }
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

    private sealed class TabManageRequest
    {
        public string? Operation { get; set; }
        public string? TabId { get; set; }
        public string? Url { get; set; }
    }

    private sealed class BookmarkManageRequest
    {
        public string? Operation { get; set; }
        public string? Url { get; set; }
        public string? Title { get; set; }
        public string? Folder { get; set; }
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

    private sealed class DownloadCommitRequest
    {
        public string? FileName { get; set; }
        public string? ContentText { get; set; }
        public string? ContentBase64 { get; set; }
        public bool ExportToUser { get; set; }
    }

    private sealed class NavigateRequest
    {
        public string? Url { get; set; }
    }
}
