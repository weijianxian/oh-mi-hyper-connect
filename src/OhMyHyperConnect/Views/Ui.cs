using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace OhMyHyperConnect.Views;

internal static class Ui
{
    internal static GridLength Auto => GridLength.Auto;
    internal static GridLength Star => new(1, GridUnitType.Star);
    internal static Style Style(string key) => (Style)Application.Current.Resources[key];
    internal static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    internal static Grid Columns(double spacing, GridLength[] widths, params FrameworkElement[] cells)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        for (int i = 0; i < widths.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = widths[i] });
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }

    internal static Grid Rows(GridLength[] heights, params FrameworkElement[] cells)
    {
        var grid = new Grid();
        for (int i = 0; i < heights.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = heights[i] });
            Grid.SetRow(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }

    internal static StackPanel Stack(double spacing, params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    internal static StackPanel Inline(double spacing, params UIElement[] children)
    {
        var panel = Stack(spacing, children);
        panel.Orientation = Orientation.Horizontal;
        panel.VerticalAlignment = VerticalAlignment.Center;
        return panel;
    }

    internal static ScrollViewer Page(UIElement content) => new()
    {
        HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Content = content,
        Padding = new Thickness(0, 0, 0, 32)
    };

    internal static Border Card(UIElement content) => new Border
    {
        Child = content,
        BorderThickness = new Thickness(1),
        CornerRadius = (CornerRadius)Application.Current.Resources["OverlayCornerRadius"],
        Padding = new Thickness(20, 16, 20, 16)
    }.Themed(static card =>
    {
        card.Background = Brush("CardBackgroundFillColorDefaultBrush");
        card.BorderBrush = Brush("CardStrokeColorDefaultBrush");
    });

    internal static FontIcon Glyph(string glyph, double size) => new() { Glyph = glyph, FontSize = size };

    internal static TextBlock Detail(string text = "") => new TextBlock
    {
        Text = text,
        Style = Style("CaptionTextBlockStyle"),
        TextWrapping = TextWrapping.Wrap
    }.Themed(static label => label.Foreground = Brush("TextFillColorSecondaryBrush"));

    internal static TextBlock Heading(string text, AutomationHeadingLevel level = AutomationHeadingLevel.Level2)
    {
        var label = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Style = Style(level == AutomationHeadingLevel.Level1 ? "TitleTextBlockStyle" : "BodyStrongTextBlockStyle"),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetHeadingLevel(label, level);
        return label;
    }

    internal static T Centered<T>(this T element) where T : FrameworkElement
    {
        element.VerticalAlignment = VerticalAlignment.Center;
        return element;
    }

    internal static T OnClick<T>(this T button, RoutedEventHandler click) where T : ButtonBase
    {
        button.Click += click;
        return button;
    }

    internal static T Named<T>(this T element, string name) where T : FrameworkElement
    {
        AutomationProperties.SetName(element, name);
        return element;
    }

    internal static T Tip<T>(this T element, string text) where T : FrameworkElement
    {
        ToolTipService.SetToolTip(element, text);
        return element;
    }

    internal static TextBlock Live(this TextBlock label)
    {
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
        return label;
    }

    internal static T Themed<T>(this T element, Action<T> apply) where T : FrameworkElement
    {
        apply(element);
        element.ActualThemeChanged += (sender, _) => apply((T)sender);
        return element;
    }
}
