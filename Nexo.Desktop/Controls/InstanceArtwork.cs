using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Image = System.Windows.Controls.Image;

namespace Nexo.Desktop.Controls;

/// <summary>Share frozen built-in icons. Decode player-supplied art off the UI thread without locking the file.</summary>
public static class InstanceArtwork
{
    internal static readonly string[] Icons = ["CobbleStone", "CommandBlock", "GoldBlock", "Grass", "GrassPath",
        "Anvil", "RedstoneBlock", "RedstoneLampOn", "RedstoneLampOff", "Egg",
        "Fabric", "Quilt", "NeoForge", "Cleanroom", "LabyMod"];

    private static readonly Dictionary<string, BitmapImage> BuiltIn = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Decoders = new(2, 2);

    public static readonly DependencyProperty GameProperty = DependencyProperty.RegisterAttached(
        "Game", typeof(GameInstance), typeof(InstanceArtwork), new PropertyMetadata(null, Changed));
    public static GameInstance? GetGame(DependencyObject target) => (GameInstance?)target.GetValue(GameProperty);
    public static void SetGame(DependencyObject target, GameInstance? value) => target.SetValue(GameProperty, value);

    internal static int IconIndex(string? value)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        var index = Array.FindIndex(Icons, x => x.Equals(value, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? 1 : index + 2;
    }

    internal static string Resolve(GameInstance item)
    {
        if (IconIndex(item.Icon) is >= 2 and var index) return Icons[index - 2];
        if (item.ProfileError is not null) return "RedstoneBlock";
        if (InstanceCatalog.IsAprilFools(item.GameVersion, item.ReleasedAt, item.VersionKind)) return "GoldBlock";
        return InstanceCatalog.LoaderOrder(item) switch
        {
            0 or 2 => "Fabric", 1 => "Quilt", 3 => "NeoForge", 4 => "Anvil", 5 => "Cleanroom",
            6 => "LabyMod", 7 => "GrassPath", 8 => "Egg",
            _ when item.VersionKind == "snapshot" => "CommandBlock",
            _ when item.VersionKind is "old_beta" or "old_alpha" => "CobbleStone",
            _ => "Grass"
        };
    }

    private static string? CustomFile(GameInstance item) => item.Icon switch
    {
        "legacy" => Path.Combine(item.Directory, "PCL", "Logo.png"),
        "pack" => Path.Combine(item.Directory, "icon.png"),
        { } key when key.StartsWith("custom-", StringComparison.Ordinal) && Guid.TryParseExact(key[7..], "N", out _)
            => Path.Combine(NexoPaths.SetupsDirectory, key + ".png"),
        _ => null
    };

    internal static BitmapSource BuiltInIcon(string key)
    {
        if (!BuiltIn.TryGetValue(key, out var icon))
        {
            icon = new BitmapImage(new Uri($"pack://application:,,,/Nexo;component/Assets/Versions/{key}.png"));
            icon.Freeze();
            BuiltIn[key] = icon;
        }
        return icon;
    }

    private static async void Changed(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not Image image) return;
        if (e.NewValue is not GameInstance game) { image.Source = null; return; }
        image.Source = BuiltInIcon(Resolve(game));
        if (CustomFile(game) is not { } file) return;
        await Decoders.WaitAsync();
        try
        {
            if (!ReferenceEquals(GetGame(image), game)) return;
            var bitmap = await Task.Run(() => Decode(file));
            if (ReferenceEquals(GetGame(image), game)) image.Source = bitmap;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Missing or unreadable pack artwork falls back to the game's icon.
        }
        finally { Decoders.Release(); }
    }

    private static BitmapImage Decode(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > 8 * 1024 * 1024 ||
            info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Directory?.LinkTarget is not null)
            throw new InvalidDataException("请选择小于 8 MB 的本地图片。");
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        if (frame.PixelWidth is <= 0 or > 8192 || frame.PixelHeight is <= 0 or > 8192 ||
            (long)frame.PixelWidth * frame.PixelHeight > 16_777_216) throw new InvalidDataException("图片尺寸过大。");
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        if (frame.PixelWidth >= frame.PixelHeight) bitmap.DecodePixelWidth = Math.Min(frame.PixelWidth, 96);
        else bitmap.DecodePixelHeight = Math.Min(frame.PixelHeight, 96);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    internal static Task<string> ImportAsync(string source, CancellationToken ct) => Task.Run(() =>
    {
        var bitmap = Decode(source);
        var key = "custom-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(NexoPaths.SetupsDirectory);
        var path = Path.Combine(NexoPaths.SetupsDirectory, key + ".png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        ct.ThrowIfCancellationRequested();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        encoder.Save(output);
        return key;
    }, ct);
}
