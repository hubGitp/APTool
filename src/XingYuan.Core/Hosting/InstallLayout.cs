namespace XingYuan.Core.Hosting;

/// <summary>
/// 发布包的安装布局：一次安装的根目录下只有三个文件夹——<c>app\</c> 放界面、<c>worker\</c> 放采集服务、
/// <c>updater\</c> 放独立更新器，发布根里不再散落任何文件（<c>scripts\publish-selfcontained.ps1</c> 有门禁）。
/// 开发态 App 与 Worker 输出在同一个目录里，<see cref="Root"/> 直接把程序目录当根。
/// 「找兄弟组件」只走这里：几处各判一次，改了一处就会悄悄分叉。
/// </summary>
public static class InstallLayout
{
    /// <summary>界面目录名（发布根下的子目录）。</summary>
    public const string AppFolderName = "app";

    /// <summary>采集服务目录名（发布根下的子目录）。</summary>
    public const string WorkerFolderName = "worker";

    /// <summary>独立更新器目录名（发布根下的子目录）。</summary>
    public const string UpdaterFolderName = "updater";

    /// <summary>采集服务可执行文件名。</summary>
    public const string WorkerExeName = "XingYuan.Worker.exe";

    /// <summary>独立更新器可执行文件名。</summary>
    public const string UpdaterExeName = "XingYuan.Updater.exe";

    /// <summary>
    /// 安装根：程序目录的<b>上一级</b>同时有 <c>worker\XingYuan.Worker.exe</c> 与 <c>updater\</c> 时，
    /// 说明程序自己就在发布包的 <c>app\</c> 里，根是上一级；否则（开发态输出目录、旧版「App 在根目录」的包）
    /// 程序目录本身即根，原样返回。两种情况都只用相对程序目录的路径，不认任何机器绝对路径。
    /// </summary>
    public static string Root(string baseDirectory)
    {
        var here = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        var parent = Path.GetDirectoryName(here);
        if (!string.IsNullOrEmpty(parent)
            && File.Exists(Path.Combine(parent, WorkerFolderName, WorkerExeName))
            && Directory.Exists(Path.Combine(parent, UpdaterFolderName)))
        {
            return parent;
        }

        return here;
    }

    /// <summary>界面目录：<c>&lt;root&gt;\app</c>。</summary>
    public static string AppDir(string root) => Path.Combine(root, AppFolderName);

    /// <summary>采集服务目录：<c>&lt;root&gt;\worker</c>。</summary>
    public static string WorkerDir(string root) => Path.Combine(root, WorkerFolderName);

    /// <summary>采集服务可执行文件：<c>&lt;root&gt;\worker\XingYuan.Worker.exe</c>。</summary>
    public static string WorkerExe(string root) => Path.Combine(WorkerDir(root), WorkerExeName);

    /// <summary>独立更新器目录：<c>&lt;root&gt;\updater</c>。</summary>
    public static string UpdaterDir(string root) => Path.Combine(root, UpdaterFolderName);

    /// <summary>独立更新器可执行文件：<c>&lt;root&gt;\updater\XingYuan.Updater.exe</c>。</summary>
    public static string UpdaterExe(string root) => Path.Combine(UpdaterDir(root), UpdaterExeName);

    /// <summary>
    /// Worker 可执行文件的候选顺序：发布布局的 <c>&lt;root&gt;\worker\</c> → 程序目录下的 <c>worker\</c>
    /// （旧的「App 在根目录」布局）→ 程序目录同级（开发态）。只给路径，命不命中由调用方判断，
    /// 顺带能原样进错误文案。
    /// </summary>
    public static IReadOnlyList<string> WorkerCandidates(string baseDirectory)
    {
        var here = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        var list = new List<string>(3);
        Add(WorkerExe(Root(here)));
        Add(Path.Combine(here, WorkerFolderName, WorkerExeName));
        Add(Path.Combine(here, WorkerExeName));
        return list;

        void Add(string candidate)
        {
            foreach (var existing in list)
            {
                if (string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase)) return;
            }

            list.Add(candidate);
        }
    }
}
