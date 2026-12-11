using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using XingYuan.Core.Updates;

namespace XingYuan.App.Pages;

/// <summary>
/// 设置页的「版本与更新」一块（C5）。
///
/// 分工：清单解析与覆盖/回滚全在 <see cref="UpdateManifest"/> / <see cref="UpdateApplier"/> 里做完，
/// 这里只负责三件事——把清单找出来、把文件搬进暂存目录、把中文结果写到界面上。
/// 「检查更新」只比对哈希，不动任何文件；「下载并覆盖」才写盘，且覆盖前先备份。
/// </summary>
public partial class SettingsPage
{
    private const string UpdateFolderName = "更新";
    private const string ManifestFileName = "清单.json";
    private const string StagingFolderName = "更新包";
    private const string BackupFolderName = "更新备份";

    private static readonly HttpClient Downloader = new() { Timeout = TimeSpan.FromSeconds(30) };

    private UpdateManifest? _manifest;
    private string? _manifestPath;

    /// <summary>程序目录下的更新目录（清单默认放这里）。</summary>
    private static string UpdateRoot => Path.Combine(AppContext.BaseDirectory, UpdateFolderName);

    /// <summary>默认清单路径。</summary>
    private static string DefaultManifestPath => Path.Combine(UpdateRoot, ManifestFileName);

    /// <summary>安装根：清单里的路径相对它（发布包是 app\、worker\、updater\ 三个文件夹的父目录）；开发态就是程序目录本身。</summary>
    private static string InstallRoot => XingYuan.Core.Hosting.InstallLayout.Root(AppContext.BaseDirectory);

    /// <summary>当前版本号（显示用；本软件不自动改版本号）。</summary>
    private static string CurrentVersion()
    {
        var info = typeof(SettingsPage).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }

        return typeof(SettingsPage).Assembly.GetName().Version?.ToString(3) ?? "未知";
    }

    /// <summary>右栏之外的那两行文字：版本与紧急停止热键状态。</summary>
    private void RefreshVersionAndUpdate(XingYuan.App.AppState state)
    {
        VersionText.Text = $"当前版本 {CurrentVersion()}";
        HotkeyText.Text = HotkeyLine(state);
    }

    /// <summary>
    /// 热键状态：服务没连上时不假装正常；连上了就照服务报的结果码说人话。
    /// </summary>
    private string HotkeyLine(XingYuan.App.AppState state)
    {
        if (_host?.IsStarted != true) return "紧急停止热键 采集服务未运行，随服务一起启动";
        return state.EmergencyHotkey switch
        {
            "registered" => "紧急停止热键 已注册为全局热键，游戏在前台也收得到",
            "polled" => "紧急停止热键 被别的程序占用，已降级为轮询，仍然可用",
            _ => "紧急停止热键 服务还没有回报注册结果",
        };
    }

    private void OnCheckUpdateClicked(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        try
        {
            UpdateResult.Text = "正在检查更新…";
            if (!UpdateManifest.TryLoadFile(DefaultManifestPath, out var manifest, out var reason) || manifest is null)
            {
                _manifest = null;
                ApplyUpdateButton.IsEnabled = false;
                UpdateResult.Text = $"{reason}（清单应放在 {DefaultManifestPath}）";
                return;
            }

            _manifest = manifest;
            _manifestPath = DefaultManifestPath;
            var plan = UpdateApplier.BuildPlan(manifest, InstallRoot);
            ApplyUpdateButton.IsEnabled = !plan.IsCurrent;
            UpdateResult.Text = plan.IsCurrent
                ? $"清单版本 {manifest.Version}：共 {manifest.Count} 个文件，本地都是最新的"
                : $"清单版本 {manifest.Version}：共 {manifest.Count} 个文件，需要更新 {plan.PendingCount} 个"
                  + $"（覆盖 {plan.ReplaceCount} 个、新增 {plan.AddCount} 个），跳过 {plan.SkipCount} 个未变化";
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async void OnApplyUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (_manifest is null || _manifestPath is null)
        {
            UpdateResult.Text = "先点「检查更新」，看清楚要改哪些文件再覆盖";
            return;
        }

        var manifest = _manifest;
        CheckUpdateButton.IsEnabled = false;
        ApplyUpdateButton.IsEnabled = false;
        try
        {
            UpdateResult.Text = "正在把要变化的文件取进暂存目录…";
            var staging = Path.Combine(AppContext.BaseDirectory, StagingFolderName);
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Directory.CreateDirectory(staging);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                UpdateResult.Text = $"暂存目录清不空：{ex.Message}";
                return;
            }

            if (await StageAsync(manifest, _manifestPath, staging) is { } stageProblem)
            {
                UpdateResult.Text = stageProblem;
                return;
            }

            // App 不能覆盖自己正在用的文件，退出后也没法继续干活，所以覆盖交给独立更新器进程。
            if (!UpdateLauncher.IsAvailable)
            {
                UpdateResult.Text = $"包里没有 {UpdateLauncher.FolderName}\\{UpdateLauncher.ExeName}，无法覆盖。" +
                    "请用 scripts\\publish-selfcontained.ps1 重新打包后再更新。";
                return;
            }

            var backupRoot = Path.Combine(AppContext.BaseDirectory, BackupFolderName);
            if (!UpdateLauncher.TryStart(staging, _manifestPath, backupRoot, _host?.WorkerProcessIds ?? [], out var startProblem))
            {
                UpdateResult.Text = startProblem;
                return;
            }

            UpdateResult.Text = "已交给独立更新器：本窗口即将退出，等本体与服务都结束后再覆盖，下次启动会报告结果。";
            _host?.Append("更新交给独立更新器，正在退出以便覆盖文件");
            Application.Current.Shutdown();
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 把这次要动的文件取进暂存目录。返回 null 表示全部到位；否则返回一句中文原因。
    /// 只取「本地哈希与清单不一致」或「本地还没有」的文件：增量包只带变化的文件，
    /// 按整份清单去取就会把增量包当成缺文件（口径见 UpdateApplier.PendingFiles）。
    /// 支持两种来源：<c>http(s)://</c> 下载，或本机目录直接复制（清单没写 rootUrl 时用清单所在目录）。
    /// </summary>
    private static async Task<string?> StageAsync(UpdateManifest manifest, string manifestPath, string stagingDir)
    {
        var root = ResolveRoot(manifest, manifestPath);
        var pending = UpdateApplier.PendingFiles(manifest, InstallRoot);
        foreach (var file in pending)
        {
            var dest = UpdateApplier.ToLocalPath(stagingDir, file.Path);
            var folder = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

            try
            {
                if (root.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    root.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    var url = $"{root.TrimEnd('/')}/{file.Path}";
                    var bytes = await Downloader.GetByteArrayAsync(url);
                    await File.WriteAllBytesAsync(dest, bytes);
                }
                else
                {
                    var source = UpdateApplier.ToLocalPath(root, file.Path);
                    if (!File.Exists(source))
                    {
                        return $"更新来源里缺少 {file.Path}（{source}）：增量包只带变化的文件，" +
                               "缺文件说明这份包对不上当前版本，请改用全量包";
                    }

                    File.Copy(source, dest, true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException
                                           or TaskCanceledException)
            {
                return $"取 {file.Path} 失败：{ex.Message}";
            }
        }

        return null;
    }

    /// <summary>更新来源：清单里的 rootUrl 优先，没写就用清单所在目录。</summary>
    private static string ResolveRoot(UpdateManifest manifest, string manifestPath)
    {
        if (!string.IsNullOrWhiteSpace(manifest.RootUrl)) return manifest.RootUrl;
        var folder = Path.GetDirectoryName(Path.GetFullPath(manifestPath));
        return string.IsNullOrEmpty(folder) ? AppContext.BaseDirectory : folder;
    }

    private void OnOpenUpdateFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(UpdateRoot);
            System.Diagnostics.Process.Start("explorer.exe", UpdateRoot);
        }
        catch (Exception ex)
        {
            UpdateResult.Text = $"打开更新目录失败：{ex.Message}";
        }
    }
}
