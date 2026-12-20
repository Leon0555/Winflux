using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

internal sealed partial class Program
{
    [DllImport("user32.dll")]
    static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hwnd, out RectPx rect);
    [StructLayout(LayoutKind.Sequential)]
    struct RectPx
    {
        public int left, top, right, bottom;
    }
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(System.Drawing.Point pos);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RectPx value, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    static extern int GetCornerPreference(IntPtr hwnd, int attr, out int result, int size);
    void CaptureWindow(Window target, string name)
    {
        var hwnd = new WindowInteropHelper(target).Handle;
        if (!GetWindowRect(hwnd, out var r))
            throw new InvalidOperationException("No window bounds");
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(target).DpiScaleX;
        int Hit(int x, int y) => SendMessage(hwnd, 0x84, IntPtr.Zero, (IntPtr)((x & 0xffff) | (y << 16))).ToInt32();
        int cx = r.right - (int)(23 * dpi), cy = r.top + (int)(16 * dpi);
        var hits = new[] { 0, 46, 92, 240 }.Select(dx => Hit(cx - (int)(dx * dpi), cy)).ToArray();
        int result = DwmGetWindowAttribute(hwnd, 5, out var buttons, 16);
        var cornerStatus = GetCornerPreference(hwnd, CornerPreference, out int preference, sizeof(int));
        File.AppendAllText(
            Path.Combine(output, "frame.txt"),
            $"{name} corners={cornerStatus:X8}/{preference} smooth={smoothRail} {result} {buttons.left},{buttons.top},{buttons.right},{buttons.bottom} hit {string.Join(',', hits)} theme={frameTheme}" + Environment.NewLine);
        using var bmp = new Bitmap(r.right - r.left, r.bottom - r.top, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            var dc = g.GetHdc();
            try
            {
                if (!PrintWindow(hwnd, dc, 2))
                    throw new InvalidOperationException("Preview capture unavailable");
            }
            finally
            {
                g.ReleaseHdc(dc);
            }
        }
        // PrintWindow excludes DWM-rendered caption glyphs. Read only our own
        // visible title strip. Skip this check if it is occluded or off screen.
        if (name.StartsWith("modal-") || name is "neutral" or "mist" or "blue-settings" or "protocol" or "overview" or "minimum" or "compact")
        {
            int inset = (int)Math.Ceiling(8 * dpi), first = (int)Math.Ceiling(3 * dpi), last = (int)Math.Floor(31 * dpi);
            bool Ours()
            {
                for (int y = first; y < last; y++)
                    for (int x = inset; x < bmp.Width - inset; x++)
                        if (WindowFromPoint(new System.Drawing.Point(r.left + x, r.top + y)) != hwnd)
                            return false;
                return true;
            }
            if (Ours())
            {
                using var g = Graphics.FromImage(bmp);
                g.CopyFromScreen(r.left + inset, r.top + first, inset, first, new System.Drawing.Size(bmp.Width - 2 * inset, last - first));
                if (!Ours())
                    return;
                File.AppendAllText(Path.Combine(output, "frame.txt"), name + " DWM title visible" + Environment.NewLine);
            }
        }
        if (!SystemParameters.HighContrast && target.WindowState == WindowState.Normal)
        {
            // Sample the native top and WebView body of the rail on either side of the join.
            int Pixel(double dip) => (int)Math.Round(dip * dpi);
            int Rail(double y) => bmp.GetPixel(Pixel(60), Pixel(y)).ToArgb();
            if (name.StartsWith("modal-") || name is "rules" or "proxies" or "dismiss-dark")
            {
                int x = bmp.Width / 2, y = bmp.Height - Pixel(10);
                int[] shades ={bmp.GetPixel(x,Pixel(14)).R,bmp.GetPixel(Pixel(2),Pixel(90)).R,
                    bmp.GetPixel(bmp.Width-Pixel(3),Pixel(90)).R,bmp.GetPixel(x,bmp.Height-Pixel(3)).R,
                    bmp.GetPixel(x,y).R,bmp.GetPixel(Pixel(60),Pixel(25)).R,bmp.GetPixel(Pixel(60),Pixel(36)).R};
                File.AppendAllText(
                    Path.Combine(output, "frame.txt"),
                    $"{name} top,left,right,bottom,web,railTop,railWeb={string.Join(',', shades)}" + Environment.NewLine);
            }
            bool join = Rail(25) == Rail(36) && Rail(25) != Rail(10);
            File.AppendAllText(Path.Combine(output, "frame.txt"), $"{name} railJoin={join}" + Environment.NewLine);
        }
        bmp.Save(Path.Combine(output, name + "-window.png"), ImageFormat.Png);
    }
}
