// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Configuration;
using Ecl.Configuration.Settings;

namespace Ecl.App.Tests.Support;

/// <summary>
/// 只保存原始字符串的内存设置服务：足够覆盖页面读取频道/开关与写入断言，
/// 不复制真实设置服务的元数据、可见性或持久化逻辑。
/// </summary>
internal sealed class FakeSettingsService : ISettingsService
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    /// <summary>与真实选项定义一致的默认值；未写入的键按默认值读取。</summary>
    public Dictionary<string, string> Defaults { get; } = new(StringComparer.Ordinal)
    {
        ["launcher.checkUpdates"] = "true",
        ["launcher.updateChannel"] = "main",
        // F-12：桌面生命周期键的默认值必须与 LauncherOptionsProvider 一致，
        // 否则测试会隐式依赖“未配置 = false”这种与真实设置不同的行为。
        ["launcher.startWithWindows"] = "false",
        ["launcher.startMinimizedToTray"] = "false",
        ["launcher.showHomeOnStartup"] = "true",
        ["launcher.closeButtonAction"] = "ask",
        ["launcher.minimizeAction"] = "taskbar",
        ["launcher.confirmOnClose"] = "true",
        ["launcher.updateCheckInterval"] = "startup",
        ["launcher.notifyTaskCompleted"] = "true",
        ["launcher.notifyTaskFailed"] = "true",
        ["launcher.notifyBackgroundTasks"] = "true",
        ["launcher.showOperationHints"] = "true",
        ["launcher.confirmOrdinaryActions"] = "true",
        ["launcher.autoCloseSuccessDialogs"] = "false",
        ["launcher.update.lastCheckedAt"] = string.Empty,
        ["launcher.update.lastCheckedChannel"] = string.Empty,
        // ADR 0056：Rail 默认折叠、默认 Inspector。
        ["shell.auxiliaryRail.expanded"] = "false",
        ["shell.auxiliaryRail.mode"] = "inspector",
        // ADR 0073：主题模式默认跟随系统。
        ["launcher.themeMode"] = "system",
        // 跨境数据传输告知与同意状态默认未设置。
        ["privacy.crossBorderConsent.status"] = "unset",
        ["privacy.crossBorderConsent.noticeVersion"] = string.Empty,
        ["privacy.crossBorderConsent.installInstanceId"] = string.Empty,
    };

    public IReadOnlyList<OptionDefinition> GetDefinitions(OptionScope? scope = null) => [];

    public OptionDefinition GetDefinition(string key) => throw new KeyNotFoundException(key);

    public T? Get<T>(string key, string? instanceId = null)
    {
        var raw = GetRawString(key, instanceId);
        if (string.IsNullOrEmpty(raw))
        {
            return default;
        }

        if (typeof(T) == typeof(bool))
        {
            return (T)(object)bool.Parse(raw);
        }

        if (typeof(T) == typeof(string))
        {
            return (T)(object)raw;
        }

        return default;
    }

    public string GetRawString(string key, string? instanceId = null) =>
        Values.TryGetValue(key, out var value)
            ? value
            : Defaults.TryGetValue(key, out var fallback) ? fallback : string.Empty;

    public SettingsValueSource GetSource(string key, string? instanceId = null) =>
        Values.ContainsKey(key) ? SettingsValueSource.Global : SettingsValueSource.Default;

    public bool IsVisible(OptionDefinition definition, string? instanceId = null) => true;

    public bool TrySetRaw(string key, string? rawValue, string? instanceId, out string? error)
    {
        if (rawValue is null)
        {
            Values.Remove(key);
        }
        else
        {
            Values[key] = rawValue;
        }

        error = null;
        return true;
    }

    public bool TryClear(string key, string? instanceId, out string? error)
    {
        Values.Remove(key);
        error = null;
        return true;
    }

    public event EventHandler<SettingsChangedEventArgs>? Changed;

    /// <summary>模拟设置服务在写入成功后触发的变更通知。</summary>
    public void RaiseChanged(string key, string? instanceId = null) =>
        Changed?.Invoke(this, new SettingsChangedEventArgs(key, instanceId));
}
