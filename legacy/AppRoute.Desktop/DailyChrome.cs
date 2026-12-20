using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Fluent = Wpf.Ui.Controls;

namespace AppRoute.Desktop;

internal static class DailyChrome
{
    internal static Brush Brush(string hex)
    {
        var brush = (Brush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    internal static readonly Brush Ink = Brush("#202733"), Muted = Brush("#505D6E"), Line = Brush("#E0E6ED"),
        Subtle = Brush("#F5F7FB"), Blue = Brush("#315F9B"), Selection = Brush("#E7EFFA"),
        Success = Brush("#17733A"), Danger = Brush("#9F2C2C"),
        Warning = Brush("#884800"), WarningSurface = Brush("#FFF0D9");

    internal static Fluent.Button Button(string label, Action? click = null, Fluent.ControlAppearance appearance = Fluent.ControlAppearance.Secondary)
    {
        var button = new Fluent.Button { Content = label, Padding = new Thickness(12, 6, 12, 6), MinHeight = 38, Appearance = appearance };
        if (click is not null) button.Click += (_, _) => click();
        return button;
    }

    internal static Grid Columns(params GridLength[] widths)
    {
        var row = new Grid { Margin = new Thickness(14, 0, 14, 0) };
        foreach (var width in widths) row.ColumnDefinitions.Add(new() { Width = width });
        return row;
    }

    internal static void Put(Grid row, int column, UIElement child)
    {
        Grid.SetColumn(child, column);
        row.Children.Add(child);
    }

    internal static TextBlock Cell(string text = "", bool strong = false) => new()
    {
        Text = text, Foreground = Ink, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
    };

    internal static TextBlock Glyph(string text, Brush? brush = null) => new()
    {
        Text = text, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontSize = 15, Foreground = brush ?? Muted, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, Focusable = false
    };

    internal static Fluent.Card Frame(UIElement child, Brush? background = null) => new()
    {
        BorderBrush = Line, BorderThickness = new Thickness(1), Background = background ?? Brushes.White,
        Padding = new Thickness(0), Content = child
    };

    internal static Fluent.Card Table(FrameworkElement resources, StackPanel rows, GridLength[] widths, params string[] headings)
    {
        var columns = Columns(widths);
        columns.Height = 42;
        for (int i = 0; i < headings.Length; i++)
        {
            var label = Cell(headings[i], true);
            label.Foreground = Muted;
            label.FontSize = 13;
            Put(columns, i, label);
        }
        var radius = ((CornerRadius)resources.FindResource("ControlCornerRadius")).TopLeft;
        // Frame and header share a center after the 1 DIP frame border.
        var panel = new StackPanel();
        panel.Children.Add(new Border { Background = Subtle, CornerRadius = new CornerRadius(radius - 1, radius - 1, 0, 0), Child = columns });
        panel.Children.Add(rows);
        return Frame(panel);
    }

    internal static Border TableRow(UIElement content) => new()
    {
        BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 8, 0, 8), Child = content
    };
}
