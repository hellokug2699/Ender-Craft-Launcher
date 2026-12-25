// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Download;
using Ecl.Minecraft.Install;
using Xunit;

namespace Ecl.Tests.Install;

public sealed class InstallDownloadPlanTests
{
    [Fact]
    public void MergeDeduplicatesOnlyIdenticalContentConstraints()
    {
        var destination = Path.Combine(Path.GetTempPath(), "same-file.jar");
        var first = Item(destination, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var second = Item(destination, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

        var result = InstallDownloadPlanner.Merge([first, second]);

        Assert.NotNull(result.Items);
        var item = Assert.Single(result.Items!);
        Assert.Equal(InstallStage.Client, item.Stage);
    }

    [Fact]
    public void MergeRejectsConflictingIntegrityConstraintsForOneDestination()
    {
        var destination = Path.Combine(Path.GetTempPath(), "conflict.jar");
        var first = Item(destination, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var second = Item(
            destination,
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            InstallStage.Libraries);

        var result = InstallDownloadPlanner.Merge([first, second]);

        Assert.Null(result.Items);
        Assert.NotNull(result.Conflict);
        Assert.Equal(InstallStage.Client, result.Conflict!.Existing.Stage);
        Assert.Equal(InstallStage.Libraries, result.Conflict.Incoming.Stage);
    }

    private static PlannedInstallDownload Item(string destination, string hash, InstallStage stage = InstallStage.Client) =>
        new(
            new DownloadRequest(
                destination,
                [new Uri("https://example.invalid/file.jar")],
                hash,
                HashingAlgorithm.Sha1,
                1,
                Path.GetFileName(destination)),
            stage,
            stage == InstallStage.Client ? "install.download.client" : "install.download.libraries");
}
