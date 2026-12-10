using XingYuan.Core.Frames;
using XingYuan.Core.Maps;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>一次传送运行的结果。台账、IPC 回复与断言都读它，字段名即协议。</summary>
public sealed record TeleportReport(
    bool Ok,
    string Reason,
    TeleportStage Stage,
    int Pans,
    int Scans,
    int Confirms,
    int Icons,
    double ResidualMeters,
    double ArrivalMeters,
    bool ArrivalVerified,
    IReadOnlyList<string> Steps)
{
    public string StageName => TeleportStageName.Of(Stage);
}

/// <summary>节点来源：包里的传送点（世界坐标）。真实实现吃 <see cref="MapPackage"/>，测试用合成表。</summary>
public interface ITeleportNodeSource
{
    IReadOnlyList<MapTeleport> Teleports { get; }

    bool TryFind(string id, out MapTeleport node);
}

/// <summary><see cref="MapPackage"/> 的适配：按 id 精确查（<c>node-invalid:&lt;id&gt;</c> 的判据就是“查不到”）。</summary>
public sealed class MapPackageNodeSource(MapPackage package) : ITeleportNodeSource
{
    public IReadOnlyList<MapTeleport> Teleports => package.Teleports;

    public bool TryFind(string id, out MapTeleport node)
    {
        var found = package.FindTeleport(id);
        node = found ?? new MapTeleport(string.Empty, string.Empty, 0, 0);
        return found is not null;
    }
}

/// <summary>
/// 任务与外部世界的唯一接缝：帧、场景、输入、坐标、台账、等待。Core 里不出现任何真实 IO，
/// 于是整条流程（含超时、拖拽、确认、到达校验）都能在断言里确定性地跑。
/// </summary>
public interface ITeleportSurface
{
    /// <summary>取最新一帧；返回 false 时 <paramref name="lease"/> 无意义（绝不回放旧帧）。</summary>
    bool TryGetFrame(out FrameLease lease, out long nowTicks);

    SceneId Scene { get; }

    bool Stable { get; }

    bool ClickFramePixel(FrameMeta expected, double px, double py);

    bool DragFramePixel(FrameMeta expected, double x1, double y1, double x2, double y2, int steps, int stepDelayMs);

    bool KeyPress(int virtualKey);

    bool TryPosition(out PositionSnapshot snapshot);

    void Record(string step, string? detail);

    void Wait(int milliseconds);
}
