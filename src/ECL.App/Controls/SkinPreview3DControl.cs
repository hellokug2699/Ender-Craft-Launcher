// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace Ecl.App.Controls;

/// <summary>
/// 可交互 3D Minecraft 完整人物皮肤预览控件（基于原生 WPF <see cref="Viewport3D"/>）：
/// 完整渲染头/躯干/左右臂/左右腿六部件的标准 64×64（含双层头饰/外套/袖子/裤腿）与 64×32 皮肤 UV，
/// 支持 Classic（4px）与 Slim/Alex（3px）臂宽及鼠标拖拽 360° 旋转预览。
/// </summary>
public sealed class SkinPreview3DControl : Border
{
    public static readonly DependencyProperty SkinSourceProperty = DependencyProperty.Register(
        nameof(SkinSource),
        typeof(ImageSource),
        typeof(SkinPreview3DControl),
        new PropertyMetadata(null, OnSkinVisualChanged));

    public static readonly DependencyProperty IsSlimModelProperty = DependencyProperty.Register(
        nameof(IsSlimModel),
        typeof(bool),
        typeof(SkinPreview3DControl),
        new PropertyMetadata(false, OnSkinVisualChanged));

    public static readonly DependencyProperty ClickCommandProperty = DependencyProperty.Register(
        nameof(ClickCommand),
        typeof(ICommand),
        typeof(SkinPreview3DControl),
        new PropertyMetadata(null));

    public static readonly DependencyProperty ClickCommandParameterProperty = DependencyProperty.Register(
        nameof(ClickCommandParameter),
        typeof(object),
        typeof(SkinPreview3DControl),
        new PropertyMetadata(null));

    private readonly Viewport3D _viewport = new();
    private readonly AxisAngleRotation3D _yawRotation = new(new Vector3D(0, 1, 0), 22);
    private readonly AxisAngleRotation3D _pitchRotation = new(new Vector3D(1, 0, 0), -8);
    private readonly Model3DGroup _characterGroup = new();

    private Point? _dragStart;
    private double _dragStartYaw;
    private double _dragStartPitch;
    private bool _dragMoved;

    public SkinPreview3DControl()
    {
        ClipToBounds = true;
        Cursor = Cursors.SizeAll;
        Background = Brushes.Transparent;
        BuildScene();
        RebuildCharacter();
        Child = _viewport;

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
    }

    public ImageSource? SkinSource
    {
        get => (ImageSource?)GetValue(SkinSourceProperty);
        set => SetValue(SkinSourceProperty, value);
    }

    public bool IsSlimModel
    {
        get => (bool)GetValue(IsSlimModelProperty);
        set => SetValue(IsSlimModelProperty, value);
    }

    public ICommand? ClickCommand
    {
        get => (ICommand?)GetValue(ClickCommandProperty);
        set => SetValue(ClickCommandProperty, value);
    }

    public object? ClickCommandParameter
    {
        get => GetValue(ClickCommandParameterProperty);
        set => SetValue(ClickCommandParameterProperty, value);
    }

    private static void OnSkinVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkinPreview3DControl control)
        {
            control.RebuildCharacter();
        }
    }

    private void BuildScene()
    {
        // 角色总高 32 像素（以 1px = 0.1 场景单位，总高 3.2，中心在 Y=0）。
        _viewport.Camera = new PerspectiveCamera(
            new Point3D(0, 0.12, 6.2),
            new Vector3D(0, -0.02, -1),
            new Vector3D(0, 1, 0),
            34);

        var rootGroup = new Model3DGroup();
        rootGroup.Children.Add(new AmbientLight(Color.FromRgb(0xD2, 0xD2, 0xD2)));
        rootGroup.Children.Add(new DirectionalLight(Color.FromRgb(0xFF, 0xFF, 0xFF), new Vector3D(-0.45, -0.65, -1.0)));
        rootGroup.Children.Add(new DirectionalLight(Color.FromRgb(0x88, 0x88, 0x88), new Vector3D(0.55, 0.25, 0.9)));

        var transform = new Transform3DGroup();
        transform.Children.Add(new RotateTransform3D(_yawRotation));
        transform.Children.Add(new RotateTransform3D(_pitchRotation));
        _characterGroup.Transform = transform;

        rootGroup.Children.Add(_characterGroup);
        _viewport.Children.Add(new ModelVisual3D { Content = rootGroup });
    }

    private void RebuildCharacter()
    {
        _characterGroup.Children.Clear();

        var skin = ExtractBgraPixels(SkinSource);
        var isModern = skin is not null && skin.Height >= skin.Width;
        var armPixels = IsSlimModel ? 3 : 4;
        const double u = 0.1; // 1 Minecraft pixel = 0.1 3D unit

        // 坐标：脚底 y=-1.6，腰 y=-0.4，肩 y=+0.8，头顶 y=+1.6
        // 头 (8x8x8)，中心 y=+1.2
        AddTexturedBox(
            center: new Point3D(0, 12 * u, 0),
            wPx: 8,
            hPx: 8,
            dPx: 8,
            skin: skin,
            baseBox: new BoxUv(0, 0, 8, 8, 8),
            overlayBox: new BoxUv(32, 0, 8, 8, 8),
            flipHorizontal: false,
            fallbackColor: Color.FromRgb(0xC6, 0x9B, 0x7B));

        // 躯干 (8x12x4)，中心 y=+0.2
        AddTexturedBox(
            center: new Point3D(0, 2 * u, 0),
            wPx: 8,
            hPx: 12,
            dPx: 4,
            skin: skin,
            baseBox: new BoxUv(16, 16, 8, 12, 4),
            overlayBox: isModern ? new BoxUv(16, 32, 8, 12, 4) : null,
            flipHorizontal: false,
            fallbackColor: Color.FromRgb(0x3B, 0x7A, 0xA8));

        var armCenterX = (4.0 + armPixels / 2.0) * u;
        // 右臂（视角左侧 x=-armCenterX）
        AddTexturedBox(
            center: new Point3D(-armCenterX, 2 * u, 0),
            wPx: armPixels,
            hPx: 12,
            dPx: 4,
            skin: skin,
            baseBox: new BoxUv(40, 16, armPixels, 12, 4),
            overlayBox: isModern ? new BoxUv(40, 32, armPixels, 12, 4) : null,
            flipHorizontal: false,
            fallbackColor: Color.FromRgb(0xC6, 0x9B, 0x7B));

        // 左臂（视角右侧 x=+armCenterX；64×32 旧版镜像复用右臂贴图）
        AddTexturedBox(
            center: new Point3D(armCenterX, 2 * u, 0),
            wPx: armPixels,
            hPx: 12,
            dPx: 4,
            skin: skin,
            baseBox: isModern ? new BoxUv(32, 48, armPixels, 12, 4) : new BoxUv(40, 16, armPixels, 12, 4),
            overlayBox: isModern ? new BoxUv(48, 48, armPixels, 12, 4) : null,
            flipHorizontal: !isModern,
            fallbackColor: Color.FromRgb(0xC6, 0x9B, 0x7B));

        // 右腿（视角左侧 x=-2u），中心 y=-1.0
        AddTexturedBox(
            center: new Point3D(-2 * u, -10 * u, 0),
            wPx: 4,
            hPx: 12,
            dPx: 4,
            skin: skin,
            baseBox: new BoxUv(0, 16, 4, 12, 4),
            overlayBox: isModern ? new BoxUv(0, 32, 4, 12, 4) : null,
            flipHorizontal: false,
            fallbackColor: Color.FromRgb(0x34, 0x4E, 0x73));

        // 左腿（视角右侧 x=+2u；64×32 旧版镜像复用右腿贴图）
        AddTexturedBox(
            center: new Point3D(2 * u, -10 * u, 0),
            wPx: 4,
            hPx: 12,
            dPx: 4,
            skin: skin,
            baseBox: isModern ? new BoxUv(16, 48, 4, 12, 4) : new BoxUv(0, 16, 4, 12, 4),
            overlayBox: isModern ? new BoxUv(0, 48, 4, 12, 4) : null,
            flipHorizontal: !isModern,
            fallbackColor: Color.FromRgb(0x34, 0x4E, 0x73));
    }

    private void AddTexturedBox(
        Point3D center,
        int wPx,
        int hPx,
        int dPx,
        SkinPixelBuffer? skin,
        BoxUv baseBox,
        BoxUv? overlayBox,
        bool flipHorizontal,
        Color fallbackColor)
    {
        const double u = 0.1;
        var hx = wPx * u / 2.0;
        var hy = hPx * u / 2.0;
        var hz = dPx * u / 2.0;

        var x0 = center.X - hx;
        var x1 = center.X + hx;
        var y0 = center.Y - hy;
        var y1 = center.Y + hy;
        var z0 = center.Z - hz;
        var z1 = center.Z + hz;

        // Mojang 展开图六面 UV（相对于 box 左上角 (u0, v0)）：
        // Top:    (u0 + d,           v0,     w, d)
        // Bottom: (u0 + d + w,       v0,     w, d)
        // Right:  (u0,               v0 + d, d, h)  -> 角色右侧（场景 -X 面）
        // Front:  (u0 + d,           v0 + d, w, h)  -> 角色正面（场景 +Z 面）
        // Left:   (u0 + d + w,       v0 + d, d, h)  -> 角色左侧（场景 +X 面）
        // Back:   (u0 + d + w + d,   v0 + d, w, h)  -> 角色背面（场景 -Z 面）
        Material FaceMat(Int32Rect baseRect, Int32Rect? overlayRect)
        {
            if (skin is null)
            {
                return new DiffuseMaterial(new SolidColorBrush(fallbackColor));
            }

            var bmp = CropAndCompositeFace(skin, baseRect, overlayRect, flipHorizontal);
            var brush = new ImageBrush(bmp) { Stretch = Stretch.Fill };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
            return new DiffuseMaterial(brush);
        }

        // Front (+Z)
        AddQuad(
            new Point3D(x0, y0, z1),
            new Point3D(x1, y0, z1),
            new Point3D(x1, y1, z1),
            new Point3D(x0, y1, z1),
            FaceMat(baseBox.Front, overlayBox?.Front));

        // Back (-Z)
        AddQuad(
            new Point3D(x1, y0, z0),
            new Point3D(x0, y0, z0),
            new Point3D(x0, y1, z0),
            new Point3D(x1, y1, z0),
            FaceMat(baseBox.Back, overlayBox?.Back));

        // Right (-X)
        AddQuad(
            new Point3D(x0, y0, z0),
            new Point3D(x0, y0, z1),
            new Point3D(x0, y1, z1),
            new Point3D(x0, y1, z0),
            FaceMat(flipHorizontal ? baseBox.Left : baseBox.Right, flipHorizontal ? overlayBox?.Left : overlayBox?.Right));

        // Left (+X)
        AddQuad(
            new Point3D(x1, y0, z1),
            new Point3D(x1, y0, z0),
            new Point3D(x1, y1, z0),
            new Point3D(x1, y1, z1),
            FaceMat(flipHorizontal ? baseBox.Right : baseBox.Left, flipHorizontal ? overlayBox?.Right : overlayBox?.Left));

        // Top (+Y)
        AddQuad(
            new Point3D(x0, y1, z1),
            new Point3D(x1, y1, z1),
            new Point3D(x1, y1, z0),
            new Point3D(x0, y1, z0),
            FaceMat(baseBox.Top, overlayBox?.Top));

        // Bottom (-Y)
        AddQuad(
            new Point3D(x0, y0, z0),
            new Point3D(x1, y0, z0),
            new Point3D(x1, y0, z1),
            new Point3D(x0, y0, z1),
            FaceMat(baseBox.Bottom, overlayBox?.Bottom));
    }

    private void AddQuad(Point3D p0, Point3D p1, Point3D p2, Point3D p3, Material material)
    {
        var mesh = new MeshGeometry3D();
        mesh.Positions.Add(p0);
        mesh.Positions.Add(p1);
        mesh.Positions.Add(p2);
        mesh.Positions.Add(p3);
        mesh.TextureCoordinates.Add(new Point(0, 1));
        mesh.TextureCoordinates.Add(new Point(1, 1));
        mesh.TextureCoordinates.Add(new Point(1, 0));
        mesh.TextureCoordinates.Add(new Point(0, 0));
        mesh.TriangleIndices.Add(0);
        mesh.TriangleIndices.Add(1);
        mesh.TriangleIndices.Add(2);
        mesh.TriangleIndices.Add(0);
        mesh.TriangleIndices.Add(2);
        mesh.TriangleIndices.Add(3);
        _characterGroup.Children.Add(new GeometryModel3D(mesh, material));
    }

    private static SkinPixelBuffer? ExtractBgraPixels(ImageSource? source)
    {
        if (source is not BitmapSource bitmap || bitmap.PixelWidth < 64 || bitmap.PixelHeight < 32)
        {
            return null;
        }

        BitmapSource formatted = bitmap.Format == PixelFormats.Bgra32
            ? bitmap
            : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);

        var stride = formatted.PixelWidth * 4;
        var pixels = new byte[stride * formatted.PixelHeight];
        formatted.CopyPixels(pixels, stride, 0);
        return new SkinPixelBuffer(formatted.PixelWidth, formatted.PixelHeight, pixels);
    }

    private static BitmapSource CropAndCompositeFace(
        SkinPixelBuffer skin,
        Int32Rect baseRect,
        Int32Rect? overlayRect,
        bool flipHorizontal)
    {
        var scale = Math.Max(1, skin.Width / 64);
        var w = Math.Max(1, baseRect.Width * scale);
        var h = Math.Max(1, baseRect.Height * scale);
        var output = new byte[w * h * 4];

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var srcX = flipHorizontal ? (w - 1 - x) : x;
                var bx = baseRect.X * scale + srcX;
                var by = baseRect.Y * scale + y;
                var (b, g, r, a) = skin.GetPixel(bx, by);

                if (overlayRect is { } ov)
                {
                    var ox = ov.X * scale + srcX;
                    var oy = ov.Y * scale + y;
                    if (ox < skin.Width && oy < skin.Height)
                    {
                        var (ob, og, orr, oa) = skin.GetPixel(ox, oy);
                        (b, g, r, a) = AlphaComposite(b, g, r, a, ob, og, orr, oa);
                    }
                }

                // 身体基础层若透明则不透明兜底，避免 WPF 3D 表面穿透黑洞。
                var dst = (y * w + x) * 4;
                output[dst] = b;
                output[dst + 1] = g;
                output[dst + 2] = r;
                output[dst + 3] = a == 0 ? (byte)255 : a;
            }
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, output, w * 4);
        result.Freeze();
        return result;
    }

    private static (byte B, byte G, byte R, byte A) AlphaComposite(
        byte ub, byte ug, byte ur, byte ua,
        byte ob, byte og, byte orr, byte oa)
    {
        if (oa == 0)
        {
            return (ub, ug, ur, ua);
        }

        if (oa == 255 || ua == 0)
        {
            return (ob, og, orr, oa);
        }

        var ow = oa / 255d;
        var uw = ua / 255d * (1d - ow);
        var alpha = ow + uw;
        if (alpha <= 0)
        {
            return (0, 0, 0, 0);
        }

        return (
            (byte)Math.Clamp(Math.Round((ob * ow + ub * uw) / alpha), 0, 255),
            (byte)Math.Clamp(Math.Round((og * ow + ug * uw) / alpha), 0, 255),
            (byte)Math.Clamp(Math.Round((orr * ow + ur * uw) / alpha), 0, 255),
            (byte)Math.Clamp(Math.Round(alpha * 255), 0, 255));
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _dragStartYaw = _yawRotation.Angle;
        _dragStartPitch = _pitchRotation.Angle;
        _dragMoved = false;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var current = e.GetPosition(this);
        var delta = current - _dragStart.Value;
        if (!_dragMoved && (Math.Abs(delta.X) >= 4 || Math.Abs(delta.Y) >= 4))
        {
            _dragMoved = true;
        }

        _yawRotation.Angle = _dragStartYaw + delta.X * 0.9;
        _pitchRotation.Angle = Math.Clamp(_dragStartPitch + delta.Y * 0.5, -45, 45);
        e.Handled = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragStart is not null)
        {
            var wasClick = !_dragMoved;
            _dragStart = null;
            _dragMoved = false;
            ReleaseMouseCapture();
            e.Handled = true;

            if (wasClick && ClickCommand?.CanExecute(ClickCommandParameter) == true)
            {
                ClickCommand.Execute(ClickCommandParameter);
            }
        }
    }

    private sealed record SkinPixelBuffer(int Width, int Height, byte[] Pixels)
    {
        public (byte B, byte G, byte R, byte A) GetPixel(int x, int y)
        {
            var cx = Math.Clamp(x, 0, Width - 1);
            var cy = Math.Clamp(y, 0, Height - 1);
            var offset = (cy * Width + cx) * 4;
            return (Pixels[offset], Pixels[offset + 1], Pixels[offset + 2], Pixels[offset + 3]);
        }
    }

    private readonly record struct BoxUv(int U, int V, int W, int H, int D)
    {
        public Int32Rect Top => new(U + D, V, W, D);
        public Int32Rect Bottom => new(U + D + W, V, W, D);
        public Int32Rect Right => new(U, V + D, D, H);
        public Int32Rect Front => new(U + D, V + D, W, H);
        public Int32Rect Left => new(U + D + W, V + D, D, H);
        public Int32Rect Back => new(U + D + W + D, V + D, W, H);
    }
}
