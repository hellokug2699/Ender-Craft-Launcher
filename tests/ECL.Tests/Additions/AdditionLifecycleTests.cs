// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Additions;
using Ecl.Core;
using Xunit;

namespace Ecl.Tests.Additions;

public sealed class AdditionLifecycleTests
{
    [Fact]
    public void WithdrawnEntryIsBlockedWithReason()
    {
        var id = AdditionId.Parse("ecl.demo");
        var decision = AdditionLifecyclePolicy.Evaluate(id, withdrawn: true, deprecationReason: "security");

        Assert.False(decision.CanInstall);
        Assert.True(decision.IsBlocked);
        Assert.Equal(AdditionLifecycleDisposition.BlockedWithdrawn, decision.Disposition);
        Assert.Contains("已撤回", decision.Message, StringComparison.Ordinal);
        Assert.Contains("ecl.demo", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeprecatedEntryIsInstallableWithWarning()
    {
        var decision = AdditionLifecyclePolicy.Evaluate(
            AdditionId.Parse("ecl.demo"),
            withdrawn: false,
            deprecationReason: "请迁移到 ecl.demo-v2");

        Assert.True(decision.CanInstall);
        Assert.Equal(AdditionLifecycleDisposition.DeprecatedWarning, decision.Disposition);
        Assert.Contains("已弃用", decision.Message, StringComparison.Ordinal);
        Assert.Contains("ecl.demo-v2", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ActiveEntryIsAllowedWithoutWarning()
    {
        var decision = AdditionLifecyclePolicy.Evaluate(AdditionId.Parse("ecl.demo"), withdrawn: false, deprecationReason: null);

        Assert.True(decision.CanInstall);
        Assert.Equal(AdditionLifecycleDisposition.Allowed, decision.Disposition);
        Assert.Null(decision.Message);
    }
}
