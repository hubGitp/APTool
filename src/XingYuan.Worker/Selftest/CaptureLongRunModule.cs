using System.Text.Json.Nodes;
using XingYuan.Core.Tasks;

namespace XingYuan.Worker.Selftest;

/// <summary>
/// 长跑取样任务：8 步 × 250ms，专门用来验收“Pause 后任务停在原步骤、Resume 能接上”。
/// 冒烟任务太快（0.1s），没法观察节点边界暂停。
/// </summary>
internal sealed class CaptureLongRunModule : ITaskModule
{
    public string Id => "capture.longrun";

    public string Name => "长跑取样";

    public TaskCategory Category => TaskCategory.Utility;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        // 自测钩子：让第 N 步稳定失败（1-3 的链失败策略与断点续跑需要一个确定的失败点，
        // 否则只能靠“偶发 no-frame”碰运气）。生产路径不传这个参数，行为一字不变。
        var failAt = int.TryParse(args?["failAtStep"]?.ToString(), out var parsed) ? parsed : -1;
        var nodes = new List<TaskNode>();
        for (var i = 0; i < 8; i++)
        {
            var index = i;
            nodes.Add(new ActionNode($"sample.{index}", async (_, ct) =>
            {
                using var frame = ctx.TryFrame();
                if (frame is null) return ActionResult.Fail("no-frame", needsRecovery: false);
                ctx.Log.Info($"longrun {index} {frame.Lease.Meta.Width}x{frame.Lease.Meta.Height}");
                if (index == failAt) return ActionResult.Fail($"selftest-fail:{index}", needsRecovery: false);
                await Task.Delay(250, ct).ConfigureAwait(false);
                return ActionResult.Success;
            }));
        }

        return new TaskGraph(Id, Name, Category, new SequenceNode("root", nodes));
    }
}
