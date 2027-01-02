// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Ecl.Additions;
using Ecl.App.ViewModels;

namespace Ecl.App.Controls.NativeUi;

/// <summary>Native UI v1.1 内联图像渲染宿主：解码已校验的 data:image/*;base64 并按 fit 策略展示。</summary>
public sealed class NativeUiImageControl : Border
{
    public static readonly DependencyProperty BlockProperty = DependencyProperty.Register(
        nameof(Block),
        typeof(NativeUiHostBlock),
        typeof(NativeUiImageControl),
        new PropertyMetadata(null, OnBlockChanged));

    private readonly StackPanel _layout = new();
    private readonly Image _image = new()
    {
        MaxHeight = 360,
        HorizontalAlignment = HorizontalAlignment.Left,
    };
    private readonly TextBlock _caption = new()
    {
        FontSize = 11,
        Margin = new Thickness(0, 6, 0, 0),
        TextWrapping = TextWrapping.Wrap,
    };

    public NativeUiImageControl()
    {
        Padding = new Thickness(8);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "MdSurfaceContainerLowBrush");
        SetResourceReference(BorderBrushProperty, "MdOutlineVariantBrush");
        SetResourceReference(CornerRadiusProperty, "MdShapeSmall");
        _caption.SetResourceReference(TextBlock.ForegroundProperty, "MdOnSurfaceVariantBrush");
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.NearestNeighbor);
        _layout.Children.Add(_image);
        _layout.Children.Add(_caption);
        Child = _layout;
    }

    public NativeUiHostBlock? Block
    {
        get => (NativeUiHostBlock?)GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    public bool HasDecodedImage { get; private set; }

    private static void OnBlockChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((NativeUiImageControl)d).RenderBlock(e.NewValue as NativeUiHostBlock);
    }

    private void RenderBlock(NativeUiHostBlock? block)
    {
        HasDecodedImage = false;
        _image.Source = null;
        if (block is null)
        {
            _caption.Text = string.Empty;
            _caption.Visibility = Visibility.Collapsed;
            return;
        }

        _image.Stretch = block.Fit switch
        {
            "cover" => Stretch.UniformToFill,
            "stretch" => Stretch.Fill,
            _ => Stretch.Uniform,
        };

        if (NativeUiMediaParser.TryDecodeDataImage(block.Source, out var bitmap))
        {
            _image.Source = bitmap;
            _image.Visibility = Visibility.Visible;
            HasDecodedImage = true;
            _caption.Text = block.Alt ?? string.Empty;
            _caption.Visibility = string.IsNullOrWhiteSpace(_caption.Text) ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            _image.Visibility = Visibility.Collapsed;
            _caption.Text = string.IsNullOrWhiteSpace(block.Alt)
                ? "无法解码内联图像载荷。"
                : $"{block.Alt}（无法解码内联图像载荷）";
            _caption.Visibility = Visibility.Visible;
        }
    }
}

/// <summary>Native UI v1.1 矢量画布渲染宿主：只绘制受校验的 rect / line / text 图元。</summary>
public sealed class NativeUiCanvasControl : Border
{
    public static readonly DependencyProperty BlockProperty = DependencyProperty.Register(
        nameof(Block),
        typeof(NativeUiHostBlock),
        typeof(NativeUiCanvasControl),
        new PropertyMetadata(null, OnBlockChanged));

    private readonly Viewbox _viewbox = new()
    {
        Stretch = Stretch.Uniform,
        MaxHeight = 420,
        HorizontalAlignment = HorizontalAlignment.Left,
    };
    private readonly Canvas _canvas = new() { ClipToBounds = true };

    public NativeUiCanvasControl()
    {
        Padding = new Thickness(8);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "MdSurfaceContainerLowBrush");
        SetResourceReference(BorderBrushProperty, "MdOutlineVariantBrush");
        SetResourceReference(CornerRadiusProperty, "MdShapeSmall");
        _viewbox.Child = _canvas;
        Child = _viewbox;
    }

    public NativeUiHostBlock? Block
    {
        get => (NativeUiHostBlock?)GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    public int RenderedPrimitiveCount => _canvas.Children.Count;

    private static void OnBlockChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((NativeUiCanvasControl)d).RenderBlock(e.NewValue as NativeUiHostBlock);
    }

    private void RenderBlock(NativeUiHostBlock? block)
    {
        _canvas.Children.Clear();
        if (block is null || block.Width <= 0 || block.Height <= 0)
        {
            _canvas.Width = 0;
            _canvas.Height = 0;
            return;
        }

        _canvas.Width = block.Width;
        _canvas.Height = block.Height;
        _canvas.Background = NativeUiMediaParser.TryParseColor(block.Background, out var bg)
            ? new SolidColorBrush(bg)
            : Brushes.Transparent;

        foreach (var primitive in block.Primitives)
        {
            switch (primitive.Type)
            {
                case "rect":
                    {
                        var rect = new Rectangle
                        {
                            Width = Math.Max(0d, primitive.Width ?? 0d),
                            Height = Math.Max(0d, primitive.Height ?? 0d),
                            Fill = primitive.Fill is not null ? NativeUiMediaParser.CreateBrush(primitive.Fill, Colors.Transparent) : Brushes.Transparent,
                            Stroke = primitive.Stroke is not null ? NativeUiMediaParser.CreateBrush(primitive.Stroke, Colors.Transparent) : null,
                            StrokeThickness = primitive.StrokeWidth ?? (primitive.Stroke is not null ? 1d : 0d),
                        };
                        Canvas.SetLeft(rect, primitive.X);
                        Canvas.SetTop(rect, primitive.Y);
                        _canvas.Children.Add(rect);
                        break;
                    }

                case "line":
                    {
                        var defaultTextColor = Ecl.App.Services.ThemePalette.Current["TextPrimaryColor"];
                        if (defaultTextColor.A == 0)
                        {
                            defaultTextColor = (TryFindResource("MdOnSurfaceBrush") as SolidColorBrush)?.Color ?? Color.FromRgb(0xF3, 0xF2, 0xF7);
                        }

                        var line = new Line
                        {
                            X1 = primitive.X1 ?? 0d,
                            Y1 = primitive.Y1 ?? 0d,
                            X2 = primitive.X2 ?? 0d,
                            Y2 = primitive.Y2 ?? 0d,
                            Stroke = NativeUiMediaParser.CreateBrush(primitive.Stroke, defaultTextColor),
                            StrokeThickness = primitive.StrokeWidth ?? 1d,
                        };
                        _canvas.Children.Add(line);
                        break;
                    }

                case "text":
                    {
                        var fallbackBrush = TryFindResource("MdOnSurfaceBrush") as Brush ?? Brushes.Gray;
                        var fallbackColor = (fallbackBrush as SolidColorBrush)?.Color ?? Color.FromRgb(0xF3, 0xF2, 0xF7);
                        var label = new TextBlock
                        {
                            Text = primitive.Text ?? string.Empty,
                            FontSize = Math.Clamp(primitive.Size ?? 12d, 11d, 256d),
                            Foreground = primitive.Fill is not null
                                ? NativeUiMediaParser.CreateBrush(primitive.Fill, fallbackColor)
                                : fallbackBrush,
                        };
                        Canvas.SetLeft(label, primitive.X);
                        Canvas.SetTop(label, primitive.Y);
                        _canvas.Children.Add(label);
                        break;
                    }
            }
        }
    }
}

/// <summary>Native UI v1.1 音频波形渲染宿主：绘制归一化峰值条与播放进度指示。</summary>
public sealed class NativeUiWaveformControl : Border
{
    public static readonly DependencyProperty BlockProperty = DependencyProperty.Register(
        nameof(Block),
        typeof(NativeUiHostBlock),
        typeof(NativeUiWaveformControl),
        new PropertyMetadata(null, OnBlockChanged));

    private readonly StackPanel _layout = new();
    private readonly WaveformCanvas _visual = new() { Height = 64, Margin = new Thickness(0, 4, 0, 4) };
    private readonly TextBlock _header = new() { FontSize = 12 };

    public NativeUiWaveformControl()
    {
        Padding = new Thickness(10, 8, 10, 8);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "MdSurfaceContainerLowBrush");
        SetResourceReference(BorderBrushProperty, "MdOutlineVariantBrush");
        SetResourceReference(CornerRadiusProperty, "MdShapeSmall");
        _header.SetResourceReference(TextBlock.ForegroundProperty, "MdOnSurfaceVariantBrush");
        _layout.Children.Add(_header);
        _layout.Children.Add(_visual);
        Child = _layout;
    }

    public NativeUiHostBlock? Block
    {
        get => (NativeUiHostBlock?)GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    public int PeakCount => _visual.Peaks.Count;

    private static void OnBlockChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((NativeUiWaveformControl)d).RenderBlock(e.NewValue as NativeUiHostBlock);
    }

    private void RenderBlock(NativeUiHostBlock? block)
    {
        if (block is null)
        {
            _header.Text = string.Empty;
            _visual.Update([], 0, 1);
            return;
        }

        var pos = TimeSpan.FromMilliseconds(Math.Max(0, block.PositionMs));
        var dur = TimeSpan.FromMilliseconds(Math.Max(1, block.DurationMs));
        var label = string.IsNullOrWhiteSpace(block.Label) ? "Waveform" : block.Label;
        _header.Text = $"{label}  ({pos:mm\\:ss} / {dur:mm\\:ss})";
        _visual.Update(block.Peaks, block.PositionMs, block.DurationMs);
    }

    private sealed class WaveformCanvas : FrameworkElement
    {
        public IReadOnlyList<double> Peaks { get; private set; } = [];
        private int _positionMs;
        private int _durationMs = 1;

        public WaveformCanvas()
        {
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Ecl.App.Services.ThemePalette.Current.PropertyChanged -= OnThemeChanged;
            Ecl.App.Services.ThemePalette.Current.PropertyChanged += OnThemeChanged;
            InvalidateVisual();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Ecl.App.Services.ThemePalette.Current.PropertyChanged -= OnThemeChanged;
        }

        private void OnThemeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
            Dispatcher.BeginInvoke(InvalidateVisual);

        public void Update(IReadOnlyList<double> peaks, int positionMs, int durationMs)
        {
            Peaks = peaks;
            _positionMs = Math.Max(0, positionMs);
            _durationMs = Math.Max(1, durationMs);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            var width = ActualWidth;
            var height = ActualHeight;
            if (width <= 2 || height <= 2 || Peaks.Count == 0)
            {
                return;
            }

            var activeBrush = TryFindResource("MdPrimaryBrush") as Brush ?? Brushes.MediumPurple;
            var inactiveBrush = TryFindResource("MdProgressTrackBrush") as Brush ?? Brushes.Gray;
            var progress = Math.Clamp((double)_positionMs / _durationMs, 0d, 1d);
            var playheadX = progress * width;
            var count = Math.Min(Peaks.Count, (int)Math.Max(2, width / 3));
            var step = (double)Peaks.Count / count;
            var barWidth = Math.Max(1.5d, (width / count) - 1d);
            var centerY = height / 2d;

            for (var index = 0; index < count; index++)
            {
                var sampleIndex = Math.Min(Peaks.Count - 1, (int)(index * step));
                var amplitude = Math.Clamp(Peaks[sampleIndex], 0.05d, 1d);
                var barHeight = Math.Max(2d, amplitude * (height - 6d));
                var x = index * (width / count);
                var brush = x <= playheadX ? activeBrush : inactiveBrush;
                drawingContext.DrawRectangle(
                    brush,
                    null,
                    new Rect(x, centerY - (barHeight / 2d), barWidth, barHeight));
            }

            var playheadPen = new Pen(activeBrush, 1.5d);
            drawingContext.DrawLine(playheadPen, new Point(playheadX, 0), new Point(playheadX, height));
        }
    }
}

/// <summary>
/// Native UI v1.2 专用 2D 区域地图视图宿主（ADD-02 World Region Selector 前置）：
/// 渲染只读瓦片网格（颜色或内联 PNG）、选中边框与坐标标签，支持滚轮缩放与鼠标拖拽平移。
/// </summary>
public sealed class MapRegionViewControl : Border
{
    public static readonly DependencyProperty BlockProperty = DependencyProperty.Register(
        nameof(Block),
        typeof(NativeUiHostBlock),
        typeof(MapRegionViewControl),
        new PropertyMetadata(null, OnBlockChanged));

    private const double TilePixelSize = 48d;

    private readonly Grid _root = new();
    private readonly Border _viewport = new() { ClipToBounds = true, Height = 300, Cursor = Cursors.Hand };
    private readonly Canvas _canvas = new();
    private readonly ScaleTransform _scale = new(1d, 1d);
    private readonly TranslateTransform _translate = new(0d, 0d);
    private readonly TextBlock _caption = new() { FontSize = 11, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    private Point? _dragStart;
    private double _dragOriginX;
    private double _dragOriginY;

    public MapRegionViewControl()
    {
        Padding = new Thickness(10, 8, 10, 8);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "MdSurfaceContainerLowBrush");
        SetResourceReference(BorderBrushProperty, "MdOutlineVariantBrush");
        SetResourceReference(CornerRadiusProperty, "MdShapeSmall");
        _viewport.SetResourceReference(BackgroundProperty, "MdSurfaceBrush");
        _viewport.SetResourceReference(BorderBrushProperty, "MdOutlineVariantBrush");
        _viewport.BorderThickness = new Thickness(1);
        _viewport.SetResourceReference(CornerRadiusProperty, "MdShapeSmall");
        _caption.SetResourceReference(TextBlock.ForegroundProperty, "MdOnSurfaceVariantBrush");

        var group = new TransformGroup();
        group.Children.Add(_scale);
        group.Children.Add(_translate);
        _canvas.RenderTransform = group;
        _viewport.Child = _canvas;

        _viewport.MouseLeftButtonDown += OnMouseDown;
        _viewport.MouseMove += OnMouseMove;
        _viewport.MouseLeftButtonUp += OnMouseUp;
        _viewport.MouseWheel += OnMouseWheel;

        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.Children.Add(_viewport);
        Grid.SetRow(_caption, 1);
        _root.Children.Add(_caption);
        Child = _root;
    }

    public NativeUiHostBlock? Block
    {
        get => (NativeUiHostBlock?)GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    public int RenderedTileCount { get; private set; }

    public double CurrentZoom => _scale.ScaleX;

    private static void OnBlockChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((MapRegionViewControl)d).RenderBlock(e.NewValue as NativeUiHostBlock);
    }

    private void RenderBlock(NativeUiHostBlock? block)
    {
        _canvas.Children.Clear();
        RenderedTileCount = 0;
        if (block is null)
        {
            _caption.Text = string.Empty;
            return;
        }

        var zoom = Math.Clamp(block.Zoom, 0.25d, 8d);
        _scale.ScaleX = zoom;
        _scale.ScaleY = zoom;
        _translate.X = 120d - (block.CenterX * TilePixelSize * zoom);
        _translate.Y = 120d - (block.CenterZ * TilePixelSize * zoom);

        if (NativeUiMediaParser.TryParseColor(block.Background, out var bg))
        {
            var brush = new SolidColorBrush(bg);
            brush.Freeze();
            _viewport.Background = brush;
        }

        var selectedBrush = TryFindResource("MdPrimaryBrush") as Brush ?? Brushes.MediumPurple;
        var borderBrush = TryFindResource("MdOutlineVariantBrush") as Brush ?? Brushes.Gray;
        var textBrush = TryFindResource("MdOnSurfaceBrush") as Brush ?? Brushes.Black;
        var labelScrim = TryFindResource("MdPreviewOverlayBrush") as Brush ?? Brushes.Transparent;

        foreach (var tile in block.Tiles)
        {
            var tileHost = new Border
            {
                Width = TilePixelSize - 2,
                Height = TilePixelSize - 2,
                BorderThickness = new Thickness(tile.Selected ? 2 : 1),
                BorderBrush = tile.Selected ? selectedBrush : borderBrush,
                Background = tile.Color is not null
                    ? NativeUiMediaParser.CreateBrush(tile.Color, Colors.DimGray)
                    : (TryFindResource("MdSurfaceContainerHighBrush") as Brush ?? Brushes.DimGray),
            };

            var content = new Grid();
            if (NativeUiMediaParser.TryDecodeDataImage(tile.Image, out var bitmap))
            {
                var img = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
                content.Children.Add(img);
            }

            var labelText = string.IsNullOrWhiteSpace(tile.Label)
                ? $"{tile.X},{tile.Z}"
                : tile.Label;
            var labelBadge = new Border
            {
                Background = labelScrim,
                Padding = new Thickness(4, 1, 4, 1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2),
            };
            labelBadge.SetResourceReference(CornerRadiusProperty, "MdShapeExtraSmall");
            labelBadge.Child = new TextBlock
            {
                Text = labelText,
                FontSize = 11,
                Foreground = textBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            content.Children.Add(labelBadge);
            tileHost.Child = content;
            Canvas.SetLeft(tileHost, tile.X * TilePixelSize);
            Canvas.SetTop(tileHost, tile.Z * TilePixelSize);
            _canvas.Children.Add(tileHost);
            RenderedTileCount++;
        }

        var selectedCount = block.Tiles.Count(item => item.Selected);
        var baseCaption = string.IsNullOrWhiteSpace(block.Alt)
            ? $"地图视图：{RenderedTileCount} 块瓦片（已选 {selectedCount}）· 拖拽平移，滚轮缩放"
            : $"{block.Alt}（{RenderedTileCount} 块瓦片，已选 {selectedCount}）";
        _caption.Text = baseCaption;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(_viewport);
        _dragOriginX = _translate.X;
        _dragOriginY = _translate.Y;
        _viewport.CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start)
        {
            return;
        }

        var current = e.GetPosition(_viewport);
        _translate.X = _dragOriginX + (current.X - start.X);
        _translate.Y = _dragOriginY + (current.Y - start.Y);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragStart is not null)
        {
            _dragStart = null;
            _viewport.ReleaseMouseCapture();
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var factor = e.Delta > 0 ? 1.15d : 1d / 1.15d;
        var next = Math.Clamp(_scale.ScaleX * factor, 0.25d, 8d);
        _scale.ScaleX = next;
        _scale.ScaleY = next;
        e.Handled = true;
    }
}
