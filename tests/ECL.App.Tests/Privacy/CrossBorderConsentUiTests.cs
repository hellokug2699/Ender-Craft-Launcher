// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Net.Http;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.Auth;
using Ecl.Configuration.Privacy;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Core.Privacy;
using Ecl.Download;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.App.Tests.Privacy;

public sealed class CrossBorderConsentUiTests
{
    [Fact]
    public void ConsentViewModelWalksThroughNoticeAndSecondaryDeclineWarning()
    {
        var settings = new FakeSettingsService();
        var consent = new CrossBorderConsentService(settings, () => "install-a");
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var vm = new CrossBorderConsentViewModel(consent, localizer, isMandatoryFirstRun: true);
        bool? completed = null;
        vm.Completed += (_, result) => completed = result;

        Assert.True(vm.IsShowingNotice);
        Assert.False(vm.IsShowingDeclineWarning);

        vm.RequestDeclineCommand.Execute(null);
        Assert.False(vm.IsShowingNotice);
        Assert.True(vm.IsShowingDeclineWarning);
        Assert.Null(completed);
        Assert.Equal(CrossBorderConsentStatus.Unset, consent.Status);

        vm.BackToNoticeCommand.Execute(null);
        Assert.True(vm.IsShowingNotice);
        Assert.False(vm.IsShowingDeclineWarning);

        vm.RequestDeclineCommand.Execute(null);
        vm.ConfirmDeclineCommand.Execute(null);
        Assert.True(completed);
        Assert.Equal(CrossBorderConsentStatus.Declined, consent.Status);
        Assert.True(consent.IsRestricted);

        completed = null;
        vm.AcceptCommand.Execute(null);
        Assert.True(completed);
        Assert.Equal(CrossBorderConsentStatus.Accepted, consent.Status);
        Assert.False(consent.IsRestricted);
    }

    [Fact]
    public async Task UpdateCheckAndBackgroundRefreshRespectRestrictedMode()
    {
        var settings = new FakeSettingsService();
        settings.TrySetRaw("launcher.checkUpdates", "true", null, out _);
        var consent = new CrossBorderConsentService(settings, () => "install-b");
        consent.Decline();

        var updateService = new UpdateCheckService(
            settings,
            new ThrowingHttpClientProvider(),
            NullLogger<UpdateCheckService>.Instance,
            new UpdateCheckEnvironment(Path.GetTempPath(), UpdateCheckEnvironment.OfficialFeed),
            consent);

        var autoReport = await updateService.CheckAsync(userInitiated: false);
        Assert.Equal(UpdateCheckOutcome.Disabled, autoReport.Outcome);

        var manualReport = await updateService.CheckAsync(userInitiated: true);
        Assert.Equal(UpdateCheckOutcome.Unavailable, manualReport.Outcome);
        Assert.Equal(CrossBorderErrors.DeclinedCode, manualReport.ErrorCode);

        var accounts = new FakeAccountService
        {
            StoredAccounts =
            {
                new Account
                {
                    Id = "ms-1",
                    Type = AccountType.Microsoft,
                    Name = "Steve",
                    Uuid = "11111111-1111-1111-1111-111111111111",
                },
            },
        };
        var monitor = new AccountCredentialRefreshMonitor(
            accounts,
            TimeProvider.System,
            NullLogger<AccountCredentialRefreshMonitor>.Instance,
            consent);

        var refreshed = await monitor.RefreshAuthenticatedAccountsAsync();
        Assert.True(refreshed);
        Assert.Equal(0, accounts.EnsureFreshCalls);
    }

    private sealed class ThrowingHttpClientProvider : IHttpClientProvider
    {
        public HttpClient CreateClient() =>
            throw new InvalidOperationException("HTTP client must not be created when cross-border transfer is declined.");
    }
}
