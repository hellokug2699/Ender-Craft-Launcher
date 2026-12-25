// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Ecl.App.ViewModels;
using Ecl.Core.Localization;
using Ecl.Operations;
using Xunit;

namespace Ecl.App.Tests.Output;

public sealed class OperationCenterQuotaTests
{
    [Fact]
    public void QuotaFailureIsLocalizedAndOffersNoRetry()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var item = new OperationCenterViewModel.OperationItemViewModel(
            Guid.NewGuid(),
            _ => false,
            _ => Task.FromResult(false),
            localizer);
        var now = DateTimeOffset.UtcNow;
        var snapshot = new OperationSnapshot
        {
            Id = item.Id,
            Kind = OperationKind.Install,
            Title = "demo",
            State = OperationState.Failed,
            Error = OperationErrors.FromCode(
                "curseforge.quota_exhausted",
                "raw upstream response"),
            CanRetry = false,
            StartedAt = now,
            UpdatedAt = now,
        };

        item.Apply(snapshot, localizer);

        Assert.False(item.CanRetry);
        Assert.Contains("今日请求额度已经用完", item.DiagnosticText);
        Assert.Contains("已安装内容", item.DiagnosticText);
        Assert.DoesNotContain("raw upstream response", item.DiagnosticText);
    }
}
