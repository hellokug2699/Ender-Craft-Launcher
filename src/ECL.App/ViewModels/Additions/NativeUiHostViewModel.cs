// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Localization;

namespace Ecl.App.ViewModels;

/// <summary>
/// Native UI SDK 的基础宿主：替指定 Addition 调用 <c>native-ui</c> 命令，校验声明式组件树后
/// 映射为可由原生 WPF DataTemplate 呈现的有界行集合；按钮动作只通过受控命令路由回该扩展，
/// 不接受任意 XAML/脚本/URL。后续可在其上扩展布局组件、数据视图虚拟化与能力协商。
/// </summary>
public sealed partial class NativeUiHostViewModel : ObservableObject
{
    public const string UiCommand = "native-ui";

    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private AdditionId? _additionId;

    public NativeUiHostViewModel(IAdditionFeatureService additions, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _additions = additions;
        _localizer = localizer;
        _status = string.Empty;
        _resultText = string.Empty;
    }

    public ObservableCollection<NativeUiHostBlock> Blocks { get; } = [];

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private string _resultText;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _apiVersion = NativeUiSdk.BaseApiVersion;

    public async Task ActivateAsync(string additionId)
    {
        Blocks.Clear();
        Title = string.Empty;
        ResultText = string.Empty;
        _additionId = null;
        if (!AdditionId.TryParse(additionId, out var id))
        {
            Status = _localizer.Get("additions.native_ui.loadFailed", "invalid addition id");
            return;
        }

        var state = await AdditionPageAccess.GetStateAsync(_additions, id).ConfigureAwait(true);
        if (!state.IsSuccess)
        {
            Status = _localizer.Get("additions.native_ui.loadFailed", state.Error?.Message ?? "state error");
            return;
        }

        if (!state.Value!.IsReady)
        {
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        IsBusy = true;
        Status = _localizer.Get("additions.native_ui.running");
        try
        {
            var result = await _additions.ExecuteCommandAsync(id, UiCommand).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.native_ui.loadFailed", result.Error?.Message ?? "command failed");
                return;
            }

            var document = NativeUiValidator.Validate(result.Value);
            if (!document.IsSuccess)
            {
                Status = _localizer.Get("additions.native_ui.invalid", document.Error?.Message ?? "invalid document");
                return;
            }

            ApplyDocument(id, document.Value!);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public bool HasContent => Blocks.Count > 0;

    public Task LoadAsync(AdditionId additionId, string command = UiCommand) =>
        ActivateAsync(additionId.Value);

    public void ApplyDocument(AdditionId additionId, NativeUiDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Blocks.Clear();
        _additionId = additionId;
        Title = document.Title;
        ApiVersion = document.ApiVersion;
        foreach (var child in document.Children)
        {
            AddNode(child, depth: 0);
        }

        OnPropertyChanged(nameof(HasContent));
        Status = _localizer.Get("additions.native_ui.ready", Blocks.Count);
    }

    public async Task ExecuteBlockAsync(NativeUiHostBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        if (_additionId is not { } additionId ||
            !string.Equals(block.Kind, NativeUiHostBlockKind.Button, StringComparison.Ordinal))
        {
            return;
        }

        if (block.Command is not { } command)
        {
            return;
        }

        var inputs = Blocks
            .Where(item => string.Equals(item.Kind, NativeUiHostBlockKind.Input, StringComparison.Ordinal) &&
                           !string.IsNullOrWhiteSpace(item.InputId))
            .ToDictionary(item => item.InputId!, item => item.Value ?? string.Empty, StringComparer.Ordinal);
        var payload = inputs.Count == 0 ? null : JsonSerializer.Serialize(new { inputs }, EclJson.Default);
        IsBusy = true;
        Status = _localizer.Get("additions.native_ui.running");
        try
        {
            var result = await _additions.ExecuteCommandAsync(additionId, command, payload).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = _localizer.Get("additions.native_ui.actionFailed", result.Error?.Message ?? "error");
                return;
            }

            ResultText = result.Value ?? string.Empty;
            Status = _localizer.Get("additions.native_ui.actionCompleted", command);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void AddNode(NativeUiNode node, int depth)
    {
        switch (node.Type)
        {
            case "section":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.Section, depth)
                {
                    Title = node.Title ?? string.Empty,
                });
                foreach (var child in node.Children ?? [])
                {
                    AddNode(child, depth + 1);
                }
                break;

            case "text":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.Text, depth) { Text = node.Text ?? string.Empty });
                break;

            case "list":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.List, depth)
                {
                    Text = string.Join(Environment.NewLine, node.Items ?? []),
                });
                break;

            case "input":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.Input, depth)
                {
                    InputId = node.Id,
                    Label = node.Label ?? string.Empty,
                    Placeholder = node.Placeholder ?? string.Empty,
                    Value = node.Value ?? string.Empty,
                });
                break;

            case "button":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.Button, depth)
                {
                    Label = node.Label ?? string.Empty,
                    Command = node.Command,
                });
                break;

            case "image":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.Image, depth)
                {
                    Source = node.Source,
                    Alt = node.Alt ?? string.Empty,
                    Fit = node.Fit ?? "contain",
                });
                break;

            case "canvas":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.Canvas, depth)
                {
                    Width = node.Width ?? 0,
                    Height = node.Height ?? 0,
                    Background = node.Background,
                    Primitives = node.Primitives ?? [],
                });
                break;

            case "model3d":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.Model3D, depth)
                {
                    Source = node.Source,
                    Alt = node.Alt ?? string.Empty,
                    Variant = node.Variant ?? "classic",
                    Yaw = node.Yaw ?? 0d,
                    Pitch = node.Pitch ?? 0d,
                    Zoom = node.Zoom ?? 1d,
                });
                break;

            case "waveform":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.Waveform, depth)
                {
                    Label = node.Label ?? string.Empty,
                    Peaks = node.Peaks ?? [],
                    DurationMs = node.DurationMs ?? 0,
                    PositionMs = node.PositionMs ?? 0,
                });
                break;

            case "voxel3d":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.Voxel3D, depth)
                {
                    Alt = node.Alt ?? string.Empty,
                    SizeX = node.SizeX ?? 0,
                    SizeY = node.SizeY ?? 0,
                    SizeZ = node.SizeZ ?? 0,
                    Palette = node.Palette ?? [],
                    Voxels = node.Voxels ?? [],
                    Yaw = node.Yaw ?? 35d,
                    Pitch = node.Pitch ?? 25d,
                    Zoom = node.Zoom ?? 1d,
                });
                break;

            case "mapview":
                Blocks.Add(new NativeUiHostBlock(NativeUiHostBlockKind.MapView, depth)
                {
                    Width = node.Width ?? 0,
                    Height = node.Height ?? 0,
                    Background = node.Background,
                    Alt = node.Alt ?? string.Empty,
                    Zoom = node.Zoom ?? 1d,
                    CenterX = node.CenterX ?? 0d,
                    CenterZ = node.CenterZ ?? 0d,
                    Tiles = node.Tiles ?? [],
                });
                break;
        }
    }
}

public static class NativeUiHostBlockKind
{
    public const string Section = "section";
    public const string Text = "text";
    public const string List = "list";
    public const string Input = "input";
    public const string Button = "button";
    public const string Image = "image";
    public const string Canvas = "canvas";
    public const string Model3D = "model3d";
    public const string Waveform = "waveform";
    public const string Voxel3D = "voxel3d";
    public const string MapView = "mapview";
}

public sealed partial class NativeUiHostBlock : ObservableObject
{
    public NativeUiHostBlock(string kind, int depth)
    {
        Kind = kind;
        Depth = depth;
        _value = string.Empty;
        _title = string.Empty;
        _text = string.Empty;
        _label = string.Empty;
        _placeholder = string.Empty;
    }

    public string Kind { get; }

    public int Depth { get; }

    public string? InputId { get; init; }

    public string? Command { get; init; }

    // Native UI v1.1 富媒体描述符：只承载宿主已校验的结构化数据，渲染由宿主专用视图负责。
    public string? Source { get; init; }

    public string? Alt { get; init; }

    public string? Fit { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public string? Background { get; init; }

    public IReadOnlyList<NativeUiCanvasPrimitive> Primitives { get; init; } = [];

    public string? Variant { get; init; }

    public double Yaw { get; init; }

    public double Pitch { get; init; }

    public double Zoom { get; init; } = 1d;

    public IReadOnlyList<double> Peaks { get; init; } = [];

    public int DurationMs { get; init; }

    public int PositionMs { get; init; }

    // Native UI v1.2 空间体素与 2D 区域地图描述符。
    public int SizeX { get; init; }

    public int SizeY { get; init; }

    public int SizeZ { get; init; }

    public IReadOnlyList<string> Palette { get; init; } = [];

    public IReadOnlyList<NativeUiVoxel> Voxels { get; init; } = [];

    public double CenterX { get; init; }

    public double CenterZ { get; init; }

    public IReadOnlyList<NativeUiMapTile> Tiles { get; init; } = [];

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    private string _label;

    [ObservableProperty]
    private string _placeholder;

    [ObservableProperty]
    private string _value;

    public bool IsSection => string.Equals(Kind, NativeUiHostBlockKind.Section, StringComparison.Ordinal);

    public bool IsText => string.Equals(Kind, NativeUiHostBlockKind.Text, StringComparison.Ordinal);

    public bool IsList => string.Equals(Kind, NativeUiHostBlockKind.List, StringComparison.Ordinal);

    public bool IsInput => string.Equals(Kind, NativeUiHostBlockKind.Input, StringComparison.Ordinal);

    public bool IsButton => string.Equals(Kind, NativeUiHostBlockKind.Button, StringComparison.Ordinal);

    public bool IsImage => string.Equals(Kind, NativeUiHostBlockKind.Image, StringComparison.Ordinal);

    public bool IsCanvas => string.Equals(Kind, NativeUiHostBlockKind.Canvas, StringComparison.Ordinal);

    public bool IsModel3D => string.Equals(Kind, NativeUiHostBlockKind.Model3D, StringComparison.Ordinal);

    public bool IsWaveform => string.Equals(Kind, NativeUiHostBlockKind.Waveform, StringComparison.Ordinal);

    public bool IsVoxel3D => string.Equals(Kind, NativeUiHostBlockKind.Voxel3D, StringComparison.Ordinal);

    public bool IsMapView => string.Equals(Kind, NativeUiHostBlockKind.MapView, StringComparison.Ordinal);

    public bool IsRichMedia => IsImage || IsCanvas || IsModel3D || IsWaveform || IsVoxel3D || IsMapView;

    public double Indent => Depth * 14d;
}
