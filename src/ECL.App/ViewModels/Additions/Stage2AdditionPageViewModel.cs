// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core.Json;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Java;
using Microsoft.Extensions.Logging;

namespace Ecl.App.ViewModels;

/// <summary>工具中心阶段 2 扩展页面的单个动作按钮描述。</summary>
public sealed record Stage2PageAction(string Label, IRelayCommand Command, bool IsPrimary = false);

/// <summary>阶段 2/3 扩展页面的可点击快捷列表项（如发现的投影文件或曲库曲目）。</summary>
public sealed record Stage2SelectableItem(string Title, string Subtitle, string PayloadValue);

/// <summary>ABA（Audio Bridge Agent）安装下拉选项，带自动推荐标记与字节码兼容性元数据。</summary>
public sealed record AbaVariantOption(
    AudioBridgeVariant Variant,
    bool IsRecommended,
    bool IsJavaCompatible,
    string DisplayLabel,
    string Reason)
{
    public override string ToString() => DisplayLabel;
}

/// <summary>
/// 阶段 2 扩展原生入口页公共基类（ADR 0032 / 0053 / 0055）：
/// 统一读取安装/启用/必需能力状态，未就绪时绝不激活隔离运行时并提供「打开扩展管理」入口；
/// 就绪后通过 <see cref="IAdditionFeatureService"/> 调度隔离命令并将 Native UI v1.1/v1.2 文档渲染到真实 WPF 宿主。
/// </summary>
public abstract partial class Stage2AdditionPageViewModel : ObservableObject, IInstanceScopedToolPage
{
    private readonly IAdditionFeatureService _additions;
    private readonly IInstanceService? _instances;
    private readonly ILocalizer _localizer;
    private readonly ILogger? _logger;
    private string? _pendingInstanceId;

    protected Stage2AdditionPageViewModel(
        AdditionId additionId,
        string heading,
        string subtitle,
        string boundaryNotice,
        IAdditionFeatureService additions,
        ILocalizer localizer,
        IInstanceService? instances = null,
        ILogger? logger = null)
    {
        AdditionId = additionId;
        Heading = heading;
        Subtitle = subtitle;
        BoundaryNotice = boundaryNotice;
        _additions = additions;
        _localizer = localizer;
        _instances = instances;
        _logger = logger;
        NativeUi = new NativeUiHostViewModel(additions, localizer);
        _availabilityText = localizer.Get("tools.additions.status.loading");
    }

    public AdditionId AdditionId { get; }

    public string Heading { get; }

    public string Subtitle { get; }

    public string BoundaryNotice { get; }

    public NativeUiHostViewModel NativeUi { get; }

    public ObservableCollection<InstanceChoice> Instances { get; } = [];

    public ObservableCollection<Stage2PageAction> Actions { get; } = [];

    /// <summary>可点击快捷列表（例如投影文件列表、本地音乐曲库），减少手填路径。</summary>
    public ObservableCollection<Stage2SelectableItem> QuickListItems { get; } = [];

    public bool HasQuickListItems => QuickListItems.Count > 0;

    public virtual IReadOnlyList<string> PrimaryInputChoices => [];

    public bool HasPrimaryInputChoices => PrimaryInputChoices.Count > 0;

    public virtual IReadOnlyList<string> SecondaryInputChoices => [];

    public bool HasSecondaryInputChoices => SecondaryInputChoices.Count > 0;

    [ObservableProperty]
    private string _formattedOutput = string.Empty;

    [RelayCommand]
    private async Task SelectQuickListItemAsync(Stage2SelectableItem? item)
    {
        if (item is null)
        {
            return;
        }

        await OnQuickListItemSelectedAsync(item).ConfigureAwait(true);
    }

    protected virtual Task OnQuickListItemSelectedAsync(Stage2SelectableItem item) => Task.CompletedTask;

    protected void ReplaceQuickListItems(IEnumerable<Stage2SelectableItem> items)
    {
        QuickListItems.Clear();
        foreach (var item in items)
        {
            QuickListItems.Add(item);
        }

        OnPropertyChanged(nameof(HasQuickListItems));
    }

    public Action? OpenAdditionsManagement { get; set; }

    public virtual bool UsesInstancePicker => _instances is not null;

    public virtual bool ShowPrimaryInput => false;

    public virtual string PrimaryInputLabel => string.Empty;

    public virtual bool ShowSecondaryInput => false;

    public virtual string SecondaryInputLabel => string.Empty;

    public virtual bool ShowCoreAudioBar => false;

    public virtual bool ShowAbaRecommendationPanel => false;

    [ObservableProperty]
    private InstanceChoice? _selectedInstance;

    partial void OnSelectedInstanceChanged(InstanceChoice? value) => OnTargetInstanceChanged(value);

    protected virtual void OnTargetInstanceChanged(InstanceChoice? value)
    {
    }

    [ObservableProperty]
    private string _primaryInput = string.Empty;

    [ObservableProperty]
    private string _secondaryInput = string.Empty;

    [ObservableProperty]
    private bool _isReady;

    [ObservableProperty]
    private bool _showInstallHint;

    [ObservableProperty]
    private bool _isBusy;

    partial void OnIsBusyChanged(bool value) => OnBusyChanged(value);

    protected virtual void OnBusyChanged(bool value)
    {
    }

    [ObservableProperty]
    private string _availabilityText;

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private string _resultSummary = string.Empty;

    [ObservableProperty]
    private bool _hasNativeUiPreview;

    [ObservableProperty]
    private string _coreAudioStatus = string.Empty;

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

    public virtual async Task ActivateAsync()
    {
        if (UsesInstancePicker && _instances is not null)
        {
            var loaded = await AdditionPageAccess.LoadInstancesAsync(_instances).ConfigureAwait(true);
            if (loaded.IsSuccess)
            {
                var currentId = _pendingInstanceId ?? SelectedInstance?.Id;
                _pendingInstanceId = null;
                Instances.Clear();
                foreach (var item in loaded.Value!)
                {
                    Instances.Add(item);
                }

                SelectedInstance = Instances.FirstOrDefault(i => string.Equals(i.Id, currentId, StringComparison.Ordinal))
                    ?? Instances.FirstOrDefault();
            }
        }

        await RefreshStateAsync().ConfigureAwait(true);
    }

    protected virtual void OnStateRefreshed(AdditionFeatureState? state)
    {
    }

    [RelayCommand]
    protected async Task RefreshStateAsync()
    {
        var state = await AdditionPageAccess.GetStateAsync(_additions, AdditionId).ConfigureAwait(true);
        if (!state.IsSuccess)
        {
            IsReady = false;
            ShowInstallHint = true;
            VersionText = string.Empty;
            AvailabilityText = _localizer.Get("tools.additions.status.corrupt");
            Status = state.Error!.Message;
            OnStateRefreshed(null);
            return;
        }

        var value = state.Value!;
        IsReady = value.IsReady;
        ShowInstallHint = !value.IsReady;
        VersionText = string.IsNullOrWhiteSpace(value.Version) ? string.Empty : $"v{value.Version}";
        AvailabilityText = AdditionAvailabilityText.Describe(value, _localizer);
        if (value.IsReady && string.IsNullOrWhiteSpace(Status))
        {
            Status = _localizer.Get("tools.stage2.readyHint");
        }

        OnStateRefreshed(value);
    }

    [RelayCommand]
    private void OpenManagement() => OpenAdditionsManagement?.Invoke();

    [RelayCommand]
    protected async Task LoadNativeUiAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        IsBusy = true;
        try
        {
            await NativeUi.LoadAsync(AdditionId, "native-ui").ConfigureAwait(true);
            HasNativeUiPreview = NativeUi.HasContent;
            Status = NativeUi.Status;
        }
        finally
        {
            IsBusy = false;
        }
    }

    protected async Task<string?> ExecuteAdditionCommandAsync(
        string command,
        object? payloadObject = null,
        string? nativeUiPropertyName = "nativeUiDocument")
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return null;
        }

        IsBusy = true;
        try
        {
            var payload = payloadObject is null ? null : JsonSerializer.Serialize(payloadObject, EclJson.Default);
            var result = await _additions.ExecuteCommandAsync(AdditionId, command, payload).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = $"{result.Error!.Code}: {result.Error.Message}";
                _logger?.LogWarning("扩展 {Addition} 执行命令 {Command} 失败：{Code} {Message}", AdditionId.Value, command, result.Error.Code, result.Error.Message);
                return null;
            }

            var raw = result.Value ?? string.Empty;
            ResultSummary = FormatReadableJson(raw);
            var autoSummary = BuildReadableSummary(command, raw);
            if (!string.IsNullOrWhiteSpace(autoSummary))
            {
                FormattedOutput = autoSummary;
            }

            Status = _localizer.Get("additions.native_ui.actionCompleted", command);
            _logger?.LogInformation("扩展 {Addition} 已完成命令 {Command}。", AdditionId.Value, command);

            if (!string.IsNullOrWhiteSpace(nativeUiPropertyName) && !string.IsNullOrWhiteSpace(raw))
            {
                TryLoadEmbeddedNativeUi(raw, nativeUiPropertyName);
            }

            return raw;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void TryLoadEmbeddedNativeUi(string json, string propertyName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(propertyName, out var uiNode) &&
                uiNode.ValueKind == JsonValueKind.Object)
            {
                var validated = NativeUiValidator.Validate(uiNode.GetRawText());
                if (validated.IsSuccess)
                {
                    NativeUi.ApplyDocument(AdditionId, validated.Value!);
                    HasNativeUiPreview = NativeUi.HasContent;
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private static readonly JsonSerializerOptions PrettyJsonOptions = new() { WriteIndented = true };

    private static string BuildReadableSummary(string command, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return string.Empty;
            }

            var lines = new List<string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "nativeUiDocument", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                switch (prop.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        var s = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(s) && s.Length <= 240)
                        {
                            lines.Add($"• {prop.Name}：{s}");
                        }

                        break;
                    case JsonValueKind.Number:
                    case JsonValueKind.True:
                    case JsonValueKind.False:
                        lines.Add($"• {prop.Name}：{prop.Value.GetRawText()}");
                        break;
                    case JsonValueKind.Array:
                        lines.Add($"• {prop.Name}：共 {prop.Value.GetArrayLength()} 项");
                        break;
                }

                if (lines.Count >= 10)
                {
                    break;
                }
            }

            return lines.Count > 0 ? $"[{command}] 摘要\n" + string.Join("\n", lines) : string.Empty;
        }
        catch (JsonException)
        {
            return raw.Length <= 240 ? raw : string.Empty;
        }
    }

    private static string FormatReadableJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var pretty = JsonSerializer.Serialize(doc.RootElement, PrettyJsonOptions);
            return pretty.Length <= 8000 ? pretty : pretty[..8000] + "\n…（已截断展示）";
        }
        catch (JsonException)
        {
            return raw.Length <= 8000 ? raw : raw[..8000] + "…";
        }
    }
}

public sealed partial class WorldRegionSelectorPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.world-region-selector");

    public WorldRegionSelectorPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.world-region-selector.title"),
            localizer.Get("tools.entry.world-region-selector.description"),
            localizer.Get("tools.entry.world-region-selector.boundary"),
            additions,
            localizer,
            instances)
    {
        PrimaryInput = "New World";
        SecondaryInput = "overworld";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.world.listWorlds"), ListWorldsCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.world.scanRegions"), ScanRegionsCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.world.renderMap"), RenderMapCommand));
    }

    public override bool ShowPrimaryInput => true;

    public override string PrimaryInputLabel => "世界目录名（saves/<world>）";

    public override bool ShowSecondaryInput => true;

    public override string SecondaryInputLabel => "维度（overworld / the_nether / the_end）";

    [RelayCommand]
    private async Task ListWorldsAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择一个受管理实例。";
            return;
        }

        var raw = await ExecuteAdditionCommandAsync("worlds.list", new { instanceId = SelectedInstance.Id }, null).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var items = new List<Stage2SelectableItem>();
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("worlds", out var worldsEl) && worldsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var w in worldsEl.EnumerateArray())
                    {
                        var id = w.TryGetProperty("worldId", out var wid) ? wid.GetString() : (w.TryGetProperty("name", out var nm) ? nm.GetString() : null);
                        var display = w.TryGetProperty("displayName", out var dn) ? dn.GetString() : id;
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            items.Add(new Stage2SelectableItem(display ?? id, id, id));
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            ReplaceQuickListItems(items);
            if (items.Count > 0)
            {
                FormattedOutput = $"已发现 {items.Count} 个存档世界，点击下方条目可直接渲染 Region 预览。";
            }
        }
    }

    protected override async Task OnQuickListItemSelectedAsync(Stage2SelectableItem item)
    {
        PrimaryInput = item.PayloadValue;
        await RenderMapAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ScanRegionsAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择一个受管理实例。";
            return;
        }

        await ExecuteAdditionCommandAsync(
            "regions.scan",
            new { instanceId = SelectedInstance.Id, worldId = PrimaryInput, dimensionKey = SecondaryInput },
            null).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RenderMapAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择一个受管理实例。";
            return;
        }

        await ExecuteAdditionCommandAsync(
            "preview.render",
            new { instanceId = SelectedInstance.Id, worldId = PrimaryInput, dimensionKey = SecondaryInput }).ConfigureAwait(true);
    }
}

public sealed partial class SchematicPreviewPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.schematic-preview");
    private string? _lastDocumentId;

    public SchematicPreviewPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.schematic-preview.title"),
            localizer.Get("tools.entry.schematic-preview.description"),
            localizer.Get("tools.entry.schematic-preview.boundary"),
            additions,
            localizer,
            instances)
    {
        PrimaryInput = "schematics";
        SecondaryInput = "0";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.schematic.discover"), DiscoverCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.schematic.inspect"), InspectCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.schematic.importLocal"), ImportLocalCommand));
        Actions.Add(new Stage2PageAction("查看 Y 层切片", SliceLayerCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.schematic.voxel3d"), RenderVoxel3DCommand));
    }

    public override bool ShowPrimaryInput => true;

    public override string PrimaryInputLabel => "实例相对路径（目录或 .litematic/.schem/.schematic/.nbt）";

    public override bool ShowSecondaryInput => true;

    public override string SecondaryInputLabel => "Y 切片层索引（0 基）";

    /// <summary>由配方图鉴等其他扩展调用：聚焦实例、填入 .nbt/.litematic 路径并立即执行结构检查。</summary>
    public async Task OpenAndInspectSchematicAsync(string instanceId, string relativePath)
    {
        FocusInstance(instanceId);
        PrimaryInput = relativePath;
        await ActivateAsync().ConfigureAwait(true);
        await InspectAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DiscoverAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择一个受管理实例。";
            return;
        }

        var raw = await ExecuteAdditionCommandAsync(
            "discover",
            new { instanceId = SelectedInstance.Id, relativeDirectory = PrimaryInput },
            null).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var items = new List<Stage2SelectableItem>();
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in filesEl.EnumerateArray())
                    {
                        var rel = f.TryGetProperty("relativePath", out var rp) ? rp.GetString() : null;
                        var name = f.TryGetProperty("name", out var nm) ? nm.GetString() : rel;
                        if (!string.IsNullOrWhiteSpace(rel))
                        {
                            items.Add(new Stage2SelectableItem(name ?? rel, rel, rel));
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            ReplaceQuickListItems(items);
            FormattedOutput = items.Count > 0
                ? $"已发现 {items.Count} 个投影文件，点击下方条目即可直接检查结构。"
                : "当前目录下未发现 .litematic / .schem / .schematic / .nbt 文件。";
        }
    }

    protected override async Task OnQuickListItemSelectedAsync(Stage2SelectableItem item)
    {
        PrimaryInput = item.PayloadValue;
        await InspectAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task InspectAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择一个受管理实例。";
            return;
        }

        var raw = await ExecuteAdditionCommandAsync(
            "inspect",
            new { instanceId = SelectedInstance.Id, relativePath = PrimaryInput, sourceScope = "instance" },
            null).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("documentId", out var did))
                {
                    _lastDocumentId = did.GetString();
                }
            }
            catch (JsonException)
            {
            }
        }
    }

    [RelayCommand]
    private async Task ImportLocalAsync() =>
        await ExecuteAdditionCommandAsync("import-local", null, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task SliceLayerAsync()
    {
        if (string.IsNullOrWhiteSpace(_lastDocumentId))
        {
            Status = "请先执行「检查结构」加载投影文件。";
            return;
        }

        var layerIndex = int.TryParse(SecondaryInput, out var y) ? y : 0;
        await ExecuteAdditionCommandAsync("slice", new { documentId = _lastDocumentId, axis = "y", index = layerIndex }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RenderVoxel3DAsync()
    {
        if (string.IsNullOrWhiteSpace(_lastDocumentId))
        {
            Status = "请先执行「检查结构」加载投影文件。";
            return;
        }

        await ExecuteAdditionCommandAsync("voxel3d", new { documentId = _lastDocumentId }).ConfigureAwait(true);
    }
}

public sealed partial class ResourcePackStudioPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.resource-pack-studio");

    public ResourcePackStudioPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.resource-pack-studio.title"),
            localizer.Get("tools.entry.resource-pack-studio.description"),
            localizer.Get("tools.entry.resource-pack-studio.boundary"),
            additions,
            localizer,
            instances)
    {
        PrimaryInput = "resourcepacks/pack.zip";
        SecondaryInput = "assets/minecraft/blockstates/redstone_wire.json";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.rp.open"), OpenPackCommand, true));
        Actions.Add(new Stage2PageAction("列出包内文件", ListEntriesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.rp.import"), ImportPackCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.rp.blockstate"), InspectBlockStateCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.rp.diagnose"), DiagnosePackCommand));
    }

    public override bool ShowPrimaryInput => true;

    public override string PrimaryInputLabel => "资源包 ZIP 相对路径（实例内或工作区 imports/）";

    public override bool ShowSecondaryInput => true;

    public override string SecondaryInputLabel => "包内条目路径（材质/模型/blockstates）";

    [RelayCommand]
    private async Task ImportPackAsync() =>
        await ExecuteAdditionCommandAsync("pack.import", null, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task OpenPackAsync() =>
        await ExecuteAdditionCommandAsync(
            "pack.open",
            new { sourceScope = PrimaryInput.StartsWith("imports/", StringComparison.OrdinalIgnoreCase) ? "workspace" : "instance", instanceId = SelectedInstance?.Id, relativePath = PrimaryInput },
            null).ConfigureAwait(true);

    [RelayCommand]
    private async Task ListEntriesAsync()
    {
        var raw = await ExecuteAdditionCommandAsync(
            "pack.list",
            new { sourceScope = PrimaryInput.StartsWith("imports/", StringComparison.OrdinalIgnoreCase) ? "workspace" : "instance", instanceId = SelectedInstance?.Id, relativePath = PrimaryInput, limit = 100 },
            null).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var items = new List<Stage2SelectableItem>();
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("entries", out var entriesEl) && entriesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in entriesEl.EnumerateArray())
                    {
                        var rel = e.TryGetProperty("relativePath", out var rp) ? rp.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(rel))
                        {
                            items.Add(new Stage2SelectableItem(System.IO.Path.GetFileName(rel), rel, rel));
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            ReplaceQuickListItems(items);
            if (items.Count > 0)
            {
                FormattedOutput = $"已列出 {items.Count} 个包内文件，点击条目可直接预览（支持 PNG 纹理）。";
            }
        }
    }

    protected override async Task OnQuickListItemSelectedAsync(Stage2SelectableItem item)
    {
        SecondaryInput = item.PayloadValue;
        await ExecuteAdditionCommandAsync(
            "pack.read-entry",
            new { sourceScope = PrimaryInput.StartsWith("imports/", StringComparison.OrdinalIgnoreCase) ? "workspace" : "instance", instanceId = SelectedInstance?.Id, relativePath = PrimaryInput, entryPath = item.PayloadValue }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task InspectBlockStateAsync() =>
        await ExecuteAdditionCommandAsync(
            "pack.inspect-blockstate",
            new { sourceScope = PrimaryInput.StartsWith("imports/", StringComparison.OrdinalIgnoreCase) ? "workspace" : "instance", instanceId = SelectedInstance?.Id, relativePath = PrimaryInput, entryPath = SecondaryInput },
            null).ConfigureAwait(true);

    [RelayCommand]
    private async Task DiagnosePackAsync() =>
        await ExecuteAdditionCommandAsync(
            "pack.diagnostics",
            new { sourceScope = PrimaryInput.StartsWith("imports/", StringComparison.OrdinalIgnoreCase) ? "workspace" : "instance", instanceId = SelectedInstance?.Id, relativePath = PrimaryInput },
            null).ConfigureAwait(true);
}

public sealed partial class AppearanceEnhancePageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.appearance-enhance");

    public AppearanceEnhancePageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.appearance-enhance.title"),
            localizer.Get("tools.entry.appearance-enhance.description"),
            localizer.Get("tools.entry.appearance-enhance.boundary"),
            additions,
            localizer)
    {
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.appearance.read"), ReadAppearanceCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.appearance.listWardrobe"), ListWardrobeCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.appearance.importSkin"), ImportSkinCommand));
        Actions.Add(new Stage2PageAction("删除选中皮肤", DeleteSelectedSkinCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.appearance.recover"), RecoverDraftsCommand));
    }

    private string? _selectedWardrobeItemId;

    [RelayCommand]
    private async Task ReadAppearanceAsync() =>
        await ExecuteAdditionCommandAsync("appearance.read", new { accountId = (string?)null }).ConfigureAwait(true);

    [RelayCommand]
    private async Task ListWardrobeAsync()
    {
        var raw = await ExecuteAdditionCommandAsync("wardrobe.list", new { }, null).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var items = new List<Stage2SelectableItem>();
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        var id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        var name = el.TryGetProperty("displayName", out var nm) ? nm.GetString() : id;
                        var model = el.TryGetProperty("model", out var md) ? md.GetString() : "classic";
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            items.Add(new Stage2SelectableItem(name ?? id, $"模型：{model}", id));
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            ReplaceQuickListItems(items);
            if (items.Count > 0)
            {
                FormattedOutput = $"衣柜共有 {items.Count} 套本地皮肤，点击条目即可 3D 预览。";
            }
        }
    }

    protected override async Task OnQuickListItemSelectedAsync(Stage2SelectableItem item)
    {
        _selectedWardrobeItemId = item.PayloadValue;
        await ExecuteAdditionCommandAsync("wardrobe.preview", new { itemId = item.PayloadValue }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteSelectedSkinAsync()
    {
        if (string.IsNullOrWhiteSpace(_selectedWardrobeItemId))
        {
            Status = "请先在下方衣柜列表中点击要删除的皮肤。";
            return;
        }

        await ExecuteAdditionCommandAsync("wardrobe.delete", new { itemId = _selectedWardrobeItemId }, null).ConfigureAwait(true);
        _selectedWardrobeItemId = null;
        await ListWardrobeAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ImportSkinAsync() =>
        await ExecuteAdditionCommandAsync("wardrobe.import", new { }, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task RecoverDraftsAsync() =>
        await ExecuteAdditionCommandAsync("wardrobe.recover", null, null).ConfigureAwait(true);
}

public sealed partial class MapArtStudioPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.map-art-studio");

    public MapArtStudioPageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.map-art-studio.title"),
            localizer.Get("tools.entry.map-art-studio.description"),
            localizer.Get("tools.entry.map-art-studio.boundary"),
            additions,
            localizer)
    {
        PrimaryInput = "2x2";
        SecondaryInput = "adaptive";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.mapart.render"), CreateAndRenderCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.mapart.importImage"), ImportImageCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.mapart.analyzeSizes"), AnalyzeSizesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.mapart.materials"), AnalyzeMaterialsCommand));
        Actions.Add(new Stage2PageAction("导出材料 CSV", ExportMaterialsCsvCommand));
        Actions.Add(new Stage2PageAction("导出投影草案", ExportSchematicDraftCommand));
    }

    public override bool ShowPrimaryInput => true;

    public override string PrimaryInputLabel => "地图拼接网格（例如 1x1、2x2、3x2）";

    public override bool ShowSecondaryInput => true;

    public override string SecondaryInputLabel => "颜色映射策略（direct / dithered / adaptive）";

    [RelayCommand]
    private async Task CreateAndRenderAsync()
    {
        var (cols, rows) = ParseGrid(PrimaryInput);
        await ExecuteAdditionCommandAsync(
            "canvas.create",
            new { name = "Map Art Canvas", mapColumns = cols, mapRows = rows, zoomLevel = 0, mappingMode = SecondaryInput, staircased3D = false },
            null).ConfigureAwait(true);
        await ExecuteAdditionCommandAsync("render.map", null).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ImportImageAsync()
    {
        var (cols, rows) = ParseGrid(PrimaryInput);
        await ExecuteAdditionCommandAsync(
            "import.image",
            new { mapColumns = cols, mapRows = rows, mappingMode = SecondaryInput },
            null).ConfigureAwait(true);
        await ExecuteAdditionCommandAsync("render.map", null).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AnalyzeSizesAsync() =>
        await ExecuteAdditionCommandAsync("analyze.sizes", new { mappingMode = SecondaryInput, zoomLevel = 0 }, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task AnalyzeMaterialsAsync() =>
        await ExecuteAdditionCommandAsync("materials.analyze", null, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task ExportMaterialsCsvAsync() =>
        await ExecuteAdditionCommandAsync("export.materials-csv", null, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task ExportSchematicDraftAsync() =>
        await ExecuteAdditionCommandAsync("export.schematic-draft", null, null).ConfigureAwait(true);

    private static (int Cols, int Rows) ParseGrid(string raw)
    {
        var parts = (raw ?? "1x1").ToLowerInvariant().Split('x', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var c) && int.TryParse(parts[1], out var r))
        {
            return (Math.Clamp(c, 1, 8), Math.Clamp(r, 1, 8));
        }

        return (1, 1);
    }
}

public sealed partial class MusicPlayerPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.music-player");
    private readonly IInstanceService _instanceService;
    private readonly IAdditionFeatureService _featureService;
    private readonly ICoreAudioPlaybackService _audio;
    private readonly ILocalizer _musicLocalizer;
    private readonly IJavaSelectionService? _javaSelection;
    private readonly IAdditionsService? _additionsService;
    private readonly IDialogService? _dialogs;
    private readonly ILogger<MusicPlayerPageViewModel>? _musicLogger;
    private readonly Dictionary<string, GameInstance> _instanceMap = new(StringComparer.Ordinal);
    private IReadOnlyList<AudioBridgeVariant> _abaCatalog = AudioBridgeRecommendationEngine.BuiltInVariants;
    private AudioBridgeRecommendation? _currentRecommendation;
    private bool _syncingAbaPreview;

    public MusicPlayerPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ICoreAudioPlaybackService audio,
        ILocalizer localizer,
        IJavaSelectionService? javaSelection = null,
        IAdditionsService? additionsService = null,
        IDialogService? dialogs = null,
        ILogger<MusicPlayerPageViewModel>? logger = null)
        : base(
            Id,
            localizer.Get("tools.entry.music-player.title"),
            localizer.Get("tools.entry.music-player.description"),
            localizer.Get("tools.entry.music-player.boundary"),
            additions,
            localizer,
            instances,
            logger)
    {
        _instanceService = instances;
        _featureService = additions;
        _audio = audio;
        _musicLocalizer = localizer;
        _javaSelection = javaSelection;
        _additionsService = additionsService;
        _dialogs = dialogs;
        _musicLogger = logger;
        _audio.StateChanged += (_, snapshot) => UpdateCoreAudioText(snapshot);
        UpdateCoreAudioText(_audio.GetSnapshot());

        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.music.import"), ImportTrackCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.music.library"), ListLibraryCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.music.bridgeStatus"), BridgeStatusCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.music.waveform"), LoadNativeUiCommand));

        ApplyRecommendationForParameters("1.21.4", "fabric", null, null, "预览配置（尚无已选实例）");
    }

    [ObservableProperty]
    private bool _isAudioBridgeGranted;

    [ObservableProperty]
    private string _abaActionNotice = string.Empty;

    [ObservableProperty]
    private bool _isAbaInstalledForInstance;

    [ObservableProperty]
    private string? _installedAbaVariantId;

    [ObservableProperty]
    private string _installedAbaBadgeText = string.Empty;

    public bool IsSelectedVariantAlreadyInstalled =>
        IsAbaInstalledForInstance &&
        !string.IsNullOrWhiteSpace(InstalledAbaVariantId) &&
        SelectedAbaVariant is not null &&
        string.Equals(InstalledAbaVariantId, SelectedAbaVariant.Variant.VariantId, StringComparison.OrdinalIgnoreCase);

    public bool CanClickInstallAba => !IsBusy && !IsSelectedVariantAlreadyInstalled;

    public bool CanReleaseAba => IsReady && !IsBusy && IsAbaInstalledForInstance;

    public string InstallAbaButtonText => IsSelectedVariantAlreadyInstalled
        ? "已为当前实例启用"
        : IsAbaInstalledForInstance
            ? "切换为所选 ABA"
            : _musicLocalizer.Get("tools.stage2.music.aba.installAction");

    private void NotifyAbaInstallStateChanged()
    {
        OnPropertyChanged(nameof(IsSelectedVariantAlreadyInstalled));
        OnPropertyChanged(nameof(CanClickInstallAba));
        OnPropertyChanged(nameof(CanReleaseAba));
        OnPropertyChanged(nameof(InstallAbaButtonText));
    }

    protected override void OnBusyChanged(bool value) => NotifyAbaInstallStateChanged();

    partial void OnSelectedAbaVariantChanged(AbaVariantOption? value) => NotifyAbaInstallStateChanged();

    partial void OnIsAbaInstalledForInstanceChanged(bool value) => NotifyAbaInstallStateChanged();

    partial void OnInstalledAbaVariantIdChanged(string? value) => NotifyAbaInstallStateChanged();

    protected override void OnStateRefreshed(AdditionFeatureState? state)
    {
        IsAudioBridgeGranted = state is { IsReady: true } &&
            state.IsCapabilityGranted(AdditionCapabilityCatalog.MinecraftAudioBridge);
        UpdateAbaActionNotice(state);
        NotifyAbaInstallStateChanged();
    }

    private void UpdateAbaActionNotice(AdditionFeatureState? state)
    {
        if (state is null || !state.Installed)
        {
            AbaActionNotice = "尚未安装「ECL 音乐播放器」扩展：请先前往「设置 → 扩展管理」安装，点击下方按钮也可直接跳转。";
            return;
        }

        if (!state.Enabled)
        {
            AbaActionNotice = "「ECL 音乐播放器」扩展当前已禁用，请在「设置 → 扩展管理」启用后再安装 ABA。";
            return;
        }

        if (!state.RequiredCapabilitiesGranted)
        {
            AbaActionNotice = $"缺少必需权限（{string.Join("、", state.MissingCapabilities)}），请先在扩展管理中授予必需权限。";
            return;
        }

        AbaActionNotice = IsAudioBridgeGranted
            ? "已获得游戏内音频桥接权限（ecl.minecraft.audio-bridge），可直接为所选实例安装/启用推荐 ABA。"
            : "「ECL 音乐播放器」已就绪，但可选权限「游戏内音频桥接」尚未开启；点击「安装/启用推荐 ABA」将弹出确认并自动授权。";
    }

    public override bool ShowCoreAudioBar => true;

    public override bool ShowAbaRecommendationPanel => true;

    public IReadOnlyList<string> AvailableLoaders { get; } = ["vanilla", "fabric", "forge", "neoforge", "cleanroom"];

    public ObservableCollection<AbaVariantOption> AbaVariants { get; } = [];

    [ObservableProperty]
    private AbaVariantOption? _selectedAbaVariant;

    [ObservableProperty]
    private string _abaPreviewGameVersion = "1.21.4";

    [ObservableProperty]
    private string _abaPreviewLoader = "fabric";

    [ObservableProperty]
    private string _abaTargetSummary = string.Empty;

    [ObservableProperty]
    private string _abaRecommendedHeadline = string.Empty;

    [ObservableProperty]
    private string _abaRecommendedReason = string.Empty;

    [ObservableProperty]
    private string _abaAdapterProfileSummary = string.Empty;

    [ObservableProperty]
    private string _abaWarningSummary = string.Empty;

    [ObservableProperty]
    private bool _canQuickPause;

    [ObservableProperty]
    private bool _canQuickResume;

    [ObservableProperty]
    private bool _canQuickStop;

    public override async Task ActivateAsync()
    {
        await ReloadInstanceMetadataAsync().ConfigureAwait(true);
        await base.ActivateAsync().ConfigureAwait(true);
        await RefreshAbaRecommendationAsync().ConfigureAwait(true);
    }

    protected override void OnTargetInstanceChanged(InstanceChoice? value)
    {
        _ = RefreshAbaRecommendationAsync();
    }

    partial void OnAbaPreviewGameVersionChanged(string value)
    {
        if (!_syncingAbaPreview)
        {
            ApplyRecommendationForParameters(value, AbaPreviewLoader, null, null, "按指定版本与加载器推荐");
        }
    }

    partial void OnAbaPreviewLoaderChanged(string value)
    {
        if (!_syncingAbaPreview)
        {
            ApplyRecommendationForParameters(AbaPreviewGameVersion, value, null, null, "按指定版本与加载器推荐");
        }
    }

    [RelayCommand]
    private async Task RefreshAbaRecommendationAsync()
    {
        await ReloadInstanceMetadataAsync().ConfigureAwait(true);

        if (IsReady)
        {
            var catalogRaw = await ExecuteAdditionCommandAsync("aba.catalog", null, null).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(catalogRaw))
            {
                try
                {
                    var doc = JsonSerializer.Deserialize<AudioBridgeCatalogDocument>(catalogRaw, EclJson.Default);
                    if (doc?.Variants is { Count: > 0 })
                    {
                        _abaCatalog = doc.Variants;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (SelectedInstance is { } choice && _instanceMap.TryGetValue(choice.Id, out var instance))
        {
            int? detectedJava = null;
            if (_javaSelection is not null)
            {
                try
                {
                    var resolved = await _javaSelection.ResolveAsync(instance, null).ConfigureAwait(true);
                    detectedJava = resolved.Runtime?.Version?.Major;
                }
                catch (Exception)
                {
                    detectedJava = null;
                }
            }

            _syncingAbaPreview = true;
            try
            {
                AbaPreviewGameVersion = instance.GameVersion;
                AbaPreviewLoader = AudioBridgeRecommendationEngine.NormalizeLoader(instance.Loader);
            }
            finally
            {
                _syncingAbaPreview = false;
            }

            ApplyRecommendationForParameters(
                instance.GameVersion,
                instance.Loader,
                instance.LoaderVersion,
                detectedJava,
                $"目标实例：{instance.Name}");
            await RefreshAbaInstalledStatusAsync(instance.Id, instance.Name).ConfigureAwait(true);
        }
        else
        {
            ClearInstalledAbaState();
            ApplyRecommendationForParameters(
                AbaPreviewGameVersion,
                AbaPreviewLoader,
                null,
                null,
                "按 Minecraft 版本与加载器预览推荐");
        }
    }

    private void ClearInstalledAbaState()
    {
        IsAbaInstalledForInstance = false;
        InstalledAbaVariantId = null;
        InstalledAbaBadgeText = string.Empty;
    }

    private async Task RefreshAbaInstalledStatusAsync(string instanceId, string instanceName)
    {
        if (!IsReady || !IsAudioBridgeGranted || string.IsNullOrWhiteSpace(instanceId))
        {
            ClearInstalledAbaState();
            return;
        }

        try
        {
            var payload = JsonSerializer.Serialize(new { instanceId }, EclJson.Default);
            var res = await _featureService.ExecuteCommandAsync(Id, "bridge.status", payload).ConfigureAwait(true);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
            {
                return;
            }

            using var doc = JsonDocument.Parse(res.Value);
            var root = doc.RootElement;
            if (root.TryGetProperty("instances", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var id = item.TryGetProperty("instanceId", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : null;
                    if (!string.Equals(id, instanceId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var variantId = item.TryGetProperty("variantId", out var vEl) && vEl.ValueKind == JsonValueKind.String
                        ? vEl.GetString()
                        : null;
                    var connected = item.TryGetProperty("connected", out var cEl) && cEl.ValueKind == JsonValueKind.True;
                    var variantDisplay = AbaVariants.FirstOrDefault(v =>
                        string.Equals(v.Variant.VariantId, variantId, StringComparison.OrdinalIgnoreCase))?.Variant.DisplayName
                        ?? variantId
                        ?? "Audio Bridge Agent";

                    IsAbaInstalledForInstance = true;
                    InstalledAbaVariantId = variantId;
                    InstalledAbaBadgeText = connected
                        ? $"已为「{instanceName}」启用并已连接：{variantDisplay}"
                        : $"已为「{instanceName}」启用：{variantDisplay}（下次启动该实例自动生效）";
                    return;
                }
            }

            ClearInstalledAbaState();
        }
        catch (Exception)
        {
            // 状态回读失败不阻塞页面交互
        }
    }

    [RelayCommand]
    private async Task InstallRecommendedAbaAsync()
    {
        if (!IsReady)
        {
            await RefreshStateAsync().ConfigureAwait(true);
            if (!IsReady)
            {
                Status = "「ECL 音乐播放器」扩展尚未就绪，正在为你打开「设置 → 扩展管理」以完成安装或启用。";
                OpenAdditionsManagement?.Invoke();
                return;
            }
        }

        if (SelectedInstance is null)
        {
            Status = "请先选择一个受管理实例，再为其安装/启用 Audio Bridge Agent。";
            return;
        }

        var chosen = SelectedAbaVariant ?? AbaVariants.FirstOrDefault(v => v.IsRecommended);
        if (chosen is null)
        {
            Status = "未找到可用的 ABA 变体，请先刷新推荐。";
            return;
        }

        if (!chosen.IsJavaCompatible)
        {
            Status = $"所选 ABA 变体「{chosen.Variant.VariantId}」需要 Java {chosen.Variant.MinJavaMajor}+，与当前实例 Java 运行时不兼容，已阻止安装。";
            return;
        }

        if (!IsAudioBridgeGranted && _additionsService is not null)
        {
            var confirmed = _dialogs is null || _dialogs.Confirm(
                AdditionCapabilityCatalog.ProcessModificationWarningHeadline,
                $"{AdditionCapabilityCatalog.ProcessModificationWarningDetail}\n\n" +
                $"目标实例：{SelectedInstance.Name}\n" +
                $"推荐 ABA：{chosen.Variant.DisplayName}\n\n" +
                "是否授予「ecl.minecraft.audio-bridge」权限并为该实例启用 ABA？");
            if (!confirmed)
            {
                Status = "已取消授予 Audio Bridge 权限；本地音乐播放仍可独立使用。";
                return;
            }

            var granted = await _additionsService
                .GrantCapabilityAsync(Id, AdditionCapabilityCatalog.MinecraftAudioBridge)
                .ConfigureAwait(true);
            if (!granted.IsSuccess)
            {
                Status = $"授予 Audio Bridge 权限失败：{granted.Error!.Message}";
                return;
            }

            await RefreshStateAsync().ConfigureAwait(true);
        }

        var rec = _currentRecommendation;
        var raw = await ExecuteAdditionCommandAsync(
            "bridge.configure",
            new
            {
                instanceId = SelectedInstance.Id,
                variantId = chosen.Variant.VariantId,
                gameVersion = rec?.GameVersion ?? AbaPreviewGameVersion,
                loader = rec?.Loader ?? AbaPreviewLoader,
                adapterProfile = rec?.AdapterProfile.ProfileId,
                minJavaMajor = chosen.Variant.MinJavaMajor,
            },
            null).ConfigureAwait(true);

        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("configured", out var configuredProp) &&
                    configuredProp.ValueKind == JsonValueKind.False)
                {
                    var err = doc.RootElement.TryGetProperty("errorMessage", out var msgProp)
                        ? msgProp.GetString()
                        : null;
                    Status = string.IsNullOrWhiteSpace(err)
                        ? "未能启用 Audio Bridge Agent：请确认已授予「ecl.minecraft.audio-bridge」权限。"
                        : $"未能启用 Audio Bridge Agent：{err}";
                }
                else
                {
                    IsAbaInstalledForInstance = true;
                    InstalledAbaVariantId = chosen.Variant.VariantId;
                    InstalledAbaBadgeText = $"已为「{SelectedInstance.Name}」启用：{chosen.Variant.DisplayName}（下次启动该实例自动生效）";
                    AbaActionNotice = $"安装完成：已为实例「{SelectedInstance.Name}」启用 {chosen.Variant.DisplayName}。如需更换版本，可在上方改选其他变体后切换。";
                    Status = $"已为实例「{SelectedInstance.Name}」安装并启用 {chosen.Variant.DisplayName}，下次启动该实例时生效。";
                    _musicLogger?.LogInformation("已为实例 {Instance} 安装并启用 ABA 变体 {Variant}。", SelectedInstance.Name, chosen.Variant.VariantId);
                    await RefreshAbaInstalledStatusAsync(SelectedInstance.Id, SelectedInstance.Name).ConfigureAwait(true);
                }
            }
            catch (JsonException)
            {
            }
        }
    }

    [RelayCommand]
    private async Task ReleaseAbaAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择一个受管理实例。";
            return;
        }

        var raw = await ExecuteAdditionCommandAsync("bridge.release", new { instanceId = SelectedInstance.Id }, null).ConfigureAwait(true);
        if (raw is not null)
        {
            ClearInstalledAbaState();
            AbaActionNotice = $"已解除实例「{SelectedInstance.Name}」的 Audio Bridge Agent，可随时重新安装。";
            Status = AbaActionNotice;
            _musicLogger?.LogInformation("已解除实例 {Instance} 的 Audio Bridge Agent。", SelectedInstance.Name);
        }
    }

    [RelayCommand]
    private async Task QuickPauseAsync()
    {
        var res = await _audio.QuickPauseAsync().ConfigureAwait(true);
        if (res.IsSuccess)
        {
            UpdateCoreAudioText(res.Value!);
        }
    }

    [RelayCommand]
    private async Task QuickResumeAsync()
    {
        var res = await _audio.QuickResumeAsync().ConfigureAwait(true);
        if (res.IsSuccess)
        {
            UpdateCoreAudioText(res.Value!);
        }
        else
        {
            Status = res.Error!.Message;
        }
    }

    [RelayCommand]
    private async Task QuickStopAsync()
    {
        var res = await _audio.QuickStopAsync().ConfigureAwait(true);
        if (res.IsSuccess)
        {
            UpdateCoreAudioText(res.Value!);
        }
    }

    [RelayCommand]
    private async Task ImportTrackAsync() =>
        await ExecuteAdditionCommandAsync("library.import", new { }, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task ListLibraryAsync()
    {
        var raw = await ExecuteAdditionCommandAsync("library.list", null, null).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var items = new List<Stage2SelectableItem>();
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var propName = doc.RootElement.TryGetProperty("tracks", out _) ? "tracks" : "items";
                if (doc.RootElement.TryGetProperty(propName, out var listEl) && listEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in listEl.EnumerateArray())
                    {
                        var id = entry.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        var title = entry.TryGetProperty("title", out var tEl) ? tEl.GetString() : id;
                        var artist = entry.TryGetProperty("artist", out var aEl) ? aEl.GetString() : "本地曲目";
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            items.Add(new Stage2SelectableItem(title ?? id, artist ?? "本地曲目", id));
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            ReplaceQuickListItems(items);
            FormattedOutput = items.Count > 0
                ? $"曲库共有 {items.Count} 首曲目，点击任意曲目即可开始播放。"
                : "曲库暂无曲目，请先点击「导入本地音频」。";
        }
    }

    protected override async Task OnQuickListItemSelectedAsync(Stage2SelectableItem item)
    {
        await ExecuteAdditionCommandAsync("playback.play", new { trackId = item.PayloadValue }, null).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task BridgeStatusAsync() =>
        await ExecuteAdditionCommandAsync("bridge.status", new { instanceId = SelectedInstance?.Id }, null).ConfigureAwait(true);

    private async Task ReloadInstanceMetadataAsync()
    {
        try
        {
            var list = await _instanceService.GetInstancesAsync().ConfigureAwait(true);
            _instanceMap.Clear();
            foreach (var item in list)
            {
                _instanceMap[item.Id] = item;
            }
        }
        catch (Exception)
        {
        }
    }

    private void ApplyRecommendationForParameters(
        string gameVersion,
        string loader,
        string? loaderVersion,
        int? detectedJavaMajor,
        string sourceLabel)
    {
        var rec = AudioBridgeRecommendationEngine.Recommend(
            gameVersion,
            loader,
            loaderVersion,
            detectedJavaMajor,
            _abaCatalog);
        _currentRecommendation = rec;

        var loaderDisplay = AudioBridgeRecommendationEngine.FormatLoaderName(rec.Loader);
        var javaText = rec.EffectiveJavaMajor is { } java ? $"Java {java}" : "Java 8+";
        AbaTargetSummary = $"{sourceLabel} · Minecraft {rec.GameVersion} · {loaderDisplay} · 目标运行时 {javaText}";
        AbaRecommendedHeadline = rec.RecommendedVariant is not null
            ? $"自动推荐：{rec.RecommendedVariant.DisplayName}（v{rec.RecommendedVariant.Version} · 字节码 Java {rec.RecommendedVariant.BytecodeJavaMajor}+）"
            : "当前 Java 版本低于 ABA 最低要求（Java 8+），将仅使用本地播放";
        AbaRecommendedReason = rec.Reason;
        AbaAdapterProfileSummary = $"适配档案：{rec.AdapterProfile.ProfileId} · 映射：{rec.AdapterProfile.MappingNamespace} · 音量接口：{rec.AdapterProfile.VolumeApiKind} · 类加载：{rec.AdapterProfile.ClassLoaderStrategy}";
        AbaWarningSummary = rec.Warnings.Count > 0 ? string.Join(" ", rec.Warnings) : string.Empty;

        AbaVariants.Clear();
        AbaVariantOption? recommendedOption = null;
        foreach (var candidate in rec.Candidates)
        {
            var prefix = candidate.IsRecommended
                ? "[推荐] "
                : !candidate.IsJavaCompatible
                    ? "[Java不兼容] "
                    : string.Empty;
            var option = new AbaVariantOption(
                candidate.Variant,
                candidate.IsRecommended,
                candidate.IsJavaCompatible,
                $"{prefix}{candidate.Variant.DisplayName}",
                candidate.Reason);
            AbaVariants.Add(option);
            if (candidate.IsRecommended)
            {
                recommendedOption = option;
            }
        }

        SelectedAbaVariant = recommendedOption ?? AbaVariants.FirstOrDefault();
    }

    private void UpdateCoreAudioText(CoreAudioPlaybackSnapshot snapshot)
    {
        var stateLabel = snapshot.State switch
        {
            "playing" => "播放中",
            "paused" => "已暂停",
            _ => "已停止",
        };
        CoreAudioStatus = $"音频状态：{stateLabel} · 曲目：{snapshot.TrackTitle ?? "无"} · 音量：{(int)Math.Round(snapshot.Volume * 100)}%";
        CanQuickPause = string.Equals(snapshot.State, "playing", StringComparison.OrdinalIgnoreCase);
        CanQuickResume = string.Equals(snapshot.State, "paused", StringComparison.OrdinalIgnoreCase);
        CanQuickStop = CanQuickPause || CanQuickResume;
    }
}

public sealed partial class MediaEnginePageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.media-engine");

    public MediaEnginePageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.media-engine.title"),
            localizer.Get("tools.entry.media-engine.description"),
            localizer.Get("tools.entry.media-engine.boundary"),
            additions,
            localizer)
    {
        PrimaryInput = "imports/sample.wav";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.media.capabilities"), ListCapabilitiesCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.media.import"), ImportMediaCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.media.probe"), ProbeMediaCommand));
        Actions.Add(new Stage2PageAction("转为 PNG 预览", ConvertToPngCommand));
        Actions.Add(new Stage2PageAction("加载媒体预览", LoadNativeUiCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.media.recover"), ListRecoverableCommand));
    }

    public override bool ShowPrimaryInput => true;

    public override string PrimaryInputLabel => "工作区副本相对路径（imports/... 或 jobs/...）";

    [RelayCommand]
    private async Task ListCapabilitiesAsync() =>
        await ExecuteAdditionCommandAsync("capabilities.list", null, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task ImportMediaAsync() =>
        await ExecuteAdditionCommandAsync("workspace.import", new { }, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task ProbeMediaAsync() =>
        await ExecuteAdditionCommandAsync("media.probe", new { workspaceRelativePath = PrimaryInput }, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task ConvertToPngAsync()
    {
        await ExecuteAdditionCommandAsync("image.process", new { sourceWorkspacePath = PrimaryInput, operation = "convert", outputFormat = "png" }, null).ConfigureAwait(true);
        await LoadNativeUiAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ListRecoverableAsync() =>
        await ExecuteAdditionCommandAsync("workspace.recover", null, null).ConfigureAwait(true);
}

public sealed partial class PlayerWorkspacePageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.player-workspace");

    public PlayerWorkspacePageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.player-workspace.title"),
            localizer.Get("tools.entry.player-workspace.description"),
            localizer.Get("tools.entry.player-workspace.boundary"),
            additions,
            localizer)
    {
        PrimaryInput = "个人计划";
        SecondaryInput = "待办记录";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.pw.summary"), LoadSummaryCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.pw.addProject"), AddProjectCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.pw.addNote"), AddNoteCommand));
        Actions.Add(new Stage2PageAction("新增任务", AddTaskCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage2.pw.backup"), ExportBackupCommand));
    }

    public override bool ShowPrimaryInput => true;

    public override string PrimaryInputLabel => "项目 / 标题名称";

    public override bool ShowSecondaryInput => true;

    public override string SecondaryInputLabel => "笔记正文 / 任务说明";

    [RelayCommand]
    private async Task LoadSummaryAsync()
    {
        var raw = await ExecuteAdditionCommandAsync("workspace.summary", null, null).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var items = new List<Stage2SelectableItem>();
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in projects.EnumerateArray())
                    {
                        var name = p.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            items.Add(new Stage2SelectableItem($"项目：{name}", p.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "", name));
                        }
                    }
                }

                if (doc.RootElement.TryGetProperty("notes", out var notes) && notes.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in notes.EnumerateArray())
                    {
                        var title = n.TryGetProperty("title", out var t) ? t.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(title))
                        {
                            items.Add(new Stage2SelectableItem($"笔记：{title}", n.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "", title));
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            ReplaceQuickListItems(items);
        }
    }

    [RelayCommand]
    private async Task AddProjectAsync() =>
        await ExecuteAdditionCommandAsync("project.upsert", new { name = PrimaryInput, description = SecondaryInput }, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task AddNoteAsync() =>
        await ExecuteAdditionCommandAsync("note.upsert", new { title = PrimaryInput, body = SecondaryInput }, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task AddTaskAsync() =>
        await ExecuteAdditionCommandAsync("task.upsert", new { title = PrimaryInput, description = SecondaryInput, status = "todo" }, null).ConfigureAwait(true);

    [RelayCommand]
    private async Task ExportBackupAsync() =>
        await ExecuteAdditionCommandAsync("backup.export", null, null).ConfigureAwait(true);
}
