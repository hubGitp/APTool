using XingYuan.Core;
using XingYuan.Core.Input;
using XingYuan.Core.Replay;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// <see cref="TaskLauncher"/> 的输入守门与兜底还原（1-3 拆文件：启动器本体只留状态字、
/// 所有权代次与线程收尾）。这两件事都依赖运行期的窗口句柄与几何快照，是同一份关注点，
/// 拆开以后「什么情况下会拦输入」一处可读。
/// </summary>
internal sealed partial class TaskLauncher
{
    /// <summary>
    /// 兜底还原（Stop / F10 收尾超时后调用）：把「谁装谁拆」没走完的两样收回——回放清空的前台守门、
    /// 残留的假输入后端。正常路径由回放/录制自己的 finally 完成，这里是第二道，不能省：
    /// 少了它，settled=false 之后新任务会在没有窗口校验的情况下发真输入。
    /// </summary>
    public void RestoreInputIfDirty()
    {
        _input.Preflight = PreflightInput;
        if (_input.Backend is not FakeInputBackend fake) return;
        if (_input.TryRestoreBackend(fake, _input.Original))
        {
            _log.Warn("stop 兜底：假后端已还原为真实后端");
            return;
        }

        // check-then-act 的失败分支：回放自己的 finally 可能已经抢先还原成功，那就不是问题。
        if (ReferenceEquals(_input.Backend, _input.Original)) return;

        _log.Error($"stop 兜底失败：当前输入后端是 {_input.Backend.Name}，需重启 Worker");
    }

    /// <summary>
    /// 输入守门：目标窗口还在前台、客户区几何没变才放行。
    /// 拦下时一律先把已按下的键抬起来——失焦后游戏还在收“W 按住”是最典型的一类 bug。
    /// </summary>
    private (bool Ok, string Reason) PreflightInput()
    {
        var frames = _switcher.Current;
        if (_gameHandle == 0 || !Win32.IsWindow(_gameHandle))
        {
            _input.ReleaseAllInputs();
            return (false, "window-gone");
        }

        if (!GameWindowFinder.IsForeground(_gameHandle))
        {
            _input.ReleaseAllInputs();
            return (false, "not-foreground");
        }

        if (!GameWindowFinder.TryGetClientRect(_gameHandle, out var rect) || rect != frames.ClientRect)
        {
            _input.ReleaseAllInputs();
            // 几何变化是“点击莫名偏了”的头号原因，但这条以前一句日志都不留，
            // 出事时只能靠猜。只在“变化”那一刻记一条（同一个矩形不会重复刷屏）。
            if (rect != _lastLoggedRect)
            {
                _log.Warn($"geometry changed: {_lastLoggedRect} → {rect}（按下全部抬起，输入被拦）");
                _lastLoggedRect = rect;
            }

            return (false, "geometry-changed");
        }

        return (true, "ok");
    }
}
