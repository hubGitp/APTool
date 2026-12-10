namespace XingYuan.Core.Maps;

/// <summary>
/// 画布视口：<see cref="CenterX"/>/<see cref="CenterY"/> 是视口中心落在底图上的像素坐标，
/// <see cref="Zoom"/> 是「屏幕上 1 地图像素 = 多少屏幕像素」。这是纯粹的数，不含任何 WPF 类型。
/// </summary>
public readonly record struct MapView(double CenterX, double CenterY, double Zoom)
{
    public const double MinZoom = 0.05;

    public const double MaxZoom = 4.0;

    /// <summary>把整张图塞进视口、居中。</summary>
    public static MapView Fit(int mapSize, double width, double height)
    {
        if (mapSize <= 0 || width <= 0 || height <= 0)
        {
            return new MapView(0, 0, 1);
        }

        var zoom = Math.Min(width / mapSize, height / mapSize);
        return new MapView(mapSize / 2.0, mapSize / 2.0, Clamp(zoom));
    }

    /// <summary>缩放系数夹到合法区间，非有限值一律退回 1。</summary>
    public static double Clamp(double zoom) =>
        double.IsFinite(zoom) ? Math.Clamp(zoom, MinZoom, MaxZoom) : 1;

    /// <summary>
    /// 收进地图范围：图的边长比视口小时把中心固定在正中，否则中心不许露出图外。
    /// 这样往边上拖到底就是停住，不会拖出一片空白。
    /// </summary>
    public MapView Clamp(int mapSize)
    {
        if (mapSize <= 0)
        {
            return new MapView(0, 0, Clamp(Zoom));
        }

        var zoom = Clamp(Zoom);
        return new MapView(
            Math.Clamp(CenterX, 0, mapSize),
            Math.Clamp(CenterY, 0, mapSize),
            zoom);
    }

    public override string ToString() => string.Create(
        System.Globalization.CultureInfo.InvariantCulture, $"({CenterX:0.#},{CenterY:0.#}) x{Zoom:0.###}");
}

/// <summary>一张要画的瓦片：第几级、行列、左上角屏幕坐标与屏幕边长。</summary>
public readonly record struct MapTileRef(int Level, int Row, int Col, double ScreenX, double ScreenY, double ScreenSize);

/// <summary>
/// 地图画布的纯计算：屏幕↔底图坐标、按缩放选瓦片档、算可见瓦片、点位命中。
/// 全部是静态纯函数，不碰 WPF，方便在冒烟里直接断言。
/// </summary>
public static class MapCanvasMath
{
    /// <summary>
    /// 选瓦片档：让瓦片像素与屏幕像素尽量 1:1。缩放 1 用 0 级，0.5 用 1 级，0.25 用 2 级。
    /// </summary>
    public static int SelectLevel(double zoom, int levels)
    {
        if (levels <= 1)
        {
            return 0;
        }

        var safe = MapView.Clamp(zoom);
        var level = (int)Math.Round(-Math.Log2(safe), MidpointRounding.AwayFromZero);
        return Math.Clamp(level, 0, levels - 1);
    }

    public static Vec2 PixelToScreen(double pixelX, double pixelY, MapView view, double width, double height)
    {
        var zoom = MapView.Clamp(view.Zoom);
        return new Vec2(
            (width / 2.0) + ((pixelX - view.CenterX) * zoom),
            (height / 2.0) + ((pixelY - view.CenterY) * zoom));
    }

    public static Vec2 ScreenToPixel(double screenX, double screenY, MapView view, double width, double height)
    {
        var zoom = MapView.Clamp(view.Zoom);
        return new Vec2(
            view.CenterX + ((screenX - (width / 2.0)) / zoom),
            view.CenterY + ((screenY - (height / 2.0)) / zoom));
    }

    /// <summary>以某个屏幕点为中心缩放（滚轮缩放时鼠标下的地图像素保持不动）。</summary>
    public static MapView ZoomAt(
        MapView view, double factor, double anchorScreenX, double anchorScreenY,
        double width, double height, int mapSize)
    {
        var anchor = ScreenToPixel(anchorScreenX, anchorScreenY, view, width, height);
        var zoom = MapView.Clamp(view.Zoom * factor);
        var zoomed = view with { Zoom = zoom };

        // 让 anchor 这个地图像素重新落回同一个屏幕点：反解出新的中心。
        var centerX = anchor.X - ((anchorScreenX - (width / 2.0)) / zoom);
        var centerY = anchor.Y - ((anchorScreenY - (height / 2.0)) / zoom);
        return new MapView(centerX, centerY, zoom).Clamp(mapSize);
    }

    /// <summary>保持缩放，把视口中心挪到指定地图像素。</summary>
    public static MapView CenterOn(MapView view, double pixelX, double pixelY, int mapSize) =>
        new MapView(pixelX, pixelY, MapView.Clamp(view.Zoom)).Clamp(mapSize);

    /// <summary>
    /// 收集当前视口里要画的瓦片，按「行优先」顺序写入 <paramref name="into"/> 并返回写入数量。
    /// 每张瓦片覆盖的地图像素恒为 <see cref="MapTileSet.Coverage"/>，所以换级位置不跳。
    /// </summary>
    public static int VisibleTiles(
        MapView view, MapTileSet tiles, int mapSize, double width, double height, List<MapTileRef> into)
    {
        into.Clear();
        if (tiles is null || !tiles.IsValid || width <= 0 || height <= 0)
        {
            return 0;
        }

        var size = mapSize > 0 ? mapSize : tiles.MapSizeAt(0);
        var coverage = (double)tiles.Coverage;
        var zoom = MapView.Clamp(view.Zoom);
        var level = SelectLevel(zoom, tiles.Levels);

        // 视口覆盖到的地图像素矩形，夹回图内；完全在图外就什么都不画。
        var left = Math.Max(0, view.CenterX - (width / 2.0 / zoom));
        var right = Math.Min(size, view.CenterX + (width / 2.0 / zoom));
        var top = Math.Max(0, view.CenterY - (height / 2.0 / zoom));
        var bottom = Math.Min(size, view.CenterY + (height / 2.0 / zoom));
        if (right <= left || bottom <= top)
        {
            return 0;
        }

        var firstCol = Math.Clamp((int)Math.Floor(left / coverage), 0, tiles.Grid - 1);
        var lastCol = Math.Clamp((int)Math.Floor((right - 1e-6) / coverage), 0, tiles.Grid - 1);
        var firstRow = Math.Clamp((int)Math.Floor(top / coverage), 0, tiles.Grid - 1);
        var lastRow = Math.Clamp((int)Math.Floor((bottom - 1e-6) / coverage), 0, tiles.Grid - 1);

        for (var row = firstRow; row <= lastRow; row++)
        {
            for (var col = firstCol; col <= lastCol; col++)
            {
                var origin = PixelToScreen(col * coverage, row * coverage, view, width, height);
                into.Add(new MapTileRef(level, row, col, origin.X, origin.Y, coverage * zoom));
            }
        }

        return into.Count;
    }

    /// <summary>点位命中：屏幕上离点击处最近、且在 <paramref name="radius"/> 内的那个点；没有就 null。</summary>
    public static MapDisplayMarker? HitTest(
        IReadOnlyList<MapDisplayMarker> markers, double screenX, double screenY,
        MapView view, double width, double height, double radius = 10)
    {
        MapDisplayMarker? best = null;
        var bestDistance = radius * radius;
        foreach (var marker in markers)
        {
            var point = PixelToScreen(marker.X, marker.Y, view, width, height);
            var dx = point.X - screenX;
            var dy = point.Y - screenY;
            var distance = (dx * dx) + (dy * dy);
            if (distance <= bestDistance)
            {
                bestDistance = distance;
                best = marker;
            }
        }

        return best;
    }

    /// <summary>屏幕上某点是否落在视口内（用来跳过画布外的点位，省掉大量绘制）。</summary>
    public static bool OnScreen(double pixelX, double pixelY, MapView view, double width, double height, double margin = 0)
    {
        var point = PixelToScreen(pixelX, pixelY, view, width, height);
        return point.X >= -margin && point.X <= width + margin
            && point.Y >= -margin && point.Y <= height + margin;
    }
}
