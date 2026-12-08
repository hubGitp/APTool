namespace XingYuan.Core.Windowing;

/// <summary>
/// 游戏窗口的统一身份描述，供地图/定位接入前使用。包含窗口句柄、进程、标题、
/// 客户区尺寸（物理像素）、DPI 与客户区在屏幕坐标系的原点。
/// 后续接 Locator 时统一以此坐标系换算，避免整体偏移。
/// </summary>
public sealed record GameWindowInfo(
    nint Hwnd,
    uint ProcessId,
    string ProcessName,
    string Title,
    int ClientWidth,
    int ClientHeight,
    int Dpi,
    int ClientScreenX,
    int ClientScreenY)
{
    /// <summary>是否真的识别到一个可用的游戏窗口。</summary>
    public bool IsDetected => Hwnd != 0 && !string.IsNullOrEmpty(ProcessName);

    /// <summary>DPI 缩放系数（96 为 100%）。DPI 异常时按 1 处理。</summary>
    public double DpiScale => Dpi <= 0 ? 1.0 : Dpi / 96.0;

    /// <summary>客户区换算到逻辑像素（DIP）后的宽度。</summary>
    public int ScaledWidth => (int)Math.Round(ClientWidth / DpiScale);

    /// <summary>客户区换算到逻辑像素（DIP）后的高度。</summary>
    public int ScaledHeight => (int)Math.Round(ClientHeight / DpiScale);

    /// <summary>客户区在屏幕坐标系的矩形（Left, Top, Right, Bottom）。</summary>
    public (int Left, int Top, int Right, int Bottom) ClientScreenRect =>
        (ClientScreenX, ClientScreenY, ClientScreenX + ClientWidth, ClientScreenY + ClientHeight);
}
