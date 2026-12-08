using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using XingYuan.App.ViewModels;

namespace XingYuan.App;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _vm = new();
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        DateText.Text = DateTime.Now.ToString("yyyy-MM-dd dddd", CultureInfo.GetCultureInfo("zh-CN"));
        Loaded += async (_, _) => await _vm.InitializeAsync();
        Closing += OnClosing;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); }
        catch { /* 非左键或已最大化等情况 */ }
    }

    private void MinButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        // 第一次关闭：拦截并异步停 Worker；后续（重入）直接放行，避免重复关闭竞态。
        if (_closing)
        {
            e.Cancel = false;
            return;
        }
        _closing = true;
        e.Cancel = true;
        try { await _vm.ShutdownAsync(); }
        finally { Close(); }
    }
}
