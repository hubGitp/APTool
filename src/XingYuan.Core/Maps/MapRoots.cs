using XingYuan.Core.Hosting;

namespace XingYuan.Core.Maps;

/// <summary>
/// 地图产物根目录的解析规则：App 界面、徽标解法、传送与诊断包都走这一处，免得几处各写一遍、改了一处就悄悄分叉。
/// <list type="number">
/// <item>正式包只有一份地图：<c>&lt;安装根&gt;/worker/data/map</c>（App 自己在 <c>app/</c> 里，往上一级找；Worker 先发布，App 不再各带一份）；</item>
/// <item>开发态用程序目录下的 <c>data/map</c>；</item>
/// <item>选中的根目录里若有带清单的 <c>import/</c>，优先读它（那是 <c>--map-convert</c> 的真实产物）。</item>
/// </list>
/// </summary>
public static class MapRoots
{
    /// <summary>随包产物目录：<c>&lt;baseDirectory&gt;/data/map</c>（开发态，App 与 Worker 输出目录各有这一份）。</summary>
    public static string Default(string baseDirectory) => Path.Combine(baseDirectory, "data", "map");

    /// <summary>正式包的共用地图目录：<c>&lt;baseDirectory&gt;/worker/data/map</c>。</summary>
    public static string Worker(string baseDirectory) => Path.Combine(baseDirectory, "worker", "data", "map");

    /// <summary>本次真正在读的地图产物目录；界面、传送与诊断包必须用同一个结果。</summary>
    public static string Resolve(string baseDirectory)
    {
        var root = SharedOrLocal(baseDirectory);
        var imported = Path.Combine(root, "import");
        return File.Exists(Path.Combine(imported, MapImporter.ManifestFileName)) ? imported : root;
    }

    /// <summary>
    /// 共用地图目录优先：发布根（由 <see cref="InstallLayout.Root"/> 从程序目录往上一级认出来）下的
    /// <c>worker/data/map</c>；没有才退回程序目录的 <c>data/map</c>（开发态）。
    /// </summary>
    private static string SharedOrLocal(string baseDirectory)
    {
        var shared = Worker(InstallLayout.Root(baseDirectory));
        return Directory.Exists(shared) ? shared : Default(baseDirectory);
    }
}
