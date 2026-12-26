// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Core.Workspace.Session;

public static class WorkspaceSessionLayout
{
    public static WorkspaceSessionLayoutNode? Capture(WorkspaceLayoutNode? node, IReadOnlyDictionary<WorkspaceId, int> indexes) =>
        node switch
        {
            WorkspaceLeafNode leaf when indexes.TryGetValue(leaf.WorkspaceId, out var index) => new(index),
            WorkspaceSplitNode split => new WorkspaceSessionLayoutNode(
                null, split.Orientation, split.Ratio, Capture(split.First, indexes), Capture(split.Second, indexes)),
            _ => null,
        };

    public static bool TryRestore(
        WorkspaceSessionLayoutNode snapshot,
        IReadOnlyDictionary<int, WorkspaceId> workspaces,
        int entryCount,
        out WorkspaceLayout layout)
    {
        layout = WorkspaceLayout.Empty;
        if (!TryRead(snapshot, workspaces, entryCount, 0, [], out var node))
        {
            return false;
        }

        if (node is not null)
        {
            var validated = WorkspaceLayoutValidation.Validate(node);
            if (!validated.IsValid)
            {
                return false;
            }

            layout = WorkspaceLayout.FromRoot(node);
        }

        return true;
    }

    private static bool TryRead(
        WorkspaceSessionLayoutNode node,
        IReadOnlyDictionary<int, WorkspaceId> workspaces,
        int entryCount,
        int depth,
        HashSet<int> seen,
        out WorkspaceLayoutNode? restored)
    {
        restored = null;
        if (node.TabIndex is { } index)
        {
            if (index < 0 || index >= entryCount || !seen.Add(index) ||
                node.First is not null || node.Second is not null || node.Orientation is not null)
            {
                return false;
            }

            if (workspaces.TryGetValue(index, out var workspace))
            {
                restored = new WorkspaceLeafNode(workspace);
            }

            return true;
        }

        if (depth >= WorkspaceLayout.MaxSplitDepth ||
            node.Orientation is not (WorkspaceSplitOrientation.Horizontal or WorkspaceSplitOrientation.Vertical) ||
            node.First is null || node.Second is null ||
            !double.IsFinite(node.Ratio) || node.Ratio is < WorkspaceSplitNode.MinRatio or > WorkspaceSplitNode.MaxRatio)
        {
            return false;
        }

        WorkspaceLayoutNode? first = null;
        WorkspaceLayoutNode? second = null;
        if (!TryRead(node.First, workspaces, entryCount, depth + 1, seen, out first) ||
            !TryRead(node.Second, workspaces, entryCount, depth + 1, seen, out second))
        {
            return false;
        }

        restored = first is not null && second is not null
            ? new WorkspaceSplitNode(node.Orientation.Value, node.Ratio, first, second)
            : first ?? second;
        return true;
    }
}
