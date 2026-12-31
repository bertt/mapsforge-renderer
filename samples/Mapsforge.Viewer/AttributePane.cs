using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Mapsforge.Core;
using Mapsforge.Core.MapData;

namespace Mapsforge.Viewer;

/// <summary>Right-hand pane that lists the features found at the clicked location and shows the attributes of the selected one.</summary>
public sealed class AttributePane : Border
{
    private readonly ListBox _features = new() { MaxHeight = 220, BorderThickness = new Thickness(0) };
    private readonly ItemsControl _tags = new();
    private readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new() { Foreground = Brushes.Gray, Margin = new Thickness(8, 6) };
    private bool _updating;

    public AttributePane()
    {
        Width = 320;
        Background = new SolidColorBrush(Color.Parse("#F7F9FC"));
        BorderBrush = new SolidColorBrush(Color.Parse("#C8D3E0"));
        BorderThickness = new Thickness(1, 0, 0, 0);

        var close = new Button { Content = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"), Background = Brushes.Transparent, Padding = new Thickness(6, 4) };
        close.Click += (_, _) => CloseRequested?.Invoke();
        var zoom = new Button { Content = "\uE721", FontFamily = new FontFamily("Segoe MDL2 Assets"), Background = Brushes.Transparent, Padding = new Thickness(6, 4) };
        ToolTip.SetTip(zoom, "Zoom to selection");
        zoom.Click += (_, _) => ZoomToSelectionRequested?.Invoke();

        var header = new DockPanel { Background = new SolidColorBrush(Color.Parse("#E6EEF7")) };
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(zoom, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(zoom);
        header.Children.Add(new TextBlock { Text = "Identify", FontWeight = FontWeight.SemiBold, Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center });

        _features.ItemTemplate = new FuncDataTemplate<MapFeature>((feature, _) => feature == null ? null : new StackPanel
        {
            Children =
            {
                new TextBlock { Text = feature.Title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = feature.Kind.ToString(), FontSize = 11, Foreground = Brushes.Gray },
            },
        });
        _features.SelectionChanged += (_, _) =>
        {
            if (!_updating && _features.SelectedItem is MapFeature feature)
                FeatureSelected?.Invoke(feature);
        };

        _tags.ItemTemplate = new FuncDataTemplate<Tag>((tag, _) =>
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("120,*"), Margin = new Thickness(0, 1) };
            row.Children.Add(new SelectableTextBlock { Text = tag.Key, Foreground = new SolidColorBrush(Color.Parse("#2B6CB0")), TextWrapping = TextWrapping.Wrap });
            var value = new SelectableTextBlock { Text = tag.Value, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            return row;
        });

        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*") };
        void Add(Control control, int row) { Grid.SetRow(control, row); body.Children.Add(control); }
        Add(header, 0);
        Add(_summary, 1);
        Add(_features, 2);
        Add(new Border { Background = new SolidColorBrush(Color.Parse("#E6EEF7")), Padding = new Thickness(8, 4), Child = _title }, 3);
        Add(new ScrollViewer { Content = new Border { Padding = new Thickness(8, 4), Child = _tags } }, 4);
        Child = body;
    }

    public event Action? CloseRequested;
    public event Action? ZoomToSelectionRequested;
    public event Action<MapFeature>? FeatureSelected;

    public void Show(IReadOnlyList<MapFeature> features)
    {
        _updating = true;
        _features.ItemsSource = features;
        _features.SelectedIndex = features.Count > 0 ? 0 : -1;
        _updating = false;
        _summary.Text = features.Count == 0 ? "No features at this location." : $"{features.Count} feature(s) at this location";
        ShowAttributes(features.Count > 0 ? features[0] : null);
    }

    public void ShowAttributes(MapFeature? feature)
    {
        _title.Text = feature?.Title ?? "";
        if (feature == null)
        {
            _tags.ItemsSource = Array.Empty<Tag>();
            return;
        }

        var rows = new List<Tag> { new("(geometry)", feature.Kind.ToString()) };
        if (feature.Name != null) rows.Add(new Tag("name", feature.Name));
        if (feature.Ref != null) rows.Add(new Tag("ref", feature.Ref));
        if (feature.HouseNumber != null) rows.Add(new Tag("addr:housenumber", feature.HouseNumber));
        rows.AddRange(feature.Tags);
        rows.Add(new Tag("(layer)", feature.Layer.ToString()));
        rows.Add(new Tag("(location)", $"{WebMercator.YToLat(feature.Y):F6}, {WebMercator.XToLon(feature.X):F6}"));
        _tags.ItemsSource = rows;
    }
}
