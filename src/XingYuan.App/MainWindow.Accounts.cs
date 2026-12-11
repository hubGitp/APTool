using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using XingYuan.Core.Hosting;
using XingYuan.Core.Ipc;

namespace XingYuan.App;

/// <summary>3-6 档案界面与切换事务的窗口侧接线：读注册表、跑切换状态机、把身份并进出站指令。</summary>
/// <remarks>判定链全在 Core（AccountRegistry / AccountSession / SessionIdentity）；App 只按预算计时、把具名
/// 原因写进状态栏、按步拆旧会话再开新档案。「绝不把 Active 改成新档案」由 AccountSession 保证。</remarks>
public partial class MainWindow
{
    private AccountRegistryState? _accounts;
    private AccountSession? _session;
    private SessionIdentity _identity = SessionIdentity.Default;
    private DispatcherTimer? _switchTimer;

    /// <summary>状态栏上的一句话（切换进度 / 失败原因）；为空时状态栏照旧显示连接状态。</summary>
    private string? _accountNote;

    // 在途请求 → 发出时的代次：迟到回包按它判「该不该采信」。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> _replyGenerations = new();

    /// <summary>档案注册表快照（页面只读）。</summary>
    public AccountRegistryState? Accounts => _accounts;
    /// <summary>切换事务快照（页面只读）。</summary>
    public AccountSessionSnapshot? AccountSnapshot => _session?.Current;
    /// <summary>状态栏正在显示的切换提示（页面取它回答「为什么没切成」）。</summary>
    public string? AccountStatusNote => _accountNote;

    /// <summary>注册表或会话变了（设置页据此重画档案列表，不跟着心跳刷）。</summary>
    internal event Action? AccountsChanged;

    /// <summary>最近一次心跳到现在的秒数：App 侧唯一的「帧龄」口径（帧本身没有时间戳）。</summary>
    public double HeartbeatAgeSeconds => (DateTime.UtcNow - _lastHeartbeat).TotalSeconds;

    /// <summary>当前可用能力。App 不知道「游戏窗口是否在前台」（Worker 采样），有窗口有帧就按前台执行显示。</summary>
    public CapabilityState Capability => SessionCapability.Evaluate(
        State.GameFound, isForeground: true, isMinimized: false, captureRunning: IsStarted && State.HasFrames);
    /// <summary>读档案注册表。产品根用本地数据目录（与 PipeToken.LoadOrCreate(AppData) 同一个目录，即
    /// DataDirectory.ProductRoot）。Load 永不抛：读不出来就返回只读快照。</summary>
    public void LoadAccounts()
    {
        _accounts = AccountRegistry.Load(AppData);
        if (_accounts.ReadOnly) Append($"档案注册表只读（{_accounts.ReadOnlyReason}）：本次只显示，不改写原文件");
        EnsureAccountSession();
        AccountsChanged?.Invoke();
        RaiseStateChanged();
    }

    /// <summary>会话只建一次：首个生效档案取注册表里的默认档案（老用户升级上来就靠它继续用原目录）。</summary>
    private void EnsureAccountSession()
    {
        if (_session is not null || _accounts is null) return;
        var profile = _accounts.Find(AccountPaths.DefaultAccountId) ?? _accounts.Profiles.FirstOrDefault();
        var scope = profile?.Scope ?? new AccountScope(AccountPaths.DefaultAccountId, AccountRegistry.DefaultRegionId);
        _session = new AccountSession(scope);
        _identity = new SessionIdentity(scope, 0);
    }

    /// <summary>新档案生效后刷新出站身份；解析失败只留痕，不自造一个身份。</summary>
    private void ApplyIdentity(AccountScope scope, long generation)
    {
        if (SessionIdentity.TryParse(scope.AccountId, scope.RegionId, generation.ToString(), out var identity, out var reason))
        {
            _identity = identity;
        }
        else
        {
            Append($"会话身份解析失败：{reason}（沿用上一个身份，服务可能判为不匹配）");
        }
    }

    /// <summary>发起切换：false = 连「开始」都没成（已有事务在跑 / 目标就是当前档案），原因已进状态栏。</summary>
    public bool BeginAccountSwitch(AccountProfile target)
    {
        EnsureAccountSession();
        if (_session is null)
        {
            SetAccountNote("未切换：档案会话没有初始化");
            return false;
        }
        if (!_session.TryBeginSwitch(target.Scope, out var snapshot, out var reason))
        {
            SetAccountNote($"未切换：{AccountReason(reason)}");
            return false;
        }
        Append($"开始切换档案 → {target.Label}（{target.AccountId}/{target.RegionId}）代次 #{snapshot.Generation}");
        SetAccountNote("正在切换档案：已停止接收新任务，等旧服务确认停止");
        ArmSwitchTimer(snapshot.Generation, "stop");
        _ = RunSwitchAsync(target, snapshot.Generation);
        return true;
    }

    /// <summary>事务骨架：停新任务 → 等 Stop 确认 → 关观察入口 → 停旧 Worker → 开新档案 → 完成；任一步失败都走 FailSwitch。</summary>
    private async Task RunSwitchAsync(AccountProfile target, long generation)
    {
        if (_session is null) return;
        // 1) 停新任务接入：SendCommandAsync 已按 CanSendInput 拦住 StartTask；2) 等 Stop 确认，超时由 _switchTimer 兜底。
        var reply = await RequestAsync(Methods.Stop, null, TimeSpan.FromMilliseconds(AccountSwitchLimits.StopTimeoutMs));
        if (reply is null)
        {
            FailSwitch(generation, "account-switch-timeout:stop", "未切换：服务不可用");
            return;
        }
        if (reply.Error is not null)
        {
            FailSwitch(generation, $"account-switch-stop-failed:{reply.Error}", "未切换：服务拒绝了停止指令");
            return;
        }
        if (!_session.TryMarkStopped(generation, out _, out var markReason))
        {
            FailSwitch(generation, markReason ?? "account-switch-mark-stopped-failed", $"未切换：{AccountReason(markReason)}");
            return;
        }
        // 后面这段包含「拆旧 + 开新」，预算换成更长的一档。
        ArmSwitchTimer(generation, "switch");
        // 3) 关观察入口：App 只有覆盖层与地图快速轮询；局域网观察在 Worker 里，随停旧进程收掉。
        DetachObservationSessions();
        // 4) 停旧 Worker 并等它真正退出：不等待就重启会撞单实例互斥，新进程直接退出码 2。
        await TeardownWorkerAsync();
        // 5) 打开新档案：Worker 换到新档案的数据目录与身份（--data / --account / --region / --generation）。
        AccountScope scope = target.Scope;
        string root;
        try
        {
            root = AccountPaths.Root(scope);
        }
        catch (AccountScopeException ex)
        {
            FailSwitch(generation, $"account-switch-scope-invalid:{ex.Reason}", "未切换：档案路径不合法");
            return;
        }
        var isDefault = string.Equals(scope.AccountId, AccountPaths.DefaultAccountId, StringComparison.Ordinal);
        try
        {
            // 管道名/令牌与数据目录一样按档案分：默认档案吃老路径，非默认档案各用 Root 下那一份。
            _pipeName = PipeNameFor(scope);
            EnsureWorker(isDefault ? null : root, new SessionIdentity(scope, generation));
            await ConnectAsync();
            _started = true;
            _connectionNote = "已连接（新档案）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException
                                       or FileNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _started = false;
            FailSwitch(generation, $"account-switch-worker-failed:{ex.GetType().Name}", "未切换：新档案的服务没起来");
            return;
        }
        // 6) 全部就绪才让 Active 换成新档案——只在这一步改。
        if (!_session.TryCompleteSwitch(generation, out var done, out var completeReason))
        {
            FailSwitch(generation, completeReason ?? "account-switch-complete-failed", $"未切换：{AccountReason(completeReason)}");
            return;
        }
        DisarmSwitchTimer();
        ApplyIdentity(done.Active, done.Generation);
        Append($"档案已切换：{target.Label}（{done.AccountId}/{done.RegionId}）代次 #{done.Generation}");
        LoadAccounts();
        _accountNote = null;
        RaiseStateChanged();
    }

    /// <summary>切换失败：只标状态与原因，Active 保持旧档案（AccountSession.Fail 保证）；不自动重试。</summary>
    private void FailSwitch(long generation, string failReason, string note)
    {
        DisarmSwitchTimer();
        _session?.Fail(generation, failReason, out _, out _);
        // 管道名回退到仍生效的那份档案：切一半失败不能把出站身份留在半路。
        _pipeName = PipeNameFor(_session?.Current.Active
            ?? new AccountScope(AccountPaths.DefaultAccountId, AccountRegistry.DefaultRegionId));
        Append($"切换失败：{failReason}");
        SetAccountNote(note);
    }

    /// <summary>从失败态恢复：会话回到 Idle（Active 仍是旧档案），代次 +1 让失败前的回包全部作废。</summary>
    public void RecoverAccountSession()
    {
        if (_session is null)
        {
            LoadAccounts();
            return;
        }
        if (_session.Current.State != AccountSessionState.Failed)
        {
            Append("当前没有失败的切换，无需恢复");
            return;
        }
        var snapshot = _session.Recover();
        ApplyIdentity(snapshot.Active, snapshot.Generation);
        Append($"会话已恢复：{snapshot.AccountId}/{snapshot.RegionId} 代次 #{snapshot.Generation}");
        LoadAccounts();
        SetAccountNote("已回到原档案；要换档案请重新点「切换到该档案」");
    }
    /// <summary>状态栏提示：切换进度与失败原因都走这里，不另开一条状态源。</summary>
    private void SetAccountNote(string? note)
    {
        _accountNote = note;
        RaiseStateChanged();
        AccountsChanged?.Invoke();
    }
    /// <summary>按 AccountSwitchLimits 计时：到点即判「未切换」，不等回包。</summary>
    private void ArmSwitchTimer(long generation, string stage)
    {
        DisarmSwitchTimer();
        var budget = stage == "stop" ? AccountSwitchLimits.StopTimeoutMs : AccountSwitchLimits.SwitchTimeoutMs;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(budget) };
        timer.Tick += (_, _) =>
        {
            DisarmSwitchTimer();
            _session?.Fail(generation, $"account-switch-timeout:{stage}", out _, out _);
            Append($"切换超时（{stage}，预算 {budget}ms）：未切换");
            SetAccountNote(stage == "stop" ? "未切换：服务不可用" : "未切换：切换超时");
        };
        timer.Start();
        _switchTimer = timer;
    }
    private void DisarmSwitchTimer()
    {
        _switchTimer?.Stop();
        _switchTimer = null;
    }
    /// <summary>关掉 App 侧的观察入口（地图快速轮询 + 覆盖层）；局域网观察在 Worker 里，随停旧进程收掉。</summary>
    private void DetachObservationSessions()
    {
        FastStatePoll = false;
        CloseGuidanceOverlay();
    }
    /// <summary>出站指令带身份：只在 StartTask / QueryState 两类上加，键已存在时不覆盖。</summary>
    private JsonNode? WithIdentity(string method, JsonNode? args)
    {
        if (_session is null) return args;
        if (method is not (Methods.StartTask or Methods.QueryState)) return args;
        if (args is not null and not JsonObject) return args;
        var merged = args is JsonObject source ? (JsonObject)source.DeepClone() : new JsonObject();
        foreach (var (key, value) in _identity.ToJson())
        {
            if (merged[key] is null) merged[key] = value?.DeepClone();
        }
        return merged;
    }

    /// <summary>新任务接入闸门：切换进行中/已失败一律不接，false 表示调用方应放弃发送。</summary>
    private bool CanAcceptNewTask(string method)
    {
        if (method != Methods.StartTask || _session is null) return true;
        if (_session.CanSendInput) return true;
        Append("档案切换中：先不接新任务");
        return false;
    }

    /// <summary>登记在途请求的代次（发送前登记，回包到达时按它对账）。</summary>
    private void TrackReplyGeneration(long requestId)
    {
        if (_session is null || requestId <= 0) return;
        _replyGenerations[requestId] = _session.Current.Generation;
    }

    /// <summary>回包分发前的代次闸门：true = 过期回包，直接丢弃；没登记过的请求一律放行。</summary>
    private bool ShouldDropReply(long requestId)
    {
        if (_session is null) return false;
        if (!_replyGenerations.TryRemove(requestId, out var generation)) return false;
        return !_session.AcceptsReply(generation);
    }

    /// <summary>档案与切换事务的具名原因 → 中文短句；界面只显示这里的结果，不显示后台原文。</summary>
    internal static string AccountReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "未知原因";
        var text = reason.Trim();
        // 带参数的原因（account-switch-timeout:stop、account-registry-newer:2）按冒号前半段匹配。
        var colon = text.IndexOf(':');
        var head = colon > 0 ? text[..colon] : text;
        return head switch
        {
            "account-registry-newer" => "档案文件版本比程序新，已只读",
            "account-registry-read-only" => "档案文件是只读的，不能改",
            "account-registry-unreadable" => "档案文件读不出来，本次只读",
            "account-registry-write-failed" => "写档案文件失败，检查磁盘与权限",
            "account-generation-stale" => "这条回包属于旧代次，已丢弃",
            "account-switch-busy" => "已有切换在进行，等它结束",
            "account-switch-redundant" => "目标就是当前档案，不用切换",
            "account-switch-state" => "会话状态对不上，切换已放弃",
            "account-switch-stop-failed" => "服务拒绝了停止指令",
            "account-switch-worker-failed" => "新档案的服务没起来",
            "account-switch-scope-invalid" => "档案路径不合法",
            "account-switch-timeout" => "等不到服务确认，已判未切换",
            "label-empty" => "档案名称不能为空",
            "label-too-long" => $"档案名称最多 {AccountProfileRules.MaxLabelLength} 个字",
            "label-invalid" => "档案名称里有控制字符，换一个",
            "region-invalid" => "服区只能用 2–32 位小写字母、数字和短横线",
            "account-missing" => "档案不存在，列表可能已过期，刷新后再试",
            _ => text,
        };
    }
}
