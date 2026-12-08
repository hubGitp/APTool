namespace XingYuan.Core;

/// <summary>
/// 二维向量，导航、投影、纯追踪都用它。全部 double，避免像素换算时反复取整。
/// </summary>
public readonly record struct Vec2(double X, double Y)
{
    public static readonly Vec2 Zero = new(0, 0);
    public static readonly Vec2 UnitX = new(1, 0);
    public static readonly Vec2 UnitY = new(0, 1);

    public double Length => Math.Sqrt(X * X + Y * Y);
    public double LengthSquared => X * X + Y * Y;

    public Vec2 Normalized()
    {
        var len = Length;
        return len < 1e-9 ? Zero : new Vec2(X / len, Y / len);
    }

    public Vec2 Perpendicular() => new(-Y, X);

    public static Vec2 operator +(Vec2 a, Vec2 b) => new(a.X + b.X, a.Y + b.Y);
    public static Vec2 operator -(Vec2 a, Vec2 b) => new(a.X - b.X, a.Y - b.Y);
    public static Vec2 operator -(Vec2 a) => new(-a.X, -a.Y);
    public static Vec2 operator *(Vec2 a, double k) => new(a.X * k, a.Y * k);
    public static Vec2 operator *(double k, Vec2 a) => new(a.X * k, a.Y * k);

    public static double Dot(Vec2 a, Vec2 b) => a.X * b.X + a.Y * b.Y;
    public static double Cross(Vec2 a, Vec2 b) => a.X * b.Y - a.Y * b.X;
    public static double Distance(Vec2 a, Vec2 b) => (a - b).Length;
}

/// <summary>
/// 整数矩形（左上角 + 宽高），ROI、客户区、窗口几何都用它。
/// </summary>
public readonly record struct RectI(int X, int Y, int Width, int Height)
{
    public static readonly RectI Empty = new(0, 0, 0, 0);

    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public Vec2 Center => new(X + Width / 2.0, Y + Height / 2.0);

    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;

    public RectI Offset(int dx, int dy) => new(X + dx, Y + dy, Width, Height);

    public RectI Inflate(int dx, int dy) => new(X - dx, Y - dy, Width + dx * 2, Height + dy * 2);

    public RectI Intersect(RectI other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        return right <= left || bottom <= top ? Empty : new RectI(left, top, right - left, bottom - top);
    }

    /// <summary>按比例缩放（分辨率归一化时用）。</summary>
    public RectI Scale(double factor) =>
        new((int)Math.Round(X * factor), (int)Math.Round(Y * factor),
            (int)Math.Round(Width * factor), (int)Math.Round(Height * factor));

    public override string ToString() => $"[{X},{Y} {Width}x{Height}]";
}
