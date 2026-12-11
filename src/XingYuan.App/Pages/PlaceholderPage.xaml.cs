using System.Windows;
using System.Windows.Controls;

namespace XingYuan.App.Pages;

/// <summary>
/// 未接入模块的占位页：只说明这个模块打算做什么，不提供任何可点的功能。
/// 模块的说明与标签写在这里，导航只负责把名字传进来。
/// </summary>
public partial class PlaceholderPage : UserControl
{
    public PlaceholderPage() => InitializeComponent();

    /// <summary>主窗口：只用来「回到任务页」，不拿它做业务。</summary>
    public MainWindow? Host { get; set; }

    /// <summary>按模块名切换内容。</summary>
    public void Show(string title, string sub)
    {
        var meta = Meta(title);
        TitleText.Text = title;
        SubText.Text = sub;
        DescText.Text = meta.Desc;
        IconPath.Data = (System.Windows.Media.Geometry)FindResource(meta.IconKey);

        TagPanel.Children.Clear();
        foreach (var tag in meta.Tags)
        {
            TagPanel.Children.Add(new Border
            {
                Style = (Style)FindResource("AccentChip"),
                Margin = new Thickness(0, 0, 6, 6),
                Child = new TextBlock
                {
                    Text = tag,
                    FontSize = 11,
                    Foreground = (System.Windows.Media.Brush)FindResource("Accent2Brush"),
                },
            });
        }
    }

    private void OnBackToTasksClicked(object sender, RoutedEventArgs e) => Host?.Navigate("task");

    private static (string Desc, string IconKey, string[] Tags) Meta(string title) => title switch
    {
        "实时辅助" => ("识别到战斗或剧情时自动接管操作，先做识别与提示，再做自动点击；待实时辅助批次接入。", "IconAssist", new[] { "识别", "提示", "自动点击" }),
        "地图与路线" => ("按点位与路线库展示地图，支持路线追踪与收藏。", "IconMap", new[] { "地图", "点位", "路线追踪" }),
        "家园自动化" => ("家园的订单、孵化与派遣等日常，按 3-1 家园订单全链、3-2 孵化/补种/派遣/补餐两批接入。", "IconHome", new[] { "订单", "孵化", "计划" }),
        _ => ("这个模块还在计划里。", "IconOverview", Array.Empty<string>()),
    };
}
