// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Dialogs;
using Ecl.App.Services;
using Ecl.Auth;
using Ecl.Core.Localization;

namespace Ecl.App.Dialogs.ViewModels;

/// <summary>
/// 添加离线账户的统一弹窗内容。用户名只在本地账户注册表中使用，不模拟 Microsoft 或其他认证方式的凭据表单。
/// </summary>
public sealed partial class OfflineAccountDialogViewModel(
    IAccountService accounts,
    ILocalizer localizer,
    bool makeDefault = false,
    IReadOnlyList<Account>? existingAccounts = null,
    Func<string, Task<WebOpenDestination>>? openWebUrl = null) : ObservableObject, IDialogSessionAware
{
    public const string OfficialMinecraftWebsiteUrl = "https://www.minecraft.net/store/minecraft-java-bedrock-edition-pc";

    private IDialogSession? _session;
    private readonly IReadOnlyList<Account> _existingAccounts = existingAccounts ?? [];

    public string IntroText => localizer.Get("home.account.offline.intro");

    public string OfficialRecommendationText => localizer.Get("home.account.offline.officialRecommendation");

    public string OfficialMinecraftLinkText => localizer.Get("home.account.offline.officialLink");

    /// <summary>仅当账户列表中尚未绑定任何正版 Microsoft 账户时展示官网链接。</summary>
    public bool ShowOfficialMinecraftLink =>
        !_existingAccounts.Any(account => account.Type == AccountType.Microsoft);

    public string UsernameLabel => localizer.Get("home.account.nameLabel");

    public string UsernameHint => localizer.Get("instances.accountNamePlaceholder");

    public string CustomUuidLabel => localizer.Get("home.account.offline.customUuidLabel");

    public string CustomUuidHint => localizer.Get("home.account.offline.customUuidHint");

    public string ConfirmText => localizer.Get("home.account.offline.confirm");

    public string CancelText => localizer.Get("authlib.cancel");

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _customUuid = string.Empty;

    [ObservableProperty]
    private string _effectiveUuidPreview = string.Empty;

    [ObservableProperty]
    private string _sameNameWarningText = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public bool HasSameNameWarning => !string.IsNullOrEmpty(SameNameWarningText);

    public bool HasUuidPreview => !string.IsNullOrEmpty(EffectiveUuidPreview);

    void IDialogSessionAware.Attach(IDialogSession session) => _session = session;

    partial void OnUsernameChanged(string value)
    {
        UpdateSameNameWarning(value);
        UpdateUuidPreview();
    }

    partial void OnCustomUuidChanged(string value) => UpdateUuidPreview();

    public async Task SubmitAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var name = Username.Trim();
        if (name.Length == 0)
        {
            StatusText = localizer.Get("instances.accountNameRequired");
            return;
        }

        string? normalizedUuid = null;
        if (!string.IsNullOrWhiteSpace(CustomUuid))
        {
            if (!OfflineUuid.TryNormalize(CustomUuid, out var parsedUuid))
            {
                StatusText = localizer.Get("home.account.offline.customUuidInvalid");
                return;
            }

            normalizedUuid = parsedUuid;
        }

        SetBusy(true, localizer.Get("home.account.offline.working"));
        Account? added = null;
        try
        {
            var result = normalizedUuid is null
                ? await accounts.AddOfflineAsync(name, makeDefault).ConfigureAwait(true)
                : await accounts.AddOfflineAsync(name, normalizedUuid, makeDefault).ConfigureAwait(true);
            if (!result.IsSuccess || result.Value is null)
            {
                StatusText = result.Error?.Message ?? localizer.Get("home.account.offline.failed");
                return;
            }

            added = result.Value;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            StatusText = localizer.Get("home.account.offline.exception", exception.Message);
        }
        finally
        {
            SetBusy(false, string.Empty);
        }

        if (added is not null)
        {
            // Dialog Engine 在 Busy 期间拒绝普通关闭；先结束忙碌态，再提交成功结果（ADR 0052）。
            _session?.TryClose(DialogOutcome.Primary, added);
        }
    }

    [RelayCommand]
    private void Cancel() => _session?.TryClose(DialogOutcome.Cancel);

    [RelayCommand]
    private async Task OpenOfficialMinecraftSiteAsync()
    {
        var destination = openWebUrl is not null
            ? await openWebUrl(OfficialMinecraftWebsiteUrl).ConfigureAwait(true)
            : (new ExternalLinkService().Open(OfficialMinecraftWebsiteUrl)
                ? WebOpenDestination.SystemBrowser
                : WebOpenDestination.Failed);

        if (destination == WebOpenDestination.BuiltInBrowser)
        {
            _session?.TryClose(DialogOutcome.Cancel);
        }
        else if (destination == WebOpenDestination.Failed)
        {
            StatusText = localizer.Get("home.account.offline.officialLinkFailed");
        }
    }

    private void UpdateSameNameWarning(string rawName)
    {
        var name = rawName.Trim();
        if (name.Length == 0 || _existingAccounts.Count == 0)
        {
            SameNameWarningText = string.Empty;
            OnPropertyChanged(nameof(HasSameNameWarning));
            return;
        }

        var matches = _existingAccounts
            .Where(account => string.Equals(account.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 0)
        {
            SameNameWarningText = string.Empty;
        }
        else if (matches.Any(account => account.Type == AccountType.Offline))
        {
            SameNameWarningText = localizer.Get("home.account.offline.duplicateOfflineWarning", name);
        }
        else
        {
            var typeLabels = matches
                .Select(account => account.Type switch
                {
                    AccountType.Microsoft => localizer.Get("accounts.microsoft"),
                    AccountType.ThirdParty => localizer.Get("accounts.thirdParty"),
                    _ => localizer.Get("accounts.offline"),
                })
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            SameNameWarningText = localizer.Get(
                "home.account.offline.sameNameCrossTypeWarning",
                string.Join(" / ", typeLabels),
                name);
        }

        OnPropertyChanged(nameof(HasSameNameWarning));
    }

    private void UpdateUuidPreview()
    {
        if (!string.IsNullOrWhiteSpace(CustomUuid))
        {
            EffectiveUuidPreview = OfflineUuid.TryNormalize(CustomUuid, out var normalized)
                ? localizer.Get("home.account.offline.uuidPreview", normalized)
                : localizer.Get("home.account.offline.customUuidInvalid");
        }
        else
        {
            var name = Username.Trim();
            EffectiveUuidPreview = name.Length == 0
                ? string.Empty
                : localizer.Get("home.account.offline.uuidPreview", OfflineUuid.Create(name));
        }

        OnPropertyChanged(nameof(HasUuidPreview));
    }

    private void SetBusy(bool busy, string status)
    {
        IsBusy = busy;
        _session?.SetBusy(busy);
        if (status.Length > 0)
        {
            StatusText = status;
        }
    }
}
