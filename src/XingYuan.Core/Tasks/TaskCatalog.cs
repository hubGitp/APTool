using System.Text.Json.Nodes;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 任务注册表：加一个任务 = 加一行 <see cref="Add"/>，diff 可审。
/// 未注册的 id 一律查不到，宿主会明确回 <c>unknown-task:&lt;id&gt;</c>，
/// 不再“静默落回某个默认任务还报成功”。
/// </summary>
public sealed class TaskCatalog
{
    private readonly Dictionary<string, ITaskModule> _modules = new(StringComparer.Ordinal);

    /// <summary>已注册的任务 id，按注册顺序（启动日志里打一遍，排障时一眼看到“有哪些任务”）。</summary>
    public IReadOnlyCollection<string> Ids => _modules.Keys;

    public int Count => _modules.Count;

    public void Add(ITaskModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (string.IsNullOrWhiteSpace(module.Id))
        {
            throw new ArgumentException($"任务 {module.GetType().Name} 的 Id 为空", nameof(module));
        }

        // 重复注册直接炸：两个模块抢同一个 id 时，谁生效取决于注册顺序，
        // 这种“悄悄覆盖”比编译错误难查得多。
        if (!_modules.TryAdd(module.Id, module))
        {
            throw new InvalidOperationException($"任务 id 重复注册：{module.Id}");
        }
    }

    public void AddRange(IEnumerable<ITaskModule> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        foreach (var module in modules) Add(module);
    }

    public bool Contains(string? id) => !string.IsNullOrEmpty(id) && _modules.ContainsKey(id);

    /// <summary>
    /// 这个任务支不支持从检查点中间续跑。未注册的 id 一律按“不支持”处理：
    /// 可续列表宁可少列，也不能列一条点了会被后台拒绝的记录（界面计划第十节第二条）。
    /// </summary>
    public bool SupportsResume(string? id) =>
        !string.IsNullOrEmpty(id)
        && _modules.TryGetValue(id, out var module)
        && module.Resume != ResumePolicy.NotResumable;

    /// <summary>按 id 建图。返回 false 表示 id 未注册（调用方应回 unknown-task，而不是跑别的任务）。</summary>
    public bool TryBuild(string? id, TaskContext ctx, JsonNode? args, out TaskGraph graph)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!string.IsNullOrEmpty(id) && _modules.TryGetValue(id, out var module))
        {
            graph = module.Build(ctx, args);
            return true;
        }

        graph = null!;
        return false;
    }
}
