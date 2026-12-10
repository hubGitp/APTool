namespace XingYuan.Core.Maps;

/// <summary>
/// 地图产物根目录的解析规则：<c>data/map/import</c> 带清单时优先读它，否则用随包目录 <c>data/map</c>。
/// App 的界面与诊断包都走这一处，免得两处各写一遍、改了一处就悄悄分叉。
/// </summary>
public static class MapRoots
{
    /// <summary>随包产物目录：<c>&lt;baseDirectory&gt;/data/map</c>。</summary>
    public static string Default(string baseDirectory) => Path.Combine(baseDirectory, "data", "map");

    /// <summary>优先 import：那里有 <c>manifest.json</c> 就用它，否则用默认目录。</summary>
    public static string Resolve(string baseDirectory)
    {
        var root = Default(baseDirectory);
        var imported = Path.Combine(root, "import");
        return File.Exists(Path.Combine(imported, MapImporter.ManifestFileName)) ? imported : root;
    }
}
