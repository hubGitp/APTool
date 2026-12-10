using System.Globalization;
using System.Windows;
using System.Windows.Media;
using XingYuan.Core.Maps;

namespace XingYuan.App.Maps;

/// <summary>
/// 解法示意图：把 <see cref="MapSolveEntry"/> 的方格图画成一格一格的小棋盘，
/// 标出起点、目标格、亮点、箱子、石柱、障碍，并把带序号的站点连成虚线路径。
/// </summary>
/// <remarks>
/// 颜色一律从主题键取（<c>TryFindResource</c>），找不到才退回保底色；
/// 不写死色值，换主题时示意图跟着变。没有解法数据时自身高度为 0，调用方再决定要不要显示卡片。
/// </remarks>
public sealed class SolveBoard : FrameworkElement
{
    private const double Pad = 10;
    private const double MaxCell = 22;
    private const double MinCell = 6;

    private MapSolveEntry? _solve;

    /// <summary>当前要画的解法。</summary>
    public MapSolveEntry? Solve => _solve;

    /// <summary>有没有可画的内容。</summary>
    public bool HasSolve => _solve is not null;

    /// <summary>换一张解法图；传 null 表示清空（高度归零）。</summary>
    public void SetSolve(MapSolveEntry? solve)
    {
        _solve = solve;
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>按方格的行列数与可用宽度算高度，保证整张棋盘完整显示。</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        if (_solve is null)
        {
            return new Size(0, 0);
        }

        var width = double.IsInfinity(availableSize.Width) || availableSize.Width < 1
            ? 320
            : availableSize.Width;
        var cell = CellSize(width, _solve.Grid.Width, _solve.Grid.Height);
        var height = Pad * 2 + cell * _solve.Grid.Height;
        return new Size(width, height);
    }

    /// <summary>尺寸变化时重画，避免拉伸后留旧帧。</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        InvalidateVisual();
    }

    /// <summary>画棋盘。</summary>
    protected override void OnRender(DrawingContext dc)
    {
        var solve = _solve;
        if (solve is null)
        {
            return;
        }

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 8 || height < 8)
        {
            return;
        }

        var grid = solve.Grid;
        var cell = CellSize(width, grid.Width, grid.Height);
        var originX = (width - cell * grid.Width) / 2;
        var originY = (height - cell * grid.Height) / 2;

        var faint = Coat("CardAltBrush", Brushes.Transparent);
        for (var row = 0; row < grid.Height; row++)
        {
            for (var col = 0; col < grid.Width; col++)
            {
                var rect = new Rect(originX + col * cell + 0.5, originY + row * cell + 0.5, cell - 1, cell - 1);
                var fill = CellBrush(grid.At(col, row), faint);
                dc.DrawRectangle(fill, null, rect);
            }
        }

        DrawSteps(dc, solve, originX, originY, cell);
    }

    private void DrawSteps(DrawingContext dc, MapSolveEntry solve, double originX, double originY, double cell)
    {
        var steps = solve.Steps;
        if (steps.Count == 0)
        {
            return;
        }

        var accent = Coat("AccentBrush", Brushes.Orange);
        if (steps.Count > 1)
        {
            var pen = new Pen(accent, Math.Max(1, cell / 14))
            {
                DashStyle = new DashStyle(new double[] { 3, 3 }, 0),
            };
            for (var i = 1; i < steps.Count; i++)
            {
                var from = Center(steps[i - 1], originX, originY, cell);
                var to = Center(steps[i], originX, originY, cell);
                dc.DrawLine(pen, from, to);
            }
        }

        var radius = Math.Max(5, cell * 0.42);
        var glyph = Coat("CardBrush", Brushes.White);
        foreach (var step in steps)
        {
            var center = Center(step, originX, originY, cell);
            dc.DrawEllipse(accent, null, center, radius, radius);
            if (radius < 7)
            {
                continue;
            }

            var text = new FormattedText(
                step.Label,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                Math.Min(13, radius * 1.15),
                glyph,
                VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                TextAlignment = TextAlignment.Center,
            };
            dc.DrawText(text, new Point(center.X, center.Y - text.Height / 2));
        }
    }

    private static Point Center(MapSolveStep step, double originX, double originY, double cell) =>
        new(originX + (step.Col + 0.5) * cell, originY + (step.Row + 0.5) * cell);

    private static double CellSize(double width, int cols, int rows)
    {
        if (cols <= 0 || rows <= 0)
        {
            return MinCell;
        }

        var byWidth = (width - Pad * 2) / cols;
        var size = Math.Min(MaxCell, byWidth);
        return Math.Max(MinCell, size);
    }

    private Brush CellBrush(char cell, Brush empty)
    {
        switch (cell)
        {
            case '.':
                return empty;
            case '#':
                return Coat("LineBrush", Brushes.Gray);
            case 'S':
                return Coat("AccentTintBrush", Brushes.LightGray);
            case 'G':
                return Coat("OkBrush", Brushes.Green);
            case 'X':
                return Coat("WaitBrush", Brushes.Goldenrod);
            case 'O':
                return Coat("AccentBrush", Brushes.Orange);
            case 'P':
                return Coat("Accent2Brush", Brushes.MediumPurple);
            default:
                return Coat("AccentTintBrush", Brushes.LightGray);
        }
    }

    private FontFamily UiFont => TryFindResource("UiFont") as FontFamily ?? new FontFamily("Microsoft YaHei UI");

    private Typeface UiTypeface => new(UiFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private Brush Coat(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;
}
