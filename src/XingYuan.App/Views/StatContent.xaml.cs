using System.Windows;
using System.Windows.Controls;

namespace XingYuan.App.Views;

public partial class StatContent : UserControl
{
    public StatContent()
    {
        InitializeComponent();
    }

    public static readonly DependencyProperty KProperty =
        DependencyProperty.Register(nameof(K), typeof(string), typeof(StatContent), new PropertyMetadata(""));

    public static readonly DependencyProperty VProperty =
        DependencyProperty.Register(nameof(V), typeof(string), typeof(StatContent), new PropertyMetadata(""));

    public static readonly DependencyProperty UnitProperty =
        DependencyProperty.Register(nameof(Unit), typeof(string), typeof(StatContent), new PropertyMetadata(""));

    public static readonly DependencyProperty V2Property =
        DependencyProperty.Register(nameof(V2), typeof(string), typeof(StatContent), new PropertyMetadata(""));

    public static readonly DependencyProperty Unit2Property =
        DependencyProperty.Register(nameof(Unit2), typeof(string), typeof(StatContent), new PropertyMetadata(""));

    public static readonly DependencyProperty SProperty =
        DependencyProperty.Register(nameof(S), typeof(string), typeof(StatContent), new PropertyMetadata(""));

    public string K { get => (string)GetValue(KProperty); set => SetValue(KProperty, value); }
    public string V { get => (string)GetValue(VProperty); set => SetValue(VProperty, value); }
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public string V2 { get => (string)GetValue(V2Property); set => SetValue(V2Property, value); }
    public string Unit2 { get => (string)GetValue(Unit2Property); set => SetValue(Unit2Property, value); }
    public string S { get => (string)GetValue(SProperty); set => SetValue(SProperty, value); }
}
