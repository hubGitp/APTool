using System.Collections.Specialized;
using System.Windows.Controls;
using System.Windows.Threading;
using XingYuan.App.ViewModels;

namespace XingYuan.App.Views;

public partial class OverviewView : UserControl
{
    private OverviewViewModel? _vm;

    public OverviewView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (_vm != null)
            {
                _vm.Diagnostics.CollectionChanged -= OnDiagnosticsChanged;
                _vm = null;
            }
            if (e.NewValue is OverviewViewModel newVm)
            {
                _vm = newVm;
                newVm.Diagnostics.CollectionChanged += OnDiagnosticsChanged;
            }
        };
        Unloaded += (_, _) =>
        {
            if (_vm != null)
            {
                _vm.Diagnostics.CollectionChanged -= OnDiagnosticsChanged;
                _vm = null;
            }
        };
    }

    /// <summary>
    /// 在集合变更回调里直接 ScrollIntoView 会强制一次布局，此时 ItemContainerGenerator
    /// 还在生成容器，计数与实际不一致并抛 InvalidOperationException。
    /// 因此只投递一个低优先级回调，等本次生成与布局全部完成后再滚动。
    /// </summary>
    private void OnDiagnosticsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (DiagList.Items.Count == 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ScrollToLatest));
    }

    private void ScrollToLatest()
    {
        try
        {
            var count = DiagList.Items.Count;
            if (count == 0) return;
            DiagList.ScrollIntoView(DiagList.Items[count - 1]);
        }
        catch
        {
            // 滚动只是便利功能，失败不影响诊断内容本身。
        }
    }
}
