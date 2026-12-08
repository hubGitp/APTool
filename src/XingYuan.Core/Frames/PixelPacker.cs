using System;

namespace XingYuan.Core.Frames;

/// <summary>
/// 像素打包：把 GPU 回读出来的 BGRA/BGRx 行数据压成 BGR24。
/// 放在 Core 是为了能脱离 D3D 单测——这里只有一个纯函数，错了就是颜色/行序错，
/// 而这类错在真机上看截图才能发现，太贵。
/// 约定：<paramref name="srcStride"/> 是源每行字节数（D3D 的 RowPitch，>= width*4，带 padding）。
/// </summary>
public static class PixelPacker
{
    public static int Bgr24Size(int width, int height) => width * height * 3;

    /// <summary>
    /// BGRA(32bpp) → BGR24，逐行拷贝并丢弃 alpha。
    /// 返回 false 表示参数不合法（负尺寸、stride 不足、目标缓冲不够），调用方应丢弃该帧而不是写坏内存。
    /// </summary>
    public static bool TryPackBgr24(ReadOnlySpan<byte> source, int sourceStride, int width, int height, Span<byte> destination)
    {
        if (width <= 0 || height <= 0) return false;
        if (sourceStride < width * 4) return false;
        if (source.Length < sourceStride * (height - 1) + width * 4) return false;
        if (destination.Length < width * height * 3) return false;

        unsafe
        {
            fixed (byte* src = source)
            fixed (byte* dst = destination)
            {
                var srcRow = src;
                var dstRow = dst;
                var dstStride = width * 3;

                for (var y = 0; y < height; y++)
                {
                    byte* s = srcRow;
                    byte* d = dstRow;
                    for (var x = 0; x < width; x++)
                    {
                        d[0] = s[0];
                        d[1] = s[1];
                        d[2] = s[2];
                        s += 4;
                        d += 3;
                    }

                    srcRow += sourceStride;
                    dstRow += dstStride;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// 整块复制（Bgra32 输出时用）：源行有 padding 时按行拷，避免把 padding 写成有效像素。
    /// </summary>
    public static bool TryCopyBgra32(ReadOnlySpan<byte> source, int sourceStride, int width, int height, Span<byte> destination)
    {
        if (width <= 0 || height <= 0) return false;
        if (sourceStride < width * 4) return false;
        if (source.Length < sourceStride * (height - 1) + width * 4) return false;
        if (destination.Length < width * height * 4) return false;

        unsafe
        {
            fixed (byte* src = source)
            fixed (byte* dst = destination)
            {
                var rowBytes = width * 4;
                for (var y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(src + y * sourceStride, dst + y * rowBytes, rowBytes, rowBytes);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// 取一块区域的通道均值（B/G/R 分别给）。给 CapturePreview 与帧健康检查用，
    /// 采样步长保证大 ROI 也只读约 2 万个点。
    /// </summary>
    public static (double B, double G, double R) AverageBgr(ReadOnlySpan<byte> pixels, int width, int height, int stride, int bytesPerPixel)
    {
        if (width <= 0 || height <= 0 || bytesPerPixel is < 3 or > 4) return (0, 0, 0);
        if (pixels.Length < stride * (height - 1) + width * bytesPerPixel) return (0, 0, 0);

        var step = Math.Max(1, (int)Math.Sqrt(width * (double)height / 20000.0));
        double b = 0, g = 0, r = 0;
        long count = 0;
        for (var y = 0; y < height; y += step)
        {
            var row = y * stride;
            for (var x = 0; x < width; x += step)
            {
                var o = row + x * bytesPerPixel;
                b += pixels[o];
                g += pixels[o + 1];
                r += pixels[o + 2];
                count++;
            }
        }

        return count == 0 ? (0, 0, 0) : (b / count, g / count, r / count);
    }
}
