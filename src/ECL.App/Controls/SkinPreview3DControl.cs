// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace Ecl.App.Controls;

/// <summary>
/// 轻量级可交互 3D Minecraft 角色皮肤预览控件（基于原生 WPF <see cref="Viewport3D"/>）：
/// 支持鼠标左右拖拽旋转视角预览头像与躯干贴图，无需额外原生渲染依赖。
/// </summary>
public sealed class SkinPreview3DControl : Border
{
    public static readonly DependencyProperty SkinSourceProperty = DependencyProperty.Register(
        nameof(SkinSource),
        typeof(ImageSource),
        typeof(SkinPreview3DControl),
        new PropertyMetadata(null, OnSkinSourceChanged));

    private readonly Viewport3D _viewport = new();
    private readonly AxisAngleRotation3D _yawRotation = new(new Vector3D(0, 1, 0), 24);
    private readonly AxisAngleRotation3D _pitchRotation = new(new Vector3D(1, 0, 0), -10);
    private readonly DiffuseMaterial _headMaterial = new(new SolidColorBrush(Color.FromRgb(0xC6, 0x9B, 0x7B)));
    private readonly DiffuseMaterial _bodyMaterial = new(new SolidColorBrush(Color.FromRgb(0x3B, 0x7A, 0xA8)));

    private Point? _dragStart;
    private double _dragStartYaw;
    private double _dragStartPitch;

    public SkinPreview3DControl()
    {
        ClipToBounds = true;
        Cursor = Cursors.SizeAll;
        Background = Brushes.Transparent;
        BuildScene();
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

    private static void OnSkinSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkinPreview3DControl control)
        {
            control.ApplySkinTexture(e.NewValue as ImageSource);
        }
    }

    private void ApplySkinTexture(ImageSource? source)
    {
        if (source is null)
        {
            _headMaterial.Brush = new SolidColorBrush(Color.FromRgb(0xC6, 0x9B, 0x7B));
            _bodyMaterial.Brush = new SolidColorBrush(Color.FromRgb(0x3B, 0x7A, 0xA8));
            return;
        }

        // 标准 64x64 / 64x32 Minecraft 皮肤头像面（UV: x=8..16, y=8..16）与躯干正面（x=20..28, y=20..32）。
        if (source is BitmapSource bitmap && bitmap.PixelWidth >= 64 && bitmap.PixelHeight >= 32)
        {
            var scale = bitmap.PixelWidth / 64;
            var faceCrop = new CroppedBitmap(bitmap, new Int32Rect(8 * scale, 8 * scale, 8 * scale, 8 * scale));
            var torsoCrop = new CroppedBitmap(bitmap, new Int32Rect(20 * scale, 20 * scale, 8 * scale, 12 * scale));
            var faceBrush = new ImageBrush(faceCrop) { Stretch = Stretch.Fill };
            var torsoBrush = new ImageBrush(torsoCrop) { Stretch = Stretch.Fill };
            RenderOptions.SetBitmapScalingMode(faceBrush, BitmapScalingMode.NearestNeighbor);
            RenderOptions.SetBitmapScalingMode(torsoBrush, BitmapScalingMode.NearestNeighbor);
            _headMaterial.Brush = faceBrush;
            _bodyMaterial.Brush = torsoBrush;
        }
        else
        {
            var brush = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
            _headMaterial.Brush = brush;
        }
    }

    private void BuildScene()
    {
        _viewport.Camera = new PerspectiveCamera(
            new Point3D(0, 0.35, 4.2),
            new Vector3D(0, -0.05, -1),
            new Vector3D(0, 1, 0),
            36);

        var group = new Model3DGroup();
        group.Children.Add(new AmbientLight(Color.FromRgb(0xC8, 0xC8, 0xC8)));
        group.Children.Add(new DirectionalLight(Color.FromRgb(0xFF, 0xFF, 0xFF), new Vector3D(-0.6, -0.8, -1)));

        var characterGroup = new Model3DGroup();
        characterGroup.Children.Add(CreateBox(center: new Point3D(0, 0.85, 0), width: 0.9, height: 0.9, depth: 0.9, _headMaterial));
        characterGroup.Children.Add(CreateBox(center: new Point3D(0, -0.15, 0), width: 0.9, height: 1.1, depth: 0.45, _bodyMaterial));
        characterGroup.Children.Add(CreateBox(center: new Point3D(-0.65, -0.15, 0), width: 0.36, height: 1.05, depth: 0.42, _bodyMaterial));
        characterGroup.Children.Add(CreateBox(center: new Point3D(0.65, -0.15, 0), width: 0.36, height: 1.05, depth: 0.42, _bodyMaterial));

        var transform = new Transform3DGroup();
        transform.Children.Add(new RotateTransform3D(_yawRotation));
        transform.Children.Add(new RotateTransform3D(_pitchRotation));
        characterGroup.Transform = transform;

        group.Children.Add(characterGroup);
        _viewport.Children.Add(new ModelVisual3D { Content = group });
    }

    private static GeometryModel3D CreateBox(Point3D center, double width, double height, double depth, Material material)
    {
        var hx = width / 2;
        var hy = height / 2;
        var hz = depth / 2;
        var mesh = new MeshGeometry3D();

        void AddFace(Point3D p0, Point3D p1, Point3D p2, Point3D p3)
        {
            var start = mesh.Positions.Count;
            mesh.Positions.Add(p0);
            mesh.Positions.Add(p1);
            mesh.Positions.Add(p2);
            mesh.Positions.Add(p3);
            mesh.TextureCoordinates.Add(new Point(0, 1));
            mesh.TextureCoordinates.Add(new Point(1, 1));
            mesh.TextureCoordinates.Add(new Point(1, 0));
            mesh.TextureCoordinates.Add(new Point(0, 0));
            mesh.TriangleIndices.Add(start);
            mesh.TriangleIndices.Add(start + 1);
            mesh.TriangleIndices.Add(start + 2);
            mesh.TriangleIndices.Add(start);
            mesh.TriangleIndices.Add(start + 2);
            mesh.TriangleIndices.Add(start + 3);
        }

        var x0 = center.X - hx;
        var x1 = center.X + hx;
        var y0 = center.Y - hy;
        var y1 = center.Y + hy;
        var z0 = center.Z - hz;
        var z1 = center.Z + hz;

        // Front, Back, Left, Right, Top, Bottom
        AddFace(new Point3D(x0, y0, z1), new Point3D(x1, y0, z1), new Point3D(x1, y1, z1), new Point3D(x0, y1, z1));
        AddFace(new Point3D(x1, y0, z0), new Point3D(x0, y0, z0), new Point3D(x0, y1, z0), new Point3D(x1, y1, z0));
        AddFace(new Point3D(x0, y0, z0), new Point3D(x0, y0, z1), new Point3D(x0, y1, z1), new Point3D(x0, y1, z0));
        AddFace(new Point3D(x1, y0, z1), new Point3D(x1, y0, z0), new Point3D(x1, y1, z0), new Point3D(x1, y1, z1));
        AddFace(new Point3D(x0, y1, z1), new Point3D(x1, y1, z1), new Point3D(x1, y1, z0), new Point3D(x0, y1, z0));
        AddFace(new Point3D(x0, y0, z0), new Point3D(x1, y0, z0), new Point3D(x1, y0, z1), new Point3D(x0, y0, z1));

        return new GeometryModel3D(mesh, material);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _dragStartYaw = _yawRotation.Angle;
        _dragStartPitch = _pitchRotation.Angle;
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var current = e.GetPosition(this);
        _yawRotation.Angle = _dragStartYaw + (current.X - start.X) * 0.8;
        _pitchRotation.Angle = Math.Clamp(_dragStartPitch + (current.Y - start.Y) * 0.5, -45, 45);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        ReleaseMouseCapture();
    }
}
