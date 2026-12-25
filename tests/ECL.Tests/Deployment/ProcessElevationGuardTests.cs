// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Deployment;
using Xunit;

namespace Ecl.Tests.Deployment;

public sealed class ProcessElevationGuardTests
{
    [Fact]
    public void StandardTokenIsAllowed()
    {
        Assert.Null(ProcessElevationGuard.GetRejectionMessage(ProcessElevationStatus.Standard));
    }

    [Fact]
    public void ElevatedTokenUsesTheRequiredNonDismissibleRecoveryMessage()
    {
        var message = ProcessElevationGuard.GetRejectionMessage(ProcessElevationStatus.Elevated);

        Assert.Equal(
            string.Join(
                Environment.NewLine,
                [
                    "ECL 不接受使用管理员身份启动",
                    "过度授权可能会造成意外的后果",
                    "请以正常形式启动 ECL",
                ]),
            message);
    }

    [Fact]
    public void UnknownTokenFailsClosed()
    {
        var message = ProcessElevationGuard.GetRejectionMessage(ProcessElevationStatus.Unknown);

        Assert.NotNull(message);
        Assert.Contains("无法确认当前启动权限", message, StringComparison.Ordinal);
    }
}
