// SPDX-License-Identifier: GPL-3.0-only

using System.Net;

namespace Ecl.Core.Privacy;

/// <summary>跨境数据传输告知与同意状态。</summary>
public enum CrossBorderConsentStatus
{
    Unset,
    Accepted,
    Declined,
}

/// <summary>跨境数据传输拦截的统一错误码与说明。</summary>
public static class CrossBorderErrors
{
    public const string DeclinedCode = "privacy.cross_border_declined";

    public const string DeclinedMessage =
        "已拒绝跨境数据传输，当前处于受限模式。如需使用此功能，请在“设置 → 常规 → 跨境数据传输与合规”中重新阅读并同意告知书。";
}

/// <summary>
/// 只读跨境数据传输策略边界：供网络层、认证层、外观层、更新检查与 GitHub 网关统一执行硬拦截。
/// </summary>
public interface ICrossBorderTransferPolicy
{
    CrossBorderConsentStatus Status { get; }

    bool IsRestricted => Status == CrossBorderConsentStatus.Declined;

    string NoticeVersion { get; }

    bool IsHostAllowed(Uri uri);

    event EventHandler? Changed;
}

/// <summary>跨境数据传输告知与同意状态管理（含首次/重装征询与设置页撤回/恢复）。</summary>
public interface ICrossBorderConsentService : ICrossBorderTransferPolicy
{
    string CurrentNoticeVersion { get; }

    bool NeedsPrompt { get; }

    string? CurrentInstallInstanceId { get; }

    string? ConsentedInstallInstanceId { get; }

    void Accept();

    void Decline();
}

/// <summary>
/// 主机分类器：在受限模式下只放行本机回环与已知境内公共下载镜像，其余境外或未知公网主机默认拦截。
/// </summary>
public static class CrossBorderHostClassifier
{
    private static readonly string[] DomesticMirrorHosts =
    [
        "bmclapi2.bangbang93.com",
        "download.mcbbs.net",
        "mirrors.tuna.tsinghua.edu.cn",
        "mirrors.ustc.edu.cn",
        "mirrors.bfsu.edu.cn",
    ];

    private static readonly string[] DomesticMirrorSuffixes =
    [
        ".bangbang93.com",
        ".mirror.aliyuncs.com",
    ];

    public static bool IsAllowedInRestrictedMode(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        var host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        if (IsLoopbackHost(uri, host))
        {
            return true;
        }

        foreach (var allowed in DomesticMirrorHosts)
        {
            if (string.Equals(host, allowed, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (var suffix in DomesticMirrorSuffixes)
        {
            if (host.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLoopbackHost(Uri uri, string normalizedHost)
    {
        if (uri.IsLoopback
            || string.Equals(normalizedHost, "localhost", StringComparison.Ordinal)
            || normalizedHost.EndsWith(".localhost", StringComparison.Ordinal))
        {
            return true;
        }

        return IPAddress.TryParse(normalizedHost.Trim('[', ']'), out var address)
               && IPAddress.IsLoopback(address);
    }
}
