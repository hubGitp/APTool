namespace XingYuan.Core.Navigation;

/// <summary>路线执行结果。</summary>
public enum RouteRunStatus
{
    Running = 0,
    Arrived = 1,
    Failed = 2,
}

/// <summary>执行器调参。默认值即产品值，改这里等于改行为，需要同步评审文档。</summary>
public sealed record RouteExecutorOptions
{
    /// <summary>卡住判定的时间窗：这么多秒内位移不超过 <see cref="StuckDistance"/> 就算卡住。</summary>
    public double StuckWindowSeconds { get; init; } = 3.0;

    /// <summary>卡住判定的位移阈值（米）。低于它视为没动。</summary>
    public double StuckDistance { get; init; } = 0.5;

    /// <summary>允许重规划的次数上限，超过就以 <c>stuck</c> / <c>no-path</c> 收工。</summary>
    public int MaxReplans { get; init; } = 3;

    /// <summary>两次重规划之间的最小间隔，避免每帧都算一遍 A*。</summary>
    public double ReplanCooldownSeconds { get; init; } = 1.0;

    /// <summary>单段最长时间（秒），超时以 <c>timeout</c> 收工。</summary>
    public double MaxSeconds { get; init; } = 600.0;

    public double LookaheadMeters { get; init; } = 5.0;

    public static RouteExecutorOptions Default { get; } = new();
}

/// <summary>一步执行决策：给任务层直接照着发输入，不含任何游戏内状态。</summary>
/// <remarks>LoopIndex 是"已跑完的圈数"：跑到终点时等于 max(1, LoopCount)，不是从 0 开始的游标。</remarks>
public sealed record RouteDecision(
    RouteRunStatus Status,
    SteeringCommand Steering,
    int LoopIndex,
    int SegmentIndex,
    string SegmentId,
    int PointIndex,
    string TargetPointId,
    bool Flying,
    bool Mounted,
    double RemainingMeters,
    int Replans,
    IReadOnlyList<Vec2> Path,
    string Reason)
{
    public bool Arrived => Status == RouteRunStatus.Arrived;

    public bool Failed => Status == RouteRunStatus.Failed;
}

/// <summary>
/// 2-3 路线执行器：把「路线定义 + 当前坐标 + 当前朝向 + 当前时刻」推进成每一步该发什么输入。
/// 纯逻辑、不看时钟也不碰输入后端，所以整条路线可以在没有任何游戏窗口的情况下跑通并断言。
/// 负责四件事：逐点到达与循环、网格重规划、卡住脱困、失败原因。
/// </summary>
public sealed class RouteExecutor
{
    private readonly RouteDefinition _route;
    private readonly NavGrid? _grid;
    private readonly RouteExecutorOptions _options;
    private readonly PurePursuit _pursuit;

    private int _loopIndex;
    private int _segmentIndex;
    private int _pointIndex;
    private int _replans;
    private double? _startedAt;
    private Vec2? _lastProgressAt;
    private double? _lastProgressTime;
    private double _lastReplanTime = double.NegativeInfinity;
    private IReadOnlyList<Vec2> _path = [];
    private string _reason = "running";

    public RouteExecutor(RouteDefinition route, NavGrid? grid = null, RouteExecutorOptions? options = null)
    {
        _route = route ?? throw new ArgumentNullException(nameof(route));
        _grid = grid;
        _options = options ?? RouteExecutorOptions.Default;
        _pursuit = new PurePursuit(_options.LookaheadMeters);
    }

    public RouteRunStatus Status { get; private set; } = RouteRunStatus.Running;

    public int SegmentIndex => _segmentIndex;

    public int PointIndex => _pointIndex;

    public int Replans => _replans;

    public string Reason => _reason;

    /// <summary>推进一次。调用方按固定节奏（建议 50~100ms）喂当前位置与朝向。</summary>
    public RouteDecision Advance(Vec2 position, double facingDegrees, double nowSeconds)
    {
        _startedAt ??= nowSeconds;
        _lastProgressAt ??= position;
        _lastProgressTime ??= nowSeconds;

        if (Status != RouteRunStatus.Running) return Result(position, facingDegrees, "done");

        if (nowSeconds - _startedAt.Value > _options.MaxSeconds)
        {
            return Fail(position, facingDegrees, "timeout");
        }

        if (_route.Segments.Count == 0)
        {
            return Fail(position, facingDegrees, "empty-route");
        }

        var segment = _route.Segments[Math.Clamp(_segmentIndex, 0, _route.Segments.Count - 1)];
        if (segment.Points.Count == 0)
        {
            // 空段直接跳过，不把它当成失败——分段录制里空段是合法中间态。
            if (!AdvanceSegment(nowSeconds)) return Finish(position, facingDegrees);
            return Advance(position, facingDegrees, nowSeconds);
        }

        var target = segment.Points[Math.Clamp(_pointIndex, 0, segment.Points.Count - 1)];

        // 1. 逐点到达：进圈就推进，不看速度也不看朝向。
        if (Vec2.Distance(position, target.Planar) <= target.ArriveRadius)
        {
            if (!AdvancePoint(nowSeconds)) return Finish(position, facingDegrees);
            return Advance(position, facingDegrees, nowSeconds);
        }

        // 2. 卡住判定：时间窗内位移过小就重规划；重规划用完还卡，明确报 stuck。
        if (CheckStuck(position, nowSeconds, out var stuck))
        {
            if (stuck) return Fail(position, facingDegrees, "stuck");
        }

        // 3. 规划：飞行段直线飞（水面/悬崖不绕），地面段走网格；没有网格就按直线走。
        if (_path.Count == 0 || ReplanDue(nowSeconds))
        {
            if (!Replan(position, target, segment, nowSeconds, out var failure))
            {
                return Fail(position, facingDegrees, failure);
            }
        }

        var polyline = BuildPolyline(position, target.Planar);
        var steering = _pursuit.Compute(polyline, position, facingDegrees, 1);
        return Result(position, facingDegrees, "running") with
        {
            Steering = steering,
            RemainingMeters = RouteGeometry.RemainingDistance(polyline, position),
        };
    }

    private RouteDecision Finish(Vec2 position, double facingDegrees)
    {
        Status = RouteRunStatus.Arrived;
        return Result(position, facingDegrees, "arrived");
    }

    private RouteDecision Fail(Vec2 position, double facingDegrees, string reason)
    {
        Status = RouteRunStatus.Failed;
        _reason = reason;
        return Result(position, facingDegrees, reason);
    }

    /// <summary>点推进；返回 false 表示整条路线走完了。</summary>
    private bool AdvancePoint(double nowSeconds)
    {
        var segment = _route.Segments[_segmentIndex];
        _pointIndex++;
        _path = [];
        ResetStuckWindow(nowSeconds);
        _reason = "point:" + (segment.Points.Count > 0 ? segment.Points[Math.Min(_pointIndex, segment.Points.Count - 1)].Id : segment.Id);
        return _pointIndex < segment.Points.Count || AdvanceSegment(nowSeconds);
    }

    /// <summary>段推进；返回 false 表示循环跑完了。</summary>
    private bool AdvanceSegment(double nowSeconds)
    {
        _segmentIndex++;
        _pointIndex = 0;
        _path = [];
        ResetStuckWindow(nowSeconds);
        if (_segmentIndex < _route.Segments.Count) return true;

        _loopIndex++;
        if (_loopIndex >= Math.Max(1, _route.LoopCount)) return false;

        _segmentIndex = 0;
        return true;
    }

    private void ResetStuckWindow(double nowSeconds)
    {
        _lastProgressAt = null;
        _lastProgressTime = nowSeconds;
    }

    /// <summary>返回 true 表示本帧发生了卡住事件（已重规划或应判失败）。</summary>
    private bool CheckStuck(Vec2 position, double nowSeconds, out bool fatal)
    {
        fatal = false;
        var anchor = _lastProgressAt ?? position;
        _lastProgressAt = anchor;
        if (Vec2.Distance(anchor, position) >= _options.StuckDistance)
        {
            _lastProgressAt = position;
            _lastProgressTime = nowSeconds;
            return false;
        }

        if (nowSeconds - (_lastProgressTime ?? nowSeconds) < _options.StuckWindowSeconds) return false;

        // 时间窗到点：先记一次卡住，再按剩余重规划次数决定脱困还是收工。
        _lastProgressTime = nowSeconds;
        if (_replans >= _options.MaxReplans)
        {
            fatal = true;
            return true;
        }

        _replans++;
        _lastReplanTime = double.NegativeInfinity;
        _path = [];
        _reason = "stuck-replan";
        return true;
    }

    private bool ReplanDue(double nowSeconds) =>
        nowSeconds - _lastReplanTime >= _options.ReplanCooldownSeconds && _path.Count > 0;

    private bool Replan(Vec2 position, RoutePoint target, RouteSegment segment, double nowSeconds, out string failure)
    {
        failure = string.Empty;
        _lastReplanTime = nowSeconds;

        if (segment.Flying || _grid is null)
        {
            _path = [position, target.Planar];
            return true;
        }

        var path = _grid.FindPath(position, target.Planar);
        if (path.Count > 0)
        {
            _path = path;
            return true;
        }

        // 网格里没有可行路径：允许用重规划额度再试，额度用完就明确报 no-path。
        if (_replans < _options.MaxReplans)
        {
            _replans++;
            _path = [position, target.Planar];
            _reason = "no-path-replan";
            return true;
        }

        failure = "no-path";
        return false;
    }

    private List<Vec2> BuildPolyline(Vec2 position, Vec2 target)
    {
        var polyline = new List<Vec2>(_path.Count + 1);

        // 网格路径是 1 米一格的格心连成的线：前几格离脚下不到一个到达半径，
        // 而 PurePursuit 把"折线第 index 个点在到达半径内"直接当成到达。
        // 不把这几格剔掉，执行器就会每帧都收到"已到达"、原地不动、3 秒后判卡住。
        var start = _path.Count;
        for (var i = 0; i < _path.Count; i++)
        {
            if (Vec2.Distance(_path[i], position) > _pursuit.ArriveRadius)
            {
                start = i;
                break;
            }
        }

        for (var i = start; i < _path.Count; i++) polyline.Add(_path[i]);
        if (polyline.Count == 0) polyline.Add(position);
        polyline.Add(target);
        return polyline;
    }

    private RouteDecision Result(Vec2 position, double facingDegrees, string reason)
    {
        // 收工时把"当前段/当前点"对齐到最后一个点：段推进会把游标归零，
        // 不这样处理，最后一条决策会报成起点，日志读起来像是没走到。
        var finished = Status == RouteRunStatus.Arrived;
        var segmentIndex = finished ? _route.Segments.Count - 1 : _segmentIndex;
        var segment = _route.Segments.Count == 0
            ? null
            : _route.Segments[Math.Clamp(segmentIndex, 0, _route.Segments.Count - 1)];
        RoutePoint? target = segment is null || segment.Points.Count == 0
            ? null
            : segment.Points[finished ? segment.Points.Count - 1 : Math.Clamp(_pointIndex, 0, segment.Points.Count - 1)];

        var remaining = target is null ? 0 : Vec2.Distance(position, target.Value.Planar);
        return new RouteDecision(
            Status,
            new SteeringCommand(0, 0, 0, Status == RouteRunStatus.Arrived, 1),
            _loopIndex,
            finished ? Math.Max(0, _route.Segments.Count - 1) : _segmentIndex,
            segment?.Id ?? string.Empty,
            _pointIndex,
            target?.Id ?? string.Empty,
            segment?.Flying ?? false,
            segment?.Mounted ?? false,
            remaining,
            _replans,
            _path,
            reason);
    }
}