using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Desktop.Controls;
using Image = System.Windows.Controls.Image;

namespace Nexo.Desktop.Views;

public sealed partial class LaunchModularView
{
    private readonly ListImages _listImages = new();
    internal ListImages Thumbnails => _listImages;

    private void OnListImageChanged(object sender, DependencyPropertyChangedEventArgs e) => _listImages.Load((Image)sender);
    private void OnListImageLoaded(object sender, RoutedEventArgs e) => _listImages.Load((Image)sender);

    internal static BitmapSource? ReadModIcon(ModEntry mod)
    {
        try
        {
            if (mod.IconEntry is not { Length: > 0 } name) return null;
            using var inputFile = File.OpenRead(mod.FilePath);
            using var index = new ModJarIndex(inputFile, default);
            using var zip = index.Open(new(StringComparer.Ordinal) { name });
            if (zip.GetEntry(name) is not { Length: > 0 and <= 2097152 } entry) return null;
            using var input = entry.Open();
            var bytes = new byte[entry.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) return null;
            using var data = new MemoryStream(bytes, false);
            var decoder = BitmapDecoder.Create(data, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder)) return null;
            var frame = decoder.Frames[0];
            if (frame.PixelWidth is <= 0 or > 4096 || frame.PixelHeight is <= 0 or > 4096) return null;
            var width = Math.Clamp((int)(64d * frame.PixelWidth / Math.Max(frame.PixelWidth, frame.PixelHeight)), 1, Math.Min(frame.PixelWidth, 64));
            return WpfUiHelper.LoadFrozenBitmap(data, width);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
            or FormatException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
