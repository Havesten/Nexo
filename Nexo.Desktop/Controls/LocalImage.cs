using System.IO;
using System.Windows.Media.Imaging;

namespace Nexo.Desktop.Controls;

internal static class LocalImage
{
    // Decode straight from a shared file handle and detach the pixels before
    // returning to the dispatcher. Limit both axes, including for tall images.
    internal static BitmapSource Read(string path, int maxWidth, int maxHeight)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("图片文件不存在或已移动。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length is <= 0 or > 96 * 1024 * 1024) throw new InvalidDataException("图片文件为空或过大。");
        return Decode(stream, maxWidth, maxHeight);
    }

    internal static BitmapSource Decode(Stream stream, int maxWidth, int maxHeight, long pixelLimit = 100_000_000)
    {
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        var w = frame.PixelWidth;
        var h = frame.PixelHeight;
        if (w is <= 0 or > 32768 || h is <= 0 or > 32768 || (long)w * h > pixelLimit)
            throw new InvalidDataException("图片分辨率无效或过大。");
        var scale = Math.Min(1d, Math.Min((double)maxWidth / w, (double)maxHeight / h));
        stream.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (scale < 1)
        {
            image.DecodePixelWidth = Math.Max(1, (int)Math.Round(w * scale));
            image.DecodePixelHeight = Math.Max(1, (int)Math.Round(h * scale));
        }
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
