using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using XingYuan.Core.Maps;

namespace MapApp;

/// <summary>玩家位置（定位器推送）</summary>
public class PlayerPos
{
    [JsonPropertyName("map")]
    public string Map { get; set; } = "";
    [JsonPropertyName("x")]
    public double X { get; set; }
    [JsonPropertyName("y")]
    public double Y { get; set; }
    [JsonPropertyName("facing")]
    public double Facing { get; set; }
    [JsonPropertyName("view")]
    public double View { get; set; }
    /// <summary>定位器状态：track / weak / occluded / search 等。</summary>
    [JsonPropertyName("state")]
    public string State { get; set; } = "";
}

/// <summary>定位器失败包附带的窗口身份与最近一帧抓图（界面用来说清“抓的是哪个窗口”）。</summary>
public sealed class FailInfo
{
    public static readonly FailInfo Empty = new();
    public string Proc = "";
    public string Title = "";
    public int W;
    public int H;
    /// <summary>定位器目录下的文件名（如 lastfail.png），空串表示这一帧没有抓图。</summary>
    public string Frame = "";
    public long FrameT;
    /// <summary>收到这条失败包的序号：同一原因限流后仍会刷新，界面据此决定要不要重读图片。</summary>
    public long Stamp;
    public bool HasWindow => Proc.Length > 0 || Title.Length > 0;
}

/// <summary>
/// 定位跟随客户端：作为本地 HTTP 服务接收定位器 POST 推送，
/// 并提供 GET 接口供本应用轮询。与之前的桥接服务思路一致，
/// 但这里内置到桌面应用中，无需额外的 server.py。
/// </summary>
public sealed class LocatorClient : IDisposable
{
    /// <summary>监听端口候选：默认 17777，被占用时依次回退到 17778–17780。</summary>
    public static readonly int[] DefaultPorts = { 17777, 17778, 17779, 17780 };

    private TcpListener? _listener;
    private PlayerPos? _latest;
    private long _latestStamp;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Process? _locatorProcess;
    private volatile bool _running;
    private volatile bool _portUnavailable;
    private volatile string? _lastWhy;
    private volatile FailInfo _lastFail = FailInfo.Empty;
    private static long _failSeq;
    private long _failureStamp;
    /// <summary>每次拉起定位器递增；旧进程的退出回调不能覆盖新进程状态。</summary>
    private int _locatorGeneration;

    /// <summary>运行期写入目录（locator.log / lastpos.json / lastfail.png / nav3.csv）。</summary>
    public string DataDir { get; }

    /// <summary>当前监听的回环端口（<see cref="Start"/> 成功后才有效）。</summary>
    public int Port { get; private set; } = DefaultPorts[0];

    /// <summary>定位器推送地址（传给 navpos3.py 的 --post-url）。</summary>
    public string PostUrl => "http://127.0.0.1:" + Port + "/position";

    /// <summary>定位器输出日志的完整路径（落在 <see cref="DataDir"/>，不写安装目录）。</summary>
    public string LogPath => Path.Combine(DataDir, "locator.log");

    /// <summary>最近一次监听失败的原因（null = 没有失败过）。</summary>
    public string? ListenError { get; private set; }

    /// <summary>dataDir 为空时默认 <c>%LOCALAPPDATA%\XingYuan\locator</c>，不可写回退临时目录。</summary>
    public LocatorClient(string? dataDir = null)
    {
        DataDir = ResolveDataDir(dataDir);
    }

    private static string ResolveDataDir(string? preferred)
    {
        foreach (string dir in DataDirCandidates(preferred))
            if (DataPaths.TryPrepareWritable(dir)) return dir;
        // 全部不可写：仍给临时目录，让写入静默失败而不是把启动流程打断
        return Path.Combine(Path.GetTempPath(), "XingYuan", "locator");
    }

    private static IEnumerable<string> DataDirCandidates(string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred)) yield return preferred!;
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", "locator");
        yield return Path.Combine(Path.GetTempPath(), "XingYuan", "locator");
    }

    /// <summary>定位器上报的失败原因代码（window / client / offscreen / covered / bitblt / small / nofix…）。</summary>
    public string? LastWhy => _lastWhy;

    /// <summary>最近一条失败包的附带信息（窗口进程/标题/尺寸、抓图文件名）。</summary>
    public FailInfo LastFail => _lastFail;

    /// <summary>失败原因更新序号（定位器侧已限流：原因变化即推、同种原因最长 1 秒一次）。</summary>
    public long FailureStamp
    {
        get { lock (_lock) return _failureStamp; }
    }

    /// <summary>失败原因 → 界面文案（与现有「未定位 · …」风格一致）。
    ///
    /// 定位器发的是**稳定前缀码**（码表见 docs/定位日志口径.md），所以这里按前缀匹配：
    /// 旧日志里带数字的 weak(sc=0.31) / gate(...) / occluded:hud 也能落到同一句，
    /// 不会再因为等值匹配接不住而一律塌成「抓到画面但没认出小地图」。</summary>
    public static string DescribeFailure(string? why)
    {
        string w = (why ?? "").Trim();
        if (w.Length == 0) return DefaultFailure;
        if (Pre(w, "window") || Pre(w, "client")) return "找不到游戏窗口";
        if (Pre(w, "small")) return "游戏窗口太小，请放大窗口";
        if (Pre(w, "offscreen")) return "小地图不在屏幕内";
        if (Pre(w, "covered")) return "小地图被其他窗口遮挡";
        if (Pre(w, "occluded")) return "小地图被菜单或地图界面盖住";
        if (Pre(w, "bitblt")) return "抓图失败";
        if (Pre(w, "blank")) return "画面是黑的（切换场景/加载中）";
        if (Pre(w, "weak") || Pre(w, "gate")) return "这帧没认准，正在重试";
        return DefaultFailure;
    }

    /// <summary>码的前缀匹配（顺序即优先级：先判具体原因，最后才是泛化的 weak/gate）。</summary>
    private static bool Pre(string w, string prefix) => w.StartsWith(prefix, StringComparison.Ordinal);

    private const string DefaultFailure = "抓到画面但没认出小地图";

    // ---------- 子进程随主进程退出的保护 ----------
    // 之前用 Process.Kill 只在正常关闭时生效：主程序崩溃/被任务管理器结束后，
    // 定位器会变成孤儿进程继续占着几百 MB 私有内存。放进 job object 并设
    // KILL_ON_JOB_CLOSE 后，主进程句柄一消失，系统回收整个 job，子进程必死。
    private static IntPtr _job = IntPtr.Zero;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attr, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobIoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimit
    {
        public JobBasicLimit BasicLimitInformation;
        public JobIoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    /// <summary>把定位器进程挂到"随本进程退出"的 job 上；失败不影响功能，只是少了兜底。</summary>
    private static void AttachToKillOnCloseJob(Process p)
    {
        try
        {
            if (_job == IntPtr.Zero)
            {
                _job = CreateJobObject(IntPtr.Zero, null);
                if (_job == IntPtr.Zero) return;
                var info = new JobExtendedLimit();
                info.BasicLimitInformation.LimitFlags = 0x2000;   // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                int len = Marshal.SizeOf<JobExtendedLimit>();
                IntPtr ptr = Marshal.AllocHGlobal(len);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    SetInformationJobObject(_job, 9, ptr, (uint)len);
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            AssignProcessToJobObject(_job, p.Handle);
        }
        catch { /* 权限或系统限制：退回普通 Kill 兜底 */ }
    }

    public bool Running => _running;

    /// <summary>候选端口（17777–17780）全部被占用，当前没有在监听。</summary>
    public bool PortUnavailable => _portUnavailable;

    /// <summary>当前是否有一个存活的定位器子进程。</summary>
    public bool HasLocatorProcess
    {
        get
        {
            var p = _locatorProcess;
            try { return p != null && !p.HasExited; }
            catch { return false; }
        }
    }

    public PlayerPos? Latest
    {
        get { lock (_lock) return _latest; }
    }

    /// <summary>最新样本序号（每次收到 POST 递增，用于界面判断是否是新的一帧）。</summary>
    public long LatestStamp
    {
        get { lock (_lock) return _latestStamp; }
    }

    // ---------------- 定位器子进程管理 ----------------

    /// <summary>最近一次拉起定位器失败的原因（null = 没失败过），界面用它给出明确提示。</summary>
    public string? LastStartError { get; private set; }

    /// <summary>进程名白名单：只允许字母数字和 . _ -，防止 data.json 被改写后在命令行里注入额外参数。</summary>
    private static bool IsSafeProcName(string name)
    {
        if (name.Length == 0 || name.Length > 64) return false;
        foreach (char c in name)
            if (!(char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-')) return false;
        return true;
    }

    /// <summary>构造定位器启动参数；独立成纯函数，便于测试端口/路径/推送参数。</summary>
    public static string BuildLocatorArguments(string script, string procArg, string postUrl, string dataDir)
        => "-u \"" + script + "\" --fps 25" + procArg
           + " --post"
           + " --post-url \"" + postUrl + "\""
           + " --data-dir \"" + dataDir + "\"";

    /// <summary>
    /// 静默启动定位器（navpos3.py），不弹出任何命令行窗口。
    /// 定位器脚本优先取 exe 同级 locator/ 目录，开发机回退仓库 assets/locator；
    /// python 优先取 exe 同级 python/ 目录，开发机回退系统 python。
    /// 启动前先查找游戏窗口进程名，通过 --proc 传给定位器以提高识别成功率。
    /// </summary>
    public bool StartLocatorProcess()
    {
        LastStartError = null;
        // 没有成功监听端口时不要拉起定位器：数据会推给占用端口的另一个实例。
        if (!_running) return false;
        if (HasLocatorProcess) return true;   // 已经有存活实例：不要重复拉起（会造成两个定位器抢推送）
        bool bundledPython = false;
        try
        {
            var baseDir = AppContext.BaseDirectory;
            var py = Path.Combine(baseDir, "python", "python.exe");
            var script = ResolveScriptPath(baseDir);

            bundledPython = File.Exists(py);
            if (!bundledPython)
            {
                // 仅开发机可回退系统 python；发布版缺 python 目录时必须留痕，否则表现为"永远未定位"且无任何提示
                AppLog.Info("locator", "未找到内置 python\\python.exe，回退系统 PATH 里的 python");
                py = "python";
            }
            if (script == null)
            {
                LastStartError = "缺少定位器脚本 locator\\navpos3.py";
                AppLog.Error("locator", null, "定位器脚本缺失，无法启动");
                return false;
            }
            string locatorDir = Path.GetDirectoryName(script) ?? baseDir;

            // 查找游戏进程名，去掉 .exe 后缀传给定位器 --proc
            // 用户手动指定过进程名时优先用它（游戏改名 / 多开 / 启动器同名窗口会认错）
            var procName = DataService.Settings.GameProc?.Trim() ?? "";
            // 手动指定：告诉定位器“这是用户选的窗口”，复检时不要求它落在游戏进程白名单里
            // （云游戏跑在 chrome.exe 里，白名单必然判否，会把刚选好的窗口 3 秒一踢）
            bool manualProc = procName.Length > 0;
            if (!manualProc)
                procName = GameWindowFinder.FindGameProcessName() ?? "";
            string procArg = "";
            if (!string.IsNullOrEmpty(procName))
            {
                procName = procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? procName[..^4] : procName;
                if (IsSafeProcName(procName))
                    procArg = " --proc \"" + procName + "\"" + (manualProc ? " --manual" : "");
                else
                    AppLog.Info("locator", $"进程名含非法字符，已忽略 --proc：{procName}");
            }

            var psi = new ProcessStartInfo
            {
                FileName = py,
                // 端口与写入目录都由 App 决定：定位器不再写死 17777，也不再往安装目录写文件
                Arguments = BuildLocatorArguments(script, procArg, PostUrl, DataDir),
                WorkingDirectory = locatorDir,
                CreateNoWindow = true,        // 不创建控制台窗口
                UseShellExecute = false,      // 必须为 false 才能隐藏窗口
                WindowStyle = ProcessWindowStyle.Hidden,
                // python 的报错必须能落盘：否则 import 失败时界面只会停在「等待定位器连接…」，
                // 用户和诊断包都拿不到任何证据
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8,
            };
            // python 往管道写时默认用系统本地编码（中文机器是 GBK），强制成 UTF-8，否则日志全是乱码
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";

            string logPath = LogPath;
            int generation = Interlocked.Increment(ref _locatorGeneration);
            _locatorProcess = Process.Start(psi);
            if (_locatorProcess != null)
            {
                AttachToKillOnCloseJob(_locatorProcess);
                PumpLocatorOutput(_locatorProcess, logPath);
                WatchLocatorExit(_locatorProcess, logPath, generation);
            }
            else LastStartError = "定位器进程启动失败";
            return _locatorProcess != null;
        }
        catch (Exception ex)
        {
            LastStartError = bundledPython
                ? "定位器启动失败：" + ex.Message
                : "缺少内置 Python 环境（python\\python.exe），定位器无法启动。请重新解压完整安装包，不要只复制 exe。";
            AppLog.Error("locator", ex, "拉起定位器失败");
            return false;
        }
    }

    /// <summary>定位器脚本路径：发布目录 locator\ 优先，其次仓库 assets\locator。都没有返回 null。</summary>
    private static string? ResolveScriptPath(string baseDir)
    {
        string published = Path.Combine(baseDir, "locator", "navpos3.py");
        if (File.Exists(published)) return published;

        string? dev = AssetPaths.LocatorDir;
        if (dev != null)
        {
            string candidate = Path.Combine(dev, "navpos3.py");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>重启定位器：重新查找游戏窗口并重新全局定位。
    /// 用于「软件先开、游戏后开」或被启动器窗口误导后手动重新识别。
    /// 异步版：等待旧进程退出的 400ms 不再卡住 UI 线程。</summary>
    public async System.Threading.Tasks.Task<bool> RestartLocatorProcessAsync()
    {
        // 端口没抢到（通常是重复启动了本程序）时不要再拉起一个定位器，
        // 否则第二个 Python 会把数据推给另一个实例，自己仍然显示未定位。
        if (!_running) return false;
        StopLocatorProcess();
        await System.Threading.Tasks.Task.Delay(400).ConfigureAwait(true);
        return StartLocatorProcess();
    }

    /// <summary>停止定位器子进程。</summary>
    public void StopLocatorProcess()
    {
        var p = _locatorProcess;
        _locatorProcess = null;
        try
        {
            if (p != null && !p.HasExited) p.Kill(true);
        }
        catch { }
        try { p?.Dispose(); } catch { }   // 每次重启都换新进程，旧句柄必须还回去
    }

    // ---------------- 定位器输出落盘 ----------------

    private static readonly object _logLock = new();
    private const long LocatorLogMaxBytes = 1024 * 1024;

    private static void AppendLocatorLog(string path, string line)
    {
        try
        {
            lock (_logLock)
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > LocatorLogMaxBytes)
                {
                    var bak = path + ".1";
                    TryDeleteFile(bak);
                    try { fi.MoveTo(bak); } catch { }
                }
                File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff}  {line}{Environment.NewLine}");
            }
        }
        catch { /* 日志失败不影响定位 */ }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>持续排空子进程的 stdout/stderr。不排空会让管道写满、python 卡死。</summary>
    private static void PumpLocatorOutput(Process p, string logPath)
    {
        void Pump(StreamReader? reader, string tag)
        {
            if (reader == null) return;
            try
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                    if (line.Length > 0) AppendLocatorLog(logPath, tag + line);
            }
            catch { }
        }
        _ = Task.Run(() => Pump(p.StandardOutput, ""));
        _ = Task.Run(() => Pump(p.StandardError, "[err] "));
    }

    /// <summary>启动 3 秒后自检：进程已经退出就把退出码与 stderr 尾部做成可读原因。</summary>
    private void WatchLocatorExit(Process p, string logPath, int generation)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3000).ConfigureAwait(false);
                // 退出的是上一次启动的旧进程时，不能覆盖当前进程的启动错误。
                if (generation != Volatile.Read(ref _locatorGeneration)
                    || !ReferenceEquals(p, _locatorProcess)) return;
                if (!p.HasExited) return;
                int code;
                try { code = p.ExitCode; } catch { code = -1; }
                string tail = TailOfLog(logPath, 3);
                LastStartError = code == 0
                    ? "定位器已退出（退出码 0），详情见 " + LogPath
                    : $"定位器启动后立即退出（退出码 {code}）" + (tail.Length > 0 ? "：" + tail : "，详情见 " + LogPath);
                AppLog.Error("locator", new InvalidOperationException(LastStartError.Length > 120 ? LastStartError[..120] : LastStartError), tail);
            }
            catch { }
        });
    }

    /// <summary>取日志最后几行（去掉时间戳前缀），用于弹给人看的一行原因。</summary>
    private static string TailOfLog(string path, int lines)
    {
        try
        {
            if (!File.Exists(path)) return "";
            var tail = File.ReadLines(path).Where(l => l.Trim().Length > 0).TakeLast(lines);
            var parts = new List<string>();
            foreach (var l in tail)
            {
                string s = System.Text.RegularExpressions.Regex
                    .Replace(l, @"^\d{2}:\d{2}:\d{2}\.\d{3}\s+(\[err\]\s*)?", "")
                    .Trim();
                if (s.Length > 0) parts.Add(s.Length > 120 ? s[..120] + "…" : s);
            }
            return string.Join(" | ", parts.TakeLast(3));
        }
        catch { return ""; }
    }

    /// <summary>启动本地服务，在回环端口上接收定位器推送（17777 被占用时回退 17778–17780）。</summary>
    public bool Start()
    {
        if (Running) return true;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        ListenError = null;

        foreach (int port in DefaultPorts)
        {
            // 用原生 TcpListener 监听回环端口，避免 HttpListener 的 URL ACL 权限坑
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
            }
            catch (SocketException)
            {
                // 端口被占用（常见于重复启动了本程序，或旧实例还在运行）：换下一个候选端口。
                // 不能静默降级成"不监听"，否则界面会一直误报「未定位 / 等待游戏画面」。
                AppLog.Info("locator", $"端口 {port} 已被占用，尝试下一个候选端口");
                continue;
            }
            _listener = listener;
            Port = port;
            _running = true;
            _portUnavailable = false;
            Task.Run(() => Loop(_cts.Token));
            return true;
        }

        // 候选端口全部被占用
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
        _cts = null;
        _listener = null;
        _running = false;
        _portUnavailable = true;
        ListenError = "端口 " + DefaultPorts[0] + "–" + DefaultPorts[^1] + " 全部被占用，请关闭其它正在运行的实例后重试";
        return false;
    }

    private async Task Loop(CancellationToken ct)
    {
        var listener = _listener;
        if (listener == null) return;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch { continue; }
            _ = Task.Run(() => Handle(client));
        }
    }

    private void Handle(TcpClient client)
    {
        try
        {
            using (client)
            {
                // keep-alive：一条连接循环服务多次推送（定位器 25fps），
                // 省掉每帧一次 TCP 握手/挥手；空闲 5 秒无新请求（定位器停止推送）即超时断开回收线程
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 2000;
                using var stream = client.GetStream();
                // 全程零分配：字节缓冲复用 + Utf8JsonReader 直接读 Span，
                // 不再每帧 new List<byte>/ToArray/Substring/Split/JsonSerializer
                using var reader = new RequestReader(stream);

                while (_running)
                {
                    int hdr;
                    while (true)
                    {
                        hdr = reader.Window.IndexOf("\r\n\r\n"u8);
                        if (hdr >= 0) break;
                        if (reader.Window.Length > 32768) return;
                        if (!reader.Fill()) return;      // 对端关闭或空闲超时
                    }

                    int contentLength = ParseContentLength(reader.Window[..hdr]);
                    // 长度上限：定位包只有几百字节，超过 1MB 的一律当畸形请求断开，
                    // 避免被异常/恶意的 Content-Length 拖成缓冲区无限翻倍或 Slice 越界
                    const int MaxBody = 1 << 20;
                    if (contentLength < 0 || contentLength > MaxBody) return;
                    int total = hdr + 4 + contentLength;
                    while (reader.Window.Length < total)
                        if (!reader.Fill()) return;

                    var headers = reader.Window[..hdr];
                    var body = reader.Window.Slice(hdr + 4, contentLength);
                    bool keepAlive = !ContainsAsciiIgnoreCase(headers, "connection: close"u8);

                    bool ok = false;
                    if (headers.Length > 5 && headers[..5].SequenceEqual("POST "u8))
                    {
                        int sp = headers[5..].IndexOf((byte)' ');
                        var path = sp > 0 ? headers.Slice(5, sp) : headers[5..];
                        if (path.SequenceEqual("/position"u8) || path.SequenceEqual("/position/"u8))
                        {
                            if (TryParsePos(body, out var pos, out bool isFix, out string why, out var fail))
                            {
                                if (isFix)
                                {
                                    lock (_lock)
                                    {
                                        _latest = pos;
                                        _latestStamp++;
                                    }
                                    _lastWhy = null;   // 定上位就不该再挂着旧失败原因
                                }
                                else
                                {
                                    // 失败帧不覆盖 _latest：否则界面会拿 x=0,y=0 当实时位置
                                    _lastWhy = why;
                                    if (!ReferenceEquals(fail, FailInfo.Empty)) _lastFail = fail;
                                    lock (_lock) _failureStamp++;
                                }
                                ok = true;
                            }
                        }
                    }

                    reader.Advance(total);
                    WriteResponse(stream, ok, keepAlive);
                    if (!keepAlive) return;
                }
            }
        }
        catch
        {
            // 单个连接异常不影响服务
        }
    }

    /// <summary>可复用的 HTTP 字节读取缓冲（ArrayPool 租借，连接结束归还）。</summary>
    private sealed class RequestReader : IDisposable
    {
        private readonly Stream _stream;
        private byte[] _buf;
        private int _start;
        private int _end;

        public RequestReader(Stream stream)
        {
            _stream = stream;
            _buf = System.Buffers.ArrayPool<byte>.Shared.Rent(16384);
        }

        /// <summary>尚未消费的字节。</summary>
        public ReadOnlySpan<byte> Window => _buf.AsSpan(_start, _end - _start);

        /// <summary>把剩余字节前移并继续读；返回 false 表示对端关闭或读超时。</summary>
        public bool Fill()
        {
            if (_start > 0)
            {
                int n = _end - _start;
                Buffer.BlockCopy(_buf, _start, _buf, 0, n);
                _end = n;
                _start = 0;
            }
            if (_end == _buf.Length)
            {
                var bigger = System.Buffers.ArrayPool<byte>.Shared.Rent(_buf.Length * 2);
                Buffer.BlockCopy(_buf, 0, bigger, 0, _end);
                System.Buffers.ArrayPool<byte>.Shared.Return(_buf);
                _buf = bigger;
            }
            int read;
            try { read = _stream.Read(_buf, _end, _buf.Length - _end); }
            catch { return false; }
            if (read <= 0) return false;
            _end += read;
            return true;
        }

        public void Advance(int n) => _start += n;

        public void Dispose() => System.Buffers.ArrayPool<byte>.Shared.Return(_buf);
    }

    private static int ParseContentLength(ReadOnlySpan<byte> headers)
    {
        while (headers.Length > 0)
        {
            int nl = headers.IndexOf((byte)'\r');
            var line = nl >= 0 ? headers[..nl] : headers;
            int colon = line.IndexOf((byte)':');
            if (colon > 0 && StartsWithAsciiIgnoreCase(line, "content-length"u8))
            {
                int v = 0;
                int i = colon + 1;
                while (i < line.Length && (line[i] == (byte)' ' || line[i] == (byte)'\t')) i++;
                for (; i < line.Length && line[i] >= (byte)'0' && line[i] <= (byte)'9'; i++)
                    v = v * 10 + (line[i] - (byte)'0');
                return v;
            }
            if (nl < 0) break;
            headers = headers[(nl + 1)..];
            if (headers.Length > 0 && headers[0] == (byte)'\n') headers = headers[1..];
        }
        return 0;
    }

    private static bool StartsWithAsciiIgnoreCase(ReadOnlySpan<byte> span, ReadOnlySpan<byte> prefix)
    {
        if (span.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            byte a = span[i], b = prefix[i];
            if (a >= (byte)'A' && a <= (byte)'Z') a = (byte)(a + 32);
            if (b >= (byte)'A' && b <= (byte)'Z') b = (byte)(b + 32);
            if (a != b) return false;
        }
        return true;
    }

    private static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> span, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i + needle.Length <= span.Length; i++)
            if (StartsWithAsciiIgnoreCase(span[i..], needle)) return true;
        return false;
    }

    /// <summary>
    /// 零对象分配的定位 JSON 解析：取 map/x/y/facing/view/state，以及失败包的 ok/why
    /// 和附带信息（winproc/wintitle/winw/winh/frame/frame_t）。
    /// 失败包用的是扁平键而不是嵌套对象：这里按属性名平铺解析，嵌套会多一层状态机。
    /// </summary>
    private static bool TryParsePos(ReadOnlySpan<byte> body, out PlayerPos pos, out bool isFix, out string why,
        out FailInfo fail)
    {
        pos = new PlayerPos();
        isFix = true;      // 定位包没有 ok 字段，默认当成定位结果
        why = "";
        fail = FailInfo.Empty;
        string? fproc = null, ftitle = null, fframe = null;
        int fw = 0, fh = 0;
        long ft = 0;
        if (body.IsEmpty) return false;
        try
        {
            var r = new Utf8JsonReader(body);
            string? prop = null;
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.PropertyName) { prop = r.GetString(); continue; }
                if (r.TokenType is JsonTokenType.True or JsonTokenType.False)
                {
                    if (prop == "ok") isFix = r.TokenType == JsonTokenType.True;
                    prop = null;
                    continue;
                }
                if (r.TokenType != JsonTokenType.String && r.TokenType != JsonTokenType.Number) continue;
                switch (prop)
                {
                    case "map": pos.Map = r.GetString() ?? ""; break;
                    case "x": pos.X = r.GetDouble(); break;
                    case "y": pos.Y = r.GetDouble(); break;
                    case "facing": pos.Facing = r.GetDouble(); break;
                    case "view": pos.View = r.GetDouble(); break;
                    case "state": pos.State = r.GetString() ?? ""; break;
                    case "why": why = r.GetString() ?? ""; break;
                    case "winproc": fproc = r.GetString() ?? ""; break;
                    case "wintitle": ftitle = r.GetString() ?? ""; break;
                    case "winw": fw = (int)r.GetDouble(); break;
                    case "winh": fh = (int)r.GetDouble(); break;
                    case "frame": fframe = r.GetString() ?? ""; break;
                    case "frame_t": ft = (long)r.GetDouble(); break;
                }
                prop = null;
            }
        }
        catch { return false; }
        if (fproc != null || ftitle != null || fframe != null)
        {
            fail = new FailInfo
            {
                Proc = fproc ?? "",
                Title = ftitle ?? "",
                W = fw,
                H = fh,
                Frame = fframe ?? "",
                FrameT = ft,
                Stamp = Interlocked.Increment(ref _failSeq),
            };
        }
        return true;
    }

    private static readonly byte[] Resp200KeepAlive = BuildResponse("200 OK", "{\"ok\":true}", true);
    private static readonly byte[] Resp200Close = BuildResponse("200 OK", "{\"ok\":true}", false);
    private static readonly byte[] Resp404KeepAlive = BuildResponse("404 Not Found", "{\"ok\":false}", true);
    private static readonly byte[] Resp404Close = BuildResponse("404 Not Found", "{\"ok\":false}", false);

    private static byte[] BuildResponse(string status, string json, bool keepAlive)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            $"Connection: {(keepAlive ? "keep-alive" : "close")}\r\n" +
            "\r\n");
        var all = new byte[header.Length + body.Length];
        header.CopyTo(all, 0);
        body.CopyTo(all, header.Length);
        return all;
    }

    private static void WriteResponse(Stream stream, bool ok, bool keepAlive)
    {
        var buf = ok
            ? (keepAlive ? Resp200KeepAlive : Resp200Close)
            : (keepAlive ? Resp404KeepAlive : Resp404Close);
        stream.Write(buf, 0, buf.Length);
        stream.Flush();
    }

    public void Dispose()
    {
        StopLocatorProcess();
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _running = false;
        _portUnavailable = false;
    }
}
