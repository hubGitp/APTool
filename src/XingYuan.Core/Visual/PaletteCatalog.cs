using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace XingYuan.Core.Visual;

/// <summary>固定尺寸 RGBA 色板：宽 128、高 128、每像素 4 字节，共 65536 字节。</summary>
/// <remarks>
/// <para>
/// 文件布局（总长恒为 <see cref="ByteLength"/>）：0–3 魔数 <c>XYPL</c>；4–7 版本号（int32 小端，只认 1）；
/// 8–39 区域标识（UTF-8，以 0 填充，最长 31 字节）；40 起为像素区（行优先 RGBA 连续存放）。
/// </para>
/// <para>
/// 具名原因：<c>ok</c> / <c>palette-missing</c> / <c>palette-not-file</c> / <c>palette-reparse-point</c> /
/// <c>palette-size-mismatch</c> / <c>palette-version-unknown</c> / <c>palette-region-mismatch</c> /
/// <c>palette-unreadable</c>；<c>palette-hash-mismatch</c> 与 <c>palette-outside-root</c> 由应用器使用
/// （只有它才谈得上“期望哈希”和“允许根”）。
/// </para>
/// <para>
/// App 与独立视觉补丁工具共用这一套规则：两边各写一份校验，迟早会一个认、一个不认，症状是
/// “界面说没装、工具说已应用”。
/// </para>
/// </remarks>
public static class PaletteCatalog
{
    /// <summary>色板宽度（像素）。</summary>
    public const int Width = 128;

    /// <summary>色板高度（像素）。</summary>
    public const int Height = 128;

    /// <summary>色板文件总长：宽 × 高 × 每像素 4 字节。</summary>
    public const int ByteLength = Width * Height * 4;

    /// <summary>文件头总长：8 字节魔数+版本，加 32 字节区域标识。</summary>
    public const int HeaderLength = 40;

    /// <summary>版本号在文件里的偏移（int32 小端）。</summary>
    public const int VersionOffset = 4;

    /// <summary>区域标识在文件里的偏移（UTF-8，以 0 填充）。</summary>
    public const int RegionOffset = 8;

    /// <summary>区域标识的固定宽度；末字节留作 0 结尾，因此区域名最长 31 字节。</summary>
    public const int RegionLength = 32;

    /// <summary>唯一认得的版本号。</summary>
    public const int Version = 1;

    /// <summary>区域标识最大长度（<see cref="RegionLength"/> 少一个结尾 0）。</summary>
    public const int MaxRegionBytes = RegionLength - 1;

    private static readonly byte[] Magic = { (byte)'X', (byte)'Y', (byte)'P', (byte)'L' };

    /// <summary>
    /// 校验并读出 <paramref name="path"/> 处的色板。目录、符号链接/重解析点、长度不对、版本不认识、
    /// 区域标识与 <paramref name="expectedRegion"/> 不一致都算失败，失败必带具名原因。
    /// </summary>
    public static PaletteLoad Load(string? path, string expectedRegion)
    {
        if (string.IsNullOrWhiteSpace(path)) return PaletteLoad.Fail("palette-missing");

        // 先看“是不是目录、是不是链接”：这两种情况 File.Exists 会给 false，直接报 missing 会掩盖真正原因。
        if (Directory.Exists(path)) return PaletteLoad.Fail("palette-not-file");
        if (!File.Exists(path)) return PaletteLoad.Fail("palette-missing");

        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return PaletteLoad.Fail("palette-reparse-point");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return PaletteLoad.Fail("palette-unreadable");
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return PaletteLoad.Fail("palette-unreadable");
        }

        // 先校长度：后面的魔数/版本/区域读取都建立在“长度够”之上。
        if (bytes.Length != ByteLength) return PaletteLoad.Fail("palette-size-mismatch");

        for (var i = 0; i < Magic.Length; i++)
        {
            if (bytes[i] != Magic[i]) return PaletteLoad.Fail("palette-version-unknown");
        }

        var version = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(VersionOffset, sizeof(int)));
        if (version != Version) return PaletteLoad.Fail("palette-version-unknown");

        var region = ReadRegion(bytes);
        var expected = (expectedRegion ?? string.Empty).Trim();
        if (!string.Equals(region, expected, StringComparison.Ordinal))
        {
            return PaletteLoad.Fail("palette-region-mismatch");
        }

        return PaletteLoad.Success(bytes);
    }

    /// <summary>
    /// 程序内确定性生成的基线色板（房间自带的那一份）：同一区域两次调用字节完全一致，
    /// 不同区域不同。不依赖任何外部文件，发布包里也不必带素材。
    /// </summary>
    public static byte[] BuiltInBaseline(string region)
    {
        var bytes = new byte[ByteLength];
        Array.Copy(Magic, bytes, Magic.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(VersionOffset, sizeof(int)), Version);

        var name = (region ?? string.Empty).Trim();
        var nameBytes = Encoding.UTF8.GetBytes(name);
        Array.Copy(nameBytes, 0, bytes, RegionOffset, Math.Min(nameBytes.Length, MaxRegionBytes));

        // 图案由坐标 + 区域散列决定：不是随机数，所以“同一区域两次生成一致”是可断言的。
        var seed = Fnv1a(nameBytes);
        for (var offset = HeaderLength; offset + 4 <= ByteLength; offset += 4)
        {
            var index = (offset - HeaderLength) / 4;
            var x = index % Width;
            var y = index / Width;
            bytes[offset] = (byte)((x * 2 + (seed & 0xFF)) & 0xFF);
            bytes[offset + 1] = (byte)((y * 2 + ((seed >> 8) & 0xFF)) & 0xFF);
            bytes[offset + 2] = (byte)((x + y + ((seed >> 16) & 0xFF)) & 0xFF);
            // alpha 恒非 0：全透明像素在预览里看不见，等于把“色板没打上”和“打上了但全透明”混成一件事。
            bytes[offset + 3] = (byte)(((seed >> 24) & 0xFF) | 0x01);
        }

        return bytes;
    }

    /// <summary>小写十六进制的 SHA-256；应用器、回执与断言都用同一份实现。</summary>
    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>覆盖层强调色槽位：像素区第一个像素。</summary>
    public const int SlotAccent = 0;

    /// <summary>覆盖层金色槽位：像素区第二个像素。</summary>
    public const int SlotGold = 1;

    /// <summary>覆盖层粉色槽位：像素区第三个像素。</summary>
    public const int SlotPink = 2;

    /// <summary>
    /// 读像素区第 <paramref name="slot"/> 个像素（行优先，槽位从 0 起）。语义槽目前只定前三个，
    /// 其余留作以后的槽位；长度不符或越界一律 false，调用方回落内置令牌色。
    /// </summary>
    public static bool TryReadSlot(ReadOnlySpan<byte> palette, int slot, out byte r, out byte g, out byte b, out byte a)
    {
        r = g = b = a = 0;
        if (palette.Length != ByteLength || slot < 0) return false;

        var offset = HeaderLength + slot * 4;
        if (offset + 4 > ByteLength) return false;

        r = palette[offset];
        g = palette[offset + 1];
        b = palette[offset + 2];
        a = palette[offset + 3];
        return true;
    }

    /// <summary>读文件里的区域标识：取到第一个 0 为止，其余视为填充。</summary>
    private static string ReadRegion(byte[] bytes)
    {
        var span = bytes.AsSpan(RegionOffset, RegionLength);
        var end = span.IndexOf((byte)0);
        if (end >= 0) span = span[..end];
        return Encoding.UTF8.GetString(span);
    }

    /// <summary>FNV-1a：不能用 <c>string.GetHashCode</c>（它每进程随机化），否则基线色板会随进程变化。</summary>
    private static uint Fnv1a(ReadOnlySpan<byte> bytes)
    {
        var hash = 2166136261u;
        foreach (var b in bytes)
        {
            hash ^= b;
            hash *= 16777619u;
        }

        return hash;
    }
}

/// <summary>一次校验/加载的结果。<see cref="Ok"/> 时 <see cref="Bytes"/> 是文件里的原始字节。</summary>
/// <param name="Ok">是否通过校验。</param>
/// <param name="Bytes">读出的原始字节；失败为 <c>null</c>。</param>
/// <param name="Reason">具名原因；成功为 <c>ok</c>。</param>
/// <param name="Sha256">原始字节的 SHA-256（小写十六进制）；失败为空串。</param>
public sealed record PaletteLoad(bool Ok, byte[]? Bytes, string? Reason, string Sha256)
{
    /// <summary>成功结果：<c>Bytes</c> 与哈希都是这一份字节的。</summary>
    internal static PaletteLoad Success(byte[] bytes) => new(true, bytes, "ok", PaletteCatalog.Sha256(bytes));

    /// <summary>失败结果：只带具名原因，不带字节（免得调用方拿半截数据去覆盖目标）。</summary>
    internal static PaletteLoad Fail(string reason) => new(false, null, reason, string.Empty);
}
