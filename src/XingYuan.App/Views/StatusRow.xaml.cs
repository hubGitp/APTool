using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace XingYuan.App.Views;

public partial class StatusRow : UserControl
{
    public StatusRow()
    {
        InitializeComponent();
    }

    public static readonly DependencyProperty DotProperty =
        DependencyProperty.Register(nameof(Dot), typeof(Brush), typeof(StatusRow), new PropertyMetadata(Brushes.Transparent));

    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(StatusRow), new PropertyMetadata(""));

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(string), typeof(StatusRow), new PropertyMetadata(""));

    public static readonly DependencyProperty LastProperty =
        DependencyProperty.Register(nameof(Last), typeof(bool), typeof(StatusRow), new PropertyMetadata(false));

    public Brush Dot
    {
        get => (Brush)GetValue(DotProperty);
        set => SetValue(DotProperty, value);
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string Value
    {
        get => (string)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public bool Last
    {
        get => (bool)GetValue(LastProperty);
        set => SetValue(LastProperty, value);
    }
}
