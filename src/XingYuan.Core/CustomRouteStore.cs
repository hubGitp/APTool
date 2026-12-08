using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MapApp;

public class CustomRoute
{
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("color")] public string Color { get; set; } = "";
    [JsonPropertyName("desc")] public string? Desc { get; set; }
    [JsonPropertyName("origin")] public string Origin { get; set; } = "";
    [JsonPropertyName("originname")] public string? OriginName { get; set; }
    [JsonPropertyName("originid")] public string? OriginId { get; set; }
    [JsonPropertyName("createdat")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("scenes")] public Dictionary<string, CustomRouteScene> Scenes { get; set; } = new();
}

public class CustomRouteScene
{
    [JsonPropertyName("order")] public List<long> Order { get; set; } = new();
    [JsonPropertyName("lines")] public List<List<double[]>> Lines { get; set; } = new();
    [JsonPropertyName("groups")] public List<CustomRouteGroup> Groups { get; set; } = new();
    /// <summary>手工落点（折线里 id=0 的点）的名称与「已标记」状态，按 (line, index) 定位。</summary>
    [JsonPropertyName("marks")] public List<CustomRouteMark> Marks { get; set; } = new();
    /// <summary>只有 1 个点的路段：折线模型要求每段 ≥2 点，点位单独记在这里，导出时按原样还回去。</summary>
    [JsonPropertyName("solos")] public List<CustomRouteSoloSegment> Solos { get; set; } = new();
}

/// <summary>单点路段的残片：点位仍在 order 里（有点位、无连线），颜色与段名跟着它存，导出才不丢。</summary>
public class CustomRouteSoloSegment
{
    [JsonPropertyName("color")] public string Color { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("sid")] public string Sid { get; set; } = "";
}

/// <summary>手工途经点的元信息：默认名「途经点 N」，默认不计入完成，可带一段简介。</summary>
public class CustomRouteMark
{
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("counted")] public bool Counted { get; set; }
    /// <summary>简介（可选）。空值不落盘，避免给成千上万个导入点位平白加字段。</summary>
    [JsonPropertyName("desc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Desc { get; set; }
}

public class CustomRouteGroup
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("color")] public string Color { get; set; } = "";
    [JsonPropertyName("dashed")] public bool Dashed { get; set; }
    [JsonPropertyName("linefrom")] public int LineFrom { get; set; }
    [JsonPropertyName("lineto")] public int LineTo { get; set; } = -1;
}

public static class CustomRouteStore
{
    private sealed class Document
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
        /// <summary>已分配过的最大编号。删除路线后不回退，避免删掉 r3 再新建时复用 user/r3、把旧记忆键指到新路线。</summary>
        [JsonPropertyName("seq")] public int Seq { get; set; }
        [JsonPropertyName("routes")] public List<CustomRoute> Routes { get; set; } = new();
    }

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private static List<CustomRoute> routes = new();
    private static int _seq;   // 单调递增的编号水位，删除路线后也不回退
    // 走 DataService.DataRoot（已探测可写的实际数据目录）：用户数据目录只读时自动跟着回退，
    // 不能自己拼 UserDataDir，否则目录只读就会抛异常、把启动流程打断。
    private static string FilePath => Path.Combine(DataService.DataRoot, "custom_routes.json");
    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;

    // 返回独立快照，修改返回值不会修改库内数据。
    public static List<CustomRoute> All { get { lock (Gate) return Copy(routes); } }

    /// <summary>
    /// 按 key 取单条快照（只拷贝这一条）。热路径按 key 找路线时用这个入口，
    /// 别用 <see cref="All"/>——那是整库 JSON 往返，几十上百条路线时一次就是几十毫秒。
    /// </summary>
    public static CustomRoute? Get(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (Gate)
        {
            var found = routes.Find(r => string.Equals(r.Key, key, StringComparison.Ordinal));
            return found == null ? null : Copy(found);
        }
    }

    public static void Load()
    {
        lock (Gate)
        {
            routes = new();
            _seq = 0;
            string path = "";
            try
            {
                path = FilePath;
                if (!File.Exists(path)) MigrateFromUserData(path);
                if (!File.Exists(path)) return;
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Options);
                if (document == null || document.SchemaVersion != 1 || document.Routes == null)
                    throw new InvalidDataException("不支持的路线文件格式。");
                foreach (var route in document.Routes)
                {
                    if (route == null) throw new InvalidDataException("路线为空。");
                    Normalize(route);
                    if (Validate(route).Count != 0 || routes.Any(r => r.Key == route.Key))
                        throw new InvalidDataException("路线数据无效。");
                    routes.Add(route);
                }
                _seq = Math.Max(document.Seq, _seq);
            }
            catch (Exception ex)
            {
                // 启动阶段一律降级为空数据：异常/弹窗打断启动比丢一次路线列表更糟，细节只进日志。
                AppLog.Error("route", ex, "读取自定义路线失败，本次以空数据启动：" + path);
                routes = new();
                _seq = 0;
                // 备份失败（例如目录只读）也不能阻止程序启动。
                try
                {
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                    var backup = path + ".bak_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                    var candidate = backup;
                    for (int i = 2; File.Exists(candidate); i++) candidate = backup + "_" + i;
                    File.Move(path, candidate);
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// 数据目录回退后（用户数据目录只读），把原来那份 custom_routes.json 复制到新的可写目录，
    /// 否则用户会看到「我的路线」突然清空。目标已存在时不覆盖。
    /// </summary>
    private static void MigrateFromUserData(string target)
    {
        try
        {
            if (string.IsNullOrEmpty(target)) return;
            string source = Path.Combine(DataService.UserDataDir, "custom_routes.json");
            if (!File.Exists(source)) return;
            if (string.Equals(Path.GetDirectoryName(target), DataService.UserDataDir, StringComparison.OrdinalIgnoreCase)) return;
            File.Copy(source, target, false);
        }
        catch (Exception ex)
        {
            AppLog.Error("route", ex, "把自定义路线复制到备用数据目录失败");
        }
    }

    /// <summary>写入自定义路线。失败只写日志并返回 false，不把异常抛给调用方。</summary>
    public static bool Save()
    {
        lock (Gate)
        {
            string path = "";
            string temporary = "";
            try
            {
                path = FilePath;
                temporary = path + ".tmp";
                var json = JsonSerializer.Serialize(new Document { SchemaVersion = 1, Seq = _seq, Routes = routes }, Options);
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                // 只读属性会让 File.Replace 报 Access denied（文件夹设只读会传给文件）
                DataService.ClearReadOnly(path);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                return true;
            }
            catch (Exception ex)
            {
                try { if (temporary.Length > 0) File.Delete(temporary); } catch { }
                AppLog.Error("route", ex, "保存自定义路线失败，请检查数据目录写入权限和磁盘空间：" + path);
                return false;
            }
        }
    }

    public static string NextKey()
    {
        lock (Gate)
        {
            // 编号规则（4.6）：现有最大 key + 1。删掉 r1/r2 后下一条接着剩下的最大编号 +1。
            // 删除单条路线时会清空 Settings.RouteKey，避免旧记忆键指到新路线。
            var maximum = System.Numerics.BigInteger.Zero;
            foreach (var route in routes)
                if (Regex.IsMatch(route.Key ?? "", @"^user/r[0-9]+$") &&
                    System.Numerics.BigInteger.TryParse(route.Key![6..], out var number))
                    maximum = System.Numerics.BigInteger.Max(maximum, number);
            _seq = (int)System.Numerics.BigInteger.Min(maximum + 1, int.MaxValue);
            return "user/r" + _seq.ToString(CultureInfo.InvariantCulture);
        }
    }

    public static CustomRoute? FindByName(string name)
    {
        lock (Gate)
        {
            var found = routes.Find(r => string.Equals(r.Name.Trim(), name?.Trim(), StringComparison.Ordinal));
            return found == null ? null : Copy(found);
        }
    }

    public static string UniqueName(string baseName)
    {
        lock (Gate)
        {
            var name = (baseName ?? "").Trim();
            var candidate = name;
            for (int i = 2; routes.Any(r => string.Equals(r.Name.Trim(), candidate, StringComparison.Ordinal)); i++)
            {
                var suffix = " (" + i + ")";
                candidate = name[..Math.Min(name.Length, Math.Max(0, 100 - suffix.Length))] + suffix;
            }
            return candidate;
        }
    }

    public static void Upsert(CustomRoute route, bool overwrite)
    {
        ArgumentNullException.ThrowIfNull(route);
        lock (Gate)
        {
            // 在副本上处理，验证失败不污染现有库。
            var item = Copy(route);
            if (!overwrite) item.Key = NextKey();
            Normalize(item);
            var errors = Validate(item);
            if (errors.Count != 0) throw new ArgumentException(string.Join("；", errors), nameof(route));
            int index = overwrite ? routes.FindIndex(r => r.Key == item.Key) : -1;
            if (index >= 0) routes[index] = item;
            else routes.Add(item);
            route.Key = item.Key;
        }
    }

    public static bool Delete(string key)
    {
        lock (Gate) return routes.RemoveAll(r => string.Equals(r.Key, key, StringComparison.Ordinal)) > 0;
    }

    public static List<string> Validate(CustomRoute route)
    {
        var errors = new List<string>();
        if (route == null) { errors.Add("路线不能为空。"); return errors; }
        if (string.IsNullOrWhiteSpace(route.Name) || route.Name.Length > 100) errors.Add("路线名称不能为空且不能超过100字。");
        if (!Regex.IsMatch(route.Color ?? "", @"\A#[0-9a-fA-F]{6}\z")) errors.Add("路线颜色必须为 #RRGGBB。");
        if (route.Origin is not ("self" or "apbroute" or "susudesu" or "sharecode")) errors.Add("路线来源无效。");
        if (route.Scenes == null) { errors.Add("地图数据不能为空。"); return errors; }
        foreach (var (key, scene) in route.Scenes)
        {
            bool known = DataService.MapOrder.TryGetValue(key, out var map);
            if (!known) errors.Add($"未知地图：{key}。");
            if (scene == null) { errors.Add($"地图 {key} 数据为空。"); continue; }
            if (scene.Order == null || scene.Order.Distinct().Count() != scene.Order.Count) errors.Add($"地图 {key} 点位顺序为空或有重复。");
            if (scene.Lines == null) { errors.Add($"地图 {key} 折线集合为空。"); continue; }
            foreach (var line in scene.Lines)
            {
                if (line == null || line.Count < 2) { errors.Add($"地图 {key} 每条折线至少需要两个点。"); continue; }
                foreach (var point in line)
                {
                    if (point == null || point.Length != 3 || !point.All(double.IsFinite))
                    { errors.Add($"地图 {key} 点必须为三个有限数 [x,y,id]。"); continue; }
                    if (known && map.Size >= 0)
                    {
                        point[0] = Math.Clamp(point[0], 0, map.Size);
                        point[1] = Math.Clamp(point[1], 0, map.Size);
                    }
                }
            }
            if (scene.Groups == null) { errors.Add($"地图 {key} 分组集合为空。"); continue; }
            foreach (var group in scene.Groups)
            {
                if (group == null) { errors.Add($"地图 {key} 分组为空。"); continue; }
                int end = group.LineTo == -1 ? scene.Lines.Count : group.LineTo;
                if (group.LineFrom < 0 || group.LineFrom > scene.Lines.Count || end < group.LineFrom || end > scene.Lines.Count)
                    errors.Add($"地图 {key} 分组 {group.Name} 折线范围越界。");
            }
        }
        return errors;
    }

    /// <summary>4.5 诊断用：只读校验磁盘上的路线库文件，返回结论文本（不触碰内存里的路线库）。</summary>
    public static string DescribeFileValidation(string path)
    {
        try
        {
            if (!File.Exists(path)) return "文件不存在（还没有保存过自定义路线）";
            Document? doc;
            try
            {
                doc = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Options);
            }
            catch (Exception ex)
            {
                return "JSON 解析失败：" + ex.GetType().Name + "（文件可能损坏）";
            }
            if (doc?.Routes == null) return "JSON 结构不对：缺少 routes 数组";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("文件：" + path);
            sb.AppendLine("约 " + new FileInfo(path).Length / 1024 + " KB，schemaVersion=" + doc.SchemaVersion + "，seq=" + doc.Seq);
            sb.AppendLine("路线数量：" + doc.Routes.Count);
            int bad = 0;
            foreach (var route in doc.Routes)
            {
                if (route == null) { bad++; sb.AppendLine("  (空条目)"); continue; }
                Normalize(route);   // 只补键/颜色等缺省值，验证在副本上做，不影响内存库
                var errors = Validate(route);
                if (errors.Count == 0) continue;
                bad++;
                sb.AppendLine("  " + (string.IsNullOrEmpty(route.Key) ? "(无键)" : route.Key) + "「" + route.Name + "」：" + string.Join("；", errors));
            }
            sb.AppendLine(bad == 0 ? "校验结论：全部通过" : "校验结论：" + bad + " 条有问题");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return "读取失败：" + ex.GetType().Name + " " + ex.Message;
        }
    }

    public static void Normalize(CustomRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        lock (Gate)
        {
            if (string.IsNullOrWhiteSpace(route.Key)) route.Key = NextKey();
            if (string.IsNullOrWhiteSpace(route.Color)) route.Color = "#7fb8ff";
            if (string.IsNullOrWhiteSpace(route.CreatedAt)) route.CreatedAt = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(route.Origin)) route.Origin = "self";
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var existing in routes.Where(r => r.Key != route.Key))
                foreach (var scene in existing.Scenes.Values)
                    foreach (var group in scene.Groups) used.Add(group.Id);
            var groups = (route.Scenes?.Values ?? Enumerable.Empty<CustomRouteScene>())
                .Where(s => s != null).SelectMany(s => s.Groups ?? new()).Where(g => g != null).ToList();
            // 先预留已有编号，补齐时不会抢占后续分组的编号。
            var reserved = new HashSet<string>(used, StringComparer.Ordinal);
            foreach (var group in groups)
                if (!string.IsNullOrWhiteSpace(group.Id)) reserved.Add(group.Id);
            long next = 1;
            foreach (var group in groups)
            {
                if (string.IsNullOrWhiteSpace(group.Id) || !used.Add(group.Id))
                {
                    while (reserved.Contains("g" + next)) next++;
                    group.Id = "g" + next++;
                    reserved.Add(group.Id);
                    used.Add(group.Id);
                }
            }
            if (route.Scenes != null)
                foreach (var scene in route.Scenes.Values)
                {
                    DedupeScene(scene);
                    if (scene?.Order != null) scene.Order = scene.Order.Distinct().ToList();
                }
        }
    }

    /// <summary>
    /// 去掉完全重复的折线（同坐标、同段名、同颜色）：旧版导入会把 APBetterMap 的重复笔画收两遍，
    /// 图上叠两条线、徽标编号从后半段开始，详情里的分段也翻倍。
    /// </summary>
    private static void DedupeScene(CustomRouteScene scene)
    {
        if (scene?.Lines == null || scene.Lines.Count == 0) return;
        int oldCount = scene.Lines.Count;
        var groups = scene.Groups ?? new List<CustomRouteGroup>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var remap = new int[oldCount];
        var dropped = new bool[oldCount];
        var lines = new List<List<double[]>>(oldCount);
        for (int i = 0; i < oldCount; i++)
        {
            var line = scene.Lines[i] ?? new List<double[]>();
            var group = groups.FirstOrDefault(g => g != null && g.LineFrom <= i &&
                i < (g.LineTo < 0 ? oldCount : g.LineTo));
            string key = (group?.Name ?? "") + "|" + (group?.Color ?? "") + "|" + LineKey(line);
            if (seen.TryGetValue(key, out int kept))
            {
                remap[i] = kept;
                dropped[i] = true;
                continue;
            }
            seen[key] = lines.Count;
            remap[i] = lines.Count;
            lines.Add(line);
        }
        if (lines.Count == oldCount) return;
        var keptGroups = new List<CustomRouteGroup>(groups.Count);
        foreach (var group in groups)
        {
            if (group == null) continue;
            int from = Math.Clamp(group.LineFrom, 0, oldCount);
            int to = group.LineTo < 0 ? oldCount : Math.Clamp(group.LineTo, from, oldCount);
            int nf = int.MaxValue, nt = -1;
            for (int i = from; i < to; i++)
            {
                if (dropped[i]) continue;
                nf = Math.Min(nf, remap[i]);
                nt = Math.Max(nt, remap[i]);
            }
            if (nt < 0) continue;   // 整段都是重复笔画
            group.LineFrom = nf;
            group.LineTo = nt + 1;
            keptGroups.Add(group);
        }
        scene.Lines = lines;
        scene.Groups = keptGroups;
        if (scene.Marks != null)
            foreach (var mark in scene.Marks)
                if (mark != null && mark.Line >= 0 && mark.Line < oldCount)
                    mark.Line = remap[mark.Line];
    }

    private static string LineKey(List<double[]> line) =>
        string.Join(";", line.Select(p => p == null || p.Length < 2
            ? ""
            : p[0].ToString("0.###", CultureInfo.InvariantCulture) + "," +
              p[1].ToString("0.###", CultureInfo.InvariantCulture)));
}
