using System.Windows;
using System.Windows.Controls;
using XingYuan.Core.Visual;

namespace XingYuan.VisualPatch;

/// <summary>
/// 极小界面：选服区、看状态、应用/恢复、一行结果。
/// <para>
/// 刻意不做预览图：这一版没有可发布的素材，画一个假色块比不画更误导。
/// 界面上每条结论都来自 <see cref="PatchApplier"/> 的具名原因，不自己另编一套说法。
/// </para>
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>占位服区 id；真实服区接入后只改这张表。</summary>
    private static readonly string[] Regions = { "asia", "europe", "america" };

    private readonly PatchApplier _applier;

    /// <summary>默认用产品根 <c>%LOCALAPPDATA%\XingYuan</c> 打开。</summary>
    public MainWindow()
        : this(null)
    {
    }

    /// <summary>指定产品根打开（自测与便携场景用）。</summary>
    public MainWindow(string? productRoot)
    {
        // 先建好应用器再建界面：SelectionChanged 在初始化期间就可能触发，那时它必须已经可用。
        _applier = new PatchApplier(productRoot);
        InitializeComponent();
        RegionBox.ItemsSource = Regions;
        RegionBox.SelectedIndex = 0;
        Refresh();
    }

    /// <summary>当前选中的服区 id。</summary>
    private string CurrentRegion => RegionBox.SelectedItem as string ?? Regions[0];

    /// <summary>把三态翻成中文：这里只说状态，不含原因。</summary>
    private void Refresh()
    {
        var state = _applier.Inspect(CurrentRegion);
        StateText.Text = state switch
        {
            PatchState.Applied => "状态：已应用",
            PatchState.Drift => "状态：漂移（文件被别的程序改过）",
            _ => "状态：原件",
        };

        ApplyButton.IsEnabled = state != PatchState.Applied;
        RestoreButton.IsEnabled = state == PatchState.Applied;
    }

    private void OnRegionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 切换服区只清掉上一次的结果文字：状态由 Refresh 重新读盘得出，不做缓存。
        ResultText.Text = string.Empty;
        Refresh();
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        var region = CurrentRegion;
        var result = _applier.Apply(region, PaletteCatalog.BuiltInBaseline(region));
        ResultText.Text = Describe("应用", result);
        Refresh();
    }

    private void OnRestore(object sender, RoutedEventArgs e)
    {
        var result = _applier.Restore(CurrentRegion);
        ResultText.Text = Describe("恢复", result);
        Refresh();
    }

    /// <summary>结果一行文字：成功说“做了什么”，失败把具名原因原样带上。</summary>
    private static string Describe(string action, PatchResult result)
    {
        if (result.Ok)
        {
            return result.BackupPath is null
                ? $"{action}成功（没有原件需要备份）"
                : $"{action}成功，原件备份在 {result.BackupPath}";
        }

        return $"{action}失败：{result.Reason}";
    }
}
