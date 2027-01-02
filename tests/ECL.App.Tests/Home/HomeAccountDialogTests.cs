// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Ecl.App.Dialogs;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.Core;
using Ecl.Core.Localization;
using Xunit;

namespace Ecl.App.Tests.Home;

/// <summary>账号弹窗沿用统一 Dialog Engine 的结果语义；离线添加只提交用户名一次并在成功后返回账户。</summary>
public sealed class HomeAccountDialogTests
{
    private static ILocalizer Localizer() => new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));

    [Fact]
    public async Task OfflineSubmitRequiresAUsernameBeforeTouchingTheRegistry()
    {
        var accounts = new FakeAccountService();
        var viewModel = new OfflineAccountDialogViewModel(accounts, Localizer(), makeDefault: true);
        var session = new RecordingDialogSession();
        ((IDialogSessionAware)viewModel).Attach(session);

        await viewModel.SubmitAsync();

        Assert.Equal("请输入用户名。", viewModel.StatusText);
        Assert.Empty(accounts.Calls);
        Assert.Null(session.Result);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task OfflineSubmitAddsTheNamedAccountAndClosesWithTheAccountResult()
    {
        var accounts = new FakeAccountService();
        var expected = accounts.AddOfflineResult.Value!;
        var viewModel = new OfflineAccountDialogViewModel(accounts, Localizer(), makeDefault: true)
        {
            Username = "  LocalPlayer  ",
        };
        var session = new RecordingDialogSession();
        ((IDialogSessionAware)viewModel).Attach(session);

        await viewModel.SubmitAsync();

        Assert.Equal(["offline:LocalPlayer:True"], accounts.Calls);
        Assert.Equal(DialogOutcome.Primary, session.Result?.Outcome);
        Assert.Same(expected, session.Result?.Value);
        Assert.False(viewModel.IsBusy);
        Assert.False(session.IsBusy);
        Assert.Contains(true, session.BusyStates);
        Assert.False(session.BusyStates[^1]);
    }

    [Fact]
    public async Task OfflineSubmitKeepsTheDialogOpenWithTheDomainFailureMessage()
    {
        var accounts = new FakeAccountService
        {
            AddOfflineResult = Result<Ecl.Auth.Account>.Fail("account.duplicate", "已存在同名离线账户：LocalPlayer"),
        };
        var viewModel = new OfflineAccountDialogViewModel(accounts, Localizer()) { Username = "LocalPlayer" };
        var session = new RecordingDialogSession();
        ((IDialogSessionAware)viewModel).Attach(session);

        await viewModel.SubmitAsync();

        Assert.Equal(["offline:LocalPlayer:False"], accounts.Calls);
        Assert.Equal("已存在同名离线账户：LocalPlayer", viewModel.StatusText);
        Assert.Null(session.Result);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public void OfflineCancelClosesAsCancelWithoutAddingAnAccount()
    {
        var accounts = new FakeAccountService();
        var viewModel = new OfflineAccountDialogViewModel(accounts, Localizer());
        var session = new RecordingDialogSession();
        ((IDialogSessionAware)viewModel).Attach(session);

        viewModel.CancelCommand.Execute(null);

        Assert.Equal(DialogOutcome.Cancel, session.Result?.Outcome);
        Assert.Empty(accounts.Calls);
    }

    [Fact]
    public async Task OfflineDialogShowsRecommendationCrossTypeWarningAndCustomUuidSupport()
    {
        var accounts = new FakeAccountService();
        var existing = new[]
        {
            new Ecl.Auth.Account
            {
                Id = "ms-1",
                Type = Ecl.Auth.AccountType.Microsoft,
                Name = "Steve",
                Uuid = "11111111-1111-1111-1111-111111111111",
            },
        };
        var viewModel = new OfflineAccountDialogViewModel(accounts, Localizer(), makeDefault: false, existingAccounts: existing);
        var session = new RecordingDialogSession();
        ((IDialogSessionAware)viewModel).Attach(session);

        Assert.Equal("ECL支持离线账号登录，但仍然推荐使用正版登录以获得更好的游戏体验", viewModel.OfficialRecommendationText);

        viewModel.Username = "Steve";
        Assert.True(viewModel.HasSameNameWarning);
        Assert.Contains("Microsoft", viewModel.SameNameWarningText, StringComparison.Ordinal);

        viewModel.CustomUuid = "invalid-uuid";
        await viewModel.SubmitAsync();
        Assert.Empty(accounts.Calls);
        Assert.Contains("UUID", viewModel.StatusText, StringComparison.Ordinal);

        viewModel.CustomUuid = "0123456789ABCDEF0123456789ABCDEF";
        await viewModel.SubmitAsync();
        Assert.Equal(["offline:Steve:01234567-89ab-cdef-0123-456789abcdef:False"], accounts.Calls);
        Assert.Equal(DialogOutcome.Primary, session.Result?.Outcome);
    }

    [Fact]
    public async Task OfflineDialogShowsOfficialMinecraftLinkOnlyWhenNoMicrosoftAccountBound()
    {
        var opened = new List<string>();
        Task<WebOpenDestination> OpenBuiltIn(string url)
        {
            opened.Add(url);
            return Task.FromResult(WebOpenDestination.BuiltInBrowser);
        }

        // 无正版账户 -> 显示官网链接，命中内置浏览器时关闭弹窗。
        var accounts = new FakeAccountService();
        var withoutMs = new OfflineAccountDialogViewModel(accounts, Localizer(), false, [], OpenBuiltIn);
        var session = new RecordingDialogSession();
        ((IDialogSessionAware)withoutMs).Attach(session);

        Assert.True(withoutMs.ShowOfficialMinecraftLink);
        await withoutMs.OpenOfficialMinecraftSiteCommand.ExecuteAsync(null);
        Assert.Equal([OfflineAccountDialogViewModel.OfficialMinecraftWebsiteUrl], opened);
        Assert.Equal(DialogOutcome.Cancel, session.Result?.Outcome);

        // 已绑定正版账户 -> 隐藏官网链接。
        var withMs = new OfflineAccountDialogViewModel(
            accounts,
            Localizer(),
            false,
            [
                new Ecl.Auth.Account
                {
                    Id = "ms-1",
                    Type = Ecl.Auth.AccountType.Microsoft,
                    Name = "Steve",
                    Uuid = "11111111-1111-1111-1111-111111111111",
                },
            ],
            OpenBuiltIn);
        Assert.False(withMs.ShowOfficialMinecraftLink);
    }

    [Fact]
    public async Task AuthlibDialogShowsPasswordRecoveryLinkOnInvalidCredentials()
    {
        var opened = new List<string>();
        var authServers = new FakeAuthServerService
        {
            AddResult = Result<Ecl.Auth.AuthServer>.Ok(new Ecl.Auth.AuthServer
            {
                Id = "srv-1",
                Url = "https://skin.example.com/api/yggdrasil",
                Name = "Example Skin",
                HomepageUrl = "https://skin.example.com/auth/forgot",
            }),
        };
        var accounts = new FakeAccountService
        {
            SignInResult = Result<Ecl.Auth.Account>.Fail("auth.thirdparty_invalid_credentials", "用户名或密码无效"),
        };
        var vm = new AuthlibAccountDialogViewModel(
            authServers,
            accounts,
            new NoopExternalLinkService(),
            Localizer(),
            openWebUrl: url =>
            {
                opened.Add(url);
                return Task.FromResult(WebOpenDestination.BuiltInBrowser);
            })
        {
            ServerUrl = "https://skin.example.com/api/yggdrasil",
            Username = "Steve",
        };
        var session = new RecordingDialogSession();
        ((IDialogSessionAware)vm).Attach(session);

        await vm.SubmitAsync("wrong-password");

        Assert.True(vm.HasRecoveryAction);
        Assert.Equal("https://skin.example.com/auth/forgot", vm.RecoveryActionUrl);
        await vm.OpenRecoveryLinkCommand.ExecuteAsync(null);
        Assert.Equal(["https://skin.example.com/auth/forgot"], opened);
        Assert.Equal(DialogOutcome.Cancel, session.Result?.Outcome);
    }

    private sealed class NoopExternalLinkService : IExternalLinkService
    {
        public bool Open(string target) => true;
    }

    private sealed class RecordingDialogSession : IDialogSession
    {
        public bool IsOpen { get; private set; } = true;

        public bool IsBusy { get; private set; }

        public DialogResult? Result { get; private set; }

        public List<bool> BusyStates { get; } = [];

        public event EventHandler? Closed;

        public void SetBusy(bool isBusy)
        {
            IsBusy = isBusy;
            BusyStates.Add(isBusy);
        }

        public bool TryClose(DialogOutcome outcome, object? value = null)
        {
            if (!IsOpen || (IsBusy && outcome != DialogOutcome.Failed))
            {
                return false;
            }

            Result = new DialogResult(outcome, value);
            IsOpen = false;
            Closed?.Invoke(this, EventArgs.Empty);
            return true;
        }
    }
}
