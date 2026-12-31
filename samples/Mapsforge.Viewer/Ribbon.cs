using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Mapsforge.Viewer;

/// <summary>ArcGIS Pro style ribbon: tabs containing groups of large icon buttons with a caption under each group.</summary>
public sealed class Ribbon : TabControl
{
    private static readonly FontFamily IconFont = new("Segoe MDL2 Assets");
    private static readonly IBrush GroupLabelBrush = new SolidColorBrush(Color.Parse("#666666"));
    private static readonly IBrush ActiveBrush = new SolidColorBrush(Color.Parse("#CFE3F7"));

    protected override Type StyleKeyOverride => typeof(TabControl); // a subclass has no template of its own

    public Ribbon(params TabItem[] tabs)
    {
        Background = new SolidColorBrush(Color.Parse("#E6EEF7"));
        ItemsSource = tabs;
        SelectedIndex = 0;
    }

    public static TabItem Tab(string header, params Control[] groups)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var group in groups)
            panel.Children.Add(group);

        return new TabItem
        {
            Header = header,
            FontWeight = FontWeight.SemiBold,
            Content = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#F7F9FC")),
                BorderBrush = new SolidColorBrush(Color.Parse("#C8D3E0")),
                BorderThickness = new Thickness(0, 1),
                Padding = new Thickness(4, 4, 4, 0),
                Child = panel,
            },
        };
    }

    public static Control Group(string label, params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var control in controls)
            row.Children.Add(control);

        var content = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        content.Children.Add(row);
        var text = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = GroupLabelBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 3),
        };
        Grid.SetRow(text, 1);
        content.Children.Add(text);

        return new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#D5DCE6")),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(4, 0),
            Child = content,
        };
    }

    public static Button Button(string glyph, string text, Action action, string? tip = null)
    {
        var button = new Button
        {
            Width = 68,
            Background = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = glyph,
                        FontFamily = IconFont,
                        FontSize = 28,
                        Foreground = new SolidColorBrush(Color.Parse("#2B6CB0")),
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    new TextBlock { Text = text, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap },
                },
            },
        };
        if (tip != null)
            ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>A button that is highlighted while its tool is active.</summary>
    public static void SetActive(Button button, bool active) => button.Background = active ? ActiveBrush : Brushes.Transparent;

    /// <summary>Control with a caption above, used for combo boxes in a group.</summary>
    public static Control Labeled(string caption, Control control, double width = 150) => new StackPanel
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(6, 0),
        Spacing = 2,
        Width = width,
        Children = { new TextBlock { Text = caption, FontSize = 11, Foreground = GroupLabelBrush }, control },
    };
}
