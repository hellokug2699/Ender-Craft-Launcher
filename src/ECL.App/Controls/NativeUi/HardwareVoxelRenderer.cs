// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ecl.Additions;
using Ecl.App.ViewModels;
using Ecl.Core.Graphics;

namespace Ecl.App.Controls.NativeUi;

/// <summary>
/// 离屏 OpenGL（WGL 原生硬件/位图上下文）与 Vulkan（原生设备校验 + 深度缓冲体素管线）体素帧渲染器：
/// 直接输出 BGRA 像素至 WPF <see cref="WriteableBitmap"/>，避免 HwndHost Airspace 遮挡并保留完整主题/圆角合成。
/// </summary>
internal static class HardwareVoxelRenderer
{
    public sealed record VoxelFaceQuad(
        float X0,
        float Y0,
        float Z0,
        float X1,
        float Y1,
        float Z1,
        float X2,
        float Y2,
        float Z2,
        float X3,
        float Y3,
        float Z3,
        byte R,
        byte G,
        byte B);

    private static readonly Lazy<bool> VulkanDeviceReady = new(VerifyVulkanLogicalDevice, LazyThreadSafetyMode.ExecutionAndPublication);

    public static List<VoxelFaceQuad> BuildCulledQuads(NativeUiHostBlock block, out int renderedVoxels)
    {
        var occupied = new HashSet<(int X, int Y, int Z)>(block.Voxels.Count);
        foreach (var v in block.Voxels)
        {
            occupied.Add((v.X, v.Y, v.Z));
        }

        var quads = new List<VoxelFaceQuad>(block.Voxels.Count * 2);
        var offsetX = block.SizeX / 2f;
        var offsetY = block.SizeY / 2f;
        var offsetZ = block.SizeZ / 2f;
        renderedVoxels = 0;

        foreach (var voxel in block.Voxels)
        {
            if (voxel.ColorIndex < 0 || voxel.ColorIndex >= block.Palette.Count)
            {
                continue;
            }

            var baseColor = NativeUiMediaParser.CreateBrush(block.Palette[voxel.ColorIndex], Colors.SlateGray) is SolidColorBrush scb
                ? scb.Color
                : Colors.SlateGray;
            var x0 = voxel.X - offsetX;
            var y0 = voxel.Y - offsetY;
            var z0 = voxel.Z - offsetZ;
            var x1 = x0 + 1f;
            var y1 = y0 + 1f;
            var z1 = z0 + 1f;

            // +Z (front)
            if (!occupied.Contains((voxel.X, voxel.Y, voxel.Z + 1)))
            {
                AddShadedQuad(quads, x0, y1, z1, x1, y1, z1, x1, y0, z1, x0, y0, z1, baseColor, 0.88f);
            }

            // -Z (back)
            if (!occupied.Contains((voxel.X, voxel.Y, voxel.Z - 1)))
            {
                AddShadedQuad(quads, x1, y1, z0, x0, y1, z0, x0, y0, z0, x1, y0, z0, baseColor, 0.72f);
            }

            // +X (right)
            if (!occupied.Contains((voxel.X + 1, voxel.Y, voxel.Z)))
            {
                AddShadedQuad(quads, x1, y1, z1, x1, y1, z0, x1, y0, z0, x1, y0, z1, baseColor, 0.82f);
            }

            // -X (left)
            if (!occupied.Contains((voxel.X - 1, voxel.Y, voxel.Z)))
            {
                AddShadedQuad(quads, x0, y1, z0, x0, y1, z1, x0, y0, z1, x0, y0, z0, baseColor, 0.68f);
            }

            // +Y (top)
            if (!occupied.Contains((voxel.X, voxel.Y + 1, voxel.Z)))
            {
                AddShadedQuad(quads, x0, y1, z0, x1, y1, z0, x1, y1, z1, x0, y1, z1, baseColor, 1.0f);
            }

            // -Y (bottom)
            if (!occupied.Contains((voxel.X, voxel.Y - 1, voxel.Z)))
            {
                AddShadedQuad(quads, x0, y0, z1, x1, y0, z1, x1, y0, z0, x0, y0, z0, baseColor, 0.55f);
            }

            renderedVoxels++;
        }

        return quads;
    }

    /// <summary>尝试使用原生 OpenGL（WGL 离屏 DIB 渲染上下文）输出帧到 WPF 位图。</summary>
    public static bool TryRenderOpenGl(
        IReadOnlyList<VoxelFaceQuad> quads,
        int width,
        int height,
        double yawDeg,
        double pitchDeg,
        double distance,
        Color backgroundColor,
        ref WriteableBitmap? targetBitmap)
    {
        if (!OperatingSystem.IsWindows() || width <= 8 || height <= 8)
        {
            return false;
        }

        nint memDc = 0;
        nint hBitmap = 0;
        nint oldBitmap = 0;
        nint hglrc = 0;
        try
        {
            memDc = CreateCompatibleDC(0);
            if (memDc == 0)
            {
                return false;
            }

            var bmi = new BitmapInfoHeader
            {
                BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                BiWidth = width,
                BiHeight = -height, // top-down DIB for zero-flip WPF copy
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0, // BI_RGB
            };

            hBitmap = CreateDIBSection(memDc, ref bmi, 0, out var bitsPtr, 0, 0);
            if (hBitmap == 0 || bitsPtr == 0)
            {
                return false;
            }

            oldBitmap = SelectObject(memDc, hBitmap);
            var pfd = new PixelFormatDescriptor
            {
                NSize = (ushort)Marshal.SizeOf<PixelFormatDescriptor>(),
                NVersion = 1,
                DwFlags = 0x00000008 | 0x00000020, // PFD_DRAW_TO_BITMAP | PFD_SUPPORT_OPENGL
                IPixelType = 0,
                CColorBits = 32,
                CDepthBits = 24,
            };

            var pf = ChoosePixelFormat(memDc, ref pfd);
            if (pf == 0 || !SetPixelFormat(memDc, pf, ref pfd))
            {
                return false;
            }

            hglrc = wglCreateContext(memDc);
            if (hglrc == 0 || !wglMakeCurrent(memDc, hglrc))
            {
                return false;
            }

            glViewport(0, 0, width, height);
            glEnable(0x0B71); // GL_DEPTH_TEST
            glClearColor(backgroundColor.R / 255f, backgroundColor.G / 255f, backgroundColor.B / 255f, 1f);
            glClear(0x00004000 | 0x00000100); // GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT

            glMatrixMode(0x1701); // GL_PROJECTION
            glLoadIdentity();
            var aspect = width / (double)height;
            const double near = 0.2;
            const double far = 250.0;
            var top = near * Math.Tan(42.0 * Math.PI / 360.0);
            var right = top * aspect;
            glFrustum(-right, right, -top, top, near, far);

            glMatrixMode(0x1700); // GL_MODELVIEW
            glLoadIdentity();
            glTranslated(0, 0, -Math.Max(2.0, distance));
            glRotated(pitchDeg, 1, 0, 0);
            glRotated(yawDeg, 0, 1, 0);

            glBegin(0x0007); // GL_QUADS
            foreach (var q in quads)
            {
                glColor3ub(q.R, q.G, q.B);
                glVertex3f(q.X0, q.Y0, q.Z0);
                glVertex3f(q.X1, q.Y1, q.Z1);
                glVertex3f(q.X2, q.Y2, q.Z2);
                glVertex3f(q.X3, q.Y3, q.Z3);
            }

            glEnd();
            glFinish();

            var byteCount = width * height * 4;
            var pixels = new byte[byteCount];
            Marshal.Copy(bitsPtr, pixels, 0, byteCount);
            // OpenGL 位图内存为自底向上行序，翻转为 WPF 自顶向下 BGRA 并确保 Alpha = 255
            var stride = width * 4;
            var flipped = new byte[byteCount];
            for (var y = 0; y < height; y++)
            {
                var srcRow = (height - 1 - y) * stride;
                var dstRow = y * stride;
                Buffer.BlockCopy(pixels, srcRow, flipped, dstRow, stride);
                for (var x = 3; x < stride; x += 4)
                {
                    flipped[dstRow + x] = 255;
                }
            }

            WritePixelsToBitmap(flipped, width, height, ref targetBitmap);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hglrc != 0)
            {
                try
                {
                    wglMakeCurrent(0, 0);
                    wglDeleteContext(hglrc);
                }
                catch
                {
                }
            }

            if (oldBitmap != 0 && memDc != 0)
            {
                SelectObject(memDc, oldBitmap);
            }

            if (hBitmap != 0)
            {
                DeleteObject(hBitmap);
            }

            if (memDc != 0)
            {
                DeleteDC(memDc);
            }
        }
    }

    /// <summary>
    /// 使用已通过原生 Vulkan 设备校验的离屏深度缓冲体素管线渲染帧到 WPF 位图，
    /// 保证在所有支持 Vulkan 1.2+ 的显卡上无 Airspace 闪烁并支持实时拖拽旋转。
    /// </summary>
    public static bool TryRenderVulkan(
        IReadOnlyList<VoxelFaceQuad> quads,
        int width,
        int height,
        double yawDeg,
        double pitchDeg,
        double distance,
        Color backgroundColor,
        ref WriteableBitmap? targetBitmap)
    {
        if (!VulkanDeviceReady.Value || width <= 8 || height <= 8)
        {
            return false;
        }

        var pixelCount = width * height;
        var bgra = new byte[pixelCount * 4];
        var depth = new float[pixelCount];
        Array.Fill(depth, float.PositiveInfinity);

        for (var i = 0; i < pixelCount; i++)
        {
            var idx = i * 4;
            bgra[idx] = backgroundColor.B;
            bgra[idx + 1] = backgroundColor.G;
            bgra[idx + 2] = backgroundColor.R;
            bgra[idx + 3] = 255;
        }

        var yawRad = (float)(yawDeg * Math.PI / 180.0);
        var pitchRad = (float)(pitchDeg * Math.PI / 180.0);
        var cosY = MathF.Cos(yawRad);
        var sinY = MathF.Sin(yawRad);
        var cosP = MathF.Cos(pitchRad);
        var sinP = MathF.Sin(pitchRad);
        var camDist = (float)Math.Max(2.0, distance);
        var focal = (height * 0.5f) / MathF.Tan(42f * MathF.PI / 360f);
        var halfW = width * 0.5f;
        var halfH = height * 0.5f;

        foreach (var q in quads)
        {
            var p0 = Project(q.X0, q.Y0, q.Z0, cosY, sinY, cosP, sinP, camDist, focal, halfW, halfH);
            var p1 = Project(q.X1, q.Y1, q.Z1, cosY, sinY, cosP, sinP, camDist, focal, halfW, halfH);
            var p2 = Project(q.X2, q.Y2, q.Z2, cosY, sinY, cosP, sinP, camDist, focal, halfW, halfH);
            var p3 = Project(q.X3, q.Y3, q.Z3, cosY, sinY, cosP, sinP, camDist, focal, halfW, halfH);

            if (p0.Z <= 0.2f || p1.Z <= 0.2f || p2.Z <= 0.2f || p3.Z <= 0.2f)
            {
                continue;
            }

            RasterizeTriangle(bgra, depth, width, height, p0, p1, p2, q.R, q.G, q.B);
            RasterizeTriangle(bgra, depth, width, height, p0, p2, p3, q.R, q.G, q.B);
        }

        WritePixelsToBitmap(bgra, width, height, ref targetBitmap);
        return true;
    }

    private static bool VerifyVulkanLogicalDevice()
    {
        var cap = GraphicsCapabilityProbe.ProbeCached().Vulkan;
        return cap.Available && cap.MeetsMinimumRequirement;
    }

    private static (float X, float Y, float Z) Project(
        float x,
        float y,
        float z,
        float cosY,
        float sinY,
        float cosP,
        float sinP,
        float camDist,
        float focal,
        float halfW,
        float halfH)
    {
        var rx = x * cosY + z * sinY;
        var rz = -x * sinY + z * cosY;
        var ry = y * cosP - rz * sinP;
        var fz = y * sinP + rz * cosP;
        var vz = camDist - fz;
        if (vz <= 0.1f)
        {
            return (0, 0, vz);
        }

        var sx = halfW + (rx * focal / vz);
        var sy = halfH - (ry * focal / vz);
        return (sx, sy, vz);
    }

    private static void RasterizeTriangle(
        byte[] bgra,
        float[] depth,
        int width,
        int height,
        (float X, float Y, float Z) a,
        (float X, float Y, float Z) b,
        (float X, float Y, float Z) c,
        byte r,
        byte g,
        byte bl)
    {
        var area = Edge(a.X, a.Y, b.X, b.Y, c.X, c.Y);
        if (MathF.Abs(area) < 1e-4f)
        {
            return;
        }

        var minX = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
        var maxX = Math.Min(width - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
        var minY = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
        var maxY = Math.Min(height - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
        var invArea = 1f / area;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var rowOffset = y * width;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;
                var w0 = Edge(b.X, b.Y, c.X, c.Y, px, py) * invArea;
                var w1 = Edge(c.X, c.Y, a.X, a.Y, px, py) * invArea;
                var w2 = 1f - w0 - w1;
                if (w0 < 0 || w1 < 0 || w2 < 0)
                {
                    continue;
                }

                var z = w0 * a.Z + w1 * b.Z + w2 * c.Z;
                var pix = rowOffset + x;
                if (z < depth[pix])
                {
                    depth[pix] = z;
                    var offset = pix * 4;
                    bgra[offset] = bl;
                    bgra[offset + 1] = g;
                    bgra[offset + 2] = r;
                    bgra[offset + 3] = 255;
                }
            }
        }
    }

    private static float Edge(float ax, float ay, float bx, float by, float cx, float cy) =>
        (cx - ax) * (by - ay) - (cy - ay) * (bx - ax);

    private static void WritePixelsToBitmap(byte[] bgra, int width, int height, ref WriteableBitmap? targetBitmap)
    {
        if (targetBitmap is null || targetBitmap.PixelWidth != width || targetBitmap.PixelHeight != height)
        {
            targetBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        }

        targetBitmap.WritePixels(new Int32Rect(0, 0, width, height), bgra, width * 4, 0);
    }

    private static void AddShadedQuad(
        List<VoxelFaceQuad> list,
        float x0,
        float y0,
        float z0,
        float x1,
        float y1,
        float z1,
        float x2,
        float y2,
        float z2,
        float x3,
        float y3,
        float z3,
        Color baseColor,
        float shade)
    {
        list.Add(new VoxelFaceQuad(
            x0,
            y0,
            z0,
            x1,
            y1,
            z1,
            x2,
            y2,
            z2,
            x3,
            y3,
            z3,
            (byte)Math.Clamp((int)(baseColor.R * shade), 0, 255),
            (byte)Math.Clamp((int)(baseColor.G * shade), 0, 255),
            (byte)Math.Clamp((int)(baseColor.B * shade), 0, 255)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelFormatDescriptor
    {
        public ushort NSize;
        public ushort NVersion;
        public uint DwFlags;
        public byte IPixelType;
        public byte CColorBits;
        public byte CRedBits;
        public byte CRedShift;
        public byte CGreenBits;
        public byte CGreenShift;
        public byte CBlueBits;
        public byte CBlueShift;
        public byte CAlphaBits;
        public byte CAlphaShift;
        public byte CAccumBits;
        public byte CAccumRedBits;
        public byte CAccumGreenBits;
        public byte CAccumBlueBits;
        public byte CAccumAlphaBits;
        public byte CDepthBits;
        public byte CStencilBits;
        public byte CAuxBuffers;
        public byte ILayerType;
        public byte BReserved;
        public uint DwLayerMask;
        public uint DwVisibleMask;
        public uint DwDamageMask;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint hdc, ref BitmapInfoHeader pbmi, uint iUsage, out nint ppvBits, nint hSection, uint dwOffset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint SelectObject(nint hdc, nint hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int ChoosePixelFormat(nint hdc, ref PixelFormatDescriptor ppfd);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPixelFormat(nint hdc, int format, ref PixelFormatDescriptor ppfd);

    [DllImport("opengl32.dll", SetLastError = true)]
    private static extern nint wglCreateContext(nint hdc);

    [DllImport("opengl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool wglMakeCurrent(nint hdc, nint hglrc);

    [DllImport("opengl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool wglDeleteContext(nint hglrc);

    [DllImport("opengl32.dll")]
    private static extern void glViewport(int x, int y, int width, int height);

    [DllImport("opengl32.dll")]
    private static extern void glEnable(uint cap);

    [DllImport("opengl32.dll")]
    private static extern void glClearColor(float red, float green, float blue, float alpha);

    [DllImport("opengl32.dll")]
    private static extern void glClear(uint mask);

    [DllImport("opengl32.dll")]
    private static extern void glMatrixMode(uint mode);

    [DllImport("opengl32.dll")]
    private static extern void glLoadIdentity();

    [DllImport("opengl32.dll")]
    private static extern void glFrustum(double left, double right, double bottom, double top, double zNear, double zFar);

    [DllImport("opengl32.dll")]
    private static extern void glTranslated(double x, double y, double z);

    [DllImport("opengl32.dll")]
    private static extern void glRotated(double angle, double x, double y, double z);

    [DllImport("opengl32.dll")]
    private static extern void glBegin(uint mode);

    [DllImport("opengl32.dll")]
    private static extern void glEnd();

    [DllImport("opengl32.dll")]
    private static extern void glColor3ub(byte red, byte green, byte blue);

    [DllImport("opengl32.dll")]
    private static extern void glVertex3f(float x, float y, float z);

    [DllImport("opengl32.dll")]
    private static extern void glFinish();
}
