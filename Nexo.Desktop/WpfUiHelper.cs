using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Nexo.Desktop;

internal static class WpfUiHelper
{
    // Collapsing a ContentPresenter doesn't prevent WPF from building the visual tree.
    // Keep unopened tabs as BAML resources, then keep the controls and their state on revisits.
    internal static bool LoadVisibleTab(object sender)
    {
        if (sender is not System.Windows.Controls.Border { IsVisible: true, Child: null, DataContext: not null } host)
            return false;
        var body = (DataTemplate)host.Resources["TabBody"];
        host.Child = (FrameworkElement)body.LoadContent();
        return true;
    }

    public static void Post(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            action();
            return;
        }
        if (priority == DispatcherPriority.Normal && dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action, priority);
    }

    public static void PostAsync(Func<Task> action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        Post(() => _ = action(), priority);
    }

    public static BitmapImage LoadFrozenBitmap(Stream stream, int? decodePixelWidth = null)
    {
        if (stream.CanSeek) stream.Position = 0;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (decodePixelWidth is > 0)
            bmp.DecodePixelWidth = decodePixelWidth.Value;
        bmp.StreamSource = stream;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public static BitmapImage LoadFrozenBitmapFromFile(string path, int? decodePixelWidth = null)
    {
        using var fs = File.OpenRead(path);
        return LoadFrozenBitmap(fs, decodePixelWidth);
    }

    /// <summary>
    /// PCL MySkin 1:1 2-layer avatar head renderer: crops base face (8,8,8,8) and hat overlay (40,8,8,8)
    /// scaled proportionally to skin width (64px, 128px, etc.) with crisp nearest-neighbor pixel scaling.
    /// </summary>
    public static BitmapSource LoadMinecraftAvatarHeadFromFile(string path, int outputSize = 64)
    {
        var skin = Controls.LocalImage.Read(path, 1024, 1024);
        if (skin.PixelWidth < 64 || skin.PixelHeight < 32)
            return skin;

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputSize);
        var scale = Math.Max(1, skin.PixelWidth / 64);
        var headPx = 8 * scale;
        if (skin.PixelHeight < 2 * headPx)
            throw new InvalidDataException("皮肤高度不足，无法读取头像。");
        var format = System.Windows.Media.PixelFormats.Bgra32;
        var source = new FormatConvertedBitmap(skin, format, null, 0);
        var face = new int[headPx * headPx];
        var hat = new int[face.Length];
        source.CopyPixels(new Int32Rect(headPx, headPx, headPx, headPx), face, headPx * 4, 0);
        source.CopyPixels(new Int32Rect(5 * headPx, headPx, headPx, headPx), hat, headPx * 4, 0);
        var pixels = new int[checked(outputSize * outputSize)];
        int pad = outputSize / 16, faceSize = outputSize - outputSize / 8;

        // Sample pixel centers and preserve partially transparent outer-layer pixels as-is.
        int Sample(int[] data, int x, int y, int width) =>
            data[((2 * y + 1) * headPx / (2 * width)) * headPx + (2 * x + 1) * headPx / (2 * width)];
        for (var y = 0; y < outputSize; y++)
        for (var x = 0; x < outputSize; x++)
        {
            var top = Sample(hat, x, y, outputSize);
            pixels[y * outputSize + x] = (top >>> 24) != 0 ? top :
                (uint)(x - pad) < faceSize && (uint)(y - pad) < faceSize ? Sample(face, x - pad, y - pad, faceSize) : 0;
        }
        var result = BitmapSource.Create(outputSize, outputSize, 96, 96, format, null, pixels, outputSize * 4);
        result.Freeze();
        return result;
    }

    internal static BitmapSource LoadMinecraftCapeFront(string path)
    {
        var source = Controls.LocalImage.Read(path, 1024, 1024);
        if (source.PixelWidth % 64 != 0 || source.PixelHeight < source.PixelWidth / 2)
            throw new InvalidDataException("无法读取披风预览。");
        var scale = source.PixelWidth / 64;
        var front = new CroppedBitmap(source, new Int32Rect(scale, 0, 11 * scale, 17 * scale));
        front.Freeze();
        return front;
    }

    public static bool IsWindowsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
                return value == 0;
        }
        catch { }
        return false;
    }
}
