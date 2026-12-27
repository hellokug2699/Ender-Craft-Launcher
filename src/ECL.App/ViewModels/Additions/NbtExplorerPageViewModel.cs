// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「NBT 浏览器」原生页（P1 优先级 8）：调用隔离的 <c>ecl.nbt-explorer</c> 只读解析实例内
/// NBT 文件并展示路径/类型/值，支持本地检索；当前版本不开放写入，受控编辑仍需事务/快照边界。
/// </summary>
public sealed partial class NbtExplorerPageViewModel : ObservableObject
{
    public static readonly AdditionId NbtAdditionId = AdditionId.Parse("ecl.nbt-explorer");

    private readonly IInstanceService _instances;
    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private readonly List<NbtNodeRow> _allNodes = [];

    public NbtExplorerPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _instances = instances;
        _additions = additions;
        _localizer = localizer;
        _availabilityText = localizer.Get("tools.additions.status.loading");
        _status = string.Empty;
    }

    public ObservableCollection<InstanceChoice> Instances { get; } = [];

    public ObservableCollection<NbtNodeRow> Nodes { get; } = [];

    [ObservableProperty]
    private InstanceChoice? _selectedInstance;

    [ObservableProperty]
    private string _relativePath = "saves/New World/level.dat";

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _isReady;

    [ObservableProperty]
    private bool _showInstallHint;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _availabilityText;

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private string _readOnlyNote = string.Empty;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private string _summary = string.Empty;

    public bool HasNodes => Nodes.Count > 0;

    public bool ShowNoNodes => !HasNodes;

    public async Task ActivateAsync()
    {
        Clear();
        IsReady = false;
        ShowInstallHint = false;
        ReadOnlyNote = _localizer.Get("additions.nbt.readOnlyNote");

        var state = await AdditionPageAccess.GetStateAsync(_additions, NbtAdditionId).ConfigureAwait(true);
        if (!state.IsSuccess)
        {
            AvailabilityText = _localizer.Get("additions.page.state.stateCorrupt");
            Status = _localizer.Get("additions.page.stateFailed", state.Error?.Message ?? "error");
            return;
        }

        var value = state.Value!;
        AvailabilityText = AdditionAvailabilityText.Describe(value, _localizer);
        VersionText = value.Version is null ? string.Empty : _localizer.Get("additions.page.version", value.Version);
        if (!value.IsReady)
        {
            ShowInstallHint = true;
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        IsReady = true;
        var instances = await AdditionPageAccess.LoadInstancesAsync(_instances).ConfigureAwait(true);
        if (!instances.IsSuccess)
        {
            Status = _localizer.Get("additions.nbt.status.failed", instances.Error?.Message ?? "error");
            return;
        }

        foreach (var instance in instances.Value!)
        {
            Instances.Add(instance);
        }

        SelectedInstance = Instances.FirstOrDefault();
        Status = Instances.Count == 0
            ? _localizer.Get("settings.noInstances")
            : _localizer.Get("additions.nbt.status.ready");
    }

    [RelayCommand]
    private async Task InspectAsync()
    {
        if (!IsReady)
        {
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        if (SelectedInstance is null)
        {
            Status = _localizer.Get("instances.selectFirst");
            return;
        }

        if (string.IsNullOrWhiteSpace(RelativePath))
        {
            Status = _localizer.Get("additions.nbt.path.empty");
            return;
        }

        IsBusy = true;
        Clear();
        Status = _localizer.Get("additions.nbt.status.running");
        try
        {
            var payload = JsonSerializer.Serialize(
                new
                {
                    instanceId = SelectedInstance.Id,
                    relativePath = RelativePath.Trim().Replace('\\', '/'),
                    maxNodes = 500,
                },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(NbtAdditionId, "inspect", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.nbt.status.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            var root = document.RootElement;
            var summary = root.GetProperty("summary");
            _allNodes.Clear();
            foreach (var node in root.GetProperty("nodes").EnumerateArray())
            {
                _allNodes.Add(new NbtNodeRow(
                    node.GetProperty("path").GetString() ?? string.Empty,
                    node.GetProperty("name").GetString() ?? string.Empty,
                    node.GetProperty("type").GetString() ?? string.Empty,
                    node.GetProperty("value").GetString() ?? string.Empty,
                    node.GetProperty("depth").GetInt32()));
            }

            var total = summary.GetProperty("totalNodes").GetInt32();
            var returned = summary.GetProperty("returnedNodes").GetInt32();
            var truncated = summary.GetProperty("truncated").GetBoolean();
            Summary = truncated
                ? _localizer.Get("additions.nbt.summary.truncated", total, returned)
                : _localizer.Get("additions.nbt.summary", total);
            ApplyFilter();
            Status = _localizer.Get("additions.nbt.status.completed", _allNodes.Count);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            Status = _localizer.Get("additions.nbt.status.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Search() => ApplyFilter();

    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = string.Empty;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        Nodes.Clear();
        var query = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        foreach (var node in _allNodes)
        {
            if (query is null ||
                node.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                node.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                node.Type.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                node.Value.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                Nodes.Add(node);
            }
        }

        RaiseFlags();
        if (Nodes.Count == 0 && _allNodes.Count > 0)
        {
            Status = _localizer.Get("additions.nbt.search.none", query ?? string.Empty);
        }
    }

    private void Clear()
    {
        _allNodes.Clear();
        Nodes.Clear();
        Summary = string.Empty;
        RaiseFlags();
    }

    private void RaiseFlags()
    {
        OnPropertyChanged(nameof(HasNodes));
        OnPropertyChanged(nameof(ShowNoNodes));
    }
}

public sealed record NbtNodeRow(string Path, string Name, string Type, string Value, int Depth)
{
    public string IndentedPath => $"{new string(' ', Math.Min(Depth, 12) * 2)}{Name}";
}
