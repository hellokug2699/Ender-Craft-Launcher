// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Download;

namespace Ecl.Minecraft.Install;

internal sealed record PlannedInstallDownload(
    DownloadRequest Request,
    InstallStage Stage,
    string CategoryMessageKey);

internal sealed record InstallDownloadPlanResult(
    IReadOnlyList<PlannedInstallDownload>? Items,
    InstallDownloadConflict? Conflict);

internal sealed record InstallDownloadConflict(
    PlannedInstallDownload Existing,
    PlannedInstallDownload Incoming);

/// <summary>
/// 为一次安装合并正文下载请求。同一目标只有内容约束完全一致时才可合并；
/// 不同哈希、大小或候选地址必须显式拒绝，不能被下载层“先到先得”吞掉。
/// </summary>
internal static class InstallDownloadPlanner
{
    public static InstallDownloadPlanResult Merge(IEnumerable<PlannedInstallDownload> planned)
    {
        var merged = new List<PlannedInstallDownload>();
        var destinations = new Dictionary<string, PlannedInstallDownload>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in planned)
        {
            var destination = Path.GetFullPath(item.Request.DestinationPath);
            if (!destinations.TryGetValue(destination, out var existing))
            {
                destinations.Add(destination, item);
                merged.Add(item);
                continue;
            }

            if (!HaveSameContent(existing.Request, item.Request))
            {
                return new InstallDownloadPlanResult(
                    null,
                    new InstallDownloadConflict(existing, item));
            }
        }

        return new InstallDownloadPlanResult(merged, null);
    }

    internal static bool HaveSameContent(DownloadRequest left, DownloadRequest right) =>
        left.Algorithm == right.Algorithm &&
        long.Equals(left.Size, right.Size) &&
        string.Equals(left.Hash, right.Hash, StringComparison.OrdinalIgnoreCase) &&
        left.Urls.SequenceEqual(right.Urls);
}
