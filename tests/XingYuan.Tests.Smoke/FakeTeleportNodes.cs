using XingYuan.Core.Maps;
using XingYuan.Core.Tasks;

/// <summary>传送点索引夹具：只按 id 命中；命中不到返回空节点（与真实包一致，不给“猜一个”的机会）。</summary>
internal sealed class FakeNodes(IReadOnlyList<MapTeleport> teleports) : ITeleportNodeSource
{
    public IReadOnlyList<MapTeleport> Teleports => teleports;

    public bool TryFind(string id, out MapTeleport node)
    {
        foreach (var teleport in teleports)
        {
            if (!string.Equals(teleport.Id, id, StringComparison.Ordinal)) continue;
            node = teleport;
            return true;
        }

        node = new MapTeleport(string.Empty, string.Empty, 0, 0);
        return false;
    }
}
