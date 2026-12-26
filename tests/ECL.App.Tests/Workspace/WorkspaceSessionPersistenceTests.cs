// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Ecl.Core;
using Ecl.Core.Workspace;
using Ecl.Core.Workspace.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.App.Tests.Workspace;

/// <summary>会话快照跨越重启与显示器配置变化：布局、实例子页和分离窗口位置必须完整往返。</summary>
public sealed class WorkspaceSessionPersistenceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "ecl-workspace-session-tests",
        Guid.NewGuid().ToString("N"));

    private readonly AppPaths _paths;
    private readonly JsonWorkspaceSessionStore _store;

    public WorkspaceSessionPersistenceTests()
    {
        _paths = new AppPaths(_root);
        _paths.EnsureCreated();
        _store = new JsonWorkspaceSessionStore(_paths, NullLogger<JsonWorkspaceSessionStore>.Instance);
    }

    [Fact]
    public void NestedLayoutDetachedPlacementAndInstanceSubpageRoundTrip()
    {
        var snapshot = new WorkspaceSessionSnapshot(
            WorkspaceSessionSnapshot.CurrentSchemaVersion,
            [
                new WorkspaceSessionEntry("instance", "survival-a1b2c3", null)
                {
                    InstancePage = "mods",
                },
                new WorkspaceSessionEntry("logs", null, "logs"),
                new WorkspaceSessionEntry("instance", "creative-d4e5f6", null)
                {
                    InstancePage = "worlds",
                    IsDetached = true,
                    Placement = new WorkspaceWindowPlacement(120, 96, 900, 680),
                },
            ],
            ActiveIndex: 0,
            NavigationDestination: "instances",
            CapturedAt: new DateTimeOffset(2026, 12, 26, 8, 30, 0, TimeSpan.Zero))
        {
            Layout = new WorkspaceSessionLayoutNode(null, WorkspaceSplitOrientation.Vertical, 0.62,
                new WorkspaceSessionLayoutNode(0), new WorkspaceSessionLayoutNode(1)),
        };

        _store.Save(snapshot);
        var loaded = _store.Load();

        Assert.Equal(WorkspaceSessionLoadStatus.Available, _store.LastLoadStatus);
        Assert.NotNull(loaded);
        Assert.Equal("mods", loaded.Open[0].InstancePage);
        Assert.Equal("worlds", loaded.Open[2].InstancePage);
        Assert.True(loaded.Open[2].IsDetached);
        Assert.Equal(new WorkspaceWindowPlacement(120, 96, 900, 680), loaded.Open[2].Placement);
        var layout = Assert.IsType<WorkspaceSessionLayoutNode>(loaded.Layout);
        Assert.Equal(WorkspaceSplitOrientation.Vertical, layout.Orientation);
        Assert.Equal(0.62, layout.Ratio, 3);
        Assert.Equal(0, layout.First?.TabIndex);
        Assert.Equal(1, layout.Second?.TabIndex);
    }

    [Fact]
    public void OversizedSnapshotIsRejectedBeforeJsonParsing()
    {
        Directory.CreateDirectory(_paths.ConfigDirectory);
        using (var stream = new FileStream(_store.FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.SetLength((1024 * 1024) + 1);
        }

        Assert.Null(_store.Load());
        Assert.Equal(WorkspaceSessionLoadStatus.Unreadable, _store.LastLoadStatus);
    }

    [Fact]
    public void ExplicitNullOpenCollectionIsUnreadableInsteadOfAnEmptySession()
    {
        Directory.CreateDirectory(_paths.ConfigDirectory);
        File.WriteAllText(
            _store.FilePath,
            """{"schemaVersion":1,"open":null,"activeIndex":0,"capturedAt":"2026-01-01T00:00:00+00:00"}""");

        Assert.Null(_store.Load());
        Assert.Equal(WorkspaceSessionLoadStatus.Unreadable, _store.LastLoadStatus);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响测试结论。
        }
    }
}
