namespace XingYuan.Core.Gacha;

/// <summary>
/// 抽卡导入的硬限额表（计划 3-4 第二节的限额条款）。
///
/// <para>
/// 全部是「超了就整体拒绝、给具名原因」的上限，不做静默截断：截断会让用户以为导全了，
/// 而统计是拿这批记录当分母的。宁可让人拆文件，也不让一次导入把内存或界面拖死。
/// </para>
/// </summary>
public static class GachaLimits
{
    /// <summary>文本输入上限 16 MiB：单个文件或一次粘贴的最大 UTF-8 字节数（计划 3-4：文本输入限制 16 MiB）。</summary>
    public const int MaxTextBytes = 16 * 1024 * 1024;

    /// <summary>行数上限 10 万：CSV 数据行 / JSON 数组元素的数量上限（计划 3-4：10 万行）。</summary>
    public const int MaxRows = 100_000;

    /// <summary>JSON 嵌套深度上限 16（计划 3-4：JSON 深度 16），超限报 <c>parse-json-depth</c>。</summary>
    public const int MaxJsonDepth = 16;

    /// <summary>截图文件上限 20 MiB：OCR 输入只接受 PNG/JPEG（计划 3-4：限制 20 MiB）。</summary>
    public const int MaxImageBytes = 20 * 1024 * 1024;

    /// <summary>截图像素上限 2000 万：解压后的宽 × 高，防解压炸弹（计划 3-4：2000 万像素）。</summary>
    public const int MaxImagePixels = 20_000_000;
}
