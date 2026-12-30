// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core.Localization;

namespace Ecl.App.Dialogs.ViewModels;

/// <summary>
/// 已安装扩展的权限查看与撤销/重新授权弹窗（ADR 0053 §6）。逐项区分声明能力与实际授予状态，
/// 显示范围、操作类型与授权时间；撤销只影响后续调用，不声称收回已读取的数据。
/// </summary>
public sealed partial class AdditionPermissionsDialogViewModel : ObservableObject, IDialogSessionAware
{
    private readonly IAdditionsService _additions;
    private readonly InstalledAddition _record;
    private readonly ILocalizer _localizer;
    private IDialogSession? _session;

    public AdditionPermissionsDialogViewModel(
        IAdditionsService additions,
        InstalledAddition record,
        ILocalizer localizer)
    {
        _additions = additions;
        _record = record;
        _localizer = localizer;
    }

    public string Title => _localizer.Get("settings.page.additions.permissions.title");

    public string ExtensionName => _record.Id.Value;

    public string Subtitle => _localizer.Get("settings.page.additions.permissions.subtitle", _record.Id.Value, _record.Version);

    public string BoundaryNote => _localizer.Get("settings.page.additions.permissions.boundary");

    public string CloseText => _localizer.Get("dialog.close");

    public ObservableCollection<AdditionPermissionRowViewModel> Capabilities { get; } = [];

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _emptyMessage = string.Empty;

    public bool HasCapabilities => Capabilities.Count > 0;

    void IDialogSessionAware.Attach(IDialogSession session)
    {
        _session = session;
        _ = LoadAsync();
    }

    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _additions.GetCapabilityStatesAsync(_record.Id).ConfigureAwait(true);
            Capabilities.Clear();
            if (!result.IsSuccess)
            {
                StatusMessage = result.Error!.Message;
                EmptyMessage = result.Error.Message;
            }
            else
            {
                foreach (var state in result.Value!)
                {
                    Capabilities.Add(new AdditionPermissionRowViewModel(state, _localizer));
                }

                EmptyMessage = _localizer.Get("settings.page.additions.permissions.empty");
                StatusMessage = string.Empty;
            }

            OnPropertyChanged(nameof(HasCapabilities));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleAsync(AdditionPermissionRowViewModel? row)
    {
        if (IsBusy || row is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = row.IsGranted
                ? await _additions.RevokeCapabilityAsync(_record.Id, row.CapabilityId).ConfigureAwait(true)
                : await _additions.GrantCapabilityAsync(_record.Id, row.CapabilityId).ConfigureAwait(true);
            StatusMessage = result.IsSuccess
                ? _localizer.Get(
                    row.IsGranted
                        ? "settings.page.additions.permissions.revoked"
                        : "settings.page.additions.permissions.regranted",
                    row.Name)
                : result.Error!.Message;
            await LoadAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Close() => _session?.TryClose(DialogOutcome.Secondary);
}

public sealed class AdditionPermissionRowViewModel
{
    public AdditionPermissionRowViewModel(AdditionCapabilityState state, ILocalizer localizer)
    {
        CapabilityId = state.Definition.Id;
        Name = state.Definition.Name;
        IdText = $"{state.Definition.Id} {state.Definition.Version}";
        Description = state.Definition.Description;
        ScopeText = localizer.Get("settings.page.additions.consent.scope", state.Definition.Scope);
        TargetsText = state.Declaration.Targets.Count == 0
            ? string.Empty
            : localizer.Get("settings.page.additions.consent.targets", string.Join(", ", state.Declaration.Targets));
        RequiredText = state.Declaration.Required
            ? localizer.Get("settings.page.additions.consent.required")
            : localizer.Get("settings.page.additions.consent.optional");
        IsGranted = state.Granted;
        StatusText = state.Granted
            ? localizer.Get("settings.page.additions.permissions.status.granted")
            : localizer.Get("settings.page.additions.permissions.status.notGranted");
        GrantedAtText = state.GrantedAtUtc is { } granted
            ? localizer.Get("settings.page.additions.permissions.grantedAt", granted.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
            : string.Empty;
        ActionText = state.Granted
            ? localizer.Get("settings.page.additions.permissions.action.revoke")
            : localizer.Get("settings.page.additions.permissions.action.grant");
    }

    public string CapabilityId { get; }

    public string Name { get; }

    public string IdText { get; }

    public string Description { get; }

    public string ScopeText { get; }

    public string TargetsText { get; }

    public string RequiredText { get; }

    public bool IsGranted { get; }

    public string StatusText { get; }

    public string GrantedAtText { get; }

    public string ActionText { get; }
}
