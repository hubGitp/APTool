using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using XingYuan.Core.Maps;

namespace XingYuan.App.Pages;

/// <summary>
/// 地图页的竖向分层（E 批）：同址多层索引、详情高度行、列表尾注、画布小三角、追踪接近提示。
/// 两条硬规矩：没有高度就说「高度未知」，绝不拿 0 顶替；甲阶段拿不到玩家高度，
/// 所以任何地方都不能断言玩家自己在哪一层。
/// </summary>
public partial class MapPage
{
    /// <summary>追踪提示的平面距离门槛（米）：走到这么近还看不见，才提「同址还有一层」。</summary>
    private const double LayerHintDistanceMeters = 15;

    /// <summary>追踪提示的高差门槛（米）：坡道与台阶不提示，只有真正的上下叠层才提示。</summary>
    private const double LayerHintDeltaMeters = 5;

    private MapStackIndex _stacks = MapStackIndex.Empty;

    /// <summary>
    /// 当前正在显示的接近提示（目标 id + 文案）。「每个目标只说一次」的写法撑不过第二次刷新：
    /// 状态每秒刷一遍，第一次刷完就把提示抹掉了，用户根本没机会看见（P1-03）。
    /// 改成单槽保持：同目标继续接近就一直显示，走开、换目标、结束追踪才清。
    /// </summary>
    private (string? Id, string? Text) _layerHint;

    /// <summary>
    /// 载入地图包后重建同址多层索引（10 米内 + 高差 6 米以上），
    /// 顺手把叠置点位 id 交给画布画小三角。没有包就全部退回空索引。
    /// </summary>
    private void BuildVerticalIndex()
    {
        _stacks = _package is null ? MapStackIndex.Empty : MapVertical.Stack(_package.Points);
        _layerHint = default;
        _confirmStops.Clear();
        if (_package is not null)
        {
            foreach (var point in _package.Points)
            {
                if (_stacks.Contains(point.Id)) _confirmStops.Add(point.Id);
            }
        }

        MapCanvas.SetStacks(_package is null
            ? null
            : _confirmStops.ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// 站到跟前也不算「到」的站点：索引里认定这一处还叠着别一层（P1-05）。
    /// 甲阶段没有玩家高度，只有用户自己能判断是否已经上/下到同一层，所以需要一次确认。
    /// </summary>
    private readonly HashSet<string> _confirmStops = new(StringComparer.Ordinal);

    /// <summary>详情卡片的高度行与同址提示：高度未知就明说，同址只有它自己就不铺这一行。</summary>
    private void UpdateVerticalDetail()
    {
        var row = SelectedRow;
        HeightText.Text = row?.Point.Y is { } height ? UiText.MapHeightValue(height) : UiText.MapHeightUnknown;
        var note = row is null ? string.Empty : StackNote(row.Point.Id);
        StackText.Text = note;
        StackText.Visibility = note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>同址提示只念最近的那一层：整簇都念出来会把详情挤满。</summary>
    private string StackNote(string id)
    {
        var neighbors = _stacks.NeighborsOf(id);
        if (neighbors.Count == 0) return string.Empty;

        double? nearest = null;
        foreach (var neighbor in neighbors)
        {
            if (nearest is not { } best || Math.Abs(neighbor.DeltaY) < Math.Abs(best)) nearest = neighbor.DeltaY;
        }

        if (nearest is not { } delta) return string.Empty;
        var relation = delta > 0 ? UiText.MapStackAbove(delta) : UiText.MapStackBelow(Math.Abs(delta));
        return UiText.MapStackOther(neighbors.Count, relation);
    }

    /// <summary>
    /// 列表第二行的尾注：有高度就报「高 137.3 米」；叠置点位前面加 ↑ / ↓ 徽标。
    /// 没有高度时只留徽标，不写「高 0 米」这种假数。
    /// </summary>
    private string HeightTail(string id, double? height)
    {
        var badge = string.Empty;
        if (_stacks.Contains(id))
        {
            if (_stacks.NearestAbove(id) is not null) badge += UiText.MapStackBadgeUp;
            if (_stacks.NearestBelow(id) is not null) badge += UiText.MapStackBadgeDown;
        }

        var meters = height is { } value ? UiText.MapRowHeight(value) : string.Empty;
        if (badge.Length == 0) return meters;
        return meters.Length == 0 ? badge : $"{badge} {meters}";
    }

    /// <summary>
    /// 追踪接近提示：平面已经走到 15 米内，而目标这一处还叠着高差 5 米以上的另一层 ——
    /// 这一层很可能没有入口。每个目标只提示一次，且只说「目标这一处还叠着一层、在它上方多少米」。
    /// </summary>
    private string LayerHint(string id, double planarMeters)
    {
        if (planarMeters > LayerHintDistanceMeters || !LayerDelta(id, out var hint))
        {
            // 走开了，或者这处已经不值得提：提示跟着消失，不留成永久的旧状态。
            _layerHint = default;
            return string.Empty;
        }

        // 同目标、同文案就一直显示：界面每秒刷新一次也不会把提示刷没（P1-03 复核项）。
        if (string.Equals(_layerHint.Id, id, StringComparison.Ordinal)
            && string.Equals(_layerHint.Text, hint, StringComparison.Ordinal))
        {
            return hint;
        }

        _layerHint = (id, hint);
        return hint;
    }

    /// <summary>这处是否值得提一句叠层：有无高差 5 米以上的邻居，以及该怎么说。</summary>
    private bool LayerDelta(string id, out string hint)
    {
        hint = string.Empty;
        VerticalNeighbor neighbor;
        if (_stacks.NearestAbove(id) is { } above) neighbor = above;
        else if (_stacks.NearestBelow(id) is { } below) neighbor = below;
        else return false;
        if (Math.Abs(neighbor.DeltaY) <= LayerHintDeltaMeters) return false;

        hint = neighbor.DeltaY > 0
            ? UiText.MapTrackLayerAbove(neighbor.DeltaY)
            : UiText.MapTrackLayerBelow(Math.Abs(neighbor.DeltaY));
        return true;
    }

    /// <summary>
    /// 取消追踪、换追踪目标或换图时清掉当前提示：A→B→A 来回切不会带着上一段的旧提示，
    /// 但重新接近同一目标照样会再出现一次。
    /// </summary>
    private void ForgetLayerHints() => _layerHint = default;
}
