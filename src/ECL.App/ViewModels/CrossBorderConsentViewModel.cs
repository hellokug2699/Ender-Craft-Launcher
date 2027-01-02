// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Core.Localization;
using Ecl.Core.Privacy;

namespace Ecl.App.ViewModels;

/// <summary>
/// 跨境数据传输告知与同意弹窗视图模型（支持首次启动/覆盖重装强制抉择与设置页复核/撤回）。
/// 步骤 1 呈现完整告知书；用户选择“拒绝”后进入步骤 2 二次警告页，列明受限功能与保留功能后方可确认进入受限模式。
/// </summary>
public sealed partial class CrossBorderConsentViewModel : ObservableObject
{
    private readonly ICrossBorderConsentService _consent;
    private readonly ILocalizer _localizer;

    public CrossBorderConsentViewModel(
        ICrossBorderConsentService consent,
        ILocalizer localizer,
        bool isMandatoryFirstRun,
        bool startOnDeclineWarning = false)
    {
        _consent = consent ?? throw new ArgumentNullException(nameof(consent));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        IsMandatoryFirstRun = isMandatoryFirstRun;
        _isShowingDeclineWarning = startOnDeclineWarning;
    }

    public event EventHandler<bool>? Completed;

    public bool IsMandatoryFirstRun { get; }

    public string Title => _localizer.Get("privacy.consent.title");

    public string NoticeVersionText => _localizer.Get("privacy.consent.version", _consent.CurrentNoticeVersion);

    public string IntroText => _localizer.Get("privacy.consent.intro");

    public string RecipientsTitle => _localizer.Get("privacy.consent.recipients.title");

    public string RecipientsBody => _localizer.Get("privacy.consent.recipients.body");

    public string DataTypesTitle => _localizer.Get("privacy.consent.dataTypes.title");

    public string DataTypesBody => _localizer.Get("privacy.consent.dataTypes.body");

    public string RightsTitle => _localizer.Get("privacy.consent.rights.title");

    public string RightsBody => _localizer.Get("privacy.consent.rights.body");

    public string AcceptText => _localizer.Get("privacy.consent.accept");

    public string DeclineText => _localizer.Get("privacy.consent.decline");

    public string WarningTitle => _localizer.Get("privacy.consent.warning.title");

    public string WarningIntro => _localizer.Get("privacy.consent.warning.intro");

    public string WarningDisabledTitle => _localizer.Get("privacy.consent.warning.disabledTitle");

    public string WarningDisabledBody => _localizer.Get("privacy.consent.warning.disabledBody");

    public string WarningKeptTitle => _localizer.Get("privacy.consent.warning.keptTitle");

    public string WarningKeptBody => _localizer.Get("privacy.consent.warning.keptBody");

    public string BackToNoticeText => _localizer.Get("privacy.consent.warning.back");

    public string ConfirmDeclineText => _localizer.Get("privacy.consent.warning.confirmDecline");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShowingNotice))]
    private bool _isShowingDeclineWarning;

    public bool IsShowingNotice => !IsShowingDeclineWarning;

    [RelayCommand]
    private void Accept()
    {
        _consent.Accept();
        Completed?.Invoke(this, true);
    }

    [RelayCommand]
    private void RequestDecline() => IsShowingDeclineWarning = true;

    [RelayCommand]
    private void BackToNotice() => IsShowingDeclineWarning = false;

    [RelayCommand]
    private void ConfirmDecline()
    {
        _consent.Decline();
        Completed?.Invoke(this, true);
    }
}
