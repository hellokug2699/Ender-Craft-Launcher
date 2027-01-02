// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core;
using Xunit;

namespace Ecl.Tests.Core;

public sealed class AppPathsTests
{
    [Fact]
    public void DefaultsGameRootToDataRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ecl-paths", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);

        Assert.Equal(paths.Root, paths.GameRoot);
        Assert.Equal(Path.Combine(root, "instances"), paths.InstancesDirectory);
        Assert.Equal(Path.Combine(root, "downloads"), paths.DownloadsDirectory);
    }

    [Fact]
    public void UsesConfiguredMinecraftDirectoryForInstancesOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "ecl-paths", Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(Path.GetTempPath(), "ecl-game", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root, gameRoot);

        Assert.Equal(Path.GetFullPath(gameRoot), paths.GameRoot);
        Assert.Equal(Path.GetFullPath(root), paths.Root);
        Assert.Equal(Path.Combine(gameRoot, "instances", "demo-abc123"), paths.GetInstanceDirectory("demo-abc123"));
        Assert.Equal(
            Path.Combine(gameRoot, "instances", "demo-abc123", "minecraft"),
            paths.GetInstanceGameDirectory("demo-abc123"));
        Assert.StartsWith(paths.Root, paths.GlobalSettingsFile, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(paths.Root, paths.DownloadsDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SetGameRootResetsToDataRootWhenEmpty()
    {
        var root = Path.Combine(Path.GetTempPath(), "ecl-paths", Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(Path.GetTempPath(), "ecl-game", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root, gameRoot);

        paths.SetGameRoot(null);

        Assert.Equal(Path.GetFullPath(root), paths.GameRoot);
    }

    [Fact]
    public void CreateDetectsInstalledLayoutAndPlacesDataAndAdditionsInInstallRoot()
    {
        var installRoot = Path.Combine(Path.GetTempPath(), "ecl-installed-paths", Guid.NewGuid().ToString("N"));
        var versionDir = Path.Combine(installRoot, "versions", "0.9.4");
        Directory.CreateDirectory(versionDir);
        try
        {
            File.WriteAllText(Path.Combine(installRoot, "current.json"), "{}");

            var paths = AppPaths.Create(baseDirectory: versionDir);

            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot)), paths.InstallRoot);
            Assert.Equal(Path.GetFullPath(Path.Combine(installRoot, "data")), paths.Root);
            Assert.Equal(Path.GetFullPath(Path.Combine(installRoot, "additions")), paths.AdditionsDirectory);

            var fromRoot = AppPaths.Create(baseDirectory: installRoot);
            Assert.Equal(paths.InstallRoot, fromRoot.InstallRoot);
            Assert.Equal(paths.Root, fromRoot.Root);
            Assert.Equal(paths.AdditionsDirectory, fromRoot.AdditionsDirectory);
        }
        finally
        {
            try
            {
                Directory.Delete(installRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void CreateFallsBackToLegacyAppDataWhenOutsideInstalledLayout()
    {
        var devBin = Path.Combine(Path.GetTempPath(), "ecl-dev-bin", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(devBin);
        try
        {
            var paths = AppPaths.Create(baseDirectory: devBin);

            Assert.Null(paths.InstallRoot);
            Assert.Equal(Path.Combine(paths.Root, "additions"), paths.AdditionsDirectory);
        }
        finally
        {
            try
            {
                Directory.Delete(devBin, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
