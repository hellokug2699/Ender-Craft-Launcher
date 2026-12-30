// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.IO.Compression;
using System.Text;

namespace Ecl.App.Tests.Support;

/// <summary>生成最小合法 RGBA 皮肤 PNG，供 2D 头像裁剪测试使用。</summary>
internal static class TestSkinPng
{
    public static byte[] Create(int width, int height, Action<int, int, byte[]>? paint = null)
    {
        var stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        var pixel = new byte[4];
        for (var y = 0; y < height; y++)
        {
            var row = y * (stride + 1);
            for (var x = 0; x < width; x++)
            {
                if (paint is not null)
                {
                    Array.Clear(pixel);
                    paint(x, y, pixel);
                    pixel.CopyTo(raw, y * (stride + 1) + 1 + x * 4);
                }
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        WriteInt32(header, 0, width);
        WriteInt32(header, 4, height);
        header[8] = 8;
        header[9] = 6;
        WriteChunk(output, "IHDR", header);
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        WriteInt32(length, 0, data.Length);
        stream.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        var crcInput = new byte[typeBytes.Length + data.Length];
        typeBytes.CopyTo(crcInput, 0);
        data.CopyTo(crcInput, typeBytes.Length);
        var crc = new byte[4];
        WriteInt32(crc, 0, unchecked((int)ComputeCrc(crcInput)));
        stream.Write(crc);
    }

    private static void WriteInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint ComputeCrc(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
