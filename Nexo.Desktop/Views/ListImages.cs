using System.IO;
using System.Net.Http;
using Nexo.Core.Contracts.Downloads;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nexo.Core.Contracts.Content;
using Nexo.Desktop.Controls;
using Image = System.Windows.Controls.Image;

namespace Nexo.Desktop.Views;

// Recycled rows can change their DataContext while a decode is running. Keep the queue bounded
// to the visible images and share recently decoded thumbnails with the screenshot viewer.
internal sealed class ListImages
{
    private readonly record struct ImageKey(string Path, DateTime Write, long Size, string? Entry = null);
    private readonly ThumbnailCache<ImageKey, BitmapSource?> _cache = new(160);
    private readonly Dictionary<Image, object> _pending = [];
    private DispatcherTimer? _modDelay;
    private int _workers;
    internal Func<ProjectPicture, Task<BitmapSource>>? WebThumbnail { get; set; }

    private static ImageKey ModKey(ModEntry mod) => new(mod.FilePath, mod.ModifiedUtc, mod.SizeBytes, mod.IconEntry);

    internal bool TryGetModIcon(ModEntry mod, out BitmapSource? bitmap) => _cache.TryGetValue(ModKey(mod), out bitmap);

    internal void RememberModIcon(ModEntry mod, BitmapSource bitmap) => _cache.Remember(ModKey(mod), bitmap);

    internal void Load(Image image)
    {
        var row = image.DataContext;
        if (!image.IsVisible || row == null)
        {
            _pending.Remove(image);
            image.Tag = image.Source = null;
            return;
        }
        if (ReferenceEquals(image.Tag, row)) return;
        image.Tag = row;
        _pending.Remove(image);
        if (row is ModEntry { IconEntry: not null } mod && TryGetModIcon(mod, out var cached))
        {
            image.Source = (System.Windows.Media.ImageSource?)cached ?? InstanceArtwork.BuiltInIcon(ResourceArtwork.Fallback(row));
            return;
        }
        image.Source = row is ModEntry or InstanceResourceEntry { Kind: not InstanceResourceKind.Screenshot }
            ? InstanceArtwork.BuiltInIcon(ResourceArtwork.Fallback(row)) : null;
        if (row is ModEntry { IconEntry: null }) return;
        _pending[image] = row;
        if (row is ModEntry)
        {
            // Coalesce changes when the scrollbar skips whole pages. The queue
            // is keyed by the recycled Image, so only the last row is decoded.
            if (_modDelay == null)
            {
                _modDelay = new DispatcherTimer(DispatcherPriority.Background, image.Dispatcher)
                    { Interval = TimeSpan.FromMilliseconds(42) };
                _modDelay.Tick += (_, _) =>
                {
                    _modDelay.Stop();
                    while (_workers < 2 && _pending.Count != 0) Drain();
                };
            }
            _modDelay.Stop();
            _modDelay.Start();
            return;
        }
        if (_workers < 2) Drain();
    }

    private async void Drain()
    {
        ++_workers;
        try
        {
            while (_pending.Count != 0)
            {
                var (image, row) = _modDelay?.IsEnabled == true
                    ? _pending.FirstOrDefault(entry => entry.Value is not ModEntry)
                    : _pending.First();
                if (image is null) break;
                _pending.Remove(image);
                if (!ReferenceEquals(image.Tag, row) || !image.IsVisible) continue;
                var key = row switch
                {
                    ModEntry { IconEntry: not null } mod => ModKey(mod),
                    WorldSaveEntry { IconPath: { } icon } save => new ImageKey(icon, save.IconWrittenUtc, save.IconSize),
                    InstanceResourceEntry res => new ImageKey(res.FilePath, res.ModifiedAt.UtcDateTime, res.SizeBytes),
                    ProjectPicture picture when WebThumbnail != null => new ImageKey(picture.Preview.AbsoluteUri, default, 0),
                    _ => default
                };
                if (key.Path == null) continue;
                if (!_cache.TryGetValue(key, out var bitmap))
                {
                    try
                    {
                        bitmap = row is ProjectPicture picture && WebThumbnail != null ? await WebThumbnail(picture) :
                            await Task.Run(() => row switch
                        {
                            ModEntry mod => LaunchModularView.ReadModIcon(mod),
                            InstanceResourceEntry { Kind: not InstanceResourceKind.Screenshot } pack => ResourceArtwork.ReadPack(pack),
                            WorldSaveEntry => LocalImage.Read(key.Path, 72, 72),
                            _ => LocalImage.Read(key.Path, 160, 96)
                        });
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                        or HttpRequestException or OperationCanceledException or ArgumentException or FormatException or InvalidOperationException or NotSupportedException
                        or System.Runtime.InteropServices.COMException)
                    {
                        // A screenshot may still be open in the game. Allow the next refresh to retry.
                        if (ReferenceEquals(image.Tag, row)) image.Tag = null;
                        continue;
                    }
                    _cache.Remember(key, bitmap);
                }
                if (bitmap != null && ReferenceEquals(image.Tag, row) && image.IsVisible) image.Source = bitmap;
            }
        }
        finally { --_workers; }
    }
}
