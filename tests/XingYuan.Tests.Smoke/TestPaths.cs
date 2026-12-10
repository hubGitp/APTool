using XingYuan.Core.Hosting;

// 集成场景与探针必须用「和 Worker 同一套」数据目录：Worker 用 --data 起在哪，这里就跟到哪。
// 默认仍是正式目录（老行为不变），但收口门禁改跑临时目录后就不再往用户的 runs.db 里写测试数据。
internal static class TestPaths
{
    internal static string DataDir { get; private set; } = DataDirectory.Official;

    internal static string RunsDir => Path.Combine(DataDir, "runs");

    internal static string DbPath => Path.Combine(DataDir, "runs.db");

    /// <summary>
    /// 解析 <c>--data=&lt;dir&gt;</c> 或 <c>--data &lt;dir&gt;</c>；两种写法都收，
    /// 因为 Worker 侧走的是「参数 + 值」，测试侧其它开关走的是 <c>--x=value</c>。
    /// </summary>
    internal static void UseDataArgument(string[] args)
    {
        var inline = args.FirstOrDefault(a => a.StartsWith("--data=", StringComparison.Ordinal));
        if (inline is not null)
        {
            DataDir = DataDirectory.Resolve(inline["--data=".Length..]);
            return;
        }

        var index = Array.IndexOf(args, "--data");
        if (index >= 0 && index + 1 < args.Length) DataDir = DataDirectory.Resolve(args[index + 1]);
    }
}
