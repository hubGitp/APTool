using System.Text.Json.Nodes;
using XingYuan.Core.Hosting;
using XingYuan.Core.Ipc;

/// <summary>
/// p3-6 断言集：档案注册表、切换状态机、会话身份、能力判据、跨档案隔离。
/// <para>
/// 每条断言只验一个契约点，失败行直接写结论，所以失败列表可以当清单读。
/// </para>
/// </summary>
internal static class AccountAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        Registry(check);
        RegistryRefusals(check);
        Session(check);
        Identity(check);
        Capability(check);
        Isolation(check);
    }

    /// <summary>注册表：默认升级不搬库、创建/改名/换服区/绑定往返。</summary>
    private static void Registry(Action<bool, string> check)
    {
        var root = AccountFixtures.NewRoot();
        try
        {
            AccountFixtures.InRoot(root, () =>
            {
                var state = AccountRegistry.Load(root);
                check(state.Profiles.Count == 1, "注册表：空目录只有一个默认档案");
                check(state.Profiles[0].IsDefault, "注册表：唯一档案就是默认档案");
                check(state.Profiles[0].RegionId == AccountRegistry.DefaultRegionId, "注册表：默认服区是 asia");
                check(state.ReadOnlyReason is null, "注册表：空目录可写");
                check(!File.Exists(AccountRegistry.PathFor(root)), "注册表：只读加载不落盘（升级不搬库、不建文件）");

                var defaultScope = AccountFixtures.DefaultScope();
                check(
                    string.Equals(AccountPaths.Root(defaultScope), AccountPaths.Official, StringComparison.OrdinalIgnoreCase),
                    "注册表：默认档案根目录＝原数据目录");
                check(
                    AccountPaths.BusinessDirectory(defaultScope)
                        .EndsWith(Path.Combine("business", "asia"), StringComparison.OrdinalIgnoreCase),
                    "注册表：默认业务目录落在 business/asia");

                var created = AccountRegistry.Create(state, "  主号  ");
                check(!created.IsDefault, "创建：新档案不是默认档案");
                check(created.Label == "主号", "创建：标签去掉首尾空白");
                check(created.Generation == 0, "创建：初始代次为 0");
                check(File.Exists(AccountRegistry.PathFor(root)), "创建：profiles.json 落盘");

                var reloaded = AccountRegistry.Load(root);
                check(reloaded.Profiles.Count == 2, "创建：重载后是两个档案");
                check(reloaded.Profiles[0].IsDefault, "创建：默认档案仍排第一");
                check(reloaded.Find(created.AccountId)?.Label == "主号", "创建：标签原样读回");
                check(reloaded.ReadOnlyReason is null, "创建：重载仍可写");

                var twin = AccountRegistry.Create(reloaded, "主号");
                check(twin.AccountId != created.AccountId, "隔离：同名标签生成不同档案 ID");
                var twinRoot = AccountPaths.Root(twin.Scope);
                var firstRoot = AccountPaths.Root(created.Scope);
                check(!string.Equals(twinRoot, firstRoot, StringComparison.OrdinalIgnoreCase), "隔离：同名档案不串目录");
                check(twinRoot.StartsWith(AccountPaths.AccountsRoot, StringComparison.OrdinalIgnoreCase),
                    "隔离：非默认档案目录在 accounts/ 下");
                check(!string.Equals(firstRoot, twinRoot, StringComparison.OrdinalIgnoreCase)
                      && !string.Equals(firstRoot, AccountPaths.Official, StringComparison.OrdinalIgnoreCase),
                    "隔离：非默认档案不用默认数据目录");

                var third = AccountRegistry.Load(root);
                var renamed = AccountRegistry.Rename(third, created.AccountId, "小号");
                check(renamed.Label == "小号", "改名：标签已更新");
                check(renamed.Generation == created.Generation, "改名：代次不变");
                check(renamed.UpdatedAt >= renamed.CreatedAt, "改名：更新时间不早于创建时间");

                var moved = AccountRegistry.SetRegion(AccountRegistry.Load(root), created.AccountId, "eu");
                check(moved.RegionId == "eu", "换服区：服区已更新");
                check(moved.Generation == created.Generation + 1, "换服区：代次 +1（旧回包作废）");
                check(
                    AccountPaths.BusinessDirectory(moved.Scope)
                        .EndsWith(Path.Combine("business", "eu"), StringComparison.OrdinalIgnoreCase),
                    "换服区：业务目录改走另一份库");

                var bound = AccountRegistry.SetBinding(AccountRegistry.Load(root), created.AccountId, AccountFixtures.Window());
                check(bound.Binding is not null && bound.Binding.Handle == AccountFixtures.Window().Handle, "绑定：窗口身份写入");
                var roundTrip = AccountRegistry.Load(root).Find(created.AccountId)?.Binding;
                check(
                    roundTrip is not null && roundTrip.ProcessStartUtcTicks == AccountFixtures.Window().ProcessStartUtcTicks,
                    "绑定：窗口身份原样读回（创建时间 ticks 不失真）");

                check(reloaded.Require(AccountPaths.DefaultAccountId).IsDefault, "查找：默认档案可直接取到");
            });
        }
        finally
        {
            AccountFixtures.Clean(root);
        }
    }

    /// <summary>注册表的拒绝路径：非法标签/服区/档案、坏文件、高版本、只读写回。</summary>
    private static void RegistryRefusals(Action<bool, string> check)
    {
        var root = AccountFixtures.NewRoot();
        try
        {
            AccountFixtures.InRoot(root, () =>
            {
                var state = AccountRegistry.Load(root);
                check(AccountFixtures.RegistryReason(() => AccountRegistry.Create(state, "   ")) == "label-empty",
                    "拒绝：空标签是 label-empty");
                check(AccountFixtures.RegistryReason(() => AccountRegistry.Create(state, new string('长', 25))) == "label-too-long",
                    "拒绝：超长标签是 label-too-long");
                check(AccountFixtures.RegistryReason(() => AccountRegistry.Create(state, "主\u0001号")) == "label-invalid",
                    "拒绝：控制字符标签是 label-invalid");
                check(AccountFixtures.RegistryReason(() => AccountRegistry.Create(state, "主号", "con")) == "region-invalid",
                    "拒绝：保留设备名当服区是 region-invalid");
                check(AccountFixtures.RegistryReason(() => AccountRegistry.Create(state, "主号", "../x")) == "region-invalid",
                    "拒绝：路径穿越当服区是 region-invalid");
                check(AccountFixtures.RegistryReason(() => AccountRegistry.Create(state, "副号", "eu")) is null,
                    "拒绝：合法输入不被误拒（eu 服区可建）");
                check(AccountFixtures.RegistryReason(() => AccountRegistry.Rename(AccountRegistry.Load(root), "0123456789abcdef", "x"))
                          ?.StartsWith("account-missing", StringComparison.Ordinal) == true,
                    "拒绝：改不存在的档案是 account-missing");
            });
        }
        finally
        {
            AccountFixtures.Clean(root);
        }

        var brokenRoot = AccountFixtures.NewRoot();
        try
        {
            var path = AccountRegistry.PathFor(brokenRoot);
            File.WriteAllText(path, "{ 这不是 JSON");
            var broken = AccountRegistry.Load(brokenRoot);
            check(broken.ReadOnly && broken.ReadOnlyReason == "account-registry-unreadable",
                "坏注册表：只读并给出 account-registry-unreadable");
            check(broken.Profiles.Count == 1 && broken.Profiles[0].IsDefault, "坏注册表：退回只有默认档案");
            check(File.ReadAllText(path) == "{ 这不是 JSON", "坏注册表：原文件一字不动");
            check(AccountFixtures.RegistryReason(() => AccountRegistry.Save(broken)) == "account-registry-read-only",
                "坏注册表：拒写（account-registry-read-only）");
        }
        finally
        {
            AccountFixtures.Clean(brokenRoot);
        }

        var newerRoot = AccountFixtures.NewRoot();
        try
        {
            var path = AccountRegistry.PathFor(newerRoot);
            File.WriteAllText(path, "{\"schema\":2,\"profiles\":[]}");
            var newer = AccountRegistry.Load(newerRoot);
            check(newer.ReadOnlyReason == "account-registry-newer:2", "高版本注册表：只读并给出 account-registry-newer:2");
            check(newer.Schema == 2, "高版本注册表：版本号原样展示");
            check(AccountFixtures.RegistryReason(() =>
                      AccountRegistry.Create(newer, "主号")) == "account-registry-read-only",
                "高版本注册表：新建被拒（保护原数据）");
            check(File.ReadAllText(path).Contains("\"schema\":2"), "高版本注册表：文件未被改写");
        }
        finally
        {
            AccountFixtures.Clean(newerRoot);
        }
    }

    /// <summary>切换状态机：代次单调、互斥、迟到回包丢弃、失败不动 Active。</summary>
    private static void Session(Action<bool, string> check)
    {
        var root = AccountFixtures.NewRoot();
        try
        {
            AccountFixtures.InRoot(root, () =>
            {
                var here = AccountFixtures.DefaultScope();
                var there = AccountFixtures.Scope("0123456789abcdef", "eu");
                var third = AccountFixtures.Scope("fedcba9876543210", "eu");

                var session = new AccountSession(here);
                check(session.Current.State == AccountSessionState.Idle && session.CanSendInput,
                    "会话：新建即 Idle 且允许发输入");
                check(session.Current.Generation == 0 && session.NextGeneration == 1, "会话：初始代次 0、下一次 1");

                check(!session.TryBeginSwitch(here, out _, out var redundant) && redundant == "account-switch-redundant",
                    "会话：切到同一份数据被拒（account-switch-redundant）");
                check(session.Current.Generation == 0, "会话：被拒的切换不推进代次");

                check(session.TryBeginSwitch(there, out var begun, out _), "会话：开始切换");
                check(begun.Generation == 1 && begun.State == AccountSessionState.AwaitingStop, "会话：代次 +1 且进入等 Stop");
                check(!session.CanSendInput, "会话：等 Stop 期间禁止发输入");
                check(!session.TryBeginSwitch(third, out _, out var busy) && busy == "account-switch-busy",
                    "会话：切换中再切被拒（account-switch-busy）");
                check(!session.TryMarkStopped(0, out _, out var stale) && stale == "account-generation-stale:0",
                    "会话：旧代次的 Stop 确认被丢弃");
                check(session.TryMarkStopped(1, out var stopped, out _) && stopped.State == AccountSessionState.Switching,
                    "会话：Stop 确认后进入 Switching");
                check(!session.TryMarkStopped(1, out _, out var twice) && twice == "account-switch-state:Switching",
                    "会话：重复的 Stop 确认被拒");
                check(!session.TryCompleteSwitch(0, out _, out _), "会话：旧代次不能完成切换");
                check(!session.AcceptsReply(0) && session.IsStale(0), "会话：旧代次回包被丢弃");
                check(session.TryCompleteSwitch(1, out var done, out _) && done.State == AccountSessionState.Idle,
                    "会话：完成切换回到 Idle");
                check(AccountPaths.IsSameScope(done.Active, there) && done.Target is null, "会话：Active 换成目标档案");
                check(session.CanSendInput && session.AcceptsReply(1), "会话：新代次可发输入、回包被采信");

                var before = session.Current.Active;
                check(session.TryBeginSwitch(here, out var again, out _) && again.Generation == 2, "会话：再次开始切换");
                check(session.Fail(2, "account-switch-timeout:stop", out var failed, out _)
                      && failed.State == AccountSessionState.Failed, "会话：超时进入 Failed");
                check(AccountPaths.IsSameScope(failed.Active, before), "会话：失败后 Active 仍是旧档案（绝不同时两套输入）");
                check(!failed.CanSendInput, "会话：失败期间禁止发输入");
                check(failed.Reason == "account-switch-timeout:stop", "会话：失败原因原样保留");
                check(!session.TryBeginSwitch(here, out _, out var stuck) && stuck == "account-switch-busy",
                    "会话：失败后必须先恢复才能再切");

                var recovered = session.Recover();
                check(recovered.State == AccountSessionState.Idle, "会话：恢复后回到 Idle");
                check(AccountPaths.IsSameScope(recovered.Active, before), "会话：恢复后映射不变");
                check(recovered.Generation == 3, "会话：恢复也推进代次");
                check(!session.AcceptsReply(2), "会话：失败期间的代次回包在恢复后仍被丢弃");
                check(session.CanSendInput, "会话：恢复后允许发输入");
            });
        }
        finally
        {
            AccountFixtures.Clean(root);
        }
    }

    /// <summary>会话身份：解析、缺省降级、逐字段不匹配。</summary>
    private static void Identity(Action<bool, string> check)
    {
        check(SessionIdentity.TryParse(null, null, null, out var fallback, out _) && fallback.IsDefault,
            "身份：三件套全缺省＝默认档案");
        check(!SessionIdentity.TryParse("bad/../id", null, null, out _, out var badAccount) && badAccount == "session-account-invalid",
            "身份：非法档案是 session-account-invalid");
        check(!SessionIdentity.TryParse(null, "con", null, out _, out var badRegion) && badRegion == "session-region-invalid",
            "身份：非法服区是 session-region-invalid");
        check(!SessionIdentity.TryParse(null, null, "abc", out _, out var badGen) && badGen == "session-generation-invalid",
            "身份：非数字代次是 session-generation-invalid");
        check(!SessionIdentity.TryParse(null, null, "-1", out _, out var negativeGen) && negativeGen == "session-generation-invalid",
            "身份：负代次是 session-generation-invalid");

        var identity = new SessionIdentity(AccountFixtures.Scope("0123456789abcdef", "eu"), 3);
        check(identity.ToJson()["account"]?.GetValue<string>() == "0123456789abcdef", "身份：JSON 带 account");
        check(identity.ToJson()["region"]?.GetValue<string>() == "eu", "身份：JSON 带 region");
        check(identity.ToJson()["generation"]?.GetValue<long>() == 3, "身份：JSON 的 generation 是数字");

        check(SessionIdentity.Default.Validate(null) is null, "身份：默认档案放行无身份字段的老客户端");
        check(identity.Validate(null) == "session-mismatch:missing", "身份：非默认档案拒收无身份字段的老客户端");
        check(identity.Validate(new JsonObject { ["account"] = "fedcba9876543210" }) == "session-mismatch:account",
            "身份：档案不符是 session-mismatch:account");
        check(identity.Validate(new JsonObject { ["account"] = "0123456789abcdef", ["region"] = "asia" })
              == "session-mismatch:region", "身份：服区不符是 session-mismatch:region");
        check(identity.Validate(new JsonObject
        {
            ["account"] = "0123456789abcdef", ["region"] = "EU", ["generation"] = 3,
        }) is null, "身份：服区大小写归一 + 代次一致即放行");
        check(identity.Validate(new JsonObject
        {
            ["account"] = "0123456789abcdef", ["region"] = "eu", ["generation"] = 2,
        }) == "session-mismatch:generation", "身份：代次不符是 session-mismatch:generation");
        check(identity.Validate(new JsonObject
        {
            ["account"] = "0123456789abcdef", ["region"] = "eu", ["generation"] = "3",
        }) is null, "身份：代次字符串写法同样认");
    }

    /// <summary>能力判据：三态与「后台观察发键为 0」。</summary>
    private static void Capability(Action<bool, string> check)
    {
        var foreground = SessionCapability.Evaluate(hasWindow: true, isForeground: true, isMinimized: false, captureRunning: true);
        check(foreground.Kind == CapabilityKind.Foreground && foreground.CanSendInput, "能力：前台且有帧＝前台执行");
        check(foreground.Wire == "foreground", "能力：前台执行走 foreground");

        var background = SessionCapability.Evaluate(true, false, false, true);
        check(background.Kind == CapabilityKind.BackgroundObserve && !background.CanSendInput,
            "能力：窗口失焦＝后台观察且禁止发输入");
        check(background.Wire == "background" && background.Reason == "window-background", "能力：后台观察的原因可读");

        var minimized = SessionCapability.Evaluate(true, true, true, true);
        check(minimized.Kind == CapabilityKind.BackgroundObserve, "能力：最小化一律按后台观察（哪怕判定为前台）");

        var noWindow = SessionCapability.Evaluate(false, false, false, true);
        check(noWindow.Kind == CapabilityKind.CaptureUnavailable && noWindow.Reason == "window-not-found",
            "能力：没有窗口＝采集不可用");

        var stopped = SessionCapability.Evaluate(true, true, false, false);
        check(stopped.Kind == CapabilityKind.CaptureUnavailable && stopped.Reason == "capture-stopped",
            "能力：采集停了＝采集不可用");

        // 夹逼：后台观察下「允许发键」的次数必须恒为 0。
        var sent = 0;
        for (var i = 0; i < 100; i++)
        {
            var state = SessionCapability.Evaluate(true, false, i % 2 == 0, true);
            if (state.CanSendInput) sent++;
        }

        check(sent == 0, "能力：后台观察 100 次采样允许发键次数为 0");

        // 启动准入与「现在能不能发键」有意不同：停过任务后采集已停，再按发键判会永久堵死 Stop→StartTask。
        check(SessionCapability.AllowsStartTask(foreground), "准入：前台可以启动任务");
        check(!SessionCapability.AllowsStartTask(background), "准入：后台观察拒绝启动任务");
        check(SessionCapability.AllowsStartTask(stopped), "准入：采集已停仍可启动（任务自己会重新拉起采集）");
        check(!SessionCapability.AllowsStartTask(noWindow), "准入：窗口没了拒绝启动任务");
    }

    /// <summary>跨档案隔离：句柄复用识破 + 管道凭据不串。</summary>
    private static void Isolation(Action<bool, string> check)
    {
        var window = AccountFixtures.Window();
        check(window.SameAs(AccountFixtures.Window()), "窗口：同一句柄+进程+创建时间算同一窗口");
        check(!window.SameAs(AccountFixtures.Window(ticks: window.ProcessStartUtcTicks + 1)),
            "窗口：句柄被复用（创建时间变了）必须认出来");
        check(!window.SameAs(AccountFixtures.Window(processId: 7777)), "窗口：进程换了不是同一窗口");
        check(!window.SameAs(null), "窗口：没绑定过不算匹配");
        check(window.ProcessStartUtc.Kind == DateTimeKind.Utc, "窗口：创建时间按 UTC 存");

        var root = AccountFixtures.NewRoot();
        try
        {
            AccountFixtures.InRoot(root, () =>
            {
                var first = AccountPaths.Root(AccountFixtures.DefaultScope());
                var second = AccountPaths.Root(AccountFixtures.Scope("0123456789abcdef", "eu"));
                Directory.CreateDirectory(first);
                Directory.CreateDirectory(second);

                var tokenA = PipeToken.LoadOrCreate(first);
                var tokenB = PipeToken.LoadOrCreate(second);
                check(tokenA != tokenB, "凭据：两个档案的管道凭据不同（串用会连不上）");
                check(PipeToken.LoadOrCreate(first) == tokenA, "凭据：同一档案重复读取稳定");

                var pipeA = Protocol.PipeName(Environment.UserName, tokenA);
                var pipeB = Protocol.PipeName(Environment.UserName, tokenB);
                check(pipeA != pipeB, "凭据：两个档案的管道名不同");
                check(File.Exists(Path.Combine(second, "pipe.token")), "凭据：非默认档案把 token 落在档案目录里");
            });
        }
        finally
        {
            AccountFixtures.Clean(root);
        }
    }
}
