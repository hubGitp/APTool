using System;

namespace XingYuan.Core.Maps;

/// <summary>
/// 地图像素坐标 ↔ 归一化坐标（0–1）。
/// ViewModel 只做归一化，View 再按画布尺寸缩放；这样 DPI、窗口尺寸、缩放都不影响地图坐标本身。
/// </summary>
public static class MapProjection
{
    /// <summary>
    /// 把地图像素坐标归一化到 0–1（超出地图范围的值夹到边界）。
    /// 输入非法（size &lt;= 0、NaN/Infinity）时返回 false，调用方必须放弃这一帧，不能画假坐标。
    /// </summary>
    public static bool TryNormalize(double x, double y, int size, out double nx, out double ny)
    {
        nx = 0;
        ny = 0;
        if (size <= 0) return false;
        if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
        nx = Clamp01(x / size);
        ny = Clamp01(y / size);
        return true;
    }

    /// <summary>坐标是否落在地图范围内（未夹取前判断，用于"位置是否可信"）。</summary>
    public static bool IsInside(double x, double y, int size)
    {
        if (size <= 0) return false;
        if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
        return x >= 0 && y >= 0 && x <= size && y <= size;
    }

    public static double Clamp01(double v)
    {
        if (double.IsNaN(v)) return 0;
        if (v < 0) return 0;
        if (v > 1) return 1;
        return v;
    }

    /// <summary>归一化坐标 → 画布坐标（画布边长为 canvasSize 的正方形）。</summary>
    public static double ToCanvas(double normalized, double canvasSize) => normalized * canvasSize;

    /// <summary>把定位器上报的地图 key（可能是 "100" 或 "100.0"）规范成 meta.json 用的 key。</summary>
    public static bool TryNormalizeMapKey(string? raw, out string key)
    {
        key = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        int dot = s.IndexOf('.');
        if (dot >= 0) s = s[..dot];
        if (s.Length == 0 || s.Length > 8) return false;
        foreach (char c in s)
            if (c < '0' || c > '9') return false;
        key = s;
        return true;
    }
}
