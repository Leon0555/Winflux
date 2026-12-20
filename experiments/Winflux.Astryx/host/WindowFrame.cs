using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Web.WebView2.Wpf;
using Color = System.Windows.Media.Color;
using Grid = System.Windows.Controls.Grid;
using Brushes = System.Windows.Media.Brushes;

internal sealed partial class Program
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    const int CornerPreference = 33, Round = 2; // DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND
    enum FrameTheme
    {
        Neutral, Mist, Dark
    }
    FrameTheme frameTheme;
    // Match CSS superellipse(1.5) in the 16px of the rail drawn by WPF.
    static Geometry RailClip(double width, double height, bool smooth)
    {
        if (!smooth)
            return new RectangleGeometry(new Rect(0, 0, width, height + 10), 10, 10);
        const double radius = 14;
        var path = new StreamGeometry();
        using (var ctx = path.Open())
        {
            ctx.BeginFigure(new System.Windows.Point(0, height), true, true);
            // A CSS superellipse uses exponent 2^k. Sample both mirrored quadrants.
            double exponent = 2 / Math.Pow(2, 1.5);
            foreach (bool right in new[] { false, true })
            {
                for (int i = 0; i <= 20; i++)
                {
                    double angle = (right ? 20 - i : i) * Math.PI / 40;
                    double x = radius * (1 - Math.Pow(Math.Cos(angle), exponent));
                    double y = radius * (1 - Math.Pow(Math.Sin(angle), exponent));
                    ctx.LineTo(new System.Windows.Point(right ? width - x : x, y), false, true);
                }
            }
            ctx.LineTo(new System.Windows.Point(width, height), false, true);
        }
        path.Freeze();
        return path;
    }
    bool smoothRail = true;
    void AttachFrame(Window target, WebView2 view)
    {
        target.SourceInitialized += (_, _) =>
        {
            // Only WPF paints the narrow caption and insets. WebView2 retains its own renderer.
            if (PresentationSource.FromVisual(target) is HwndSource source)
                source.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
            int round = Round;
            DwmSetWindowAttribute(new WindowInteropHelper(target).Handle, CornerPreference, ref round, sizeof(int));
        };
        var layout = new Grid { UseLayoutRounding = true, SnapsToDevicePixels = true };
        // Complete the card above the WebView while keeping the system caption draggable.
        var side = new Border
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = System.Windows.VerticalAlignment.Top,
            Height = 20,
            IsHitTestVisible = false
        };
        layout.Children.Add(side);
        layout.Children.Add(view);
        target.Content = layout;
        if (SystemParameters.HighContrast)
        {
            layout.Children.Remove(view);
            target.Content = view;
            return;
        }
        // Leave the system caption buttons uncovered. A solid WPF background
        // here masks their glyphs even though DWM still handles their clicks.
        target.Background = Brushes.Transparent;
        var body = new Border { Margin = new Thickness(0, 32, 0, 0) };
        var band = new Border { Margin = new Thickness(0, 0, 155, 0) };
        layout.Children.Insert(0, band);
        layout.Children.Insert(0, body);
        WindowChrome.SetWindowChrome(target, new WindowChrome
        {
            CaptionHeight = 27,
            ResizeBorderThickness = new Thickness(5),
            GlassFrameThickness = new Thickness(0, 34, 0, 0),
            UseAeroCaptionButtons = true,
            CornerRadius = new CornerRadius(0)
        });
        void Layout()
        {
            var maximized = target.WindowState == WindowState.Maximized;
            var edge = maximized ? SystemParameters.WindowResizeBorderThickness.Left + SystemParameters.WindowNonClientFrameThickness.Left : 5;
            view.Margin = new Thickness(edge, maximized ? 32 + edge : 32, edge, edge);
            // Match the 11px inset and responsive grid track in style.css.
            side.Margin = new Thickness(edge + 11, view.Margin.Top - 16, 0, 0);
            var railWidth = (Math.Round(layout.ActualWidth - 2 * edge) <= 1000 ? 158 : 198) - 11;
            if (side.Width != railWidth)
            {
                side.Width = railWidth;
                side.Clip = RailClip(railWidth, side.Height, smoothRail);
            }
        }
        Layout();
        layout.SizeChanged += (_, _) => Layout();
        target.StateChanged += (_, _) => Layout();
        target.SourceInitialized += (_, _) => SetFrame(target, frameTheme);
    }
    void SetFrame(Window target, FrameTheme theme, bool modal = false)
    {
        bool dark = theme == FrameTheme.Dark;
        if (target.Content is not Grid layout || layout.Children.Count != 4 || layout.Children[2] is not Border side)
            return;
        frameTheme = theme;
        var (canvas, rail) = theme switch
        {
            FrameTheme.Dark => (0x141516, 0x191a1c),
            FrameTheme.Mist => (0xffffff, 0xe9eef5),
            _ => (0xffffff, 0xf1f1f1)
        };
        if (modal)
        {
            // Match Astryx neutral --color-overlay (#00000080 / #000000cc).
            int keep = dark ? 51 : 127;
            int Dim(int rgb)
            {
                int Channel(int v) => ((v & 255) * keep + 127) / 255;
                return (Channel(rgb >> 16) << 16) | (Channel(rgb >> 8) << 8) | Channel(rgb);
            }
            canvas = Dim(canvas);
            rail = Dim(rail);
        }
        static SolidColorBrush Brush(int rgb) => new(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        ((Border)layout.Children[0]).Background = ((Border)layout.Children[1]).Background = Brush(canvas);
        side.Background = Brush(rail);
        var hwnd = new WindowInteropHelper(target).Handle;
        int mode = dark ? 1 : 0;
        int caption = ((canvas & 255) << 16) | (canvas & 0xff00) | (canvas >> 16); // DWM uses COLORREF
        DwmSetWindowAttribute(hwnd, 20, ref mode, sizeof(int));
        DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
    }
}
