using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace XingYuan.App.Pages;

/// <summary>关于页：版本、数据目录、紧急停止说明、快捷键、许可与素材声明。只读，不发指令。</summary>
public partial class AboutPage : UserControl
{
    public MainWindow? Host { get; set; }

    public AboutPage()
    {
        InitializeComponent();

        TitleText.Text = UiText.AboutTitle;
        LeadText.Text = UiText.AboutLead;
        VersionText.Text = ProductVersion();
        DataFolderText.Text = MainWindow.DataFolder;
        DataFolderText.ToolTip = MainWindow.DataFolder;
        OpenFolderButton.Content = UiText.OpenDataFolder;
        HotkeyTitleText.Text = UiText.AboutHotkeyTitle;
        HotkeyLeadText.Text = UiText.AboutHotkeyLead;
        ShortcutTitleText.Text = UiText.AboutShortcutsTitle;
        ShortcutListText.Text = UiText.StatusShortcuts;
        LicenseTitleText.Text = UiText.AboutLicenseTitle;
        LicenseLeadText.Text = UiText.AboutLicenseLead;
    }

    /// <summary>版本号优先取 InformationalVersion（去掉 + 后的构建信息），没有再退回四段式版本。</summary>
    private static string ProductVersion()
    {
        var asm = typeof(AboutPage).Assembly;
        var informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var text = string.IsNullOrWhiteSpace(informational)
            ? asm.GetName().Version?.ToString() ?? "--"
            : informational.Split('+')[0];
        return $"{UiText.LabelVersion} {text}";
    }

    private void OnOpenFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(MainWindow.DataFolder);
            System.Diagnostics.Process.Start("explorer.exe", MainWindow.DataFolder);
        }
        catch (Exception ex)
        {
            Host?.Append(UiText.OpenFolderFailed(ex.Message));
        }
    }
}
