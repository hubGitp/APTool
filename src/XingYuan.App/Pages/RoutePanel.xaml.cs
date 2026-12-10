using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using XingYuan.Core.Maps;

namespace XingYuan.App.Pages;

/// <summary>
/// 自定义路线面板（C3）：把点位攒成一条站点序列，可手工加、上下移、删；
/// 能导出成文件，也能压成一串分享码；组好后交给 C2 的追踪器按站走。
/// 文案全部走 <see cref="UiText"/>，样式全部引用 Themes 的键，面板自己不碰地图数据。
/// </summary>
public partial class RoutePanel : UserControl
{
    private readonly List<MapRouteStop> _stops = new();
    private string _mapId = string.Empty;
    private string? _candidateId;
    private string _candidateName = string.Empty;
    private double _candidateX;
    private double _candidateZ;

    public RoutePanel()
    {
        InitializeComponent();
        TitleText.Text = UiText.RoutePanelTitle;
        HintText.Text = UiText.RoutePanelHint;
        NameLabel.Text = UiText.RouteNameLabel;
        NameBox.Text = MapRouteFile.DefaultName;
        CodeLabel.Text = UiText.RouteCodeLabel;
        AddButton.Content = UiText.RouteAddCurrent;
        ClearButton.Content = UiText.RouteClear;
        ExportButton.Content = UiText.RouteExport;
        ImportButton.Content = UiText.RouteImport;
        CopyCodeButton.Content = UiText.RouteCopyCode;
        PasteCodeButton.Content = UiText.RoutePasteCode;
        TrackRouteButton.Content = UiText.RouteTrackThis;
        EmptyText.Text = UiText.RouteEmpty;
        Rebuild();
    }

    /// <summary>用户点了「按这条路线追踪」，参数是当时的站点快照。</summary>
    public event EventHandler<IReadOnlyList<MapRouteStop>>? TrackRequested;

    /// <summary>当前站点序列（只读快照，外部不要改）。</summary>
    public IReadOnlyList<MapRouteStop> Stops => _stops;

    /// <summary>路线名；空着就用默认名，绝不写空串进文件。</summary>
    public string RouteName =>
        NameBox.Text?.Trim() is { Length: > 0 } name ? name : MapRouteFile.DefaultName;

    /// <summary>换地图时清空：站点坐标属于上一张图，留着会把人指到别处。</summary>
    public void SetMapId(string? mapId)
    {
        var clean = mapId ?? string.Empty;
        if (string.Equals(clean, _mapId, StringComparison.Ordinal))
        {
            return;
        }

        _mapId = clean;
        _stops.Clear();
        CodeBox.Text = string.Empty;
        StatusText.Text = string.Empty;
        Rebuild();
    }

    /// <summary>地图页把「当前选中的点位」交给面板，加按钮才有东西可加。</summary>
    public void SetCandidate(string? id, string? name, double worldX, double worldZ)
    {
        _candidateId = id;
        _candidateName = name ?? string.Empty;
        _candidateX = worldX;
        _candidateZ = worldZ;
        CandidateText.Text = UiText.RouteCandidate(id is null ? null : _candidateName);
        Rebuild();
    }

    /// <summary>让地图页在追踪结束/切站时也能往这里写一句状态。</summary>
    public void ShowStatus(string text) => StatusText.Text = text;

    private void Rebuild()
    {
        StopList.Children.Clear();
        for (var i = 0; i < _stops.Count; i++)
        {
            StopList.Children.Add(BuildStopRow(i));
        }

        CountText.Text = UiText.RouteCount(_stops.Count);
        EmptyText.Visibility = _stops.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        AddButton.IsEnabled = _candidateId is not null;
        AddButton.ToolTip = _candidateId is null ? UiText.RouteAddHint : null;
        ClearButton.IsEnabled = _stops.Count > 0;
        ExportButton.IsEnabled = _stops.Count > 0;
        CopyCodeButton.IsEnabled = _stops.Count > 0;
        TrackRouteButton.IsEnabled = _stops.Count > 0;
    }

    private Border BuildStopRow(int index)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = UiText.RouteStopLine(index + 1, _stops[index].Name),
            Style = (Style)FindResource("FieldLabel"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 6, 2),
        };
        Grid.SetColumn(label, 0);
        grid.Children.Add(label);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var up = StopButton(UiText.RouteStopUp, UiText.RouteStopMoveName(index + 1, UiText.RouteStopUp), index > 0, () => Move(index, -1));
        var down = StopButton(UiText.RouteStopDown, UiText.RouteStopMoveName(index + 1, UiText.RouteStopDown), index < _stops.Count - 1, () => Move(index, 1));
        var remove = StopButton(UiText.RouteStopRemove, UiText.RouteStopMoveName(index + 1, UiText.RouteStopRemove), true, () => RemoveAt(index));
        buttons.Children.Add(up);
        buttons.Children.Add(down);
        buttons.Children.Add(remove);
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);

        return new Border
        {
            Style = (Style)FindResource("RecessPanel"),
            Padding = new Thickness(8, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 4),
            Child = grid,
        };
    }

    private Button StopButton(string text, string automationName, bool enabled, Action action)
    {
        var button = new Button
        {
            Content = text,
            Style = (Style)FindResource("GhostButton"),
            FontSize = 11,
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(2, 0, 0, 0),
            IsEnabled = enabled,
        };
        AutomationProperties.SetName(button, automationName);
        button.Click += (_, _) => action();
        return button;
    }

    private void Move(int index, int delta)
    {
        var target = index + delta;
        if (index < 0 || index >= _stops.Count || target < 0 || target >= _stops.Count)
        {
            return;
        }

        (_stops[index], _stops[target]) = (_stops[target], _stops[index]);
        StatusText.Text = string.Empty;
        Rebuild();
    }

    private void RemoveAt(int index)
    {
        if (index < 0 || index >= _stops.Count)
        {
            return;
        }

        _stops.RemoveAt(index);
        StatusText.Text = string.Empty;
        Rebuild();
    }

    private void OnAddClicked(object sender, RoutedEventArgs e)
    {
        if (_candidateId is null)
        {
            StatusText.Text = UiText.RouteAddHint;
            return;
        }

        _stops.Add(new MapRouteStop(_candidateId, _candidateName, _candidateX, _candidateZ));
        StatusText.Text = UiText.RouteAdded(_candidateName);
        Rebuild();
    }

    private void OnClearClicked(object sender, RoutedEventArgs e)
    {
        _stops.Clear();
        CodeBox.Text = string.Empty;
        StatusText.Text = UiText.RouteCleared;
        Rebuild();
    }

    private void OnExportClicked(object sender, RoutedEventArgs e)
    {
        if (!MapRouteFile.TryCreate(RouteName, _mapId, _stops, out var route, out var reason))
        {
            StatusText.Text = reason;
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = UiText.RouteExportTitle,
            Filter = UiText.RouteFileFilter,
            FileName = SafeFileName(RouteName) + ".json",
            DefaultExt = ".json",
            AddExtension = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        StatusText.Text = route!.TrySaveFile(dialog.FileName, out var saveReason)
            ? UiText.RouteSaved(dialog.FileName)
            : saveReason;
    }

    private void OnImportClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = UiText.RouteImportTitle,
            Filter = UiText.RouteFileFilter,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (!MapRouteFile.TryLoadFile(dialog.FileName, out var route, out var reason))
        {
            StatusText.Text = reason;
            return;
        }

        Apply(route!);
        StatusText.Text = UiText.RouteLoaded(route!.Name, route.Stops.Count);
    }

    private void OnCopyCodeClicked(object sender, RoutedEventArgs e)
    {
        if (!MapRouteFile.TryCreate(RouteName, _mapId, _stops, out var route, out var reason))
        {
            StatusText.Text = reason;
            return;
        }

        var code = route!.ToShareCode();
        CodeBox.Text = code;
        try
        {
            Clipboard.SetText(code);
            StatusText.Text = UiText.RouteCodeCopied;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            StatusText.Text = UiText.RouteClipboardBusy;
        }
    }

    private void OnPasteCodeClicked(object sender, RoutedEventArgs e)
    {
        if (!MapRouteFile.TryDecodeShareCode(CodeBox.Text, out var route, out var reason))
        {
            StatusText.Text = reason;
            return;
        }

        Apply(route!);
        StatusText.Text = UiText.RouteLoaded(route!.Name, route.Stops.Count);
    }

    private void OnTrackClicked(object sender, RoutedEventArgs e)
    {
        if (_stops.Count == 0)
        {
            StatusText.Text = UiText.RouteNeedStops;
            return;
        }

        TrackRequested?.Invoke(this, _stops.ToArray());
    }

    private void Apply(MapRouteFile route)
    {
        _mapId = route.MapId;
        _stops.Clear();
        _stops.AddRange(route.Stops);
        NameBox.Text = route.Name;
        Rebuild();
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }

        return builder.ToString();
    }
}
