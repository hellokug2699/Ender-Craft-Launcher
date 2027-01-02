// SPDX-License-Identifier: GPL-3.0-only

using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ecl.Wardrobe.Png;

namespace Ecl.App.Services;

/// <summary>把 Core 读取到的皮肤 PNG 转为原生界面可绑定的 2D 头像与完整皮肤贴图。</summary>
public interface IAccountSkinImageLoader
{
    ImageSource? Load(byte[] skinPng);

    /// <summary>将校验后的 64×64 或 64×32 完整皮肤 PNG 解码为原生位图，供主页 3D 人物皮肤预览使用。</summary>
    ImageSource? LoadFullSkin(byte[] skinPng) => null;
}

/// <summary>
/// 2D 当前皮肤展示（ADR 0070）：从 64×64 现代皮肤或 64×32 旧版皮肤裁出 8×8 面部，
/// 并按材质规则叠加帽子层。只渲染 Core 已读取并校验的 PNG；读取、裁剪失败返回 null，由界面显示回退标记。
/// </summary>
public sealed class AccountSkinImageLoader : IAccountSkinImageLoader
{
    public ImageSource? Load(byte[] skinPng)
    {
        ArgumentNullException.ThrowIfNull(skinPng);
        try
        {
            var validation = PngValidator.Validate(skinPng);
            if (!validation.IsValid || validation.Image is not { } image)
            {
                return null;
            }

            if (image.Width != 64 || image.Height is not (64 or 32))
            {
                return null;
            }

            const int size = 8;
            var pixels = new byte[size * size * 4];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var face = image.GetPixel(8 + x, 8 + y);
                    var pixel = image.Height == 64
                        ? Overlay(face, image.GetPixel(40 + x, 8 + y))
                        : face;
                    var offset = (y * size + x) * 4;
                    // Bgra32 非预乘格式；8×8 原始像素交给 WPF 最近邻放大，保持像素画边界。
                    pixels[offset] = pixel.B;
                    pixels[offset + 1] = pixel.G;
                    pixels[offset + 2] = pixel.R;
                    pixels[offset + 3] = pixel.A;
                }
            }

            var bitmap = BitmapSource.Create(
                size,
                size,
                96,
                96,
                PixelFormats.Bgra32,
                palette: null,
                pixels,
                stride: size * 4);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    public ImageSource? LoadFullSkin(byte[] skinPng)
    {
        ArgumentNullException.ThrowIfNull(skinPng);
        try
        {
            var validation = PngValidator.Validate(skinPng);
            if (!validation.IsValid || validation.Image is not { } image)
            {
                return null;
            }

            if (image.Width != 64 || image.Height is not (64 or 32))
            {
                return null;
            }

            var width = image.Width;
            var height = image.Height;
            var pixels = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var pixel = image.GetPixel(x, y);
                    var offset = (y * width + x) * 4;
                    pixels[offset] = pixel.B;
                    pixels[offset + 1] = pixel.G;
                    pixels[offset + 2] = pixel.R;
                    pixels[offset + 3] = pixel.A;
                }
            }

            var bitmap = BitmapSource.Create(
                width,
                height,
                96,
                96,
                PixelFormats.Bgra32,
                palette: null,
                pixels,
                stride: width * 4);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static PngPixel Overlay(PngPixel under, PngPixel over)
    {
        if (over.A == 0)
        {
            return under;
        }

        if (over.A == 255 || under.A == 0)
        {
            return over;
        }

        var overWeight = over.A / 255d;
        var underWeight = under.A / 255d * (1d - overWeight);
        var alpha = overWeight + underWeight;
        if (alpha <= 0)
        {
            return new PngPixel(0, 0, 0, 0);
        }

        return new PngPixel(
            (byte)Math.Clamp(Math.Round((over.R * overWeight + under.R * underWeight) / alpha), 0, 255),
            (byte)Math.Clamp(Math.Round((over.G * overWeight + under.G * underWeight) / alpha), 0, 255),
            (byte)Math.Clamp(Math.Round((over.B * overWeight + under.B * underWeight) / alpha), 0, 255),
            (byte)Math.Clamp(Math.Round(alpha * 255), 0, 255));
    }
}
