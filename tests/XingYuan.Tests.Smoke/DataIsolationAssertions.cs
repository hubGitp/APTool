using XingYuan.Core.Hosting;

// 1-10：数据目录隔离。三条都是「看不见就会踩」的东西：
// ① --data 不生效 → 集成场景继续往用户的 runs.db 里写测试数据；
// ② Mutex 不跟数据目录走 → 测试 Worker 被正式实例挡住（退出码 2），
//    要跑一次门禁就得先停掉用户正在用的 Worker；
// ③ 会写库的工具没有护栏 → 一次手滑把上千份历史台账改写。
internal static class DataIsolationAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        var official = DataDirectory.Official;
        var user = Environment.UserName;

        check(DataDirectory.Resolve(null) == official, $"[data] 未传 --data 时仍是正式目录（{official}）");
        check(DataDirectory.Resolve("   ") == official, "[data] --data 是空白时回落正式目录，而不是抛异常");

        var temp = Path.Combine(Path.GetTempPath(), "xy-data-iso");
        var resolved = DataDirectory.Resolve(temp);
        check(Path.IsPathFullyQualified(resolved) && resolved != official,
            $"[data] --data 解析成绝对路径（{resolved}）");
        check(!DataDirectory.IsOfficial(resolved), "[data] 自定义目录不算正式目录");

        // Mutex：正式目录必须沿用老名字，自定义目录必须彼此可分，否则两个实例会互踢。
        var officialMutex = $@"Local\XingYuan.Worker.{user}";
        check(DataDirectory.MutexName(official, user) == officialMutex,
            "[data] 正式目录沿用历史 Mutex 名（升级不改行为）");
        var tempMutex = DataDirectory.MutexName(temp, user);
        check(tempMutex.StartsWith(officialMutex + ".", StringComparison.Ordinal) && tempMutex != officialMutex,
            $"[data] 自定义目录的 Mutex 名带路径指纹（{tempMutex}）");
        check(DataDirectory.MutexName(temp + "\\", user) == tempMutex,
            "[data] 同一目录的不同写法得到同一个 Mutex（尾分隔符不敏感）");
        check(DataDirectory.MutexName(temp + "x", user) != tempMutex,
            "[data] 不同目录不会互相顶掉");

        check(DataDirectory.IsOfficial(official.ToUpperInvariant()), "[data] 正式目录判定不区分大小写");
        check(DataDirectory.IsUnderProductRoot(official) && !DataDirectory.IsUnderProductRoot(temp),
            "[data] 「产品根目录下」判定只覆盖正式位置");

        // 管道名：NamedPipeServerStream 允许多实例同名共存，只挡 Mutex 不够——
        // 否则两个实例会抢同一个管道，客户端连到谁由系统决定（App 的 StartTask 可能落到临时库的实例上）。
        var basePipe = XingYuan.Core.Ipc.Protocol.PipeName(user, "token");
        check(DataDirectory.ScopedPipeName(basePipe, official) == basePipe,
            "[data] 正式目录的管道名保持不变（App 照旧连得上）");
        check(DataDirectory.ScopedPipeName(basePipe, temp) != basePipe
              && DataDirectory.ScopedPipeName(basePipe, temp) != DataDirectory.ScopedPipeName(basePipe, temp + "x"),
            "[data] 自定义目录的管道名彼此可分（不与正式/其它实例抢同一管道）");

        check(RunStoreAssertions.BenchImport(DataDirectory.ProductRoot) == 2,
            "[guard] --bench-import 指向正式数据目录一律拒绝（返回 2）");
    }
}
