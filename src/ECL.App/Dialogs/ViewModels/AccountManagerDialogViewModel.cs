// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Dialogs;
using Ecl.App.ViewModels;
using Ecl.Core.Localization;

namespace Ecl.App.Dialogs.ViewModels;

/// <summary>
/// 主页账号选择/管理弹窗（home.md §5.1、ADR 0052、ADR 0065）。
/// 内容直接绑定共享的 <see cref="InstancesViewModel"/>，账户注册表、默认账号与已有认证流程只有一份实现。
/// </summary>
public sealed partial class AccountManagerDialogViewModel : ObservableObject, IDialogSessionAware
{
    private readonly ILocalizer _localizer;
    private IDialogSession? _session;

    public AccountManagerDialogViewModel(InstancesViewModel launcher, ILocalizer localizer)
    {
        Launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
    }

    public InstancesViewModel Launcher { get; }

    public bool HasAccounts => Launcher.Accounts.Count > 0;

    public bool IsEmpty => !HasAccounts;

    public bool CanEditAccount => !Launcher.IsBusy && Launcher.CanOpenAccountSettings;

    public bool CanRemoveAccount => !Launcher.IsBusy && HasAccounts;

    public string IntroText => _localizer.Get("home.account.menuHint");

    public string EmptyTitleText => _localizer.Get("home.account.dialog.emptyTitle");

    public string EmptyHintText => _localizer.Get("home.account.dialog.emptyHint");

    public string AddSectionTitle => _localizer.Get("home.account.dialog.addSection");

    public string ManageSectionTitle => _localizer.Get("home.account.dialog.manageSection");

    public string ManageHintText => _localizer.Get("home.account.dialog.manageHint");

    public string CloseText => _localizer.Get("home.account.dialog.close");

    void IDialogSessionAware.Attach(IDialogSession session)
    {
        _session = session;
        session.Closed += OnClosed;
        Launcher.Accounts.CollectionChanged += OnAccountsChanged;
        Launcher.PropertyChanged += OnLauncherPropertyChanged;
    }

    [RelayCommand]
    private void Close() => _session?.TryClose(DialogOutcome.Secondary);

    private void OnAccountsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanRemoveAccount));
    }

    private void OnLauncherPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(InstancesViewModel.IsBusy)
            or nameof(InstancesViewModel.SelectedAccount)
            or nameof(InstancesViewModel.CanOpenAccountSettings))
        {
            OnPropertyChanged(nameof(CanEditAccount));
            OnPropertyChanged(nameof(CanRemoveAccount));
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Launcher.Accounts.CollectionChanged -= OnAccountsChanged;
        Launcher.PropertyChanged -= OnLauncherPropertyChanged;
        if (_session is not null)
        {
            _session.Closed -= OnClosed;
        }
    }
}
