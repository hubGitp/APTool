using System.Runtime.InteropServices;
using XingYuan.Core.Input;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// SendInput 前台后端：最可靠的一路输入。
/// 键盘走扫描码，鼠标走虚拟屏幕绝对坐标；两者都必须能通过 ReleaseAll 收口。
/// </summary>
internal sealed class SendInputBackend : IInputBackend
{
    private readonly HashSet<int> _heldKeys = new();
    private readonly HashSet<InputButton> _heldButtons = new();
    private readonly object _gate = new();

    public string Name => "SendInput";

    public InputCapabilities Capabilities =>
        InputCapabilities.KeyPress | InputCapabilities.AbsoluteMove | InputCapabilities.Click | InputCapabilities.Scroll;

    public void KeyDown(int virtualKey)
    {
        Win32.SendKey((ushort)virtualKey, up: false);
        lock (_gate) _heldKeys.Add(virtualKey);
    }

    public void KeyUp(int virtualKey)
    {
        Win32.SendKey((ushort)virtualKey, up: true);
        lock (_gate) _heldKeys.Remove(virtualKey);
    }

    public void MouseMove(int x, int y)
    {
        var vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        var vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        var vw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        var vh = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

        var nx = (int)Math.Round((x - vx) * 65535.0 / vw);
        var ny = (int)Math.Round((y - vy) * 65535.0 / vh);

        var input = new Win32.INPUT
        {
            type = Win32.INPUT_MOUSE,
            mi = new Win32.MOUSEINPUT
            {
                dx = nx,
                dy = ny,
                mouseData = 0,
                dwFlags = Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE,
                time = 0,
                dwExtraInfo = 0,
            },
        };

        Win32.SendInput(1, new[] { input }, Marshal.SizeOf<Win32.INPUT>());
    }

    public void MouseDown(InputButton button)
    {
        Win32.SendMouse(button switch
        {
            InputButton.Left => Win32.MOUSEEVENTF_LEFTDOWN,
            InputButton.Right => Win32.MOUSEEVENTF_RIGHTDOWN,
            _ => Win32.MOUSEEVENTF_MIDDLEDOWN,
        });
        lock (_gate) _heldButtons.Add(button);
    }

    public void MouseUp(InputButton button)
    {
        Win32.SendMouse(button switch
        {
            InputButton.Left => Win32.MOUSEEVENTF_LEFTUP,
            InputButton.Right => Win32.MOUSEEVENTF_RIGHTUP,
            _ => Win32.MOUSEEVENTF_MIDDLEUP,
        });
        lock (_gate) _heldButtons.Remove(button);
    }

    public void Scroll(int clicks)
    {
        var input = new Win32.INPUT
        {
            type = Win32.INPUT_MOUSE,
            mi = new Win32.MOUSEINPUT
            {
                dx = 0,
                dy = 0,
                mouseData = (uint)(clicks * 120),
                dwFlags = Win32.MOUSEEVENTF_WHEEL,
                time = 0,
                dwExtraInfo = 0,
            },
        };
        Win32.SendInput(1, new[] { input }, Marshal.SizeOf<Win32.INPUT>());
    }

    /// <summary>兜底释放：任务取消、Worker 退出、异常路径都必须走到这里，避免“按键卡住”。</summary>
    public void ReleaseAll()
    {
        int[] keys;
        InputButton[] buttons;
        lock (_gate)
        {
            keys = _heldKeys.ToArray();
            buttons = _heldButtons.ToArray();
            _heldKeys.Clear();
            _heldButtons.Clear();
        }

        foreach (var key in keys) Win32.SendKey((ushort)key, up: true);
        foreach (var button in buttons)
        {
            Win32.SendMouse(button switch
            {
                InputButton.Left => Win32.MOUSEEVENTF_LEFTUP,
                InputButton.Right => Win32.MOUSEEVENTF_RIGHTUP,
                _ => Win32.MOUSEEVENTF_MIDDLEUP,
            });
        }
    }

    public void Dispose() => ReleaseAll();
}
