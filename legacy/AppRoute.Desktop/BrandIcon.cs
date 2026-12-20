using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace AppRoute.Desktop;
internal static class BrandIcon
{
    static Stream Open() => Application.GetResourceStream(new Uri("/AppRoute.Desktop;component/Assets/Winflux.ico", UriKind.Relative))?.Stream ?? throw new InvalidOperationException("Winflux 图标资源不可用。");
    internal static System.Drawing.Icon CreateNative()
    {
        using var stream = Open(); using var source = new System.Drawing.Icon(stream);
        return (System.Drawing.Icon)source.Clone();
    }
    internal static BitmapFrame CreateWindowIcon()
    {
        using var stream = Open(); var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames.OrderByDescending(f => f.PixelWidth).First(); frame.Freeze(); return frame;
    }
    internal static int[] FrameSizes()
    {
        using var stream = Open(); return BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames.Select(f => f.PixelWidth).Order().ToArray();
    }
}
