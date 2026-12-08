using XingYuan.Core.Frames;

namespace XingYuan.Core.Diagnostics;

/// <summary>
/// 极简 24 位 BMP 编码器。为什么不用现成库：诊断包只差"一张能看的图"，
/// 引一个图像库（或依赖 WPF/WIC）会把 Core 拖成 UI 依赖；BMP 头 54 字节，自己写最省。
/// 画质不重要——要的是"肉眼确认画面没花、UI 在这一屏"。
/// </summary>
public static class BmpWriter
{
    /// <summary>
    /// 把 BGR/BGRA 帧编码成 BMP。超过 <paramref name="maxWidth"/> 时按整数倍抽点缩小
    /// （不插值：抽点成本极低，且不会让细节糊成一团，反而不利于看 UI）。
    /// </summary>
    public static byte[] Encode(ReadOnlySpan<byte> pixels, int width, int height, int stride, PixelFormat format, int maxWidth = 960)
    {
        if (width <= 0 || height <= 0 || stride <= 0) throw new ArgumentException("invalid frame geometry");

        var bpp = format switch
        {
            PixelFormat.Bgra32 => 4,
            PixelFormat.Bgr24 => 3,
            _ => 1,
        };

        if (stride < width * bpp) throw new ArgumentException("stride smaller than width*bpp");
        if (pixels.Length < stride * height) throw new ArgumentException("pixel buffer too small");

        var step = Math.Max(1, (int)Math.Ceiling(width / (double)Math.Max(1, maxWidth)));
        // 抽点后两个方向都至少要有 1 像素：1 像素高的图（单测/异常帧）不能被算成 0
        var outWidth = Math.Max(1, width / step);
        var outHeight = Math.Max(1, height / step);

        var rowBytes = outWidth * 3;
        var padding = (4 - rowBytes % 4) % 4;
        var imageBytes = (rowBytes + padding) * outHeight;
        var fileSize = 54 + imageBytes;
        var buffer = new byte[fileSize];

        // BITMAPFILEHEADER
        buffer[0] = (byte)'B';
        buffer[1] = (byte)'M';
        WriteInt32(buffer, 2, fileSize);
        WriteInt32(buffer, 10, 54); // 像素数据偏移

        // BITMAPINFOHEADER
        WriteInt32(buffer, 14, 40);
        WriteInt32(buffer, 18, outWidth);
        WriteInt32(buffer, 22, outHeight);
        WriteUInt16(buffer, 26, 1);   // planes
        WriteUInt16(buffer, 28, 24);  // 位深
        WriteInt32(buffer, 30, 0);    // BI_RGB 不压缩
        WriteInt32(buffer, 34, imageBytes);
        WriteInt32(buffer, 38, 2835); // 72 DPI，只是为了别让查看器报 0
        WriteInt32(buffer, 42, 2835);

        // BMP 是自底向上：从最后一行往第 0 行写。灰度源没有颜色可分，按亮度复制到 RGB 三通道。
        var offset = 54;
        for (var y = outHeight - 1; y >= 0; y--)
        {
            var srcRow = (long)(y * (long)height / outHeight) * stride;
            for (var x = 0; x < outWidth; x++)
            {
                var src = srcRow + (long)(x * (long)width / outWidth) * bpp;
                var si = (int)src;
                switch (bpp)
                {
                    case 4:
                        buffer[offset++] = pixels[si];
                        buffer[offset++] = pixels[si + 1];
                        buffer[offset++] = pixels[si + 2];
                        break;
                    case 3:
                        buffer[offset++] = pixels[si];
                        buffer[offset++] = pixels[si + 1];
                        buffer[offset++] = pixels[si + 2];
                        break;
                    default:
                        var g = pixels[si];
                        buffer[offset++] = g;
                        buffer[offset++] = g;
                        buffer[offset++] = g;
                        break;
                }
            }

            offset += padding;
        }

        return buffer;
    }

    private static void WriteInt32(byte[] target, int offset, int value)
    {
        target[offset] = (byte)value;
        target[offset + 1] = (byte)(value >> 8);
        target[offset + 2] = (byte)(value >> 16);
        target[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteUInt16(byte[] target, int offset, int value)
    {
        target[offset] = (byte)value;
        target[offset + 1] = (byte)(value >> 8);
    }
}
