using System.Text.Json.Nodes;
using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

namespace XingYuan.Worker.Modules;

/// <summary>
/// Phase 0 的验收任务：确认能拿到新鲜帧、画布尺寸合理、帧不黑。
///
/// 它只验帧、不发输入，是产品功能（App 的「冒烟」按钮就用它），所以常驻注册，
/// 住在 Modules 而不是 Selftest。
/// </summary>
internal sealed class CaptureSmokeModule : ITaskModule
{
    public string Id => "capture.smoke";

    public string Name => "采集与帧健康检查";

    public TaskCategory Category => TaskCategory.Utility;

    public TaskGraph Build(TaskContext ctx, JsonNode? args) => new(
        Id,
        Name,
        Category,
        new SequenceNode("root", new TaskNode[]
        {
            new ActionNode("wait.frame", async (_, ct) =>
            {
                var deadline = Environment.TickCount64 + 3000;
                while (Environment.TickCount64 < deadline)
                {
                    using var frame = ctx.TryFrame();
                    if (frame is not null)
                    {
                        if (!FrameHealth.IsUsable(frame, out var whyInitial))
                        {
                            ctx.Log.Warn($"frame unusable: {whyInitial}");
                        }
                        else
                        {
                            ctx.Log.Info($"frame ok {frame.Lease.Meta.Width}x{frame.Lease.Meta.Height} seq={frame.Sequence}");
                            return ActionResult.Success;
                        }
                    }

                    await Task.Delay(100, ct).ConfigureAwait(false);
                }

                return ActionResult.Fail("no-usable-frame-in-3s", needsRecovery: true);
            }, MaxAttempts: 1),
            new ActionNode("capture.stats", (_, _) =>
            {
                var stats = ctx.Frames.Snapshot();
                ctx.Log.Info($"capture {stats.Mode} fps={stats.Fps:F1} total={stats.TotalFrames} dropped={stats.DroppedFrames}");
                return Task.FromResult(ActionResult.Success);
            }),
        }));
}
