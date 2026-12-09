using System.Text.Json.Nodes;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Input;
using XingYuan.Core.Replay;
using XingYuan.Core.Tasks;

namespace XingYuan.Worker.Modules;

/// <summary>
/// 回放任务图：每个动作等“回放进度追上它记录的帧序号”再执行，顺序与帧序都被还原。
///
/// 它和另外三个自测图的区别是：<see cref="Core.Ipc.Methods.ReplayRun"/> 是用户可见命令，
/// 所以这个模块常驻注册（见 WorkerHost 的 RegisterTaskModules），不是只在 --selftest 下才存在。
/// 因此它住在 Modules 而不是 Selftest：目录名要说明“这是产品代码，不是测试脚本体”。
/// </summary>
internal sealed class ReplayModule : ITaskModule
{
    public string Id => "replay";

    public string Name => "回放：重演录制动作";

    public TaskCategory Category => TaskCategory.Utility;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        // 回放任务只对回放帧源成立：被别的场景误用时明确失败，
        // 而不是跑一个“什么也不做但报成功”的空图。
        if (ctx.Frames is not ReplayFrameSource source)
        {
            return new TaskGraph(Id, Name, Category,
                new ActionNode("replay.no-source", (_, _) => Task.FromResult(ActionResult.Fail("no-replay-source"))));
        }

        var actions = source.Actions;
        var nodes = new List<TaskNode>();
        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            var index = i;
            nodes.Add(new ActionNode($"replay.{index:000}", async (c, ct) =>
            {
                // 回放帧源按录制时间轴发帧：等它追到这条动作记录时的帧，再发动作
                var deadline = Clock.NowTicks() + Clock.MsToTicks(2000);
                while (source.PublishedIndex <= action.FrameSeq && Clock.NowTicks() < deadline)
                {
                    await Task.Delay(20, ct).ConfigureAwait(false);
                }

                if (c.InputLease is null) return ActionResult.Fail("no-input-lease");

                var backend = c.InputLease.Backend;
                switch (action.Kind)
                {
                    case ReplayActionKind.Move:
                        backend.MouseMove(action.A, action.B);
                        break;
                    case ReplayActionKind.ButtonDown:
                        backend.MouseDown((InputButton)action.A);
                        break;
                    case ReplayActionKind.ButtonUp:
                        backend.MouseUp((InputButton)action.A);
                        break;
                    case ReplayActionKind.KeyDown:
                        backend.KeyDown(action.A);
                        break;
                    case ReplayActionKind.KeyUp:
                        backend.KeyUp(action.A);
                        break;
                    case ReplayActionKind.Scroll:
                        backend.Scroll(action.A);
                        break;
                    default:
                        return ActionResult.Fail($"unknown-action:{action.Kind}");
                }

                return ActionResult.Success;
            }));
        }

        return new TaskGraph(Id, Name, Category, new SequenceNode("replay.root", nodes));
    }
}
