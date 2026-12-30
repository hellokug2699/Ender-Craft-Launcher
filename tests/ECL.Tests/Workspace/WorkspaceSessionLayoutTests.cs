// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core.Workspace;
using Ecl.Core.Workspace.Session;
using Xunit;

namespace Ecl.Tests.Workspace;

/// <summary>
/// 会话中的布局只引用快照条目序号，不携带瞬时 WorkspaceId。
/// 恢复必须先验证结构，再映射到本次实际恢复出来的工作区。
/// </summary>
public sealed class WorkspaceSessionLayoutTests
{
    private static WorkspaceId Id(string value) => WorkspaceId.Create(value);

    [Fact]
    public void CaptureAndRestoreRoundTripNestedSplitAndRatio()
    {
        var original = WorkspaceLayout.Single(Id("a"))
            .AddLeaf(Id("a"), Id("b"), WorkspaceSplitOrientation.Horizontal)
            .AddLeaf(Id("a"), Id("c"), WorkspaceSplitOrientation.Vertical)
            .AddLeaf(Id("b"), Id("d"), WorkspaceSplitOrientation.Vertical)
            .WithRatio(Id("a"), 0.3);
        var indexes = original.Workspaces
            .Select((id, index) => (id, index))
            .ToDictionary(item => item.id, item => item.index);

        var snapshot = WorkspaceSessionLayout.Capture(original.Root, indexes);
        var restoredIds = new Dictionary<int, WorkspaceId>
        {
            [indexes[Id("a")]] = Id("restored-a"),
            [indexes[Id("b")]] = Id("restored-b"),
            [indexes[Id("c")]] = Id("restored-c"),
            [indexes[Id("d")]] = Id("restored-d"),
        };

        Assert.NotNull(snapshot);
        Assert.True(WorkspaceSessionLayout.TryRestore(snapshot, restoredIds, 4, out var restored));

        Assert.Equal(2, restored.SplitDepth);
        Assert.Equal(4, restored.LeafCount);
        Assert.Equal(
            new[] { Id("restored-a"), Id("restored-c"), Id("restored-b"), Id("restored-d") },
            restored.Workspaces);
        var root = Assert.IsType<WorkspaceSplitNode>(restored.Root);
        Assert.Equal(WorkspaceSplitOrientation.Horizontal, root.Orientation);
        Assert.Equal(0.3, root.Ratio, 3);
    }

    [Fact]
    public void MissingRestoredEntryCollapsesItsLeafWithoutRejectingCompatibleSiblings()
    {
        var snapshot = new WorkspaceSessionLayoutNode(
            null,
            WorkspaceSplitOrientation.Horizontal,
            0.5,
            new WorkspaceSessionLayoutNode(0),
            new WorkspaceSessionLayoutNode(1));

        var restored = WorkspaceSessionLayout.TryRestore(
            snapshot,
            new Dictionary<int, WorkspaceId> { [0] = Id("surviving") },
            entryCount: 2,
            out var layout);

        Assert.True(restored);
        Assert.Equal(new[] { Id("surviving") }, layout.Workspaces);
        Assert.Equal(0, layout.SplitDepth);
    }

    [Fact]
    public void InvalidTreeShapesRatiosIndexesAndDuplicateReferencesAreRejected()
    {
        var map = Enumerable.Range(0, 4).ToDictionary(index => index, index => Id($"w{index}"));
        var emptySplit = new WorkspaceSessionLayoutNode(null, WorkspaceSplitOrientation.Horizontal);
        var partialSplit = new WorkspaceSessionLayoutNode(null, WorkspaceSplitOrientation.Horizontal, 0.5,
            new WorkspaceSessionLayoutNode(0), null);
        var outOfRange = new WorkspaceSessionLayoutNode(null, WorkspaceSplitOrientation.Vertical, 0.95,
            new WorkspaceSessionLayoutNode(0), new WorkspaceSessionLayoutNode(1));
        var notFinite = outOfRange with { Ratio = double.NaN };
        var unknownOrientation = outOfRange with { Orientation = (WorkspaceSplitOrientation)99 };
        var unknownIndex = outOfRange with { Ratio = 0.5, Second = new WorkspaceSessionLayoutNode(4) };
        var duplicateIndex = outOfRange with { Ratio = 0.5, Second = new WorkspaceSessionLayoutNode(0) };
        var nestedTooDeep = new WorkspaceSessionLayoutNode(null, WorkspaceSplitOrientation.Horizontal, 0.5,
            new WorkspaceSessionLayoutNode(null, WorkspaceSplitOrientation.Vertical, 0.5,
                new WorkspaceSessionLayoutNode(null, WorkspaceSplitOrientation.Horizontal, 0.5,
                    new WorkspaceSessionLayoutNode(0), new WorkspaceSessionLayoutNode(1)),
                new WorkspaceSessionLayoutNode(2)),
            new WorkspaceSessionLayoutNode(3));

        foreach (var invalid in new[]
                 {
                     emptySplit, partialSplit, outOfRange, notFinite, unknownOrientation, unknownIndex,
                     duplicateIndex, nestedTooDeep,
                 })
        {
            Assert.False(WorkspaceSessionLayout.TryRestore(invalid, map, 4, out _));
        }
    }
}
