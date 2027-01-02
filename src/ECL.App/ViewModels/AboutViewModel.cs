// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.App.Services.Updates;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.App.ViewModels;

/// <summary>关于页 Windows Update 下拉选项项。</summary>
public sealed record AboutUpdateChoice(string Value, string DisplayName, string Description)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// 关于与 ECL 更新页面（Windows Update 风格排布）。
///
/// - 顶部以 Windows Update 形式集中呈现更新状态、检查/下载安装/重启操作，以及自动检查、自动更新、
///   更新通道（Stable→main / Beta→dev / Nightly→nightly）与检查周期设置；
/// - 其余区块保持单栏排布：项目信息与原生项目中心、开源许可证、第三方组件清单与集体署名。
/// </summary>
public sealed partial class AboutViewModel : ObservableObject
{
    /// <summary>原生 GitHub 项目中心所属 Feature Addition。</summary>
    public const string ProjectCenterAdditionId = "ecl.github-project-center";

    private const string RepositoryUrl = "https://github.com/hellokug2699/Ender-Craft-Launcher";
    private const string DocumentationUrl = "https://github.com/hellokug2699/Ender-Craft-Launcher/tree/nightly/docs";
    private const string LicenseUrl = "https://github.com/hellokug2699/Ender-Craft-Launcher/blob/nightly/LICENSE";
    private const string ContributorsUrl = "https://github.com/hellokug2699/Ender-Craft-Launcher/graphs/contributors";
    private const string FontLicenseFileName = "HarmonyOS_Sans_LICENSE.txt";

    private readonly IUpdateCheckScheduler _scheduler;
    private readonly ISettingsService _settings;
    private readonly IAdditionsService _additions;
    private readonly IExternalLinkService _links;
    private readonly ILocalizer _localizer;
    private readonly ILogger<AboutViewModel> _logger;
    private readonly IAppUpdateService? _appUpdate;
    private readonly IDialogService? _dialogs;

    private bool _syncingSettings;
    private UpdateCheckReport? _availableReport;
    private AppUpdateResult? _pendingRestartResult;
    private CancellationTokenSource? _installCts;

    public AboutViewModel(
        IUpdateCheckScheduler scheduler,
        ISettingsService settings,
        IAdditionsService additions,
        IExternalLinkService links,
        ILocalizer localizer,
        ILogger<AboutViewModel>? logger = null,
        IAppUpdateService? appUpdate = null,
        IDialogService? dialogs = null)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(localizer);

        _scheduler = scheduler;
        _settings = settings;
        _additions = additions;
        _links = links;
        _localizer = localizer;
        _logger = logger ?? NullLogger<AboutViewModel>.Instance;
        _appUpdate = appUpdate;
        _dialogs = dialogs;

        ProjectName = _localizer.Get("about.projectName");
        Tagline = _localizer.Get("about.subtitle");
        ProjectDescription = _localizer.Get("about.projectDescription");
        VersionText = BuildInfo.Version;
        ArchitectureText = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "ARM64",
            Architecture.X86 => "x86",
            Architecture.Arm => "ARM",
            _ => string.Empty,
        };
        BuildTimeText = BuildInfo.BuildTime ?? string.Empty;
        CopyrightText = typeof(AboutViewModel).Assembly
            .GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? string.Empty;
        LicenseName = _localizer.Get("about.license.name");
        ContributorsName = _localizer.Get("about.contributors.name");
        UpdateHeadlineText = _localizer.Get("about.update.headline.idle");
        UpdateStatusText = _localizer.Get("about.update.idle");
        LastCheckedText = _localizer.Get("settings.page.general.update.lastCheckedNever");

        UpdateChannelChoices =
        [
            new("main", _localizer.Get("about.update.channel.main"), "main"),
            new("dev", _localizer.Get("about.update.channel.dev"), "dev"),
            new("nightly", _localizer.Get("about.update.channel.nightly"), "nightly"),
        ];

        UpdateIntervalChoices =
        [
            new(LauncherKeys.UpdateCheckIntervals.Startup, _localizer.Get("option.launcher.updateCheckInterval.startup"), LauncherKeys.UpdateCheckIntervals.Startup),
            new(LauncherKeys.UpdateCheckIntervals.Daily, _localizer.Get("option.launcher.updateCheckInterval.daily"), LauncherKeys.UpdateCheckIntervals.Daily),
            new(LauncherKeys.UpdateCheckIntervals.Weekly, _localizer.Get("option.launcher.updateCheckInterval.weekly"), LauncherKeys.UpdateCheckIntervals.Weekly),
        ];

        _selectedUpdateChannel = UpdateChannelChoices[0];
        _selectedUpdateInterval = UpdateIntervalChoices[0];

        var fontLicensePath = Path.Combine(AppContext.BaseDirectory, "Fonts", FontLicenseFileName);
        ThirdPartyComponents.Add(new ThirdPartyComponentViewModel(
            _localizer.Get("about.thirdParty.font.name"),
            _localizer.Get("about.thirdParty.versionUnknown"),
            _localizer.Get("about.thirdParty.font.license"),
            _localizer.Get("about.thirdParty.font.copyright"),
            fontLicensePath,
            File.Exists(fontLicensePath)));

        Activate();
    }

    /// <summary>打开设置中心「扩展管理」的入口；由 Shell 注入，页面不自行导航。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    public string ProjectName { get; }

    public string Tagline { get; }

    public string ProjectDescription { get; }

    public string VersionText { get; }

    public string ArchitectureText { get; }

    public string BuildTimeText { get; }

    public bool HasBuildTime => !string.IsNullOrWhiteSpace(BuildTimeText);

    public string LicenseName { get; }

    public string CopyrightText { get; }

    public string ContributorsName { get; }

    public IReadOnlyList<AboutUpdateChoice> UpdateChannelChoices { get; }

    public IReadOnlyList<AboutUpdateChoice> UpdateIntervalChoices { get; }

    public ObservableCollection<ThirdPartyComponentViewModel> ThirdPartyComponents { get; } = [];

    /// <summary>页面级状态：外部链接或第三方许可证打开失败原因；成功时清空。</summary>
    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _channelText = string.Empty;

    [ObservableProperty]
    private string _updateHeadlineText;

    [ObservableProperty]
    private string _updateStatusText;

    [ObservableProperty]
    private string _updateDetailText = string.Empty;

    [ObservableProperty]
    private string _lastCheckedText;

    [ObservableProperty]
    private string _updateBadgeText = "ECL";

    [ObservableProperty]
    private bool _isCheckingUpdates;

    [ObservableProperty]
    private bool _isInstallingUpdate;

    [ObservableProperty]
    private bool _canCheckForUpdates = true;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private bool _isRestartPending;

    [ObservableProperty]
    private double _updateProgressPercentage;

    [ObservableProperty]
    private bool _isUpdateProgressIndeterminate = true;

    [ObservableProperty]
    private bool _canRollbackUpdate;

    [ObservableProperty]
    private string _rollbackVersion = string.Empty;

    [ObservableProperty]
    private bool _autoCheckUpdates = true;

    [ObservableProperty]
    private bool _autoInstallUpdates;

    [ObservableProperty]
    private AboutUpdateChoice? _selectedUpdateChannel;

    [ObservableProperty]
    private AboutUpdateChoice? _selectedUpdateInterval;

    [ObservableProperty]
    private string _projectCenterStatusText = string.Empty;

    [ObservableProperty]
    private string _projectCenterRequirementText = string.Empty;

    [ObservableProperty]
    private string _projectCenterDetailText = string.Empty;

    public string CheckUpdatesText => IsCheckingUpdates
        ? _localizer.Get("about.update.checking")
        : _localizer.Get("about.update.check");

    public string InstallUpdateText => IsInstallingUpdate
        ? _localizer.Get("about.update.installing")
        : _localizer.Get("about.update.install");

    public string RollbackButtonText => string.IsNullOrWhiteSpace(RollbackVersion)
        ? _localizer.Get("about.update.rollback")
        : _localizer.Get("about.update.rollbackTo", RollbackVersion);

    public bool IsUpdateBusy => IsCheckingUpdates || IsInstallingUpdate;

    /// <summary>手动检查更新按钮在空闲时始终可用，便于用户在关闭自动检查时主动核对。</summary>
    public bool IsUpdateCheckButtonEnabled => CanCheckForUpdates && !IsUpdateBusy;

    public bool CanInstallUpdate => IsUpdateAvailable && !IsUpdateBusy && !IsRestartPending && _appUpdate is not null;

    public bool CanEditAutoUpdateOptions => AutoCheckUpdates;

    public bool HasStatusMessage => !string.IsNullOrEmpty(StatusMessage);

    public bool HasUpdateDetail => !string.IsNullOrEmpty(UpdateDetailText);

    /// <summary>
    /// 进入页面时刷新可离线读取的真实状态：更新偏好、最近检查结果、待重启状态与项目中心状态。
    /// 不发起网络请求；检查或下载更新只由用户显式操作或后台调度触发。
    /// </summary>
    public void Activate()
    {
        RefreshUpdateSettingsFromStore();

        if (_scheduler.LastAutoUpdateResult is { Success: true, RestartRequired: true } autoApplied)
        {
            _pendingRestartResult = autoApplied;
            IsRestartPending = true;
            IsUpdateAvailable = false;
            UpdateHeadlineText = _localizer.Get("about.update.readyTitle");
            UpdateStatusText = autoApplied.Message ?? _localizer.Get("about.update.readyRestart", autoApplied.InstalledVersion ?? string.Empty);
            UpdateDetailText = string.Empty;
            UpdateBadgeText = "✓";
            OnPropertyChanged(nameof(HasUpdateDetail));
        }
        else if (_scheduler.LastReport is { } lastReport)
        {
            ApplyReport(lastReport);
        }

        RefreshChannelDisplay();
        RefreshLastCheckedText();
        RefreshRollbackAvailability();
        RefreshProjectCenterState();
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsUpdateBusy || !CanCheckForUpdates)
        {
            return;
        }

        IsCheckingUpdates = true;
        StatusMessage = string.Empty;
        UpdateHeadlineText = _localizer.Get("about.update.checking");
        UpdateStatusText = _localizer.Get("about.update.checking");
        UpdateDetailText = string.Empty;
        UpdateBadgeText = "↻";
        OnPropertyChanged(nameof(HasUpdateDetail));

        try
        {
            var report = await _scheduler.CheckNowAsync(userInitiated: true).ConfigureAwait(true);
            if (report is null)
            {
                UpdateHeadlineText = _localizer.Get("about.update.headline.failed");
                UpdateStatusText = _localizer.Get("about.update.failedNoReport");
                UpdateDetailText = string.Empty;
                UpdateBadgeText = "!";
                CanCheckForUpdates = true;
                OnPropertyChanged(nameof(HasUpdateDetail));
                return;
            }

            ApplyReport(report);
            RefreshLastCheckedText();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "关于页更新检查失败。");
            UpdateHeadlineText = _localizer.Get("about.update.headline.failed");
            UpdateStatusText = _localizer.Get("about.update.failed", exception.Message);
            UpdateDetailText = string.Empty;
            UpdateBadgeText = "!";
            CanCheckForUpdates = true;
            OnPropertyChanged(nameof(HasUpdateDetail));
        }
        finally
        {
            IsCheckingUpdates = false;
            OnPropertyChanged(nameof(CheckUpdatesText));
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (IsUpdateBusy || _appUpdate is null || _availableReport is not { } report)
        {
            return;
        }

        IsInstallingUpdate = true;
        UpdateProgressPercentage = 0;
        IsUpdateProgressIndeterminate = true;
        StatusMessage = string.Empty;
        UpdateHeadlineText = _localizer.Get("about.update.installing");
        UpdateStatusText = _localizer.Get("about.update.downloading", report.AvailableVersion ?? string.Empty);
        UpdateBadgeText = "↓";

        using var cts = new CancellationTokenSource();
        _installCts = cts;

        var progress = new Progress<AppUpdateProgress>(step =>
        {
            UpdateStatusText = step.Message;
            if (step.Percentage is { } pct)
            {
                UpdateProgressPercentage = pct;
                IsUpdateProgressIndeterminate = false;
            }
            else
            {
                IsUpdateProgressIndeterminate = true;
            }
        });

        try
        {
            var result = await _appUpdate.DownloadAndApplyAsync(report, progress, cts.Token).ConfigureAwait(true);
            if (!result.Success)
            {
                if (result.ErrorCode == "update.cancelled")
                {
                    UpdateHeadlineText = _localizer.Get("about.update.headline.idle");
                    UpdateStatusText = _localizer.Get("about.update.cancelled");
                    UpdateBadgeText = "ECL";
                    return;
                }

                UpdateHeadlineText = _localizer.Get("about.update.headline.failed");
                UpdateStatusText = _localizer.Get("about.update.installFailed", result.Message ?? result.ErrorCode ?? string.Empty);
                UpdateBadgeText = "!";
                return;
            }

            _pendingRestartResult = result;
            IsRestartPending = result.RestartRequired;
            IsUpdateAvailable = false;
            UpdateProgressPercentage = 100;
            IsUpdateProgressIndeterminate = false;
            UpdateHeadlineText = _localizer.Get("about.update.readyTitle");
            UpdateStatusText = result.Message ?? _localizer.Get("about.update.readyRestart", result.InstalledVersion ?? string.Empty);
            UpdateDetailText = string.Empty;
            UpdateBadgeText = "✓";
            RefreshRollbackAvailability();
            OnPropertyChanged(nameof(HasUpdateDetail));
        }
        catch (OperationCanceledException)
        {
            UpdateHeadlineText = _localizer.Get("about.update.headline.idle");
            UpdateStatusText = _localizer.Get("about.update.cancelled");
            UpdateBadgeText = "ECL";
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "应用内下载并安装更新失败。");
            UpdateHeadlineText = _localizer.Get("about.update.headline.failed");
            UpdateStatusText = _localizer.Get("about.update.installFailed", exception.Message);
            UpdateBadgeText = "!";
        }
        finally
        {
            if (ReferenceEquals(_installCts, cts))
            {
                _installCts = null;
            }

            IsInstallingUpdate = false;
            OnPropertyChanged(nameof(InstallUpdateText));
        }
    }

    [RelayCommand]
    private void CancelUpdate() => _installCts?.Cancel();

    [RelayCommand]
    private async Task RollbackUpdateAsync()
    {
        if (IsUpdateBusy || _appUpdate is null || !_appUpdate.CanRollback(out var previousVersion) ||
            string.IsNullOrWhiteSpace(previousVersion))
        {
            RefreshRollbackAvailability();
            return;
        }

        if (_dialogs is not null &&
            !_dialogs.Confirm(
                _localizer.Get("about.update.rollbackConfirmTitle"),
                _localizer.Get("about.update.rollbackConfirmMessage", previousVersion),
                acknowledgementToken: null))
        {
            return;
        }

        IsInstallingUpdate = true;
        IsUpdateProgressIndeterminate = true;
        StatusMessage = string.Empty;
        try
        {
            var result = await _appUpdate.RollbackAsync().ConfigureAwait(true);
            if (!result.Success)
            {
                UpdateHeadlineText = _localizer.Get("about.update.headline.failed");
                UpdateStatusText = _localizer.Get("about.update.rollbackFailed", result.Message ?? result.ErrorCode ?? string.Empty);
                UpdateBadgeText = "!";
                return;
            }

            _pendingRestartResult = result;
            IsRestartPending = result.RestartRequired;
            IsUpdateAvailable = false;
            UpdateHeadlineText = _localizer.Get("about.update.readyTitle");
            UpdateStatusText = result.Message ?? _localizer.Get("about.update.readyRestart", result.InstalledVersion ?? string.Empty);
            UpdateBadgeText = "✓";
            RefreshRollbackAvailability();
        }
        finally
        {
            IsInstallingUpdate = false;
            OnPropertyChanged(nameof(InstallUpdateText));
        }
    }

    private void RefreshRollbackAvailability()
    {
        if (_appUpdate is not null && !IsRestartPending && _appUpdate.CanRollback(out var prev) &&
            !string.IsNullOrWhiteSpace(prev))
        {
            RollbackVersion = prev;
            CanRollbackUpdate = true;
        }
        else
        {
            RollbackVersion = string.Empty;
            CanRollbackUpdate = false;
        }

        OnPropertyChanged(nameof(RollbackButtonText));
    }

    [RelayCommand]
    private void RestartToApplyUpdate()
    {
        if (_appUpdate is null || _pendingRestartResult is not { } pending)
        {
            return;
        }

        if (!_appUpdate.RestartToApply(pending))
        {
            StatusMessage = _localizer.Get("about.update.restartManualHint");
            OnPropertyChanged(nameof(HasStatusMessage));
        }
    }

    [RelayCommand]
    private void OpenRepository() => OpenExternal(RepositoryUrl);

    [RelayCommand]
    private void OpenDocumentation() => OpenExternal(DocumentationUrl);

    [RelayCommand]
    private void OpenLicense() => OpenExternal(LicenseUrl);

    [RelayCommand]
    private void OpenContributors() => OpenExternal(ContributorsUrl);

    [RelayCommand]
    private void OpenProjectCenterManagement() => OpenAdditionsManagement?.Invoke();

    [RelayCommand]
    private void OpenThirdPartyLicense(ThirdPartyComponentViewModel? component)
    {
        if (component is null)
        {
            return;
        }

        if (!component.HasLicenseText)
        {
            StatusMessage = _localizer.Get("about.thirdParty.missingLicense");
            OnPropertyChanged(nameof(HasStatusMessage));
            return;
        }

        OpenExternal(component.LicensePath);
    }

    partial void OnAutoCheckUpdatesChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditAutoUpdateOptions));
        if (_syncingSettings)
        {
            return;
        }

        _settings.TrySetRaw(LauncherKeys.CheckUpdates, value ? "true" : "false", null, out _);
        if (!value && !IsUpdateAvailable && !IsRestartPending)
        {
            UpdateHeadlineText = _localizer.Get("about.update.headline.paused");
            UpdateStatusText = _localizer.Get("about.update.disabled");
            UpdateDetailText = string.Empty;
            OnPropertyChanged(nameof(HasUpdateDetail));
        }
        else if (value && !IsUpdateAvailable && !IsRestartPending)
        {
            UpdateHeadlineText = _localizer.Get("about.update.headline.idle");
            UpdateStatusText = _localizer.Get("about.update.idle");
        }
    }

    partial void OnAutoInstallUpdatesChanged(bool value)
    {
        if (_syncingSettings)
        {
            return;
        }

        _settings.TrySetRaw(LauncherKeys.AutoUpdate, value ? "true" : "false", null, out _);
    }

    partial void OnSelectedUpdateChannelChanged(AboutUpdateChoice? value)
    {
        if (_syncingSettings || value is null)
        {
            return;
        }

        _settings.TrySetRaw(LauncherKeys.UpdateChannel, value.Value, null, out _);
        RefreshChannelDisplay();
    }

    partial void OnSelectedUpdateIntervalChanged(AboutUpdateChoice? value)
    {
        if (_syncingSettings || value is null)
        {
            return;
        }

        _settings.TrySetRaw(LauncherKeys.UpdateCheckInterval, value.Value, null, out _);
    }

    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasStatusMessage));

    partial void OnIsCheckingUpdatesChanged(bool value)
    {
        OnPropertyChanged(nameof(CheckUpdatesText));
        OnPropertyChanged(nameof(IsUpdateBusy));
        OnPropertyChanged(nameof(IsUpdateCheckButtonEnabled));
        OnPropertyChanged(nameof(CanInstallUpdate));
    }

    partial void OnIsInstallingUpdateChanged(bool value)
    {
        OnPropertyChanged(nameof(InstallUpdateText));
        OnPropertyChanged(nameof(IsUpdateBusy));
        OnPropertyChanged(nameof(IsUpdateCheckButtonEnabled));
        OnPropertyChanged(nameof(CanInstallUpdate));
    }

    partial void OnCanCheckForUpdatesChanged(bool value) =>
        OnPropertyChanged(nameof(IsUpdateCheckButtonEnabled));

    partial void OnIsUpdateAvailableChanged(bool value) =>
        OnPropertyChanged(nameof(CanInstallUpdate));

    partial void OnIsRestartPendingChanged(bool value) =>
        OnPropertyChanged(nameof(CanInstallUpdate));

    private void ApplyReport(UpdateCheckReport report)
    {
        CanCheckForUpdates = true;
        IsUpdateAvailable = false;
        _availableReport = null;

        switch (report.Outcome)
        {
            case UpdateCheckOutcome.Disabled:
                UpdateHeadlineText = _localizer.Get("about.update.headline.paused");
                UpdateStatusText = _localizer.Get("about.update.disabled");
                UpdateDetailText = string.Empty;
                UpdateBadgeText = "—";
                break;
            case UpdateCheckOutcome.Unavailable:
                UpdateHeadlineText = _localizer.Get("about.update.headline.failed");
                UpdateStatusText = _localizer.Get(
                    "about.update.unavailable",
                    report.Message ?? report.ErrorCode ?? string.Empty);
                var isLocalConfigFailure =
                    (!string.IsNullOrWhiteSpace(report.ErrorCode) &&
                     report.ErrorCode.Contains("key", StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(report.Message) &&
                     (report.Message.Contains("公钥", StringComparison.Ordinal) ||
                      report.Message.Contains("public key", StringComparison.OrdinalIgnoreCase)));
                UpdateDetailText = isLocalConfigFailure
                    ? string.Empty
                    : _localizer.Get("about.update.unavailableHint");
                UpdateBadgeText = "!";
                break;
            case UpdateCheckOutcome.UpToDate:
                UpdateHeadlineText = _localizer.Get("about.update.headline.upToDate");
                UpdateStatusText = _localizer.Get(
                    "about.update.upToDate",
                    report.CurrentVersion ?? VersionText);
                UpdateDetailText = string.Empty;
                UpdateBadgeText = "✓";
                break;
            case UpdateCheckOutcome.UpdateAvailable:
                _availableReport = report;
                IsUpdateAvailable = true;
                UpdateHeadlineText = _localizer.Get(
                    "about.update.available",
                    report.AvailableVersion ?? string.Empty,
                    ChannelDisplay(report.Channel));
                UpdateStatusText = UpdateHeadlineText;
                UpdateDetailText = !string.IsNullOrWhiteSpace(report.ReleaseNotes)
                    ? report.ReleaseNotes.Trim()
                    : _appUpdate is not null
                        ? _localizer.Get("about.update.availableInAppHint")
                        : _localizer.Get("about.update.availableHint");
                UpdateBadgeText = "↓";
                break;
            case UpdateCheckOutcome.Failed:
                UpdateHeadlineText = _localizer.Get("about.update.headline.failed");
                UpdateStatusText = _localizer.Get(
                    "about.update.failed",
                    report.Message ?? report.ErrorCode ?? string.Empty);
                UpdateDetailText = string.Empty;
                UpdateBadgeText = "!";
                break;
            default:
                UpdateHeadlineText = _localizer.Get("about.update.headline.idle");
                UpdateStatusText = _localizer.Get("about.update.idle");
                UpdateDetailText = string.Empty;
                UpdateBadgeText = "ECL";
                break;
        }

        OnPropertyChanged(nameof(HasUpdateDetail));
        OnPropertyChanged(nameof(CheckUpdatesText));
        OnPropertyChanged(nameof(CanInstallUpdate));
    }

    private void RefreshUpdateSettingsFromStore()
    {
        _syncingSettings = true;
        try
        {
            AutoCheckUpdates = _settings.Get<bool>(LauncherKeys.CheckUpdates);
            AutoInstallUpdates = _settings.Get<bool>(LauncherKeys.AutoUpdate);

            var rawChannel = _settings.Get<string>(LauncherKeys.UpdateChannel);
            var normalizedChannel = NormalizeChannelValue(rawChannel);
            SelectedUpdateChannel = UpdateChannelChoices.FirstOrDefault(c =>
                string.Equals(c.Value, normalizedChannel, StringComparison.OrdinalIgnoreCase)) ?? UpdateChannelChoices[0];

            var rawInterval = _settings.Get<string>(LauncherKeys.UpdateCheckInterval);
            SelectedUpdateInterval = UpdateIntervalChoices.FirstOrDefault(c =>
                string.Equals(c.Value, rawInterval, StringComparison.OrdinalIgnoreCase)) ?? UpdateIntervalChoices[0];
        }
        finally
        {
            _syncingSettings = false;
        }

        OnPropertyChanged(nameof(CanEditAutoUpdateOptions));
    }

    private void RefreshChannelDisplay()
    {
        var raw = _settings.Get<string>(LauncherKeys.UpdateChannel);
        var value = NormalizeChannelValue(raw);
        var display = ChannelDisplay(value);
        ChannelText = string.Equals(display, value, StringComparison.OrdinalIgnoreCase)
            ? display
            : _localizer.Get("about.channelValue", display, value);

        if (!AutoCheckUpdates && _scheduler.LastReport is null && !IsRestartPending && !IsUpdateAvailable)
        {
            UpdateHeadlineText = _localizer.Get("about.update.headline.paused");
            UpdateStatusText = _localizer.Get("about.update.disabled");
            UpdateDetailText = string.Empty;
            OnPropertyChanged(nameof(HasUpdateDetail));
        }
    }

    private void RefreshLastCheckedText()
    {
        var raw = _settings.Get<string>(LauncherKeys.UpdateLastCheckedAt);
        if (string.IsNullOrWhiteSpace(raw) ||
            !DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            LastCheckedText = _localizer.Get("settings.page.general.update.lastCheckedNever");
            return;
        }

        var channel = NormalizeChannelValue(_settings.Get<string>(LauncherKeys.UpdateChannel));
        LastCheckedText = _localizer.Get(
            "settings.page.general.update.lastChecked",
            parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture),
            ChannelDisplay(channel));
    }

    private static string NormalizeChannelValue(string? raw)
    {
        var value = raw?.Trim().ToLowerInvariant();
        return value switch
        {
            "stable" or "main" or null or "" => "main",
            "beta" or "dev" => "dev",
            "nightly" => "nightly",
            _ => value,
        };
    }

    private string ChannelDisplay(string channel)
    {
        if (string.IsNullOrWhiteSpace(channel))
        {
            return string.Empty;
        }

        var normalized = NormalizeChannelValue(channel);
        var key = $"option.launcher.updateChannel.{normalized}";
        var label = _localizer.Get(key);
        return string.Equals(label, key, StringComparison.Ordinal) ? channel : label;
    }

    private void RefreshProjectCenterState()
    {
        ProjectCenterRequirementText = _localizer.Get(
            "about.links.collaboration.requirement",
            ProjectCenterAdditionId);
        ProjectCenterDetailText = _localizer.Get("about.links.collaboration.detail");

        try
        {
            var load = _additions.LoadState();
            if (load.IsCorrupt)
            {
                ProjectCenterStatusText = _localizer.Get("about.links.collaboration.state.corrupt");
                return;
            }

            var installed = load.Document.Additions.FirstOrDefault(addition =>
                string.Equals(addition.Id.Value, ProjectCenterAdditionId, StringComparison.Ordinal));
            ProjectCenterStatusText = installed is null
                ? _localizer.Get("about.links.collaboration.state.notInstalled")
                : installed.Enabled
                    ? _localizer.Get("about.links.collaboration.state.installed", installed.Version.ToString())
                    : _localizer.Get("about.links.collaboration.state.disabled", installed.Version.ToString());
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(exception, "读取扩展安装记录失败。");
            ProjectCenterStatusText = _localizer.Get("about.links.collaboration.state.corrupt");
        }
    }

    private void OpenExternal(string target)
    {
        StatusMessage = string.Empty;
        if (!_links.Open(target))
        {
            StatusMessage = _localizer.Get("about.links.openFailed", target);
        }

        OnPropertyChanged(nameof(HasStatusMessage));
    }
}

/// <summary>
/// 第三方组件行：名称、版本、许可证、版权与可获取的许可证文本路径。
/// </summary>
public sealed class ThirdPartyComponentViewModel
{
    public ThirdPartyComponentViewModel(
        string name,
        string versionText,
        string licenseName,
        string copyright,
        string licensePath,
        bool hasLicenseText)
    {
        Name = name;
        VersionText = versionText;
        LicenseName = licenseName;
        Copyright = copyright;
        LicensePath = licensePath;
        HasLicenseText = hasLicenseText;
    }

    public string Name { get; }

    public string VersionText { get; }

    public string LicenseName { get; }

    public string Copyright { get; }

    public string LicensePath { get; }

    public bool HasLicenseText { get; }
}
