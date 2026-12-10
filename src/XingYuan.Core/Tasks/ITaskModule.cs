using System.Text.Json.Nodes;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 一个可以被 <c>StartTask</c> 按 id 拉起来的任务。
///
/// 为什么要有它：以前“新增一个业务任务”必须改 Worker 宿主里的 <c>taskId switch</c>，
/// 而那个 switch 的 default 会静默落回采集冒烟任务——任务名拼错也会报成功。
/// 现在任务自己带上 id 和建图逻辑，宿主只按注册表查表。
///
/// 注册是显式的（Worker 里一行 <c>Add()</c>），不做反射扫描：AOT/裁剪友好，
/// 而且“有哪些任务”在一处可读，排查“我的任务为什么没注册”不用翻程序集。
/// </summary>
public interface ITaskModule
{
    /// <summary>命令里的 taskId，同时也是台账 run.task 记的名字；必须与 <see cref="TaskGraph.Id"/> 一致。</summary>
    string Id { get; }

    /// <summary>给人看的名字（日志/后续 UI 用）。</summary>
    string Name { get; }

    TaskCategory Category { get; }

    /// <summary>
    /// 建任务图。<paramref name="ctx"/> 已经绑定本次运行的采集/输入/台账，节点在运行期才用它，
    /// 因此建图本身不做任何 IO；<paramref name="args"/> 是 StartTask 的原始参数（业务任务在这里读自己的配置）。
    /// </summary>
    TaskGraph Build(TaskContext ctx, JsonNode? args);

    /// <summary>
    /// 续跑口径：默认 <see cref="ResumePolicy.FromStart"/>（“没声明”，带 resumeFrom 仍可续）。
    /// 实时动作覆写成 <see cref="ResumePolicy.NotResumable"/>：建图时的 <see cref="TaskOptions.Resume"/>
    /// 与可续列表的过滤都读这一个值，声明只写一次，不会两处跑偏。
    /// </summary>
    ResumePolicy Resume => ResumePolicy.FromStart;
}
