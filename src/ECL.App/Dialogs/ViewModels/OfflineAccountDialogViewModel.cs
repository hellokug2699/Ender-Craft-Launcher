// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Dialogs;
using Ecl.Auth;
using Ecl.Core.Localization;

namespace Ecl.App.Dialogs.ViewModels;

/// <summary>
/// 添加离线账户的统一弹窗内容。用户名只在本地账户注册表中使用，不模拟 Microsoft 或其他认证方式的凭据表单。
/// </summary>
public sealed partial class OfflineAccountDialogViewModel(
    IAccountService accounts,
    ILocalizer localizer,
    bool makeDefault = false) : ObservableObject, IDialogSessionAware
{
    private IDialogSession? _session;

    public string IntroText => localizer.Get("home.account.offline.intro");

    public string UsernameLabel => localizer.Get("home.account.nameLabel");

    public string UsernameHint => localizer.Get("instances.accountNamePlaceholder");

    public string ConfirmText => localizer.Get("home.account.offline.confirm");

    public string CancelText => localizer.Get("authlib.cancel");

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    void IDialogSessionAware.Attach(IDialogSession session) => _session = session;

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

        SetBusy(true, localizer.Get("home.account.offline.working"));
        Account? added = null;
        try
        {
            var result = await accounts.AddOfflineAsync(name, makeDefault).ConfigureAwait(true);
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
