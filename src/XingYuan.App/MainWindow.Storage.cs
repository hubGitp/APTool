using System.Text.Json.Nodes;
using System.Windows;

namespace XingYuan.App;

/// <summary>
/// 1-10：运行态存储的「降级可见」。
///
/// Worker 其实早就把 <c>runStore</c> / <c>runStorePath</c> / <c>storageFallback</c> 写进 QueryState 了
/// （1-9 的不变式 20 要求降级必须留痕），但 App 一个都没读：库损坏自动回退 JSONL 之后，
/// 界面上和「一切正常」没有任何区别，用户只能靠“怎么少了几天记录”自己发现。
///
/// 这里只做一件事：把这几个字段变成一条常驻黄条，正常时空着不占版面。
/// 逻辑单独放 partial 文件，不往已经过千行的 MainWindow.xaml.cs 里继续堆。
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// 按 QueryState 回包刷新黄条。<c>storageFallback</c> 为空 = 没降级 → 收起。
    /// </summary>
    private void ApplyStorageState(JsonNode? data)
    {
        var kind = data?["runStore"]?.GetValue<string>();
        var location = data?["runStorePath"]?.GetValue<string>();
        var fallback = data?["storageFallback"]?.GetValue<string>();

        // 老版本 Worker 不回这几个键：什么都不改，别把「不知道」渲染成「正常」。
        if (kind is null && fallback is null) return;

        if (string.IsNullOrWhiteSpace(fallback))
        {
            if (StorageBanner.Visibility != Visibility.Collapsed)
            {
                StorageBanner.Visibility = Visibility.Collapsed;
                StorageBannerText.Text = string.Empty;
                StorageBanner.ToolTip = null;
            }

            return;
        }

        var store = string.IsNullOrWhiteSpace(kind) ? "未知" : kind;
        StorageBannerText.Text = string.IsNullOrWhiteSpace(location)
            ? $"降级原因：{fallback}　当前存储：{store}"
            : $"降级原因：{fallback}　当前存储：{store}　位置：{location}";
        StorageBanner.ToolTip = StorageBannerText.Text;
        StorageBanner.Visibility = Visibility.Visible;
    }
}
