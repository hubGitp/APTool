using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Frames;

namespace XingYuan.Core.Vision;

/// <summary>任务层能看到的场景枚举。顺序固定，日志与诊断包里的名字直接用它。</summary>
public enum SceneId
{
    Unknown = 0,
    Loading = 1,
    Login = 2,
    MainMenu = 3,
    World = 4,
    Map = 5,
    Dialog = 6,
    Combat = 7,
    Home = 8,
}

/// <summary>
/// 一块“页面锚点”：参考 1920×1080 坐标系下的矩形 + 事先抽好的 32×18 灰度补丁。
/// 不存原始图片：Core 是 net10.0，没有图像解码器，灰度补丁让运行时是纯数组运算，
/// 也让打包后的体积只多几十 KB。
/// </summary>
public sealed class SceneAnchor
{
    public SceneAnchor(string name, RectI referenceRect, byte[] gray)
    {
        if (gray.Length != SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight)
        {
            throw new ArgumentException($"anchor grid must be {SceneAnchorSet.GridWidth}x{SceneAnchorSet.GridHeight}", nameof(gray));
        }

        Name = name;
        ReferenceRect = referenceRect;
        Gray = gray;
        (Mean, Std) = Stats(gray);
    }

    public string Name { get; }

    /// <summary>参考 1920×1080 坐标系里的位置，运行时按帧宽等比投影。</summary>
    public RectI ReferenceRect { get; }

    public byte[] Gray { get; }

    public double Mean { get; }

    public double Std { get; }

    private static (double Mean, double Std) Stats(byte[] values)
    {
        var sum = 0.0;
        var sumSq = 0.0;
        foreach (var v in values)
        {
            sum += v;
            sumSq += v * v;
        }

        var mean = sum / values.Length;
        var variance = Math.Max(0, sumSq / values.Length - mean * mean);
        return (mean, Math.Sqrt(variance));
    }
}

/// <summary>
/// 一组锚点。一个场景可以挂多个锚点（小地图 + 底部技能盘），命中取最高分。
/// 阈值放在场景级：同一场景的不同锚点不该各调一套阈值，否则“哪个锚点先命中”会变得不可解释。
/// </summary>
public sealed class SceneAnchorSet
{
    public const int GridWidth = 32;
    public const int GridHeight = 18;
    public const int ReferenceWidth = Roi.ReferenceWidth;
    public const int ReferenceHeight = Roi.ReferenceHeight;

    private readonly Dictionary<SceneId, List<SceneAnchor>> _anchors = new();
    private readonly Dictionary<SceneId, double> _thresholds = new();

    public IReadOnlyDictionary<SceneId, List<SceneAnchor>> All => _anchors;

    /// <summary>没有显式配置时用的默认阈值。0.72 是经验值：低于它多半是「同页面不同弹窗」。</summary>
    public const double DefaultThreshold = 0.72;

    public SceneAnchorSet Add(SceneId scene, SceneAnchor anchor, double threshold = DefaultThreshold)
    {
        // Loading 可以配锚点：黑屏/纯色靠健康检查，但“带账号横幅的水晶加载页”这类
        // 有结构的加载页健康检查判不出来（亮度方差都正常），只能靠锚点认。
        if (scene is SceneId.Unknown)
        {
            throw new ArgumentException("Unknown 由“没有锚点命中”推出，不能配锚点", nameof(scene));
        }

        if (!_anchors.TryGetValue(scene, out var list))
        {
            list = new List<SceneAnchor>();
            _anchors[scene] = list;
        }

        list.Add(anchor);
        _thresholds[scene] = threshold;
        return this;
    }

    public IReadOnlyList<SceneAnchor> AnchorsOf(SceneId scene)
        => _anchors.TryGetValue(scene, out var list) ? list : Array.Empty<SceneAnchor>();

    public double ThresholdOf(SceneId scene)
        => _thresholds.TryGetValue(scene, out var value) ? value : DefaultThreshold;

    public IEnumerable<SceneId> Scenes => _anchors.Keys;

    /// <summary>锚点总数，诊断与性能基线用。</summary>
    public int AnchorCount
    {
        get
        {
            var sum = 0;
            foreach (var list in _anchors.Values) sum += list.Count;
            return sum;
        }
    }

    /// <summary>
    /// 把帧上的一块矩形采样成统一网格的灰度图。矩形是参考系坐标，先按帧宽高等比投影，
    /// 天然支持 1080p / 4K / 窗口化后的任意客户区尺寸。
    ///
    /// 采样的是「格尺度梯度幅度」而不是亮度本身：HUD 上的图标、文字在格尺度上有陡峭边缘，
    /// 而背后的 3D 场景在同一尺度上是低频的。直接用亮度做 ZNCC，同一排图标在草地/岩壁/
    /// 紫花背景下分数能从 1.00 掉到 0.13——差异全来自背景不是 HUD；换成粗梯度后，
    /// 背景被高通滤掉，HUD 结构主导分数。
    /// </summary>
    public static byte[] SampleGrid(FrameBuffer frame, RectI referenceRect)
    {
        var grid = new byte[GridWidth * GridHeight];
        SampleInto(frame, referenceRect, grid);
        return grid;
    }

    /// <summary>
    /// 采样到调用方提供的缓冲区，供识别热路径使用。
    /// 每帧要算 20 个锚点，原来每次采样都 new 一个 double[627] + byte[576]（≈5.6KB），
    /// 30fps 下 ≈3.4MB/s 的 Gen0 垃圾——识别本身只有 0.3ms，GC 反而成了主要开销。
    /// 热路径改成 stackalloc 复用后，单帧额外分配接近 0。
    /// </summary>
    public static void SampleInto(FrameBuffer frame, RectI referenceRect, Span<byte> grid)
    {
        if (grid.Length < GridWidth * GridHeight) throw new ArgumentException("grid buffer too small", nameof(grid));
        var meta = frame.Meta;
        var span = frame.Span;
        var bpp = meta.BytesPerPixel;
        var stride = meta.Stride;

        var sx = meta.Width / (double)ReferenceWidth;
        var sy = meta.Height / (double)ReferenceHeight;
        var fx = referenceRect.X * sx;
        var fy = referenceRect.Y * sy;
        var fw = referenceRect.Width * sx;
        var fh = referenceRect.Height * sy;

        // 先取 (32+1)×(18+1) 个格点亮度，再在相邻格点间求差，得到 32×18 的梯度幅度。
        var cw = fw / GridWidth;
        var ch = fh / GridHeight;
        Span<double> points = stackalloc double[(GridWidth + 1) * (GridHeight + 1)];
        for (var py = 0; py <= GridHeight; py++)
        {
            var y = (int)Math.Round(fy + py * ch);
            if (y < 0) y = 0;
            if (y >= meta.Height) y = meta.Height - 1;
            for (var px = 0; px <= GridWidth; px++)
            {
                var x = (int)Math.Round(fx + px * cw);
                if (x < 0) x = 0;
                if (x >= meta.Width) x = meta.Width - 1;

                var offset = y * stride + x * bpp;
                if (offset + bpp - 1 >= span.Length)
                {
                    points[py * (GridWidth + 1) + px] = 0;
                    continue;
                }

                // BGR / BGRA 的通道顺序一致，灰度按 ITU-R BT.601 权重取。
                points[py * (GridWidth + 1) + px] = meta.Format switch
                {
                    PixelFormat.Gray8 => span[offset],
                    _ => 0.299 * span[offset + 2] + 0.587 * span[offset + 1] + 0.114 * span[offset],
                };
            }
        }

        for (var gy = 0; gy < GridHeight; gy++)
        {
            for (var gx = 0; gx < GridWidth; gx++)
            {
                var p = points[gy * (GridWidth + 1) + gx];
                var dx = points[gy * (GridWidth + 1) + gx + 1] - p;
                var dy = points[(gy + 1) * (GridWidth + 1) + gx] - p;
                var magnitude = Math.Abs(dx) + Math.Abs(dy);
                grid[gy * GridWidth + gx] = (byte)Math.Clamp(magnitude, 0, 255);
            }
        }
    }

    /// <summary>
    /// 零均值归一化互相关。对亮度、对比度、HUD 半透明都不敏感——
    /// 野外从白天到夜晚整屏变暗，直接逐像素比差会全错，ZNCC 不会。
    /// </summary>
    public static double Similarity(ReadOnlySpan<byte> sample, ReadOnlySpan<byte> anchor, double anchorMean, double anchorStd)
    {
        if (sample.Length != anchor.Length) return 0;
        if (anchorStd < 1e-6) return 0; // 纯色锚点没有可区分性

        var mean = 0.0;
        foreach (var v in sample) mean += v;
        mean /= sample.Length;

        var cov = 0.0;
        var varSample = 0.0;
        for (var i = 0; i < sample.Length; i++)
        {
            var d = sample[i] - mean;
            cov += d * (anchor[i] - anchorMean);
            varSample += d * d;
        }

        // ZNCC = 协方差 / (样本标准差 × 锚点标准差)。
        // 注意两个标准差都是“方差”（除以 N 之后）的平方根，分母里不能再带长度——
        // 早期写成 sd × N × anchorStd 会把相似度压成 1/N，1.0 完美匹配只剩 0.04。
        var sd = Math.Sqrt(varSample / sample.Length);
        if (sd < 1e-6) return 0;
        return cov / sample.Length / (sd * anchorStd);
    }

    public double Score(FrameBuffer frame, SceneAnchor anchor)
    {
        Span<byte> sample = stackalloc byte[GridWidth * GridHeight];
        SampleInto(frame, anchor.ReferenceRect, sample);
        return Similarity(sample, anchor.Gray, anchor.Mean, anchor.Std);
    }

    /// <summary>
    /// 带缩放与平移的匹配：把锚点矩形按 scale 缩放、再平移 (dx,dy) 后重新采样。
    /// 登录卡是网页窗口，可以被拖动、也会随窗口大小缩放，固定矩形必然失配（实测 028/031 掉到 0.04）。
    /// 只在普通匹配失败时对 Login 跑一次小范围搜索，热路径成本不变。
    /// </summary>
    public double ScoreShifted(FrameBuffer frame, SceneAnchor anchor, double scale, int dx, int dy)
    {
        var rect = anchor.ReferenceRect;
        var w = (int)Math.Round(rect.Width * scale);
        var h = (int)Math.Round(rect.Height * scale);
        if (w < 8 || h < 8) return 0;
        var shifted = new RectI(rect.X + dx + (rect.Width - w) / 2, rect.Y + dy + (rect.Height - h) / 2, w, h);
        Span<byte> sample = stackalloc byte[GridWidth * GridHeight];
        SampleInto(frame, shifted, sample);
        return Similarity(sample, anchor.Gray, anchor.Mean, anchor.Std);
    }

    public string ToJson()
    {
        var scenes = new JsonArray();
        foreach (var (scene, list) in _anchors)
        {
            var anchors = new JsonArray();
            foreach (var anchor in list)
            {
                anchors.Add(new JsonObject
                {
                    ["name"] = anchor.Name,
                    ["rect"] = new JsonArray(anchor.ReferenceRect.X, anchor.ReferenceRect.Y, anchor.ReferenceRect.Width, anchor.ReferenceRect.Height),
                    ["gray"] = Convert.ToBase64String(anchor.Gray),
                });
            }

            scenes.Add(new JsonObject
            {
                ["id"] = scene.ToString(),
                ["threshold"] = _thresholds[scene],
                ["anchors"] = anchors,
            });
        }

        return new JsonObject { ["version"] = 1, ["grid"] = new JsonArray(GridWidth, GridHeight), ["scenes"] = scenes }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    public static SceneAnchorSet Load(string path) => Parse(File.ReadAllText(path));

    public static SceneAnchorSet Parse(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var set = new SceneAnchorSet();
        foreach (var sceneNode in root["scenes"]!.AsArray())
        {
            var scene = Enum.Parse<SceneId>(sceneNode!["id"]!.GetValue<string>());
            var threshold = sceneNode["threshold"]?.GetValue<double>() ?? DefaultThreshold;
            foreach (var anchorNode in sceneNode["anchors"]!.AsArray())
            {
                var rectArray = anchorNode!["rect"]!.AsArray();
                var rect = new RectI(
                    rectArray[0]!.GetValue<int>(),
                    rectArray[1]!.GetValue<int>(),
                    rectArray[2]!.GetValue<int>(),
                    rectArray[3]!.GetValue<int>());
                var gray = Convert.FromBase64String(anchorNode["gray"]!.GetValue<string>());
                set.Add(scene, new SceneAnchor(anchorNode["name"]!.GetValue<string>(), rect, gray), threshold);
            }
        }

        return set;
    }
}

/// <summary>一次识别的结果。Score 是 ZNCC，1.0 表示与锚点完全同构。</summary>
public readonly record struct SceneMatch(SceneId Scene, double Score, string? Anchor)
{
    public static readonly SceneMatch None = new(SceneId.Unknown, 0, null);
}

/// <summary>帧健康：黑屏、纯色加载页、尺寸异常时必须先停手，不进入模板匹配。</summary>
public static class SceneHealth
{
    /// <summary>方差低于该值视为纯色页（加载/过场）。整屏战斗特效也不会低于这个量级。</summary>
    public const double PlainVariance = 6.0;

    public const double MinBrightness = 6.0;

    public static bool IsUsable(FrameBuffer frame, out string reason)
    {
        var meta = frame.Meta;
        if (meta.Width < 640 || meta.Height < 360)
        {
            reason = $"frame-too-small {meta.Width}x{meta.Height}";
            return false;
        }

        var stats = Brightness(frame);
        if (stats.Mean < MinBrightness)
        {
            reason = "frame-black";
            return false;
        }

        if (stats.Variance < PlainVariance)
        {
            reason = "frame-plain";
            return false;
        }

        // 白闪过场：整帧接近纯白（均值 >230 且标准差 <28.3，即方差 <800）。
        // 这不是“纯色页”但同样不能当游戏画面用：这类帧被放进匹配流程，白底上没有锚点 → Unknown，
        // 任务会以为画面正常。方差上界从 1600 收紧到 800（评审-1-1 §F-3）：
        // 1600 对应标准差 40，雪原/雪天画面本来就在这个区间，被误判成白闪过场后任务会白等。
        if (stats.Mean > 230 && stats.Variance < 800)
        {
            reason = "frame-white";
            return false;
        }

        reason = "ok";
        return true;
    }

    /// <summary>整帧抽 64×36 个点算亮度与方差，两万像素级别的开销，不进识别热路径之外。</summary>
    public static (double Mean, double Variance) Brightness(FrameBuffer frame)
    {
        const int gw = 64, gh = 36;
        var meta = frame.Meta;
        var span = frame.Span;
        var bpp = meta.BytesPerPixel;
        var stride = meta.Stride;
        var sum = 0.0;
        var sumSq = 0.0;
        var count = 0;

        for (var gy = 0; gy < gh; gy++)
        {
            var y = (int)((gy + 0.5) * meta.Height / gh);
            if (y >= meta.Height) y = meta.Height - 1;
            for (var gx = 0; gx < gw; gx++)
            {
                var x = (int)((gx + 0.5) * meta.Width / gw);
                if (x >= meta.Width) x = meta.Width - 1;
                var offset = y * stride + x * bpp;
                if (offset + bpp - 1 >= span.Length) continue;
                var v = meta.Format == PixelFormat.Gray8
                    ? span[offset]
                    : (byte)Math.Clamp(0.299 * span[offset + 2] + 0.587 * span[offset + 1] + 0.114 * span[offset], 0, 255);
                sum += v;
                sumSq += v * v;
                count++;
            }
        }

        if (count == 0) return (0, 0);
        var mean = sum / count;
        return (mean, Math.Max(0, sumSq / count - mean * mean));
    }
}

/// <summary>
/// 分类器：对每个场景的每个锚点算一次 ZNCC，取最高分。低于阈值就判 Unknown。
/// 只认“图形锚点”（图标、边框、色块），不认文字——多语言 UI 下文字区靠不住。
/// </summary>
public sealed class SceneClassifier : IVisionUnit
{
    private readonly SceneAnchorSet _set;

    public SceneClassifier(SceneAnchorSet set)
    {
        _set = set;
    }

    public string Id => "scene.classifier";

    public Roi Roi { get; } = new("scene.full", new RectI(0, 0, Roi.ReferenceWidth, Roi.ReferenceHeight));

    public SceneMatch Classify(FrameBuffer frame)
    {
        var best = SceneMatch.None;
        var bestTier = int.MaxValue;
        foreach (var (scene, list) in _set.All)
        {
            var threshold = _set.ThresholdOf(scene);
            var tier = Specificity(scene);
            foreach (var anchor in list)
            {
                var score = _set.Score(frame, anchor);
                if (score < threshold) continue;

                // 更具体的场景一票优先；同档才比分数。
                if (tier < bestTier || (tier == bestTier && score > best.Score))
                {
                    best = new SceneMatch(scene, score, anchor.Name);
                    bestTier = tier;
                }
            }
        }

        // 登录卡是可拖动、可缩放的网页窗口，固定矩形认不出；只在这一类上补一次小范围搜索。
        // 只在“一个锚点都没命中”时搜——正常游戏画面都能命中，没必要付这 10 倍成本
        // （实测开启后单帧 0.24ms → 2.73ms，全帧都搜会把 30fps 的预算吃掉 8% CPU）。
        if (best.Scene == SceneId.Unknown)
        {
            var loginSearch = SearchFloatingPanel(frame, SceneId.Login, _set);
            if (loginSearch.Score >= _set.ThresholdOf(SceneId.Login)) best = loginSearch;
        }

        return best;
    }

    /// <summary>
    /// 浮动面板搜索：3 档缩放 × 5×5 平移。
    /// 登录卡位置漂移几十到上百像素、尺寸缩到 0.75 都见过，所以缩放必须进搜索，
    /// 但档位只放三档——再多也救不回“窗口被极端拉伸”的情况，成本却翻倍。
    /// </summary>
    private static readonly double[] SearchScales = { 1.0, 0.85, 0.72 };

    private static readonly int[] SearchOffsets = { -320, -160, 0, 160, 320 };

    private static SceneMatch SearchFloatingPanel(FrameBuffer frame, SceneId scene, SceneAnchorSet set)
    {
        var best = SceneMatch.None;
        foreach (var anchor in set.AnchorsOf(scene))
        {
            foreach (var scale in SearchScales)
            {
                foreach (var dy in SearchOffsets)
                {
                    foreach (var dx in SearchOffsets)
                    {
                        var score = set.ScoreShifted(frame, anchor, scale, dx, dy);
                        if (score > best.Score) best = new SceneMatch(scene, score, $"{anchor.Name}@{scale:F2}+{dx},{dy}");
                    }
                }
            }
        }

        return best;
    }

    /// <summary>数字越小越具体。World 是兜底档，同档内比分数。</summary>
    private static int Specificity(SceneId scene) => scene switch
    {
        // 加载页/战斗界面必须压过兜底的 World：加载页常常还留着上一帧的半透明 HUD。
        SceneId.Loading => 0,
        SceneId.Combat => 0,
        SceneId.Home => 1,
        SceneId.Dialog => 1,
        SceneId.Map => 1,
        SceneId.MainMenu => 1,
        SceneId.Login => 1,
        SceneId.World => 2,
        _ => 3,
    };

    public AnalysisResult Analyze(FrameBuffer frame)
    {
        var match = Classify(frame);
        return match.Scene == SceneId.Unknown
            ? AnalysisResult.Miss("no-anchor")
            : AnalysisResult.Hit(match.Score, match.Scene.ToString());
    }
}

/// <summary>一次跟踪结论。Stable 表示当前场景已经确认（不在切换确认期）。</summary>
public readonly record struct SceneObservation(
    SceneId Scene,
    double Confidence,
    string? Anchor,
    int Sequence,
    bool Stable,
    long ChangedAtSequence);

/// <summary>
/// 场景跟踪：单帧结论有抖动（过场动画、半透明弹窗），必须做迟滞。
/// - 新场景要连续 ConfirmFrames 帧命中才切；
/// - 当前场景连续 DropFrames 帧无命中才退回 Unknown；
/// - 黑屏/纯色直接判 Loading，且立即生效（任务必须马上停手，不能等两帧）。
/// </summary>
public sealed class SceneTracker
{
    private SceneId _current = SceneId.Unknown;
    private SceneId _candidate = SceneId.Unknown;
    private int _candidateCount;
    private int _missCount;
    private double _confidence;
    private string? _anchor;
    private long _changedAt;
    private readonly object _gate = new();

    public SceneTracker(SceneClassifier classifier, int confirmFrames = 2, int dropFrames = 3)
    {
        Classifier = classifier;
        ConfirmFrames = Math.Max(1, confirmFrames);
        DropFrames = Math.Max(1, dropFrames);
    }

    public SceneClassifier Classifier { get; }

    public int ConfirmFrames { get; }

    public int DropFrames { get; }

    public SceneId Current { get { lock (_gate) return _current; } }

    /// <summary>迟滞状态会被心跳线程与任务线程同时读：整段加锁，任何时刻读到的都是自洽的一帧结论。</summary>
    public SceneObservation Observe(FrameContext ctx)
    {
        lock (_gate) return ObserveCore(ctx);
    }

    private SceneObservation ObserveCore(FrameContext ctx)
    {
        var frame = ctx.Lease.Buffer;
        var sequence = ctx.Lease.Meta.Sequence;
        if (frame is null)
        {
            return Snapshot(SceneId.Unknown, sequence, stable: false);
        }

        if (!SceneHealth.IsUsable(frame, out _))
        {
            // 加载页不需要迟滞：一帧黑屏就该让任务停下。
            if (_current != SceneId.Loading)
            {
                _current = SceneId.Loading;
                _changedAt = sequence;
            }

            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            _missCount = 0;
            _confidence = 1.0;
            _anchor = null;
            return Snapshot(_current, sequence, stable: true);
        }

        var match = Classifier.Classify(frame);

        // 有结构的加载页（带账号横幅的水晶页）走锚点判定，但语义和黑屏一样：立即停手，不等迟滞。
        if (match.Scene == SceneId.Loading)
        {
            if (_current != SceneId.Loading)
            {
                _current = SceneId.Loading;
                _changedAt = sequence;
            }

            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            _missCount = 0;
            _confidence = match.Score;
            _anchor = match.Anchor;
            return Snapshot(_current, sequence, stable: true);
        }

        if (match.Scene == SceneId.Unknown)
        {
            _missCount++;
            if (_current is not (SceneId.Unknown or SceneId.Loading) && _missCount >= DropFrames)
            {
                _current = SceneId.Unknown;
                _changedAt = sequence;
                _confidence = 0;
                _anchor = null;
            }

            return Snapshot(_current, sequence, stable: _candidateCount > 0 ? false : _missCount == 0);
        }

        _missCount = 0;
        if (match.Scene == _current)
        {
            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            _confidence = match.Score;
            _anchor = match.Anchor;
            return Snapshot(_current, sequence, stable: true);
        }

        if (match.Scene == _candidate)
        {
            _candidateCount++;
        }
        else
        {
            _candidate = match.Scene;
            _candidateCount = 1;
        }

        _confidence = match.Score;
        _anchor = match.Anchor;

        // 从 Unknown 起步时直接采纳：第一帧就该告诉任务“我在哪”，没有历史需要保护。
        if (_current == SceneId.Unknown || _candidateCount >= ConfirmFrames)
        {
            _current = _candidate;
            _changedAt = sequence;
            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            return Snapshot(_current, sequence, stable: true);
        }

        return Snapshot(_current, sequence, stable: false);
    }

    public void Reset()
    {
        lock (_gate)
        {
            _current = SceneId.Unknown;
            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            _missCount = 0;
            _confidence = 0;
            _anchor = null;
            _changedAt = 0;
        }
    }

    private SceneObservation Snapshot(SceneId scene, int sequence, bool stable)
        => new(scene, _confidence, _anchor, sequence, stable, _changedAt);
}
