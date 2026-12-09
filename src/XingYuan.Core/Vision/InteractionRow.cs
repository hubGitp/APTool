using XingYuan.Core.Frames;

namespace XingYuan.Core.Vision;

/// <summary>
/// 可交互行条带：参考 1920×1080 坐标系下的一块竖排列表（采集物/交互点/掉落提示都长这样），
/// 行高固定、行数 = Height / RowHeight。
///
/// 为什么用“条带 + 行”而不是每类物件一个固定坐标：列表会随内容滚动，同一类图标今天在第 3 行、
/// 明天在第 7 行。把位置写成“第几行”以后，模板只管“这一行长什么样”，行号由扫描现场数，
/// 换分辨率时整块等比投影即可。
/// </summary>
public readonly record struct InteractionBand(int X, int Y, int Width, int Height, int RowHeight)
{
    /// <summary>行高下限：再矮的话 32×18 的格点会落进同一个像素，梯度全 0，等于没有模板。</summary>
    public const int MinRowHeight = 8;

    /// <summary>行数上限：防止配置里写成 Height=100000 时一次扫描把任务挂死。</summary>
    public const int MaxRows = 40;

    /// <summary>
    /// 默认条带：右侧中部、宽 380、行高 36（36 能被 18 整除，格点垂直相位在每行完全一致，
    /// 同一模板换行后分数才不会因为重采样掉下来）。
    /// </summary>
    public static readonly InteractionBand Default = new(1520, 300, 380, 360, 36);

    public int RowCount => RowHeight < MinRowHeight ? 0 : Math.Min(Height / RowHeight, MaxRows);

    public bool IsValid
        => Width > 0 && Height > 0 && RowHeight >= MinRowHeight
           && X >= 0 && Y >= 0 && RowCount > 0
           && X + Width <= SceneAnchorSet.ReferenceWidth
           && Y + Height <= SceneAnchorSet.ReferenceHeight;

    public RectI RowRect(int index)
        => TryRowRect(index, out var rect) ? rect : throw new ArgumentOutOfRangeException(nameof(index), index, $"row index out of range 0..{RowCount - 1}");

    public bool TryRowRect(int index, out RectI rect)
    {
        if (index < 0 || index >= RowCount)
        {
            rect = RectI.Empty;
            return false;
        }

        rect = new RectI(X, Y + index * RowHeight, Width, RowHeight);
        return true;
    }

    public IEnumerable<RectI> Rows()
    {
        for (var i = 0; i < RowCount; i++) yield return RowRect(i);
    }

    /// <summary>参考系 Y 落在第几行；条带外返回 -1。</summary>
    public int RowAt(int referenceY)
    {
        if (referenceY < Y || referenceY >= Y + Height || RowHeight < MinRowHeight) return -1;
        var index = (referenceY - Y) / RowHeight;
        return index < RowCount ? index : -1;
    }

    /// <summary>解析 <c>"1520,300,380,360,36"</c>。解析成功不代表合法，合法性由 <see cref="IsValid"/> 判。</summary>
    public static bool TryParse(string? text, out InteractionBand band)
    {
        band = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5) return false;
        var values = new int[5];
        for (var i = 0; i < 5; i++)
        {
            if (!int.TryParse(parts[i], out values[i])) return false;
        }

        band = new InteractionBand(values[0], values[1], values[2], values[3], values[4]);
        return true;
    }

    public override string ToString() => $"[{X},{Y} {Width}x{Height} row={RowHeight} rows={RowCount}]";
}

/// <summary>
/// 一次扫描里“第 N 行是某个模板”的结论。<see cref="Score"/> 是 ZNCC，1.0 = 与模板完全同构；
/// 分数低于阈值的行也会返回（由策略决定要不要点），这样“为什么没点”才有据可查。
/// </summary>
public readonly record struct InteractionCandidate(string TemplateId, int RowIndex, double Score, RectI ReferenceRect)
{
    /// <summary>
    /// 这一行在帧内像素坐标系里的中心点。缩放口径与 <see cref="SceneAnchorSet.SampleInto"/> 一致：
    /// 宽高各自等比缩到当前帧，不做信箱盒裁切。
    /// </summary>
    public Vec2 FrameCenter(FrameMeta meta) => new(
        (ReferenceRect.X + ReferenceRect.Width / 2.0) * meta.Width / SceneAnchorSet.ReferenceWidth,
        (ReferenceRect.Y + ReferenceRect.Height / 2.0) * meta.Height / SceneAnchorSet.ReferenceHeight);

    public override string ToString() => $"{TemplateId}@{RowIndex} {Score:F3}";
}
