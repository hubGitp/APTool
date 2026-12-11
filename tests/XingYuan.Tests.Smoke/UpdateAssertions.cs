using System.Security.Cryptography;
using System.Text;
using XingYuan.Core.Shell;
using XingYuan.Core.Updates;

/// <summary>
/// C5：分发与桌面体验。三件事各一组：
/// 清单能不能用（坏数据必须被拒）、覆盖能不能滚回（失败后目录必须与更新前一致）、
/// 第二次打开能不能唤回（命名事件往返一次）。
/// 全部只在本机临时目录里跑，不依赖网络、不依赖外部目录。
/// </summary>
internal static class UpdateAssertions
{
    public static void Run(Action<bool, string> check)
    {
        ManifestRules(check);
        IncrementalPackage(check);
        PlanRules(check);
        ApplySuccess(check);
        ApplyRejectsBadPackage(check);
        ApplyRollback(check);
        ActivationRoundTrip(check);
    }

    private static void ManifestRules(Action<bool, string> check)
    {
        var good = ManifestJson(new[] { ("a.txt", "甲"), ("sub/b.txt", "乙乙") });
        check(UpdateManifest.TryParseJson(good, out var manifest, out _) && manifest is { Count: 2 },
            "分 合法清单可以解析并数出 2 个文件");
        check(manifest?.Version == "1.2.3", "分 清单版本号读得对");
        check(manifest?.Find("sub/b.txt") is { } hit && hit.Path == "sub/b.txt", "分 清单按路径找得到文件");
        check(manifest?.Find("没有这个.txt") is null, "分 清单找不到就返回空");

        check(!UpdateManifest.TryParseJson("", out _, out var empty) && empty.Contains("空", StringComparison.Ordinal),
            "分 空清单必须拒绝");
        check(!UpdateManifest.TryParseJson("{不是 JSON", out _, out var broken) && broken.Contains("JSON", StringComparison.Ordinal),
            "分 不是 JSON 必须拒绝");
        check(!UpdateManifest.TryParseJson("[]", out _, out var notObject) && notObject.Contains("对象", StringComparison.Ordinal),
            "分 根节点不是对象必须拒绝");

        check(!UpdateManifest.TryParseJson("""{ "version": "1.0", "files": [] }""", out _, out var noSchema) &&
              noSchema.Contains("schema", StringComparison.Ordinal), "分 缺 schema 必须拒绝");
        check(!UpdateManifest.TryParseJson("""{ "schema": 2, "version": "1.0", "files": [] }""", out _, out var newer) &&
              newer.Contains("更新的版本", StringComparison.Ordinal), "分 schema 太新必须拒绝");
        check(!UpdateManifest.TryParseJson("""{ "schema": 1, "files": [] }""", out _, out var noVersion) &&
              noVersion.Contains("版本号", StringComparison.Ordinal), "分 缺版本号必须拒绝");
        check(!UpdateManifest.TryParseJson("""{ "schema": 1, "version": "1.0" }""", out _, out var noFiles) &&
              noFiles.Contains("文件列表", StringComparison.Ordinal), "分 缺文件列表必须拒绝");
        check(!UpdateManifest.TryParseJson("""{ "schema": 1, "version": "1.0", "files": [] }""", out _, out var noneList) &&
              noneList.Contains("没有任何文件", StringComparison.Ordinal), "分 空文件列表必须拒绝");

        var badSha = """
        { "schema": 1, "version": "1.0", "files": [ { "path": "a.txt", "size": 1, "sha256": "abc" } ] }
        """;
        check(!UpdateManifest.TryParseJson(badSha, out _, out var shaReason) &&
              shaReason.Contains("校验值", StringComparison.Ordinal), "分 校验值不是 64 位十六进制必须拒绝");

        var escape = """
        { "schema": 1, "version": "1.0", "files": [ { "path": "../外头.exe", "size": 1,
          "sha256": "0000000000000000000000000000000000000000000000000000000000000000" } ] }
        """;
        check(!UpdateManifest.TryParseJson(escape, out _, out var unsafeReason) &&
              unsafeReason.Contains("不安全", StringComparison.Ordinal), "分 路径带 .. 上跳必须拒绝");

        var rooted = """
        { "schema": 1, "version": "1.0", "files": [ { "path": "C:/Windows/x.dll", "size": 1,
          "sha256": "0000000000000000000000000000000000000000000000000000000000000000" } ] }
        """;
        check(!UpdateManifest.TryParseJson(rooted, out _, out var rootedReason) &&
              rootedReason.Contains("不安全", StringComparison.Ordinal), "分 绝对路径必须拒绝");

        var dup = ManifestJson(new[] { ("a.txt", "甲"), ("a.txt", "甲") });
        check(!UpdateManifest.TryParseJson(dup, out _, out var dupReason) &&
              dupReason.Contains("重复", StringComparison.Ordinal), "分 同路径出现两次必须拒绝");

        check(UpdateManifest.IsSafeRelativePath("a/b.txt"), "分 普通相对路径放行");
        check(!UpdateManifest.IsSafeRelativePath("a/../b.txt"), "分 相对路径里夹 .. 不放行");
        check(!UpdateManifest.IsSafeRelativePath("/a.txt"), "分 以斜杠开头不放行");
        check(!UpdateManifest.IsSafeRelativePath(@"\\服务器\共享\a.txt"), "分 网络路径不放行");
        check(!UpdateManifest.IsSafeRelativePath("  "), "分 空白路径不放行");
        check(UpdateManifest.IsSha256(new string('a', 64)) && !UpdateManifest.IsSha256(new string('g', 64)),
            "分 64 位十六进制判断对");
    }

    private static void PlanRules(Action<bool, string> check)
    {
        var root = NewTempDir("plan");
        try
        {
            var target = Path.Combine(root, "目标");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "没变.txt"), "一样", Utf8);
            File.WriteAllText(Path.Combine(target, "变了.txt"), "旧内容", Utf8);

            var manifest = Parse(ManifestJson(new[]
            {
                ("没变.txt", "一样"),
                ("变了.txt", "新内容"),
                ("新来的.txt", "刚出现"),
            }));
            var plan = UpdateApplier.BuildPlan(manifest!, target);
            check(plan.SkipCount == 1 && plan.ReplaceCount == 1 && plan.AddCount == 1,
                "分 增量计划：一份不变、一份覆盖、一份新增");
            check(plan.PendingCount == 2 && !plan.IsCurrent, "分 增量计划只算真正要动的文件");
            var keep = plan.Items.First(item => item.Path == "没变.txt");
            check(keep.Action == UpdateAction.Skip && keep.LocalSha256 == keep.NewSha256,
                "分 哈希一致的文件标记为跳过");
            var replace = plan.Items.First(item => item.Path == "变了.txt");
            check(replace.Action == UpdateAction.Replace && replace.LocalSha256 is { Length: 64 },
                "分 哈希不一致的文件标记为覆盖并记下本地哈希");
            var add = plan.Items.First(item => item.Path == "新来的.txt");
            check(add.Action == UpdateAction.Add && add.LocalSha256 is null, "分 本地没有的文件标记为新增");
        }
        finally
        {
            Cleanup(root);
        }
    }

    /// <summary>
    /// 增量包口径：只带「哈希变了」与「本地还没有」的文件。暂存里没有那些没变化的文件，
    /// 覆盖同样要走得完——这是发布侧 publish-delta.ps1 与 App 侧暂存共同依赖的约定。
    /// </summary>
    private static void IncrementalPackage(Action<bool, string> check)
    {
        var root = NewTempDir("incremental");
        try
        {
            var target = Path.Combine(root, "目标");
            var staging = Path.Combine(root, "更新包");
            var emptyStaging = Path.Combine(root, "空更新包");
            var backup = Path.Combine(root, "更新备份");
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(emptyStaging);
            File.WriteAllText(Path.Combine(target, "没变.txt"), "一样", Utf8);
            File.WriteAllText(Path.Combine(target, "变了.txt"), "旧内容", Utf8);

            var manifest = Parse(ManifestJson(new[]
            {
                ("没变.txt", "一样"),
                ("变了.txt", "新内容"),
                ("子目录/新来的.txt", "刚出现"),
            }));
            if (manifest is null)
            {
                check(false, "分 增量包用例的清单没解析出来");
                return;
            }

            var pending = UpdateApplier.PendingFiles(manifest, target);
            check(pending.Count == 2, $"分 增量包只取要动的文件（{pending.Count} 个）");
            check(pending.All(file => file.Path != "没变.txt"), "分 哈希一致的文件不进增量包");
            check(pending.Any(file => file.Path == "变了.txt") &&
                  pending.Any(file => file.Path == "子目录/新来的.txt"),
                "分 增量包同时带覆盖与新增两类文件");

            // 只带了新增那份、漏掉覆盖那份：必须拒绝，不能做成半套更新。
            var half = Path.Combine(root, "半套");
            Stage(half, ("子目录/新来的.txt", "刚出现"));
            var halfApplied = UpdateApplier.TryApply(manifest, target, half, backup, out _, out var halfReason);
            check(!halfApplied && halfReason.Contains("缺少", StringComparison.Ordinal),
                "分 增量包漏文件时拒绝覆盖并说明缺哪个");
            check(File.ReadAllText(Path.Combine(target, "变了.txt")) == "旧内容", "分 漏文件被拒后目标文件没动");

            // 真正的增量包：暂存里只有变化的两份，没变的那份根本不打包。
            Stage(staging, ("变了.txt", "新内容"), ("子目录/新来的.txt", "刚出现"));
            var applied = UpdateApplier.TryApply(manifest, target, staging, backup, out var result, out var reason);
            check(applied, $"分 只带变化文件的增量包也能更新（{reason}）");
            check(result is { Written: 2, Skipped: 1 }, "分 增量更新写 2 个、跳 1 个");
            check(UpdateApplier.TryVerify(manifest, target, out var verifyReason),
                $"分 增量更新后本地与清单完全一致（{verifyReason}）");

            // 全都对上了之后增量包是空的，而且不会去动任何文件。
            check(UpdateApplier.PendingFiles(manifest, target).Count == 0, "分 已是最新时增量包为空");
            var again = UpdateApplier.TryApply(manifest, target, emptyStaging, backup, out var unchanged, out _);
            check(again && unchanged is { Written: 0 } && unchanged.Message.Contains("最新", StringComparison.Ordinal),
                "分 暂存是空的也不报错，明说已是最新版本");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static void ApplySuccess(Action<bool, string> check)
    {
        var root = NewTempDir("apply");
        try
        {
            var target = Path.Combine(root, "目标");
            var staging = Path.Combine(root, "更新包");
            var backup = Path.Combine(root, "更新备份");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "没变.txt"), "一样", Utf8);
            File.WriteAllText(Path.Combine(target, "变了.txt"), "旧内容", Utf8);

            var manifest = Parse(ManifestJson(new[]
            {
                ("没变.txt", "一样"),
                ("变了.txt", "新内容"),
                ("子目录/新来的.txt", "刚出现"),
            }));
            Stage(staging, ("变了.txt", "新内容"), ("子目录/新来的.txt", "刚出现"));

            var applied = UpdateApplier.TryApply(manifest!, target, staging, backup, out var result, out var reason);
            check(applied, $"分 覆盖成功（{reason}）");
            check(result is { Ok: true, Written: 2, Skipped: 1 }, "分 覆盖结果：写 2 个、跳 1 个");
            check(File.ReadAllText(Path.Combine(target, "变了.txt")) == "新内容", "分 覆盖后目标文件内容已换新");
            check(File.ReadAllText(Path.Combine(target, "子目录", "新来的.txt")) == "刚出现", "分 新增文件落到了子目录里");
            check(File.ReadAllText(Path.Combine(target, "没变.txt")) == "一样", "分 跳过的文件没被动过");
            check(result?.BackupDir is { } dir && File.Exists(Path.Combine(dir, "变了.txt")) &&
                  File.ReadAllText(Path.Combine(dir, "变了.txt")) == "旧内容", "分 覆盖前的旧内容留在备份目录里");
            check(UpdateApplier.TryVerify(manifest!, target, out var verifyReason),
                $"分 覆盖后复核清单全部对得上（{verifyReason}）");
            check(result?.Message.Contains("已更新", StringComparison.Ordinal) == true, "分 成功结果用中文说明改了哪些");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static void ApplyRejectsBadPackage(Action<bool, string> check)
    {
        var root = NewTempDir("badpack");
        try
        {
            var target = Path.Combine(root, "目标");
            var staging = Path.Combine(root, "更新包");
            var backup = Path.Combine(root, "更新备份");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "变了.txt"), "旧内容", Utf8);

            var manifest = Parse(ManifestJson(new[] { ("变了.txt", "新内容"), ("新来的.txt", "刚出现") }));
            // 更新包里的文件内容与清单不符：一个文件都不许覆盖。
            Stage(staging, ("变了.txt", "被改过"), ("新来的.txt", "刚出现"));

            var applied = UpdateApplier.TryApply(manifest!, target, staging, backup, out var result, out var reason);
            check(!applied && result is null, "分 更新包校验值不对时拒绝覆盖");
            check(reason.Contains("校验值", StringComparison.Ordinal), "分 校验失败原因说明是校验值");
            check(File.ReadAllText(Path.Combine(target, "变了.txt")) == "旧内容", "分 拒绝覆盖后目标文件还是旧的");
            check(!File.Exists(Path.Combine(target, "新来的.txt")), "分 拒绝覆盖后没有半截新增文件");

            // 大小对不上（内容也不同）时要先报大小，别让人以为是下载坏了。
            var staging2 = Path.Combine(root, "更新包2");
            Stage(staging2, ("变了.txt", "被人改过"), ("新来的.txt", "刚出现"));
            var applied2 = UpdateApplier.TryApply(manifest!, target, staging2, backup, out _, out var sizeReason);
            check(!applied2 && sizeReason.Contains("大小", StringComparison.Ordinal), "分 大小与清单不符时单独说明");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static void ApplyRollback(Action<bool, string> check)
    {
        var root = NewTempDir("rollback");
        string? locked = null;
        try
        {
            var target = Path.Combine(root, "目标");
            var staging = Path.Combine(root, "更新包");
            var backup = Path.Combine(root, "更新备份");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "先写.txt"), "老内容", Utf8);
            locked = Path.Combine(target, "锁住.txt");
            File.WriteAllText(locked, "老内容", Utf8);
            File.SetAttributes(locked, FileAttributes.ReadOnly);

            // 顺序：先成功写入一个，再撞上只读文件——这样才验证得到「已经写下去的要回滚」。
            var manifest = Parse(ManifestJson(new[] { ("先写.txt", "新内容"), ("锁住.txt", "新内容") }));
            Stage(staging, ("先写.txt", "新内容"), ("锁住.txt", "新内容"));

            var applied = UpdateApplier.TryApply(manifest!, target, staging, backup, out var result, out var reason);
            check(!applied && result is null, "分 撞上只读文件时整批失败");
            check(reason.Contains("已回滚", StringComparison.Ordinal), "分 失败原因里说明已经回滚");
            check(File.ReadAllText(Path.Combine(target, "先写.txt")) == "老内容",
                "分 回滚后已写下去的文件恢复成更新前的内容");
            check(File.ReadAllText(locked) == "老内容", "分 回滚后只读文件保持原样");
            check(!UpdateApplier.TryVerify(manifest!, target, out _), "分 回滚后复核应当不通过（目录还是旧的）");
        }
        finally
        {
            if (locked is not null && File.Exists(locked)) File.SetAttributes(locked, FileAttributes.Normal);
            Cleanup(root);
        }
    }

    private static void ActivationRoundTrip(Action<bool, string> check)
    {
        var user = "冒烟" + Guid.NewGuid().ToString("N")[..8];
        check(AppActivation.NameFor(user).EndsWith(user, StringComparison.Ordinal), "分 唤回通道按用户名区分");
        check(!AppActivation.TrySignalExisting(user), "分 没人开着的通道敲不动");

        var channel = AppActivation.TryOpen(user, out var openReason);
        check(channel is not null, $"分 第一个实例能开唤回通道（{openReason}）");
        try
        {
            check(AppActivation.TrySignalExisting(user), "分 第二个实例能敲到已开着的通道");
            check(channel!.TryWait(TimeSpan.FromSeconds(5)), "分 第一个实例收得到唤回信号");
            check(!channel.TryWait(TimeSpan.FromMilliseconds(50)), "分 唤回信号只算一次，不会一直亮着");

            // P2-05：普通超时只是这一轮没人敲，不能当成“该收线了”——以前超时与停止分不开，
            // 首次空闲超过 500 毫秒监听线程就自己退了，之后双击图标再也不唤回。
            check(channel!.Wait(50) == XingYuan.Core.Shell.ActivationWait.Timeout, "分 空闲超时不算停止，监听线程继续等");
            check(AppActivation.TrySignalExisting(user), "分 超时过后再敲仍然敲得到");
            check(channel.Wait(5000) == XingYuan.Core.Shell.ActivationWait.Signaled, "分 连续唤回：超时之后仍收得到信号");
            channel.Signal();
            check(channel.TryWait(TimeSpan.FromSeconds(5)), "分 自己也可以直接通知自己");
            channel.Stop();
            check(channel.Wait(50) == XingYuan.Core.Shell.ActivationWait.Stopped, "分 明确停止后立刻醒来，不等下一次超时");
            check(channel.IsStopped && !channel.TryWait(TimeSpan.FromMilliseconds(50)), "分 停止后不再收信号");
        }
        finally
        {
            channel?.Dispose();
        }

        check(!AppActivation.TrySignalExisting(user), "分 通道释放后敲不动了");
    }

    private static readonly UTF8Encoding Utf8 = new(false);

    private static UpdateManifest? Parse(string json) =>
        UpdateManifest.TryParseJson(json, out var manifest, out _) ? manifest : null;

    private static string ManifestJson(IReadOnlyList<(string Path, string Content)> files,
        string version = "1.2.3", string rootUrl = "")
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"schema\": 1,\n  \"version\": \"").Append(version).Append("\",\n");
        if (rootUrl.Length > 0) sb.Append("  \"rootUrl\": \"").Append(rootUrl).Append("\",\n");
        sb.Append("  \"files\": [\n");
        for (var i = 0; i < files.Count; i++)
        {
            var size = Utf8.GetByteCount(files[i].Content);
            sb.Append("    { \"path\": \"").Append(files[i].Path).Append("\", \"size\": ").Append(size)
                .Append(", \"sha256\": \"").Append(Hash(files[i].Content)).Append("\" }")
                .Append(i == files.Count - 1 ? "\n" : ",\n");
        }

        sb.Append("  ]\n}");
        return sb.ToString();
    }

    private static string Hash(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(content)));

    private static void Stage(string stagingDir, params (string Path, string Content)[] files)
    {
        foreach (var file in files)
        {
            var path = UpdateApplier.ToLocalPath(stagingDir, file.Path);
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            File.WriteAllText(path, file.Content, Utf8);
        }
    }

    private static string NewTempDir(string tag)
    {
        var path = Path.Combine(Path.GetTempPath(), $"xy-c5-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Cleanup(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(root, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时目录清不掉不影响断言结论。
        }
    }
}
