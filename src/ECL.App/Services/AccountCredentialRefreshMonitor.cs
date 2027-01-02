// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Auth;
using Ecl.Core.Privacy;
using Microsoft.Extensions.Logging;

namespace Ecl.App.Services;

/// <summary>
/// 在 ECL 常驻期间主动轮换当前默认账户凭据。Microsoft 在到期前按有效期刷新；
/// 第三方 Yggdrasil 服务器没有独立 refresh token，必须趁 access token 仍有效时周期续期。
/// </summary>
public sealed class AccountCredentialRefreshMonitor
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(6);

    private readonly IAccountService _accounts;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AccountCredentialRefreshMonitor> _logger;
    private readonly ICrossBorderTransferPolicy? _crossBorderPolicy;
    private readonly object _gate = new();
    private Task? _loop;

    public AccountCredentialRefreshMonitor(
        IAccountService accounts,
        TimeProvider timeProvider,
        ILogger<AccountCredentialRefreshMonitor> logger,
        ICrossBorderTransferPolicy? crossBorderPolicy = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _crossBorderPolicy = crossBorderPolicy;
    }

    /// <summary>启动后立即检查一次；此后每六小时主动续期。取消时安静结束。</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return _loop ??= Task.Run(() => RunAsync(cancellationToken), CancellationToken.None);
        }
    }

    /// <summary>刷新全部已登录账户。结果写入安全凭据存储，启动流程会重新读取它。</summary>
    public async Task<bool> RefreshAuthenticatedAccountsAsync(CancellationToken cancellationToken = default)
    {
        var allSucceeded = true;
        try
        {
            var accounts = await _accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var summary in accounts.Where(account => account.Type != AccountType.Offline))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (summary.Type == AccountType.Microsoft && _crossBorderPolicy?.IsRestricted == true)
                {
                    _logger.LogDebug("已拒绝跨境数据传输，跳过 Microsoft 账户 {AccountId} 的后台自动续期。", summary.Id);
                    continue;
                }

                var account = await _accounts
                    .GetAccountAsync(summary.Id, cancellationToken)
                    .ConfigureAwait(false);
                if (account is null)
                {
                    continue;
                }

                var result = account.Type switch
                {
                    AccountType.Microsoft => await _accounts
                        .EnsureFreshAsync(
                            account,
                            new MicrosoftAuthenticationOptions
                            {
                                ClientId = MicrosoftClientIdentity.DefaultClientId,
                            },
                            TimeSpan.FromMinutes(30),
                            cancellationToken)
                        .ConfigureAwait(false),
                    AccountType.ThirdParty => await _accounts
                        .EnsureThirdPartyFreshAsync(account, cancellationToken)
                        .ConfigureAwait(false),
                    _ => Ecl.Core.Result<Account>.Ok(account),
                };
                if (result.IsSuccess)
                {
                    continue;
                }

                allSucceeded = false;
                _logger.LogWarning(
                    "账户 {AccountId} 自动续期未完成：{Code} {Message}",
                    account.Id,
                    result.Error?.Code,
                    result.Error?.Message);
            }

            return allSucceeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "默认账户自动续期发生异常。");
            return false;
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await RefreshAuthenticatedAccountsAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(RefreshInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 应用关闭时的正常结束。
        }
        catch (Exception exception)
        {
            // 后台续期不能因意外异常终止应用；下次启动会再次立即检查。
            _logger.LogError(exception, "账户凭据自动续期循环意外结束。");
        }
    }
}
