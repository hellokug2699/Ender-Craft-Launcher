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
/// 工具中心「NBT 浏览器」原生页（P1 优先级 8）：调用隔离的 <c>ecl.nbt-explorer</c> 浏览/检索实例内
/// NBT 文件；当用户授予可选写入能力并在界面明确确认后，可通过隔离模块 <c>edit</c> 命令提交修改，
/// 写入由宿主实例事务服务执行并校验读取时的文件哈希，页面本身不直接访问实例目录。
/// </summary>
public sealed partial class NbtExplorerPageViewModel : ObservableObject, IInstanceScopedToolPage
{
    public static readonly AdditionId NbtAdditionId = AdditionId.Parse("ecl.nbt-explorer");
    public const string WriteCapabilityId = "ecl.instance.files.write";

    private readonly IInstanceService _instances;
    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private readonly List<NbtNodeRow> _allNodes = [];
    private string? _lastSha256;
    private bool _lastInspectSucceeded;
    private string? _pendingInstanceId;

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
        _selectedEditType = EditTypes[0];
    }

    /// <summary>打开设置中心「扩展管理」并定位到本扩展（由 Shell 注入）。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    [RelayCommand]
    private void ManageAdditions() => OpenAdditionsManagement?.Invoke();

    [RelayCommand]
    private void SelectNodeForEdit(NbtNodeRow? node)
    {
        if (node is null || string.IsNullOrWhiteSpace(node.Path))
        {
            return;
        }

        EditPath = node.Path;
    }

    public ObservableCollection<InstanceChoice> Instances { get; } = [];

    public ObservableCollection<NbtNodeRow> Nodes { get; } = [];

    public ObservableCollection<NbtRegionChunkRow> RegionChunks { get; } = [];

    public IReadOnlyList<NbtEditTypeOption> EditTypes { get; } =
    [
        new("String"),
        new("Int"),
        new("Long"),
        new("Short"),
        new("Byte"),
        new("Float"),
        new("Double"),
    ];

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
    private bool _canEdit;

    [ObservableProperty]
    private string _availabilityText;

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private string _readOnlyNote = string.Empty;

    [ObservableProperty]
    private string _editPermissionNote = string.Empty;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _editPath = string.Empty;

    [ObservableProperty]
    private string _editValue = string.Empty;

    [ObservableProperty]
    private NbtEditTypeOption? _selectedEditType;

    [ObservableProperty]
    private bool _confirmEdit;

    [ObservableProperty]
    private NbtRegionChunkRow? _selectedRegionChunk;

    [ObservableProperty]
    private string _regionSummary = string.Empty;

    public bool HasNodes => Nodes.Count > 0;

    public bool ShowNoNodes => !HasNodes;

    public bool HasRegionChunks => RegionChunks.Count > 0;

    public async Task ActivateAsync()
    {
        Clear();
        Instances.Clear();
        IsReady = false;
        CanEdit = false;
        ConfirmEdit = false;
        _lastSha256 = null;
        _lastInspectSucceeded = false;
        ShowInstallHint = false;
        EditPermissionNote = string.Empty;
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
        CanEdit = value.IsCapabilityGranted(WriteCapabilityId);
        EditPermissionNote = _localizer.Get(
            CanEdit ? "additions.nbt.edit.enabledNote" : "additions.nbt.edit.permissionRequired");
        var instances = await AdditionPageAccess.LoadInstancesAsync(_instances).ConfigureAwait(true);
        if (!instances.IsSuccess)
        {
            Status = _localizer.Get("additions.nbt.status.failed", instances.Error?.Message ?? "error");
            return;
        }

        var currentId = _pendingInstanceId ?? SelectedInstance?.Id;
        _pendingInstanceId = null;
        foreach (var instance in instances.Value!)
        {
            Instances.Add(instance);
        }

        SelectedInstance = Instances.FirstOrDefault(i => string.Equals(i.Id, currentId, StringComparison.Ordinal))
            ?? Instances.FirstOrDefault();
        Status = Instances.Count == 0
            ? _localizer.Get("settings.noInstances")
            : _localizer.Get("additions.nbt.status.ready");
    }

    public void FocusInstance(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        _pendingInstanceId = instanceId;
        var existing = Instances.FirstOrDefault(i => string.Equals(i.Id, instanceId, StringComparison.Ordinal));
        if (existing is not null)
        {
            SelectedInstance = existing;
        }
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
            Status = _localizer.Get("additions.nbt.status.failed", _localizer.Get("additions.nbt.path.empty"));
            return;
        }

        IsBusy = true;
        _lastInspectSucceeded = false;
        _lastSha256 = null;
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
            if (root.TryGetProperty("input", out var input) &&
                input.TryGetProperty("sha256", out var shaElement) &&
                shaElement.ValueKind == JsonValueKind.String)
            {
                _lastSha256 = shaElement.GetString();
            }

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
            _lastInspectSucceeded = true;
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
    private async Task ScanRegionAsync()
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
            Status = _localizer.Get("additions.nbt.status.failed", _localizer.Get("additions.nbt.path.empty"));
            return;
        }

        IsBusy = true;
        RegionChunks.Clear();
        SelectedRegionChunk = null;
        RegionSummary = string.Empty;
        RaiseFlags();
        Status = _localizer.Get("additions.nbt.region.scanning");
        try
        {
            var payload = JsonSerializer.Serialize(
                new
                {
                    instanceId = SelectedInstance.Id,
                    relativePath = RelativePath.Trim().Replace('\\', '/'),
                },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(NbtAdditionId, "region-chunks", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.nbt.region.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            var root = document.RootElement;
            foreach (var chunk in root.GetProperty("chunks").EnumerateArray())
            {
                var localX = chunk.GetProperty("localX").GetInt32();
                var localZ = chunk.GetProperty("localZ").GetInt32();
                int? chunkX = chunk.TryGetProperty("chunkX", out var cx) && cx.ValueKind == JsonValueKind.Number ? cx.GetInt32() : null;
                int? chunkZ = chunk.TryGetProperty("chunkZ", out var cz) && cz.ValueKind == JsonValueKind.Number ? cz.GetInt32() : null;
                var byteLength = chunk.GetProperty("byteLength").GetInt64();
                RegionChunks.Add(new NbtRegionChunkRow(localX, localZ, chunkX, chunkZ, byteLength));
            }

            SelectedRegionChunk = RegionChunks.FirstOrDefault();
            RegionSummary = _localizer.Get("additions.nbt.region.summary", RegionChunks.Count);
            Status = RegionSummary;
            RaiseFlags();
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            Status = _localizer.Get("additions.nbt.region.failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task InspectRegionChunkAsync()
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

        if (SelectedRegionChunk is null)
        {
            Status = _localizer.Get("additions.nbt.region.selectChunk");
            return;
        }

        IsBusy = true;
        _lastInspectSucceeded = false;
        _lastSha256 = null;
        _allNodes.Clear();
        Nodes.Clear();
        Summary = string.Empty;
        RaiseFlags();
        Status = _localizer.Get("additions.nbt.status.running");
        try
        {
            var payload = JsonSerializer.Serialize(
                new
                {
                    instanceId = SelectedInstance.Id,
                    relativePath = RelativePath.Trim().Replace('\\', '/'),
                    localX = SelectedRegionChunk.LocalX,
                    localZ = SelectedRegionChunk.LocalZ,
                    maxNodes = 500,
                },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(NbtAdditionId, "region-chunk-inspect", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.nbt.status.failed", result.Error?.Message ?? "error");
                return;
            }

            using var document = JsonDocument.Parse(result.Value ?? string.Empty);
            var root = document.RootElement;
            var summary = root.GetProperty("summary");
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
            _lastInspectSucceeded = true;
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
    private Task SetValueAsync() => EditAsync(remove: false);

    [RelayCommand]
    private Task RemoveNodeAsync() => EditAsync(remove: true);

    private async Task EditAsync(bool remove)
    {
        if (!IsReady)
        {
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        if (!CanEdit)
        {
            Status = _localizer.Get("additions.nbt.edit.permissionRequired");
            return;
        }

        if (SelectedInstance is null)
        {
            Status = _localizer.Get("instances.selectFirst");
            return;
        }

        if (string.IsNullOrWhiteSpace(RelativePath))
        {
            Status = _localizer.Get("additions.nbt.edit.failed", _localizer.Get("additions.nbt.path.empty"));
            return;
        }

        if (string.IsNullOrWhiteSpace(EditPath))
        {
            Status = _localizer.Get("additions.nbt.edit.pathEmpty");
            return;
        }

        if (string.IsNullOrWhiteSpace(_lastSha256))
        {
            Status = _localizer.Get("additions.nbt.edit.inspectFirst");
            return;
        }

        if (!ConfirmEdit)
        {
            Status = _localizer.Get("additions.nbt.edit.confirmRequired");
            return;
        }

        if (!remove && SelectedEditType is null)
        {
            Status = _localizer.Get("additions.nbt.edit.typeRequired");
            return;
        }

        IsBusy = true;
        Status = _localizer.Get("additions.nbt.edit.running");
        try
        {
            var operation = new Dictionary<string, object?>
            {
                ["op"] = remove ? "remove" : "set",
                ["path"] = EditPath.Trim(),
            };
            if (!remove)
            {
                operation["type"] = SelectedEditType!.Type;
                operation["value"] = EditValue ?? string.Empty;
            }

            var payload = JsonSerializer.Serialize(
                new
                {
                    instanceId = SelectedInstance.Id,
                    relativePath = RelativePath.Trim().Replace('\\', '/'),
                    expectedSha256 = _lastSha256,
                    operations = new[] { operation },
                },
                EclJson.Default);
            var result = await _additions
                .ExecuteCommandAsync(NbtAdditionId, "edit", payload)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.nbt.edit.failed", result.Error?.Message ?? "error");
                return;
            }

            var appliedCount = 1;
            long bytesAfter = 0;
            try
            {
                using var document = JsonDocument.Parse(result.Value ?? string.Empty);
                var root = document.RootElement;
                if (root.TryGetProperty("applied", out var applied) && applied.ValueKind == JsonValueKind.Array)
                {
                    appliedCount = applied.GetArrayLength();
                }

                if (root.TryGetProperty("input", out var input) &&
                    input.TryGetProperty("bytesAfter", out var after) &&
                    after.ValueKind == JsonValueKind.Number)
                {
                    bytesAfter = after.GetInt64();
                }
            }
            catch (JsonException)
            {
                // 写入已成功；摘要解析失败不改变成功结果，随后的重新读取会给出真实状态。
            }

            ConfirmEdit = false;
            await InspectAsync().ConfigureAwait(true);
            if (_lastInspectSucceeded)
            {
                Status = _localizer.Get("additions.nbt.edit.applied", appliedCount, bytesAfter);
            }
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or JsonException
            or UnauthorizedAccessException
            or KeyNotFoundException)
        {
            Status = _localizer.Get("additions.nbt.edit.failed", exception.Message);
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
        RegionChunks.Clear();
        SelectedRegionChunk = null;
        RegionSummary = string.Empty;
        Summary = string.Empty;
        RaiseFlags();
    }

    private void RaiseFlags()
    {
        OnPropertyChanged(nameof(HasNodes));
        OnPropertyChanged(nameof(ShowNoNodes));
        OnPropertyChanged(nameof(HasRegionChunks));
    }
}

public sealed record NbtNodeRow(string Path, string Name, string Type, string Value, int Depth)
{
    public string IndentedPath => $"{new string(' ', Math.Min(Depth, 12) * 2)}{Name}";
}

public sealed record NbtRegionChunkRow(int LocalX, int LocalZ, int? ChunkX, int? ChunkZ, long ByteLength)
{
    public string DisplayName => ChunkX is { } cx && ChunkZ is { } cz
        ? $"Chunk ({cx}, {cz}) · local ({LocalX}, {LocalZ}) · {ByteLength:N0} B"
        : $"Local ({LocalX}, {LocalZ}) · {ByteLength:N0} B";

    public override string ToString() => DisplayName;
}

public sealed record NbtEditTypeOption(string Type)
{
    public string Label => Type;

    public override string ToString() => Label;
}
