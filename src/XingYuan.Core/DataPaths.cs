using System;
using System.IO;
using System.Linq;

namespace MapApp;

/// <summary>
/// 用户数据的落盘位置：对「用户数据 → 程序目录 → %APPDATA%」逐个做可写探测，第一个能写的胜出。
/// 全项目只有这里解析路径，界面、路线库、诊断包统一通过 <see cref="DataService.DataRoot"/> 取用，
/// 不要自己拼「用户数据」再写文件 —— 目录只读时那条路会直接抛异常、把启动流程打断。
/// </summary>
public static class DataPaths
{
    private static readonly string LegacyDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "星原地图助手");
    private static readonly string LegacyFile = Path.Combine(LegacyDir, "data.json");

    private static string? _root;
    private static string? _file;
    private static bool _fallback;

    public static string BaseDir => AppContext.BaseDirectory;

    /// <summary>用户数据目录的原始路径（可能被安全软件或目录属性挡掉）。</summary>
    public static string UserDataDir => Path.Combine(BaseDir, "用户数据");

    /// <summary>实际使用的数据目录（已确认可写）。</summary>
    public static string Root { get { Ensure(); return _root!; } }

    /// <summary>数据目录是否发生了回退（实际目录不是「用户数据」）。</summary>
    public static bool IsFallback { get { Ensure(); return _fallback; } }

    /// <summary>进度数据的完整路径，正常落在 <see cref="Root"/> 里（搬旧数据失败时可能指向旧位置）。</summary>
    public static string ProgressFile { get { Ensure(); return _file!; } }

    private static void Ensure()
    {
        if (_root != null && _file != null) return;
        try
        {
            Resolve();
        }
        catch (Exception ex)
        {
            // 探测本身出问题（路径非法、盘符消失等）：退回旧位置，绝不把异常抛给启动流程
            AppLog.Error("data", ex, "探测可写数据目录失败，退回 %APPDATA%");
        }
        if (string.IsNullOrEmpty(_root) || string.IsNullOrEmpty(_file))
        {
            _root = LegacyDir;
            _file = LegacyFile;
            _fallback = true;
        }
    }

    /// <summary>目录不存在就建，并写删一个探针文件确认真的可写。</summary>
    public static bool TryPrepareWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".write_probe_" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Info("data", $"数据目录不可写：{dir}，尝试下一级位置：{ex.Message}");
            return false;
        }
    }

    /// <summary>去掉文件的只读属性（文件夹设「只读」会把属性继承给文件，让 File.Replace 报 Access denied）。</summary>
    public static void ClearReadOnly(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static bool SamePath(string? a, string? b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a ?? ""), Path.TrimEndingDirectorySeparator(b ?? ""),
            StringComparison.OrdinalIgnoreCase);

    private static void Resolve()
    {
        foreach (string dir in new[] { UserDataDir, BaseDir, LegacyDir })
        {
            if (!TryPrepareWritable(dir)) continue;
            string file = Path.Combine(dir, "data.json");
            WriteReadme(dir);
            if (SamePath(dir, UserDataDir))
                CopyOldDataIfNeeded(file);
            else
                CopyFromUserDataIfMissing(file);
            _root = dir;
            _file = file;
            _fallback = !SamePath(dir, UserDataDir);
            return;
        }
        // 三处都不可写：仍给旧位置，让上层降级为空数据 + 日志，不阻断启动
        _root = LegacyDir;
        _file = LegacyFile;
        _fallback = true;
    }

    /// <summary>
    /// 用户数据目录可写但还没有 data.json 时，把旧的 data.json 搬过来。
    /// 搬不动就继续用旧位置 —— 绝不能落在空文件上，否则看起来进度全丢。
    /// </summary>
    private static void CopyOldDataIfNeeded(string target)
    {
        if (File.Exists(target)) return;
        string? source = new[] { Path.Combine(BaseDir, "data.json"), LegacyFile }.FirstOrDefault(File.Exists);
        if (source == null) return;
        try
        {
            File.Copy(source, target, false);
            AppLog.Info("data", $"已复制旧用户数据：{source} -> {target}");
        }
        catch (Exception ex)
        {
            AppLog.Error("data", ex, $"复制旧用户数据失败，本次继续使用旧位置 {source}");
            _root = Path.GetDirectoryName(source) ?? BaseDir;
            _file = source;
            _fallback = true;
        }
    }

    /// <summary>回退到其它目录时，把「用户数据」里已有的 data.json 复制过来（目标已有则不覆盖）。</summary>
    private static void CopyFromUserDataIfMissing(string target)
    {
        try
        {
            if (File.Exists(target)) return;
            string source = Path.Combine(UserDataDir, "data.json");
            if (!File.Exists(source)) return;
            File.Copy(source, target, false);
            AppLog.Info("data", $"用户数据目录不可写，已把进度复制到备用位置：{source} -> {target}");
        }
        catch (Exception ex)
        {
            AppLog.Error("data", ex, $"复制用户数据到备用位置失败（本次以空进度启动）：{target}");
        }
    }

    /// <summary>在真正使用的数据目录里放一份迁移说明（写不进去也不影响运行）。</summary>
    private static void WriteReadme(string dir)
    {
        try
        {
            string readme = Path.Combine(dir, "说明.txt");
            if (File.Exists(readme)) return;
            File.WriteAllText(readme,
                "这是本软件的用户数据目录，包含路线与进度。\n换电脑时直接复制整个「用户数据」文件夹到新电脑同位置即可迁移。\n请不要删除此文件夹。",
                System.Text.Encoding.UTF8);
        }
        catch (Exception ex) { AppLog.Info("data", $"写入用户数据说明失败：{ex.Message}"); }
    }
}