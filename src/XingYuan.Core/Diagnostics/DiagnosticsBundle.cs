using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;

namespace XingYuan.Core.Diagnostics;

/// <summary>导出诊断包需要的全部输入。故意用"值"而不是让 bundle 自己去摸 Worker 内部状态，
/// 这样单测可以喂假数据，Worker 也能在任意时刻拍快照。</summary>
public sealed record DiagnosticsRequest
{
    public required string OutputDirectory { get; init; }
    public required string WorkerVersion { get; init; }
    public required DiagnosticsCollector Collector { get; init; }
    public required JsonNode State { get; init; }
    public required AgentLog Log { get; init; }

    /// <summary>录制目录（`...\worker\recordings`）。只带最近几段的 meta.json。</summary>
    public string? RecordingsDirectory { get; init; }

    public string Note { get; init; } = string.Empty;

    /// <summary>已经编码好的 BMP 缩略图（导出瞬间抓的那一帧）。null 表示不带图。</summary>
    public byte[]? FrameImage { get; init; }

    /// <summary>缩略图对应的采集帧号；进文件名，方便和 frames.csv 对齐。</summary>
    public long FrameSequence { get; init; } = -1;

    /// <summary>缩略图是"整客户区"还是"ROI 裁剪"。ROI 模式下画面只是局部，不标出来会被误当成全屏。</summary>
    public string FrameLabel { get; init; } = "full";

    /// <summary>日志尾部字节上限。挂机一天的日志可能几十 MB，整包带走没有意义。</summary>
    public int LogTailBytes { get; init; } = 5 * 1024 * 1024;

    /// <summary>带几段录制的 meta.json（不含帧像素）。</summary>
    public int RecordingMetaLimit { get; init; } = 3;

    /// <summary>
    /// 1-10：从运行态库读出来的事件时间线（最旧 → 最新）。为空表示这次没读到，
    /// 包里只留内存步骤环那份 <c>metrics/steps.csv</c>，manifest 标 <c>eventSource=none</c>。
    /// </summary>
    public IReadOnlyList<JsonlRunStore.RunEvent> Events { get; init; } = Array.Empty<JsonlRunStore.RunEvent>();

    /// <summary>显示器与 DPI 明细（采集端按屏枚举的快照）。null 表示这次没采到，包里就不出这一段。</summary>
    public JsonNode? Display { get; init; }

    /// <summary>随包地图库校验结论（路径、schema、点数、清单哈希问题）。null 表示这次没校验。</summary>
    public JsonNode? Library { get; init; }

    /// <summary>诊断目录保留最近多少个包。</summary>
    public int KeepBundles { get; init; } = 20;
}

public sealed record DiagnosticsResult(string Path, long Bytes, int Entries, IReadOnlyList<string> Names);

/// <summary>
/// 把"帧时间线 + 步骤时间线 + 日志 + 录制头 + 一张缩略图"打成一个 zip。
/// 设计口径：**只带证据，不带素材**——像素只有一张，录制只有 meta，日志只留尾部。
/// 这样一个包通常在 2MB 以内，用户能直接传给人排查。
/// </summary>
public static class DiagnosticsBundle
{
    public static DiagnosticsResult Create(DiagnosticsRequest request)
    {
        Directory.CreateDirectory(request.OutputDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var finalPath = Path.Combine(request.OutputDirectory, $"diag-{stamp}.zip");
        var tempPath = finalPath + ".tmp";

        var names = new List<string>();
        var frames = request.Collector.Frames;
        var steps = request.Collector.Steps;

        var manifest = new JsonObject
        {
            ["generatedAt"] = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
            ["workerVersion"] = request.WorkerVersion,
            ["pid"] = Environment.ProcessId,
            ["os"] = Environment.OSVersion.VersionString,
            // note 来自 IPC 客户端，理论上能带 4MB；不截断就会把 manifest 撑成"日志"。
            // 200 字符足够写清复现步骤，超出部分丢弃并显式标记。
            ["note"] = Truncate(request.Note, 200),
            ["noteTruncated"] = request.Note.Length > 200,
            ["frameSamples"] = frames.Count,
            ["stepSamples"] = steps.Count,
            // 1-10：运行态存储自述（state.json 里也有全量，这里只放一眼能看的那三项）。
            ["storage"] = new JsonObject
            {
                ["kind"] = request.State["runStore"]?.ToString(),
                ["location"] = request.State["runStorePath"]?.ToString(),
                ["fallback"] = request.State["storageFallback"]?.ToString(),
            },
            ["eventSamples"] = request.Events.Count,
            ["eventSource"] = request.Events.Count > 0 ? "store" : "none",
            ["includesFrameImage"] = false,
            // 这两段是可选证据：老客户端/没接地图时不会出现，manifest 先说是"有没有"，省得读包的人挨个翻。
            ["includesDisplayMetrics"] = request.Display is not null,
            ["includesLibraryReport"] = request.Library is not null,
            ["privacy"] = "包内含窗口标题、当日日志尾部与一张画面缩略图；外发前请自行确认",
        };

        try
        {
            using (var archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
            {
                WriteJson(archive, names, "state.json", request.State);

                // 帧时间线：首列 seq 是采集侧全会递增的帧号，和 state.json 的 totalFrames 同域，
                // 所以"日志里说第 12345 帧"能直接在这张表里对上时间与耗时。
                var framesCsv = new StringBuilder();
                framesCsv.AppendLine("seq,wall,atMs,ageMs,x,y,w,h,format,copyMs,readbackMs,packMs,totalFrames,dropped");
                foreach (var f in frames)
                {
                    // x/y/w/h 是当时的客户区屏幕矩形：窗口拖动、改分辨率、DPI 变化都会在这里留痕，
                    // 这正是"点击偏了"最常见的根因，光有宽高不够。
                    framesCsv.Append(f.Sequence).Append(',')
                        .Append(Wall(f.Wall)).Append(',')
                        .Append(Time(f.AtTicks)).Append(',')
                        .Append(Num(f.AgeMs)).Append(',')
                        .Append(f.Rect.X).Append(',')
                        .Append(f.Rect.Y).Append(',')
                        .Append(f.Rect.Width).Append(',')
                        .Append(f.Rect.Height).Append(',')
                        .Append(f.Format).Append(',')
                        .Append(Num(f.CopyMs)).Append(',')
                        .Append(Num(f.ReadbackMs)).Append(',')
                        .Append(Num(f.PackMs)).Append(',')
                        .Append(f.TotalFrames).Append(',')
                        .Append(f.DroppedFrames).AppendLine();
                }

                WriteText(archive, names, "metrics/frames.csv", framesCsv.ToString());

                var stepsCsv = new StringBuilder();
                stepsCsv.AppendLine("wall,atMs,frameSeq,runId,stepId,status,detail,elapsedMs");
                foreach (var s in steps)
                {
                    // frameSeq 把"步骤"钉到"某一帧"上：排查"第 3 步点歪了"可以直接跳到那一步的画面，
                    // 不用靠墙钟在 30fps 里猜（墙钟对齐本身就有 ±1 帧误差）。
                    stepsCsv.Append(Wall(s.Wall)).Append(',').Append(Time(s.AtTicks)).Append(',')
                        .Append(s.FrameSequence).Append(',')
                        .Append(Csv(s.RunId)).Append(',')
                        .Append(Csv(s.StepId)).Append(',')
                        .Append(s.Status).Append(',')
                        .Append(Csv(s.Detail ?? string.Empty)).Append(',')
                        .Append(Num(s.ElapsedMs)).AppendLine();
                }

                WriteText(archive, names, "metrics/steps.csv", stepsCsv.ToString());

                // 1-10：库里的运行事件时间线（跨重启也在）。内存步骤环重启即空，
                // 而「刚才为什么会点错」经常要回到重启前那一轮，两份是互补关系，不互相替代。
                var eventsCsv = new StringBuilder();
                eventsCsv.AppendLine("at,runId,kind,stepId,status,detail");
                foreach (var e in request.Events)
                {
                    eventsCsv.Append(e.At.ToString("O", CultureInfo.InvariantCulture)).Append(',')
                        .Append(Csv(e.RunId)).Append(',')
                        .Append(Csv(e.Kind)).Append(',')
                        .Append(Csv(e.StepId)).Append(',')
                        .Append(e.Status).Append(',')
                        .Append(Csv(e.Detail ?? string.Empty)).AppendLine();
                }

                WriteText(archive, names, "metrics/events.csv", eventsCsv.ToString());

                // 内存环里的最近日志：进程刚重启也能看到"重启前那几行"，这是磁盘日志给不了的。
                var recent = new StringBuilder();
                foreach (var entry in request.Log.Snapshot(400))
                {
                    recent.Append(entry.At.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(' ')
                        .Append(entry.Level).Append(' ').Append(entry.Scope).Append(" | ")
                        .AppendLine(entry.Message);
                }

                WriteText(archive, names, "logs/recent.log", recent.ToString());

                var tail = ReadLogTail(request.Log.CurrentFile, request.LogTailBytes);
                if (tail is not null)
                {
                    WriteText(archive, names, $"logs/{Path.GetFileName(request.Log.CurrentFile)}", tail);
                }

                if (request.RecordingsDirectory is not null && Directory.Exists(request.RecordingsDirectory))
                {
                    foreach (var dir in Directory.EnumerateDirectories(request.RecordingsDirectory)
                                 .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d))
                                 .Take(Math.Max(0, request.RecordingMetaLimit)))
                    {
                        var meta = Path.Combine(dir, "meta.json");
                        if (!File.Exists(meta)) continue;
                        var entryName = $"recordings/{Sanitize(Path.GetFileName(dir))}/meta.json";
                        AddFile(archive, names, entryName, meta);
                    }
                }

                if (request.FrameImage is { Length: > 0 } image)
                {
                    WriteBytes(archive, names, $"frame/latest-{request.FrameSequence}-{request.FrameLabel}.bmp", image);
                    manifest["includesFrameImage"] = true;
                    manifest["frameSequence"] = request.FrameSequence;
                    manifest["frameLabel"] = request.FrameLabel;
                }

                // 显示器/DPI 明细与地图库校验结论：两段都是"对方包里也有、我方以前只有零散证据"的东西，
                // 单独成文件，免得混进 frames.csv 之后没人找得到。
                if (request.Display is { } display) WriteJson(archive, names, "metrics/display.json", display);
                if (request.Library is { } library) WriteJson(archive, names, "metrics/library.json", library);

                // 自身也要算进清单：读包的人不该发现"manifest 说 7 条、实际 8 条"
                var allNames = new List<string>(names) { "manifest.json" };
                manifest["entries"] = new JsonArray(allNames.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
                // manifest 最后写：此时条目清单已经完整，读包的人第一眼就能知道里面有什么
                WriteJson(archive, names, "manifest.json", manifest);
            }

            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 清临时文件失败不掩盖原始异常 */ }
            throw;
        }

        Prune(request.OutputDirectory, request.KeepBundles);
        return new DiagnosticsResult(finalPath, new FileInfo(finalPath).Length, names.Count, names);
    }

    private static string Wall(DateTimeOffset at) => at.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>按字符截断；不按字节，免得把中文切一半变成乱码。</summary>
    internal static string Truncate(string value, int limit)
        => value.Length <= limit ? value : value[..limit];

    private static string Time(long ticks) => Clock.TicksToMs(ticks).ToString("F1", CultureInfo.InvariantCulture);

    private static string Num(double value) => double.IsNaN(value) || double.IsInfinity(value)
        ? "0.0"
        : value.ToString("F2", CultureInfo.InvariantCulture);

    /// <summary>CSV 里逗号/引号/换行必须整体加引号，否则"detail 里带个逗号"就把列错位了。</summary>
    public static string Csv(string value)
    {
        if (value.Length == 0) return string.Empty;
        var needsQuote = value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0;
        if (!needsQuote) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static void WriteJson(ZipArchive archive, List<string> names, string entryName, JsonNode node)
        => WriteBytes(archive, names, entryName, Encoding.UTF8.GetBytes(node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));

    private static void WriteText(ZipArchive archive, List<string> names, string entryName, string text)
        => WriteBytes(archive, names, entryName, Encoding.UTF8.GetBytes(text));

    private static void WriteBytes(ZipArchive archive, List<string> names, string entryName, byte[] bytes)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
        names.Add(entryName);
    }

    private static void AddFile(ZipArchive archive, List<string> names, string entryName, string path)
    {
        try
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using var target = entry.Open();
            source.CopyTo(target);
            names.Add(entryName);
        }
        catch (IOException)
        {
            // 录制正在写、文件被独占：少一个 meta 不影响定位，不要因此导出失败
        }
    }

    /// <summary>读日志尾部：从文件末尾倒着找不超过 <paramref name="maxBytes"/> 的起点，避免整文件进内存。</summary>
    public static string? ReadLogTail(string path, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = stream.Length;
            var take = (int)Math.Min(length, Math.Max(1, maxBytes));
            stream.Seek(length - take, SeekOrigin.Begin);
            var buffer = new byte[take];
            var read = 0;
            while (read < take)
            {
                var n = stream.Read(buffer, read, take - read);
                if (n <= 0) break;
                read += n;
            }

            var text = Encoding.UTF8.GetString(buffer, 0, read);
            // 从中间截断时首行一定是半行，丢掉它，免得读者以为日志坏了
            if (take < length)
            {
                var firstBreak = text.IndexOf('\n');
                if (firstBreak >= 0) text = "...(日志已截断，以下为尾部)...\n" + text[(firstBreak + 1)..];
            }

            return text;
        }
        catch (Exception)
        {
            return null; // 日志读不到不是导出失败的理由
        }
    }

    private static string Sanitize(string name) =>
        string.Join("_", name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));

    private static void Prune(string directory, int keep)
    {
        if (keep <= 0) return;
        try
        {
            var bundles = Directory.EnumerateFiles(directory, "diag-*.zip")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(keep);
            foreach (var path in bundles)
            {
                try { File.Delete(path); } catch (IOException) { /* 被占用就下次再说 */ }
            }
        }
        catch (IOException)
        {
            // 清理失败不影响本次导出
        }
    }
}
