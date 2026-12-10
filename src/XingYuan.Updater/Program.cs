using XingYuan.Core.Updates;

// 独立更新器：App 自己既不能覆盖自己的文件，也没法在退出后继续干活，所以“覆盖/回滚”这段
// 交给这里。参数解析、等进程退出、安装范围内的更新互斥、结果文件全在
// XingYuan.Core.Updates.UpdateRunner 里，App 与冒烟用的是同一个实现。

if (!UpdateRunner.TryParse(args, out var options, out var reason) || options is null)
{
    Console.Error.WriteLine($"error: {reason}");
    Console.Error.WriteLine("用法: XingYuan.Updater --install <安装目录> --staging <暂存目录> --manifest <清单> " +
                            "--result <结果文件> [--backup <备份目录>] [--wait <pid>]... [--timeout <秒>]");
    return 2;
}

Console.WriteLine($"更新器启动：安装目录 {options.InstallDir}，等 {options.WaitProcessIds.Count} 个进程退出");
var code = UpdateRunner.Run(options, Console.WriteLine);
Console.WriteLine($"更新器结束：退出码 {code}");
return code;
