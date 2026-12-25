// SPDX-License-Identifier: GPL-3.0-only

using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.Auth;
using Ecl.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.App.Tests.Services;

public sealed class AccountCredentialRefreshMonitorTests
{
    [Fact]
    public async Task RefreshDefaultRoutesMicrosoftAccountsToExpiryRefresh()
    {
        var account = Account(AccountType.Microsoft);
        var accounts = new FakeAccountService { DefaultAccount = account };
        var monitor = Create(accounts);

        var refreshed = await monitor.RefreshAuthenticatedAccountsAsync();

        Assert.True(refreshed);
        Assert.Equal(1, accounts.EnsureFreshCalls);
        Assert.Equal(0, accounts.EnsureThirdPartyCalls);
    }

    [Fact]
    public async Task RefreshDefaultRoutesThirdPartyAccountsToYggdrasilRefresh()
    {
        var account = Account(AccountType.ThirdParty);
        var accounts = new FakeAccountService { DefaultAccount = account };
        var monitor = Create(accounts);

        var refreshed = await monitor.RefreshAuthenticatedAccountsAsync();

        Assert.True(refreshed);
        Assert.Equal(0, accounts.EnsureFreshCalls);
        Assert.Equal(1, accounts.EnsureThirdPartyCalls);
    }

    [Fact]
    public async Task RefreshFailureIsReportedWithoutThrowingFromBackgroundMonitor()
    {
        var accounts = new FakeAccountService
        {
            DefaultAccount = Account(AccountType.Microsoft),
            EnsureResult = Result<Account>.Fail("auth.relogin", "需要重新登录。"),
        };
        var monitor = Create(accounts);

        var refreshed = await monitor.RefreshAuthenticatedAccountsAsync();

        Assert.False(refreshed);
        Assert.Equal(1, accounts.EnsureFreshCalls);
    }

    [Fact]
    public async Task RefreshProcessesEveryStoredAuthenticatedAccount()
    {
        var accounts = new FakeAccountService();
        accounts.StoredAccounts.Add(Account(AccountType.Microsoft) with { Id = "microsoft" });
        accounts.StoredAccounts.Add(Account(AccountType.ThirdParty) with { Id = "third-party" });
        var monitor = Create(accounts);

        var refreshed = await monitor.RefreshAuthenticatedAccountsAsync();

        Assert.True(refreshed);
        Assert.Equal(1, accounts.EnsureFreshCalls);
        Assert.Equal(1, accounts.EnsureThirdPartyCalls);
    }

    private static AccountCredentialRefreshMonitor Create(FakeAccountService accounts) =>
        new(
            accounts,
            TimeProvider.System,
            NullLogger<AccountCredentialRefreshMonitor>.Instance);

    private static Account Account(AccountType type) => new()
    {
        Id = type == AccountType.Microsoft ? "microsoft" : "third-party",
        Type = type,
        Name = "Player",
        Uuid = "00000000000000000000000000000000",
        AccessToken = "token",
        RefreshToken = "refresh",
        ClientToken = "client",
        MinecraftTokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1),
    };
}
