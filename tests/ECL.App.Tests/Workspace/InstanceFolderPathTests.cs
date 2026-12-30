// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using Ecl.App.ViewModels;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;
using Xunit;

namespace Ecl.App.Tests.Workspace;

/// <summary>“打开实例目录”必须指向游戏数据目录，不能把启动器保存元数据的记录目录当成实例目录。</summary>
public sealed class InstanceFolderPathTests
{
    private static readonly ILocalizer Localizer =
        new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));

    [Fact]
    public void ImportedVersionIsolationInstanceOpensItsRecordedVersionDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "ecl-instance-folder-tests", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var versionDirectory = Path.Combine(root, "versions", "GreedyCraft2.8.6");
        var item = Item(
            "greedycraft2-8-6-9f2747",
            "GreedyCraft2.8.6",
            "GreedyCraft2.8.6",
            versionDirectory,
            paths);

        var folder = InstancesViewModel.GetInstanceFolderPath(paths, item);

        Assert.Equal(versionDirectory, folder);
        Assert.Equal(item.PathText, folder);
        Assert.NotEqual(paths.GetInstanceDirectory(item.Model.Id), folder);
    }

    [Fact]
    public void ManagedInstanceOpensItsMinecraftDataDirectoryRatherThanRecordDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "ecl-instance-folder-tests", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root, root);
        var item = Item("survival-a1b2c3", "生存", "1.21.1-fabric", gameDirectory: null, paths);

        var folder = InstancesViewModel.GetInstanceFolderPath(paths, item);

        Assert.Equal(paths.GetInstanceGameDirectory(item.Model.Id), folder);
        Assert.Equal(item.PathText, folder);
        Assert.NotEqual(paths.GetInstanceDirectory(item.Model.Id), folder);
    }

    [Fact]
    public void MissingSelectionHasNoFolderToOpen()
    {
        Assert.Null(InstancesViewModel.GetInstanceFolderPath(new AppPaths("D:\\temp\\ecl-empty"), null));
    }

    private static InstanceItemViewModel Item(
        string id,
        string name,
        string versionId,
        string? gameDirectory,
        IAppPaths paths) =>
        new(
            new GameInstance
            {
                Id = id,
                Name = name,
                GameVersion = versionId.StartsWith("1.", StringComparison.Ordinal) ? "1.21.1" : "1.12.2",
                VersionId = versionId,
                Loader = id.StartsWith("greedycraft", StringComparison.Ordinal) ? "cleanroom" : "fabric",
                GameDirectory = gameDirectory,
            },
            Localizer,
            paths);
}
