using System.Text.Json.Nodes;
using XingYuan.Core.Input;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

namespace XingYuan.Worker.Selftest;

/// <summary>
/// 回放自测用的固定动作任务：5 次点击落在固定的帧内像素上。
/// 它只用于“录制 → 回放”的端到端自测（点的是测试窗口，不碰游戏），
/// 也是 0-6 唯一能让动作序列可复现的最小脚本。
///
/// 注意：这个脚本故意绕过“前台守门”（测试窗口是置顶的，鼠标点的是指针下的窗口而不是焦点窗口），
/// 所以它只在自测开启时注册——用户手里的 exe 不该有“不守门就发真鼠标事件”的任务。
/// </summary>
internal sealed class DemoActionsModule : ITaskModule
{
    public string Id => "demo.actions";

    public string Name => "回放自测：固定点击序列";

    public TaskCategory Category => TaskCategory.Utility;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        var points = new[] { (320, 180), (100, 60), (540, 300), (320, 180), (60, 300) };
        var nodes = new List<TaskNode>();
        for (var i = 0; i < points.Length; i++)
        {
            var (px, py) = points[i];
            var index = i;
            nodes.Add(new ActionNode($"demo.click.{index}", async (c, ct) =>
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
                if (c.InputLease is null) return ActionResult.Fail("no-input-lease");

                using var frame = c.TryFrame();
                if (frame is null) return ActionResult.Fail("no-frame");
                var screen = Coordinates.FrameToScreen(frame.Lease.Meta.ClientRect, px, py);
                var backend = c.InputLease.Backend;
                backend.MouseMove((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
                Thread.Sleep(15);
                backend.MouseDown(InputButton.Left);
                Thread.Sleep(25);
                backend.MouseUp(InputButton.Left);
                return ActionResult.Success;
            }));
        }

        return new TaskGraph(Id, Name, Category, new SequenceNode("demo.root", nodes));
    }
}
