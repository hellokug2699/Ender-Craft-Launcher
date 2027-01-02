// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Configuration.Settings;
using Ecl.Core.Privacy;

namespace Ecl.Configuration.Privacy;

/// <summary>
/// 跨境数据传输告知与同意服务：
/// - 决定持久化于全局配置（OTA 升级保留，卸载清除）；
/// - 同时绑定安装清单中的 <c>installInstanceId</c>（覆盖重装会生成新 ID 并重新征询）；
/// - 告知书版本变化时同样重新征询。
/// </summary>
public sealed class CrossBorderConsentService : ICrossBorderConsentService
{
    public const string LatestNoticeVersion = "2027-01-02";

    private readonly ISettingsService _settings;
    private readonly Func<string?> _installInstanceIdProvider;

    public CrossBorderConsentService(
        ISettingsService settings,
        Func<string?>? installInstanceIdProvider = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _installInstanceIdProvider = installInstanceIdProvider ?? (() => null);
    }

    public string CurrentNoticeVersion => LatestNoticeVersion;

    public CrossBorderConsentStatus Status => ParseStatus(_settings.Get<string>(LauncherKeys.CrossBorderConsentStatus));

    public bool IsRestricted => Status == CrossBorderConsentStatus.Declined;

    public string NoticeVersion => _settings.Get<string>(LauncherKeys.CrossBorderConsentNoticeVersion) ?? string.Empty;

    public string? CurrentInstallInstanceId
    {
        get
        {
            var raw = _installInstanceIdProvider();
            return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        }
    }

    public string? ConsentedInstallInstanceId
    {
        get
        {
            var raw = _settings.Get<string>(LauncherKeys.CrossBorderConsentInstallId);
            return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        }
    }

    public bool NeedsPrompt
    {
        get
        {
            if (Status == CrossBorderConsentStatus.Unset)
            {
                return true;
            }

            if (!string.Equals(NoticeVersion, CurrentNoticeVersion, StringComparison.Ordinal))
            {
                return true;
            }

            var currentInstall = CurrentInstallInstanceId;
            if (currentInstall is not null &&
                !string.Equals(ConsentedInstallInstanceId, currentInstall, StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }
    }

    public event EventHandler? Changed;

    public bool IsHostAllowed(Uri uri) =>
        !IsRestricted || CrossBorderHostClassifier.IsAllowedInRestrictedMode(uri);

    public void Accept() => SaveDecision(LauncherKeys.CrossBorderConsentStatuses.Accepted);

    public void Decline() => SaveDecision(LauncherKeys.CrossBorderConsentStatuses.Declined);

    private void SaveDecision(string statusValue)
    {
        _settings.TrySetRaw(LauncherKeys.CrossBorderConsentStatus, statusValue, null, out _);
        _settings.TrySetRaw(LauncherKeys.CrossBorderConsentNoticeVersion, CurrentNoticeVersion, null, out _);
        _settings.TrySetRaw(LauncherKeys.CrossBorderConsentInstallId, CurrentInstallInstanceId ?? string.Empty, null, out _);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static CrossBorderConsentStatus ParseStatus(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            LauncherKeys.CrossBorderConsentStatuses.Accepted => CrossBorderConsentStatus.Accepted,
            LauncherKeys.CrossBorderConsentStatuses.Declined => CrossBorderConsentStatus.Declined,
            _ => CrossBorderConsentStatus.Unset,
        };
}
