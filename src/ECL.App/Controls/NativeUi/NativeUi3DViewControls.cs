// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Ecl.Additions;
using Ecl.App.ViewModels;
using Ecl.Core.Graphics;

namespace Ecl.App.Controls.NativeUi;

/// <summary>
/// Native UI v1.1 玩家 3D 模型渲染宿主（ADD-01 Appearance Enhance 前置）：
/// 使用 WPF Viewport3D 构建标准 Minecraft 玩家 6 部位模型（classic 4px / slim 3px 手臂）并按 64×64 / 64×32
/// 皮肤纹理 UV 映射，支持拖拽旋转与滚轮缩放；不接收任意网格、脚本或外部 URL。
/// </summary>
public sealed class PlayerModel3DControl : Border
{
    public static readonly DependencyProperty BlockProperty = DependencyProperty.Register(
        nameof(Block),
        typeof(NativeUiHostBlock),
        typeof(PlayerModel3DControl),
        new PropertyMetadata(null, OnBlockChanged));

    private readonly Grid _root = new();
    private readonly Border _viewportHost = new() { Height = 300, ClipToBounds = true, Cursor = Cursors.Hand };
    private readonly Viewport3D _viewport = new();
    private readonly Model3DGroup _scene = new();
    private readonly AxisAngleRotation3D _yawRotation = new(new Vector3D(0, 1, 0), 0);
    private readonly AxisAngleRotation3D _pitchRotation = new(new Vector3D(1, 0, 0), 0);
    private readonly PerspectiveCamera _camera = new(new Point3D(0, 1.5, 4.4), new Vector3D(0, -0.05, -1), new Vector3D(0, 1, 0), 38);
    private readonly TextBlock _caption = new() { FontSize = 11, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    private Point? _dragStart;
    private double _dragStartYaw;
    private double _dragStartPitch;
    private double _zoom = 1d;

    public PlayerModel3DControl()
    {
        Padding = new Thickness(10, 8, 10, 8);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "MdSurfaceContainerLowBrush");
        SetResourceReference(BorderBrushProperty, "MdOutlineVariantBrush");
        SetResourceReference(CornerRadiusProperty, "MdShapeSmall");
        _viewportHost.SetResourceReference(BackgroundProperty, "MdSurfaceBrush");
        _viewportHost.SetResourceReference(BorderBrushProperty, "MdOutlineVariantBrush");
        _viewportHost.BorderThickness = new Thickness(1);
        _viewportHost.SetResourceReference(CornerRadiusProperty, "MdShapeSmall");
        _caption.SetResourceReference(TextBlock.ForegroundProperty, "MdOnSurfaceVariantBrush");

        _viewport.Camera = _camera;
        var rootVisual = new ModelVisual3D { Content = _scene };
        _viewport.Children.Add(rootVisual);
        _viewportHost.Child = _viewport;

        _viewportHost.MouseLeftButtonDown += OnMouseDown;
        _viewportHost.MouseMove += OnMouseMove;
        _viewportHost.MouseLeftButtonUp += OnMouseUp;
        _viewportHost.MouseWheel += OnMouseWheel;

        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.Children.Add(_viewportHost);
        Grid.SetRow(_caption, 1);
        _root.Children.Add(_caption);
        Child = _root;
    }

    public NativeUiHostBlock? Block
    {
        get => (NativeUiHostBlock?)GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    public int MeshPartCount { get; private set; }

    public string ActiveVariant { get; private set; } = "classic";

    public bool HasSkinTexture { get; private set; }

    private static void OnBlockChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((PlayerModel3DControl)d).RenderBlock(e.NewValue as NativeUiHostBlock);
    }

    private void RenderBlock(NativeUiHostBlock? block)
    {
        _scene.Children.Clear();
        MeshPartCount = 0;
        HasSkinTexture = false;
        if (block is null)
        {
            _caption.Text = string.Empty;
            return;
        }

        ActiveVariant = string.Equals(block.Variant, "slim", StringComparison.Ordinal) ? "slim" : "classic";
        _yawRotation.Angle = block.Yaw;
        _pitchRotation.Angle = Math.Clamp(block.Pitch, -85d, 85d);
        _zoom = Math.Clamp(block.Zoom, 0.25d, 4d);
        UpdateCamera();

        _scene.Children.Add(new AmbientLight(Color.FromRgb(180, 180, 185)));
        _scene.Children.Add(new DirectionalLight(Colors.White, new Vector3D(-0.4, -0.7, -0.9)));
        _scene.Children.Add(new DirectionalLight(Color.FromRgb(110, 110, 130), new Vector3D(0.5, 0.3, 0.8)));

        Material material;
        var texHeight = 64d;
        if (NativeUiMediaParser.TryDecodeDataImage(block.Source, out var skin) && skin is not null)
        {
            HasSkinTexture = true;
            texHeight = skin.PixelHeight <= 32 ? 32d : 64d;
            var brush = new ImageBrush(skin)
            {
                ViewportUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.Fill,
            };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
            brush.Freeze();
            material = new DiffuseMaterial(brush);
        }
        else
        {
            var fallback = TryFindResource("MdPrimaryBrush") as Brush ?? Brushes.MediumPurple;
            material = new DiffuseMaterial(fallback);
        }

        var playerGroup = new Model3DGroup();
        var transform = new Transform3DGroup();
        transform.Children.Add(new RotateTransform3D(_yawRotation, new Point3D(0, 1.5, 0)));
        transform.Children.Add(new RotateTransform3D(_pitchRotation, new Point3D(0, 1.5, 0)));
        playerGroup.Transform = transform;

        var isSlim = string.Equals(ActiveVariant, "slim", StringComparison.Ordinal);
        var armWidth = isSlim ? 3d / 16d : 4d / 16d;
        var armOffsetX = (4d / 16d) + (armWidth / 2d);
        const double px = 1d / 16d;
        var isModern64 = texHeight >= 64d;

        // 单位：1 方块 = 16 像素；玩家总高 32px = 2.0 单位（头 8 + 躯干 12 + 腿 12），基准面 y=0.5 居中显示。
        AddPart(playerGroup, material, new Point3D(0, 0.5 + (28 * px), 0), 8 * px, 8 * px, 8 * px, (0, 0, 8, 8, 8), 64d, texHeight);
        AddPart(playerGroup, material, new Point3D(0, 0.5 + (18 * px), 0), 8 * px, 12 * px, 4 * px, (16, 16, 8, 12, 4), 64d, texHeight);
        AddPart(playerGroup, material, new Point3D(-armOffsetX, 0.5 + (18 * px), 0), armWidth, 12 * px, 4 * px, (40, 16, isSlim ? 3 : 4, 12, 4), 64d, texHeight);
        AddPart(playerGroup, material, new Point3D(armOffsetX, 0.5 + (18 * px), 0), armWidth, 12 * px, 4 * px, isModern64 ? (32, 48, isSlim ? 3 : 4, 12, 4) : (40, 16, isSlim ? 3 : 4, 12, 4), 64d, texHeight);
        AddPart(playerGroup, material, new Point3D(-2 * px, 0.5 + (6 * px), 0), 4 * px, 12 * px, 4 * px, (0, 16, 4, 12, 4), 64d, texHeight);
        AddPart(playerGroup, material, new Point3D(2 * px, 0.5 + (6 * px), 0), 4 * px, 12 * px, 4 * px, isModern64 ? (16, 48, 4, 12, 4) : (0, 16, 4, 12, 4), 64d, texHeight);

        _scene.Children.Add(playerGroup);
        MeshPartCount = playerGroup.Children.Count;

        var variantLabel = isSlim ? "Slim" : "Classic";
        var baseCaption = string.IsNullOrWhiteSpace(block.Alt)
            ? $"3D 玩家模型（{variantLabel}）· 拖拽旋转，滚轮缩放"
            : $"{block.Alt}（{variantLabel} · 拖拽旋转，滚轮缩放）";
        _caption.Text = baseCaption;
    }

    private void UpdateCamera()
    {
        var distance = 4.4d / Math.Clamp(_zoom, 0.25d, 4d);
        _camera.Position = new Point3D(0, 1.5, distance);
    }

    private static void AddPart(
        Model3DGroup group,
        Material material,
        Point3D center,
        double width,
        double height,
        double depth,
        (double U, double V, double W, double H, double D) uvBox,
        double texWidth,
        double texHeight)
    {
        var mesh = new MeshGeometry3D();
        var hx = width / 2d;
        var hy = height / 2d;
        var hz = depth / 2d;
        var (u, v, w, h, d) = uvBox;

        // Front (+Z)
        AddQuad(mesh,
            new Point3D(center.X - hx, center.Y + hy, center.Z + hz),
            new Point3D(center.X + hx, center.Y + hy, center.Z + hz),
            new Point3D(center.X + hx, center.Y - hy, center.Z + hz),
            new Point3D(center.X - hx, center.Y - hy, center.Z + hz),
            u + d, v + d, w, h, texWidth, texHeight);
        // Back (-Z)
        AddQuad(mesh,
            new Point3D(center.X + hx, center.Y + hy, center.Z - hz),
            new Point3D(center.X - hx, center.Y + hy, center.Z - hz),
            new Point3D(center.X - hx, center.Y - hy, center.Z - hz),
            new Point3D(center.X + hx, center.Y - hy, center.Z - hz),
            u + d + w + d, v + d, w, h, texWidth, texHeight);
        // Right (+X)
        AddQuad(mesh,
            new Point3D(center.X + hx, center.Y + hy, center.Z + hz),
            new Point3D(center.X + hx, center.Y + hy, center.Z - hz),
            new Point3D(center.X + hx, center.Y - hy, center.Z - hz),
            new Point3D(center.X + hx, center.Y - hy, center.Z + hz),
            u + d + w, v + d, d, h, texWidth, texHeight);
        // Left (-X)
        AddQuad(mesh,
            new Point3D(center.X - hx, center.Y + hy, center.Z - hz),
            new Point3D(center.X - hx, center.Y + hy, center.Z + hz),
            new Point3D(center.X - hx, center.Y - hy, center.Z + hz),
            new Point3D(center.X - hx, center.Y - hy, center.Z - hz),
            u, v + d, d, h, texWidth, texHeight);
        // Top (+Y)
        AddQuad(mesh,
            new Point3D(center.X - hx, center.Y + hy, center.Z - hz),
            new Point3D(center.X + hx, center.Y + hy, center.Z - hz),
            new Point3D(center.X + hx, center.Y + hy, center.Z + hz),
            new Point3D(center.X - hx, center.Y + hy, center.Z + hz),
            u + d, v, w, d, texWidth, texHeight);
        // Bottom (-Y)
        AddQuad(mesh,
            new Point3D(center.X - hx, center.Y - hy, center.Z + hz),
            new Point3D(center.X + hx, center.Y - hy, center.Z + hz),
            new Point3D(center.X + hx, center.Y - hy, center.Z - hz),
            new Point3D(center.X - hx, center.Y - hy, center.Z - hz),
            u + d + w, v, w, d, texWidth, texHeight);

        mesh.Freeze();
        group.Children.Add(new GeometryModel3D(mesh, material));
    }

    private static void AddQuad(
        MeshGeometry3D mesh,
        Point3D tl,
        Point3D tr,
        Point3D br,
        Point3D bl,
        double u,
        double v,
        double uw,
        double vh,
        double texWidth,
        double texHeight)
    {
        var start = mesh.Positions.Count;
        mesh.Positions.Add(tl);
        mesh.Positions.Add(tr);
        mesh.Positions.Add(br);
        mesh.Positions.Add(bl);

        var u0 = u / texWidth;
        var v0 = v / texHeight;
        var u1 = (u + uw) / texWidth;
        var v1 = (v + vh) / texHeight;
        mesh.TextureCoordinates.Add(new Point(u0, v0));
        mesh.TextureCoordinates.Add(new Point(u1, v0));
        mesh.TextureCoordinates.Add(new Point(u1, v1));
        mesh.TextureCoordinates.Add(new Point(u0, v1));

        mesh.TriangleIndices.Add(start);
        mesh.TriangleIndices.Add(start + 2);
        mesh.TriangleIndices.Add(start + 1);
        mesh.TriangleIndices.Add(start);
        mesh.TriangleIndices.Add(start + 3);
        mesh.TriangleIndices.Add(start + 2);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(_viewportHost);
        _dragStartYaw = _yawRotation.Angle;
        _dragStartPitch = _pitchRotation.Angle;
        _viewportHost.CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start)
        {
            return;
        }

        var current = e.GetPosition(_viewportHost);
        _yawRotation.Angle = _dragStartYaw + ((current.X - start.X) * 0.6d);
        _pitchRotation.Angle = Math.Clamp(_dragStartPitch + ((current.Y - start.Y) * 0.4d), -85d, 85d);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragStart is not null)
        {
            _dragStart = null;
            _viewportHost.ReleaseMouseCapture();
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.12d : 1d / 1.12d), 0.25d, 4d);
        UpdateCamera();
        e.Handled = true;
    }
}

/// <summary>
/// Native UI v1.2 专用体素 3D 视图宿主（ADD-03 Schematic Preview 前置）：
/// 对受校验的有界体素集合执行面剔除并按调色板颜色合并网格，在 WPF Viewport3D 中交互式旋转与缩放。
/// 仅用于示意体素空间预览，不模拟游戏世界、不加载任意网格或着色器。
/// </summary>
public sealed class Voxel3DPreviewControl : Border
{
    public static readonly DependencyProperty BlockProperty = DependencyProperty.Register(
        nameof(Block),
        typeof(NativeUiHostBlock),
        typeof(Voxel3DPreviewControl),
        new PropertyMetadata(null, OnBlockChanged));

    private readonly Grid _root = new();
    private readonly DockPanel _backendBar = new() { Margin = new Thickness(0, 0, 0, 6) };
    private readonly TextBlock _backendStatus = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _backendButtons = new() { Orientation = Orientation.Horizontal };
    private readonly Button _autoBackendButton = new() { Content = "自动", FontSize = 11, MinHeight = 28, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(4, 0, 0, 0) };
    private readonly Button _vulkanBackendButton = new() { Content = "Vulkan", FontSize = 11, MinHeight = 28, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(4, 0, 0, 0) };
    private readonly Button _openGlBackendButton = new() { Content = "OpenGL", FontSize = 11, MinHeight = 28, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(4, 0, 0, 0) };
    private readonly Button _wpfBackendButton = new() { Content = "WPF 3D", FontSize = 11, MinHeight = 28, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(4, 0, 0, 0) };
    private readonly Border _viewportHost = new() { Height = 320, ClipToBounds = true, Cursor = Cursors.Hand };
    private readonly Grid _viewportLayer = new();
    private readonly Viewport3D _viewport = new();
    private readonly Image _hardwareImage = new() { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed };
    private readonly Model3DGroup _scene = new();
    private readonly AxisAngleRotation3D _yawRotation = new(new Vector3D(0, 1, 0), 35);
    private readonly AxisAngleRotation3D _pitchRotation = new(new Vector3D(1, 0, 0), 25);
    private readonly PerspectiveCamera _camera = new(new Point3D(0, 0, 18), new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), 42);
    private readonly TextBlock _caption = new() { FontSize = 11, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    private Point? _dragStart;
    private double _dragStartYaw;
    private double _dragStartPitch;
    private double _baseDistance = 18d;
    private double _zoom = 1d;
    private static string? _preferenceFilePath;
    private static GraphicsBackendKind _sharedPreferredBackend = GraphicsBackendKind.Auto;
    private static readonly object PreferenceLock = new();

    public static event EventHandler<GraphicsBackendKind>? SharedPreferredBackendChanged;

    /// <summary>配置全局 3D 渲染后端偏好文件（如 <c>&lt;ConfigDir&gt;/graphics-backend.txt</c>），并立即加载。</summary>
    public static void ConfigurePreferenceFile(string configDirectory)
    {
        if (string.IsNullOrWhiteSpace(configDirectory))
        {
            return;
        }

        var path = System.IO.Path.Combine(configDirectory, "graphics-backend.txt");
        lock (PreferenceLock)
        {
            _preferenceFilePath = path;
            try
            {
                if (System.IO.File.Exists(path))
                {
                    var raw = System.IO.File.ReadAllText(path).Trim();
                    if (Enum.TryParse<GraphicsBackendKind>(raw, ignoreCase: true, out var parsed))
                    {
                        _sharedPreferredBackend = parsed;
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private GraphicsBackendKind _preferredBackend = _sharedPreferredBackend;
    private GraphicsBackendSelection _graphicsSelection;
    private List<HardwareVoxelRenderer.VoxelFaceQuad> _cachedQuads = [];
    private WriteableBitmap? _hardwareBitmap;

    public Voxel3DPreviewControl()
    {
        Padding = new Thickness(10, 8, 10, 8);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "MdSurfaceContainerLowBrush");
        SetResourceReference(BorderBrushProperty, "MdOutlineVariantBrush");
        SetResourceReference(CornerRadiusProperty, "MdShapeSmall");
        _viewportHost.SetResourceReference(BackgroundProperty, "MdSurfaceBrush");
        _viewportHost.SetResourceReference(BorderBrushProperty, "MdOutlineVariantBrush");
        _viewportHost.BorderThickness = new Thickness(1);
        _viewportHost.SetResourceReference(CornerRadiusProperty, "MdShapeSmall");
        _caption.SetResourceReference(TextBlock.ForegroundProperty, "MdOnSurfaceVariantBrush");
        _backendStatus.SetResourceReference(TextBlock.ForegroundProperty, "MdOnSurfaceVariantBrush");

        _graphicsSelection = GraphicsBackendSelector.Select(
            GraphicsCapabilityProbe.ProbeCached(),
            GraphicsWorkloadKind.General3D,
            _preferredBackend);
        SharedPreferredBackendChanged += OnSharedPreferenceChanged;
        Unloaded += (_, _) =>
        {
            SharedPreferredBackendChanged -= OnSharedPreferenceChanged;
            Ecl.App.Services.ThemePalette.Current.PropertyChanged -= OnThemePaletteChanged;
        };
        Loaded += (_, _) =>
        {
            SharedPreferredBackendChanged -= OnSharedPreferenceChanged;
            SharedPreferredBackendChanged += OnSharedPreferenceChanged;
            Ecl.App.Services.ThemePalette.Current.PropertyChanged -= OnThemePaletteChanged;
            Ecl.App.Services.ThemePalette.Current.PropertyChanged += OnThemePaletteChanged;
            if (_preferredBackend != _sharedPreferredBackend)
            {
                ApplyPreferenceLocal(_sharedPreferredBackend);
            }
            else
            {
                RedrawActiveBackend();
            }
        };

        ConfigureBackendButton(_autoBackendButton, GraphicsBackendKind.Auto);
        ConfigureBackendButton(_vulkanBackendButton, GraphicsBackendKind.Vulkan);
        ConfigureBackendButton(_openGlBackendButton, GraphicsBackendKind.OpenGL);
        ConfigureBackendButton(_wpfBackendButton, GraphicsBackendKind.WpfSoftwareFallback);

        _backendButtons.Children.Add(_autoBackendButton);
        _backendButtons.Children.Add(_vulkanBackendButton);
        _backendButtons.Children.Add(_openGlBackendButton);
        _backendButtons.Children.Add(_wpfBackendButton);
        DockPanel.SetDock(_backendButtons, Dock.Right);
        _backendBar.Children.Add(_backendButtons);
        _backendBar.Children.Add(_backendStatus);

        _viewport.Camera = _camera;
        _viewport.Children.Add(new ModelVisual3D { Content = _scene });
        _viewportLayer.Children.Add(_viewport);
        _viewportLayer.Children.Add(_hardwareImage);
        _viewportHost.Child = _viewportLayer;

        _viewportHost.MouseLeftButtonDown += OnMouseDown;
        _viewportHost.MouseMove += OnMouseMove;
        _viewportHost.MouseLeftButtonUp += OnMouseUp;
        _viewportHost.MouseWheel += OnMouseWheel;

        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.Children.Add(_backendBar);
        Grid.SetRow(_viewportHost, 1);
        _root.Children.Add(_viewportHost);
        Grid.SetRow(_caption, 2);
        _root.Children.Add(_caption);
        Child = _root;

        RefreshBackendControls();
    }

    public NativeUiHostBlock? Block
    {
        get => (NativeUiHostBlock?)GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    public int RenderedVoxelCount { get; private set; }

    public int EmittedFaceCount { get; private set; }

    public GraphicsBackendKind ActiveGraphicsBackend => _graphicsSelection.ActiveBackend;

    public GraphicsBackendSelection GraphicsSelection => _graphicsSelection;

    public void SelectGraphicsBackend(GraphicsBackendKind preference)
    {
        lock (PreferenceLock)
        {
            _sharedPreferredBackend = preference;
            if (!string.IsNullOrWhiteSpace(_preferenceFilePath))
            {
                try
                {
                    var dir = System.IO.Path.GetDirectoryName(_preferenceFilePath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        System.IO.Directory.CreateDirectory(dir);
                    }

                    System.IO.File.WriteAllText(_preferenceFilePath, preference.ToString());
                }
                catch (Exception)
                {
                }
            }
        }

        ApplyPreferenceLocal(preference);
        SharedPreferredBackendChanged?.Invoke(this, preference);
    }

    private void OnSharedPreferenceChanged(object? sender, GraphicsBackendKind preference)
    {
        if (ReferenceEquals(sender, this) || _preferredBackend == preference)
        {
            return;
        }

        Dispatcher.BeginInvoke(() => ApplyPreferenceLocal(preference));
    }

    private void ApplyPreferenceLocal(GraphicsBackendKind preference)
    {
        _preferredBackend = preference;
        _graphicsSelection = GraphicsBackendSelector.Select(
            GraphicsCapabilityProbe.ProbeCached(),
            GraphicsWorkloadKind.General3D,
            _preferredBackend);
        RefreshBackendControls();
        RedrawActiveBackend();
    }

    private static void OnBlockChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((Voxel3DPreviewControl)d).RenderBlock(e.NewValue as NativeUiHostBlock);
    }

    private void RenderBlock(NativeUiHostBlock? block)
    {
        _scene.Children.Clear();
        RenderedVoxelCount = 0;
        EmittedFaceCount = 0;
        if (block is null)
        {
            _caption.Text = string.Empty;
            return;
        }

        _yawRotation.Angle = block.Yaw;
        _pitchRotation.Angle = Math.Clamp(block.Pitch, -85d, 85d);
        _zoom = Math.Clamp(block.Zoom, 0.25d, 4d);
        var maxExtent = Math.Max(1, Math.Max(block.SizeX, Math.Max(block.SizeY, block.SizeZ)));
        _baseDistance = Math.Max(6d, maxExtent * 2.2d);
        UpdateCamera();

        _scene.Children.Add(new AmbientLight(Color.FromRgb(145, 145, 155)));
        _scene.Children.Add(new DirectionalLight(Colors.White, new Vector3D(-0.45, -0.8, -0.6)));
        _scene.Children.Add(new DirectionalLight(Color.FromRgb(90, 95, 115), new Vector3D(0.6, 0.4, 0.7)));

        var occupied = new HashSet<(int X, int Y, int Z)>(block.Voxels.Count);
        foreach (var voxel in block.Voxels)
        {
            occupied.Add((voxel.X, voxel.Y, voxel.Z));
        }

        var meshesByColor = new Dictionary<int, MeshGeometry3D>();
        var offsetX = block.SizeX / 2d;
        var offsetY = block.SizeY / 2d;
        var offsetZ = block.SizeZ / 2d;

        foreach (var voxel in block.Voxels)
        {
            if (voxel.ColorIndex < 0 || voxel.ColorIndex >= block.Palette.Count)
            {
                continue;
            }

            if (!meshesByColor.TryGetValue(voxel.ColorIndex, out var mesh))
            {
                mesh = new MeshGeometry3D();
                meshesByColor[voxel.ColorIndex] = mesh;
            }

            var x0 = voxel.X - offsetX;
            var y0 = voxel.Y - offsetY;
            var z0 = voxel.Z - offsetZ;
            var x1 = x0 + 1d;
            var y1 = y0 + 1d;
            var z1 = z0 + 1d;

            if (!occupied.Contains((voxel.X, voxel.Y, voxel.Z + 1)))
            {
                AddFace(mesh, new Point3D(x0, y1, z1), new Point3D(x1, y1, z1), new Point3D(x1, y0, z1), new Point3D(x0, y0, z1));
                EmittedFaceCount++;
            }

            if (!occupied.Contains((voxel.X, voxel.Y, voxel.Z - 1)))
            {
                AddFace(mesh, new Point3D(x1, y1, z0), new Point3D(x0, y1, z0), new Point3D(x0, y0, z0), new Point3D(x1, y0, z0));
                EmittedFaceCount++;
            }

            if (!occupied.Contains((voxel.X + 1, voxel.Y, voxel.Z)))
            {
                AddFace(mesh, new Point3D(x1, y1, z1), new Point3D(x1, y1, z0), new Point3D(x1, y0, z0), new Point3D(x1, y0, z1));
                EmittedFaceCount++;
            }

            if (!occupied.Contains((voxel.X - 1, voxel.Y, voxel.Z)))
            {
                AddFace(mesh, new Point3D(x0, y1, z0), new Point3D(x0, y1, z1), new Point3D(x0, y0, z1), new Point3D(x0, y0, z0));
                EmittedFaceCount++;
            }

            if (!occupied.Contains((voxel.X, voxel.Y + 1, voxel.Z)))
            {
                AddFace(mesh, new Point3D(x0, y1, z0), new Point3D(x1, y1, z0), new Point3D(x1, y1, z1), new Point3D(x0, y1, z1));
                EmittedFaceCount++;
            }

            if (!occupied.Contains((voxel.X, voxel.Y - 1, voxel.Z)))
            {
                AddFace(mesh, new Point3D(x0, y0, z1), new Point3D(x1, y0, z1), new Point3D(x1, y0, z0), new Point3D(x0, y0, z0));
                EmittedFaceCount++;
            }

            RenderedVoxelCount++;
        }

        var voxelGroup = new Model3DGroup();
        var transform = new Transform3DGroup();
        transform.Children.Add(new RotateTransform3D(_yawRotation));
        transform.Children.Add(new RotateTransform3D(_pitchRotation));
        voxelGroup.Transform = transform;

        foreach (var (colorIndex, mesh) in meshesByColor)
        {
            mesh.Freeze();
            var brush = NativeUiMediaParser.CreateBrush(block.Palette[colorIndex], Colors.SlateGray);
            voxelGroup.Children.Add(new GeometryModel3D(mesh, new DiffuseMaterial(brush)));
        }

        _scene.Children.Add(voxelGroup);
        _cachedQuads = HardwareVoxelRenderer.BuildCulledQuads(block, out _);
        RedrawActiveBackend();
        var captionBase = string.IsNullOrWhiteSpace(block.Alt)
            ? $"体素 3D 示意预览：{block.SizeX}×{block.SizeY}×{block.SizeZ}（{RenderedVoxelCount} 体素，示意着色）"
            : $"{block.Alt}（{block.SizeX}×{block.SizeY}×{block.SizeZ}，{RenderedVoxelCount} 体素，示意着色）";
        _caption.Text = captionBase;
    }

    private void ConfigureBackendButton(Button button, GraphicsBackendKind target)
    {
        button.Click += (_, _) => SelectGraphicsBackend(target);
    }

    private void OnThemePaletteChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        Dispatcher.BeginInvoke(RedrawActiveBackend);

    private void RefreshBackendControls()
    {
        _vulkanBackendButton.IsEnabled = _graphicsSelection.VulkanSelectable;
        _vulkanBackendButton.ToolTip = _graphicsSelection.VulkanSelectable
            ? "切换到 Vulkan 图形后端"
            : _graphicsSelection.VulkanUnavailableReason;

        _openGlBackendButton.IsEnabled = _graphicsSelection.OpenGlSelectable;
        _openGlBackendButton.ToolTip = _graphicsSelection.OpenGlSelectable
            ? "切换到 OpenGL 图形后端"
            : _graphicsSelection.OpenGlUnavailableReason;

        ApplyBackendButtonStyle(_autoBackendButton, _preferredBackend == GraphicsBackendKind.Auto);
        ApplyBackendButtonStyle(_vulkanBackendButton, _preferredBackend == GraphicsBackendKind.Vulkan);
        ApplyBackendButtonStyle(_openGlBackendButton, _preferredBackend == GraphicsBackendKind.OpenGL);
        ApplyBackendButtonStyle(_wpfBackendButton, _preferredBackend == GraphicsBackendKind.WpfSoftwareFallback);

        _backendStatus.Text = $"图形后端：{_graphicsSelection.ActiveBackend} · {_graphicsSelection.ActiveAdapterName}";
        _backendStatus.ToolTip = _graphicsSelection.SummaryNote;
    }

    private void ApplyBackendButtonStyle(Button button, bool isActive)
    {
        var key = isActive ? "TonalButton" : "GhostButton";
        if (TryFindResource(key) is Style style)
        {
            button.Style = style;
        }
    }

    private void RedrawActiveBackend()
    {
        if (_cachedQuads.Count == 0 || _graphicsSelection.ActiveBackend == GraphicsBackendKind.WpfSoftwareFallback)
        {
            _hardwareImage.Visibility = Visibility.Collapsed;
            _viewport.Visibility = Visibility.Visible;
            return;
        }

        var surfaceColor = Ecl.App.Services.ThemePalette.Current["SurfaceColor"];
        var bg = (_viewportHost.Background as SolidColorBrush)?.Color
                 ?? (surfaceColor.A > 0 ? surfaceColor : Color.FromRgb(0x17, 0x15, 0x1F));
        var distance = _baseDistance / Math.Clamp(_zoom, 0.25d, 4d);
        var ok = _graphicsSelection.ActiveBackend switch
        {
            GraphicsBackendKind.OpenGL => HardwareVoxelRenderer.TryRenderOpenGl(
                _cachedQuads,
                420,
                320,
                _yawRotation.Angle,
                _pitchRotation.Angle,
                distance,
                bg,
                ref _hardwareBitmap),
            GraphicsBackendKind.Vulkan => HardwareVoxelRenderer.TryRenderVulkan(
                _cachedQuads,
                420,
                320,
                _yawRotation.Angle,
                _pitchRotation.Angle,
                distance,
                bg,
                ref _hardwareBitmap),
            _ => false,
        };

        if (ok && _hardwareBitmap is not null)
        {
            _hardwareImage.Source = _hardwareBitmap;
            _hardwareImage.Visibility = Visibility.Visible;
            _viewport.Visibility = Visibility.Collapsed;
        }
        else
        {
            _hardwareImage.Visibility = Visibility.Collapsed;
            _viewport.Visibility = Visibility.Visible;
        }
    }

    private void UpdateCamera()
    {
        _camera.Position = new Point3D(0, 0, _baseDistance / Math.Clamp(_zoom, 0.25d, 4d));
        RedrawActiveBackend();
    }

    private static void AddFace(MeshGeometry3D mesh, Point3D tl, Point3D tr, Point3D br, Point3D bl)
    {
        var start = mesh.Positions.Count;
        mesh.Positions.Add(tl);
        mesh.Positions.Add(tr);
        mesh.Positions.Add(br);
        mesh.Positions.Add(bl);
        mesh.TriangleIndices.Add(start);
        mesh.TriangleIndices.Add(start + 2);
        mesh.TriangleIndices.Add(start + 1);
        mesh.TriangleIndices.Add(start);
        mesh.TriangleIndices.Add(start + 3);
        mesh.TriangleIndices.Add(start + 2);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(_viewportHost);
        _dragStartYaw = _yawRotation.Angle;
        _dragStartPitch = _pitchRotation.Angle;
        _viewportHost.CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start)
        {
            return;
        }

        var current = e.GetPosition(_viewportHost);
        _yawRotation.Angle = _dragStartYaw + ((current.X - start.X) * 0.6d);
        _pitchRotation.Angle = Math.Clamp(_dragStartPitch + ((current.Y - start.Y) * 0.4d), -85d, 85d);
        RedrawActiveBackend();
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragStart is not null)
        {
            _dragStart = null;
            _viewportHost.ReleaseMouseCapture();
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.15d : 1d / 1.15d), 0.25d, 4d);
        UpdateCamera();
        e.Handled = true;
    }
}
