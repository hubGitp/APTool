using System.Buffers.Binary;
using System.Globalization;

namespace XingYuan.Core.Gacha;

/// <summary>
/// 截图体检（3-4「2D OCR 适配」限额条款）：只认 PNG / JPEG，按文件头魔数判、**不看扩展名**，
/// 宽高从文件头解析（PNG 的 IHDR、JPEG 的 SOFn），用来卡解压炸弹。
///
/// <para>
/// 只看文件大小是挡不住的：20 MiB 的 PNG 可以解出上亿像素。这里最多读 256 KiB 头部，
/// 不引第三方图像库，也不解压像素——识别前就该知道这张图能不能进引擎。
/// </para>
///
/// <para>
/// 具名原因：<c>ocr-image-missing</c> / <c>ocr-image-unreadable</c> / <c>ocr-image-format</c> /
/// <c>ocr-image-truncated</c> / <c>ocr-image-too-large</c>。
/// </para>
/// </summary>
public static class GachaImageProbe
{
    /// <summary>不是 PNG 也不是 JPEG。</summary>
    public const string ReasonFormat = "ocr-image-format";

    /// <summary>魔数对但头部不完整（IHDR / SOFn 缺失）。</summary>
    public const string ReasonTruncated = "ocr-image-truncated";

    /// <summary>超过 20 MiB 或 2000 万像素。</summary>
    public const string ReasonTooLarge = "ocr-image-too-large";

    /// <summary>文件不存在。</summary>
    public const string ReasonMissing = "ocr-image-missing";

    /// <summary>读不出来（权限 / 占用 / 空文件）。</summary>
    public const string ReasonUnreadable = "ocr-image-unreadable";

    /// <summary>读头部最多看这么多字节：足以覆盖 PNG 的 IHDR 与真实 JPEG 的 SOFn 段。</summary>
    private const int HeaderBytes = 256 * 1024;

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>检查一张图能不能进识别引擎。成功返回 <c>true</c> 并给出像素尺寸。</summary>
    public static bool TryReadInfo(string imagePath, out int width, out int height, out string? reason)
    {
        width = 0;
        height = 0;
        reason = null;

        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            reason = ReasonMissing;
            return false;
        }

        long length;
        try
        {
            length = new FileInfo(imagePath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = ReasonUnreadable;
            return false;
        }

        if (length <= 0)
        {
            reason = ReasonUnreadable;
            return false;
        }

        if (length > GachaLimits.MaxImageBytes)
        {
            reason = ReasonTooLarge;
            return false;
        }

        byte[] header;
        try
        {
            header = ReadHeader(imagePath, length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = ReasonUnreadable;
            return false;
        }

        if (IsPng(header))
        {
            // IHDR 一定紧跟在签名后的第一个块里；块类型不是 IHDR 说明文件被改过或截断。
            if (header.Length < 24
                || header[12] != (byte)'I' || header[13] != (byte)'H' || header[14] != (byte)'D' || header[15] != (byte)'R')
            {
                reason = ReasonTruncated;
                return false;
            }

            return CheckPixels(
                BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16, 4)),
                BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4)),
                out width,
                out height,
                out reason);
        }

        if (IsJpeg(header))
        {
            if (!TryJpegSize(header, out var jpegWidth, out var jpegHeight))
            {
                reason = ReasonTruncated;
                return false;
            }

            if ((long)jpegWidth * jpegHeight > GachaLimits.MaxImagePixels)
            {
                reason = ReasonTooLarge;
                return false;
            }

            width = jpegWidth;
            height = jpegHeight;
            return true;
        }

        reason = ReasonFormat;
        return false;
    }

    /// <summary>调试用的一行描述（不含图片内容，可以进日志）。</summary>
    public static string Describe(int width, int height, long bytes)
        => string.Format(
            CultureInfo.InvariantCulture,
            "{0}x{1} pixels / {2} bytes（上限 {3} 像素 / {4} 字节）",
            width,
            height,
            bytes,
            GachaLimits.MaxImagePixels,
            GachaLimits.MaxImageBytes);

    private static bool CheckPixels(uint rawWidth, uint rawHeight, out int width, out int height, out string? reason)
    {
        width = 0;
        height = 0;
        reason = null;
        if (rawWidth == 0 || rawHeight == 0 || rawWidth > int.MaxValue || rawHeight > int.MaxValue)
        {
            reason = ReasonTruncated;
            return false;
        }

        if ((long)rawWidth * rawHeight > GachaLimits.MaxImagePixels)
        {
            reason = ReasonTooLarge;
            return false;
        }

        width = (int)rawWidth;
        height = (int)rawHeight;
        return true;
    }

    private static byte[] ReadHeader(string path, long length)
    {
        var size = (int)Math.Min(HeaderBytes, length);
        var buffer = new byte[size];
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        var read = 0;
        while (read < size)
        {
            var chunk = stream.Read(buffer, read, size - read);
            if (chunk <= 0) break;
            read += chunk;
        }

        return read == size ? buffer : buffer[..read];
    }

    private static bool IsPng(byte[] header)
        => header.Length >= PngMagic.Length && header.AsSpan(0, PngMagic.Length).SequenceEqual(PngMagic);

    private static bool IsJpeg(byte[] header)
        => header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF;

    /// <summary>
    /// 从 JPEG 段里找 SOFn（0xC0..0xCF，排除 C4/C8/CC 三个非 SOF 的段）读宽高。
    /// 扫到 SOS（0xDA）就停：那之后是熵编码数据，不会再有 SOF。
    /// </summary>
    private static bool TryJpegSize(byte[] header, out int width, out int height)
    {
        width = 0;
        height = 0;
        var index = 2;
        while (index + 3 < header.Length)
        {
            if (header[index] != 0xFF)
            {
                index++;
                continue;
            }

            var marker = header[index + 1];
            if (marker == 0xFF)
            {
                index++;
                continue;
            }

            // 无长度字段的标记：TEM(0x01)、RSTn(0xD0..0xD7)、SOI(0xD8)。
            if (marker == 0x01 || marker == 0xD8 || marker is >= 0xD0 and <= 0xD7)
            {
                index += 2;
                continue;
            }

            if (marker == 0xDA) return false;
            var segmentLength = (header[index + 2] << 8) | header[index + 3];
            if (segmentLength < 2) return false;

            if (marker is >= 0xC0 and <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
            {
                if (index + 10 > header.Length) return false;
                height = (header[index + 5] << 8) | header[index + 6];
                width = (header[index + 7] << 8) | header[index + 8];
                return width > 0 && height > 0;
            }

            index += 2 + segmentLength;
        }

        return false;
    }
}
