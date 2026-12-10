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
        var kind = Field(data, "runStore");
        var location = Field(data, "runStorePath");
        var fallback = Field(data, "storageFallback");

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

        // 标题必须跟着实际存储走：recent-runs-unreadable / timeline-unreadable 是「还在用 SQLite、
        // 只是某次读写失败」，说成「已改用 JSONL」会与下面那行的「当前存储：sqlite」自相矛盾。
        var store = string.IsNullOrWhiteSpace(kind) ? "未知" : kind;
        StorageBannerTitle.Text = string.Equals(kind, "jsonl", StringComparison.OrdinalIgnoreCase)
            ? "运行态库不可用，已临时改用 JSONL"
            : "运行态存储读写出错（仍在用当前存储）";

        StorageBannerText.Text = string.IsNullOrWhiteSpace(location)
            ? $"降级原因：{fallback}　当前存储：{store}"
            : $"降级原因：{fallback}　当前存储：{store}　位置：{location}";
        StorageBanner.ToolTip = StorageBannerText.Text;
        StorageBanner.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 宽容取值：字段缺失、显式 null、乃至类型变了（对象/数组/数字）都只返回 null 或字符串，绝不抛。
    /// 这段代码跑在 Dispatcher 的消息处理里，抛一次就会让整个读循环退出——
    /// 那不只是少一条黄条，是心跳、指令回包、日志全都收不到。
    /// </summary>
    private static string? Field(JsonNode? data, string key)
    {
        if (data is not JsonObject obj) return null;

        var node = obj[key];
        return node switch
        {
            null => null,
            JsonValue value => value.TryGetValue<string>(out var text) ? text : value.ToString(),
            _ => node.ToJsonString(),
        };
    }
}
