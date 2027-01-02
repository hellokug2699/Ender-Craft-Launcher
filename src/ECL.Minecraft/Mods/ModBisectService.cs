// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Minecraft.Mods;

/// <summary>单步二分排错状态快照，供模组页面展示当前轮次、活跃批、禁用批与锁定元凶。</summary>
public sealed record ModBisectSnapshot(
    bool IsActive,
    int StepNumber,
    int EstimatedStepsRemaining,
    IReadOnlyList<string> Suspects,
    IReadOnlyList<string> ActiveHalf,
    IReadOnlyList<string> DisabledHalf,
    IReadOnlyList<string> OriginalEnabledMods,
    string? CulpritMod,
    string Summary);

/// <summary>
/// 大型整合包（如 500+ Mods）的模组二分排错状态机（Bisect）：
/// 每次将当前嫌疑模组一分为二并暂时禁用后半批；根据用户的「仍崩溃 / 恢复正常」反馈
/// 在 $\lceil \log_2 N \rceil$ 轮内定位导致崩溃的具体模组，结束后一键恢复所有原本启用的模组。
/// </summary>
public sealed class ModBisectSession
{
    private readonly List<string> _originalEnabled;
    private List<string> _suspects;
    private List<string> _activeHalf = [];
    private List<string> _disabledHalf = [];
    private int _stepNumber;
    private string? _culprit;

    private ModBisectSession(IEnumerable<string> enabledModFileNames)
    {
        _originalEnabled = enabledModFileNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _suspects = [.. _originalEnabled];
    }

    public static ModBisectSession Start(IEnumerable<string> enabledModFileNames)
    {
        var session = new ModBisectSession(enabledModFileNames);
        session.PrepareNextSplit();
        return session;
    }

    public ModBisectSnapshot Snapshot => BuildSnapshot();

    public bool IsResolved => _culprit is not null || _suspects.Count <= 1;

    /// <summary>返回当前轮次需要处于禁用状态的全部原始模组文件名。</summary>
    public IReadOnlyList<string> GetFilesToDisableForCurrentStep()
    {
        var activeSet = _activeHalf.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _originalEnabled.Where(mod => !activeSet.Contains(mod)).ToArray();
    }

    /// <summary>返回当前轮次需要保持启用状态的全部原始模组文件名。</summary>
    public IReadOnlyList<string> GetFilesToEnableForCurrentStep() => [.. _activeHalf];

    /// <summary>用户反馈：当前启用的前半批仍然崩溃 → 嫌疑缩小到前半批。</summary>
    public ModBisectSnapshot ReportStillCrashes()
    {
        if (IsResolved)
        {
            return Snapshot;
        }

        _suspects = [.. _activeHalf];
        PrepareNextSplit();
        return Snapshot;
    }

    /// <summary>用户反馈：当前启用的前半批恢复正常 → 嫌疑缩小到被禁用的后半批。</summary>
    public ModBisectSnapshot ReportNormal()
    {
        if (IsResolved)
        {
            return Snapshot;
        }

        _suspects = [.. _disabledHalf];
        PrepareNextSplit();
        return Snapshot;
    }

    private void PrepareNextSplit()
    {
        if (_suspects.Count == 0)
        {
            _activeHalf = [];
            _disabledHalf = [];
            _culprit = null;
            return;
        }

        if (_suspects.Count == 1)
        {
            _culprit = _suspects[0];
            _activeHalf = [_culprit];
            _disabledHalf = [];
            return;
        }

        _stepNumber++;
        var mid = _suspects.Count / 2;
        _activeHalf = _suspects.Take(mid).ToList();
        _disabledHalf = _suspects.Skip(mid).ToList();
    }

    private ModBisectSnapshot BuildSnapshot()
    {
        var remaining = _suspects.Count <= 1
            ? 0
            : (int)Math.Ceiling(Math.Log2(_suspects.Count));
        var summary = _culprit is not null
            ? $"已定位疑似导致崩溃的模组：{_culprit}（共经历 {_stepNumber} 轮二分）。"
            : _suspects.Count == 0
                ? "没有可参与二分排错的已启用模组。"
                : $"第 {_stepNumber} 轮二分：剩余 {_suspects.Count} 个嫌疑模组（启用 {_activeHalf.Count} 个，暂禁 {_disabledHalf.Count} 个，预计还需 {remaining} 轮）。请启动游戏测试后反馈结果。";
        return new ModBisectSnapshot(
            IsActive: _suspects.Count > 0,
            _stepNumber,
            remaining,
            [.. _suspects],
            [.. _activeHalf],
            [.. _disabledHalf],
            [.. _originalEnabled],
            _culprit,
            summary);
    }
}
