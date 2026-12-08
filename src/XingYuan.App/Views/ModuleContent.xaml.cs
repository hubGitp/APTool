using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace XingYuan.App.Views;

public partial class ModuleContent : UserControl
{
    public ModuleContent()
    {
        InitializeComponent();
    }

    public static readonly DependencyProperty IconDataProperty =
        DependencyProperty.Register(nameof(IconData), typeof(Geometry), typeof(ModuleContent), new PropertyMetadata(null));

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(ModuleContent), new PropertyMetadata(""));

    public static readonly DependencyProperty DescProperty =
        DependencyProperty.Register(nameof(Desc), typeof(string), typeof(ModuleContent), new PropertyMetadata(""));

    public static readonly DependencyProperty FootProperty =
        DependencyProperty.Register(nameof(Foot), typeof(string), typeof(ModuleContent), new PropertyMetadata(""));

    public Geometry? IconData
    {
        get => (Geometry?)GetValue(IconDataProperty);
        set => SetValue(IconDataProperty, value);
    }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Desc { get => (string)GetValue(DescProperty); set => SetValue(DescProperty, value); }
    public string Foot { get => (string)GetValue(FootProperty); set => SetValue(FootProperty, value); }
}
