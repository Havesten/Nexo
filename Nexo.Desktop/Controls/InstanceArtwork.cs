using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;
using Image = System.Windows.Controls.Image;

namespace Nexo.Desktop.Controls;

/// <summary>Share frozen built-in icons. Decode player-supplied art off the UI thread without locking the file.</summary>
public static class InstanceArtwork
{
    internal static readonly string[] Icons = ["CobbleStone", "CommandBlock", "GoldBlock", "Grass", "GrassPath",
        "Anvil", "RedstoneBlock", "RedstoneLampOn", "RedstoneLampOff", "Egg",
        "Fabric", "Quilt", "NeoForge", "Cleanroom", "LabyMod"];

    private static readonly Dictionary<string, DrawingImage> BuiltIn = new(StringComparer.OrdinalIgnoreCase);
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
        return item.ProfileError is not null ? "RedstoneBlock" : "Grass";
    }

    private static string? CustomFile(GameInstance item) => item.Icon switch
    {
        "legacy" => Path.Combine(item.Directory, "PCL", "Logo.png"),
        "pack" => Path.Combine(item.Directory, "icon.png"),
        { } key when key.StartsWith("custom-", StringComparison.Ordinal) && Guid.TryParseExact(key[7..], "N", out _)
            => Path.Combine(NexoPaths.SetupsDirectory, key + ".png"),
        _ => null
    };

    internal static DrawingImage BuiltInIcon(string key)
    {
        if (BuiltIn.TryGetValue(key, out var icon)) return icon;
        // All coordinates share a 32-unit square. Preserve saved icon IDs across upgrades.
        var (background, foreground, path) = key switch
        {
            "CobbleStone" => (0x354656, 0xAFCDDC, "M8,10 L16,7 24,10 24,22 16,25 8,22 Z M8,10 L16,14 24,10 M16,14 L16,25"),
            "CommandBlock" => (0x543768, 0xF1CBFF, "M8,12 L12,16 8,20 M15,20 L24,20 M17,10 L22,10"),
            "GoldBlock" => (0x594017, 0xFFE29B, "M16,6 L18.5,13.5 26,16 18.5,18.5 16,26 13.5,18.5 6,16 13.5,13.5 Z"),
            "GrassPath" => (0x3F4F2C, 0xDCEC9A, "M8,24 L13,17 19,17 24,8 M12,24 L16,20 M20,14 L24,14"),
            "Anvil" => (0x51363E, 0xFFC2C2, "M8,10 L24,10 20,15 17,15 17,21 21,24 11,24 15,21 15,15 11,15 Z"),
            "RedstoneBlock" => (0x632B39, 0xFFB4BA, "M16,7 L25,23 7,23 Z M16,13 L16,17 M16,20 L16,20.5"),
            "RedstoneLampOn" => (0x65421E, 0xFFE3AA, "M16,12 A4,4 0 1 1 15.99,12 Z M16,6 L16,8 M16,24 L16,26 M6,16 L8,16 M24,16 L26,16 M9,9 L10,10 M22,22 L23,23 M9,23 L10,22 M22,10 L23,9"),
            "RedstoneLampOff" => (0x3F4148, 0xC6B5AF, "M12,10 L20,10 23,14 20,20 12,20 9,14 Z M13,24 L19,24"),
            "Egg" => (0x514362, 0xF0D2F7, "M16,7 C19,7 24,14 24,19 A8,6 0 1 1 8,19 C8,14 13,7 16,7 Z M12,18 L15,16 18,19 21,17"),
            "Fabric" => (0x514531, 0xFBE3B3, "M8,10 L24,10 24,22 8,22 Z M8,16 L24,16 M13,10 L13,22 M19,10 L19,22"),
            "Quilt" => (0x583353, 0xFFC8EB, "M16,7 L25,16 16,25 7,16 Z M16,13 L19,16 16,19 13,16 Z"),
            "NeoForge" => (0x663D25, 0xFFD0A4, "M16,7 L23,11 23,21 16,25 9,21 9,11 Z M13,20 L13,12 19,20 19,12"),
            "Cleanroom" => (0x263F58, 0xACDBFF, "M16,7 L23,11 23,18 C23,21 20,24 16,25 C12,24 9,21 9,18 L9,11 Z M13,16 L15,18 19,14"),
            "LabyMod" => (0x313D72, 0xC9D4FF, "M22,10 L10,10 10,22 22,22 22,15 15,15 15,18 18,18"),
            _ => (0x284F46, 0xAAF1CF, "M8,20 L13,13 17,17 21,11 25,20 Z M10,24 L23,24 M10,9 L10,10")
        };
        var canvas = new DrawingGroup();
        using (var draw = canvas.Open())
        {
            draw.DrawRoundedRectangle(Brush(background), null, new Rect(0, 0, 32, 32), 7, 7);
            if (key.Equals("Grass", StringComparison.OrdinalIgnoreCase))
            {
                DrawGrassBlock(draw);
            }
            else
            {
                var line = new Pen(Brush(foreground), 1.65)
                {
                    StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
                };
                draw.DrawGeometry(null, line, Geometry.Parse(path));
            }
        }
        icon = new DrawingImage(canvas);
        icon.Freeze();
        BuiltIn.Add(key, icon);
        return icon;
    }

    private static void DrawGrassBlock(DrawingContext draw)
    {
        draw.DrawGeometry(Brush(0x9B633C), null, Geometry.Parse("M4,10 L16,16 16,29 4,23 Z"));
        draw.DrawGeometry(Brush(0x73472D), null, Geometry.Parse("M16,16 L28,10 28,23 16,29 Z"));
        draw.DrawGeometry(Brush(0x4F8D34), null, Geometry.Parse("M4,10 L16,16 16,21 12,19 12,21 8,19 8,16 4,14 Z"));
        draw.DrawGeometry(Brush(0x346628), null, Geometry.Parse("M16,16 L28,10 28,15 24,17 24,15 20,17 20,19 16,21 Z"));
        draw.DrawGeometry(Brush(0x81B94A), null, Geometry.Parse("M4,10 L16,4 28,10 16,16 Z"));
        draw.DrawGeometry(Brush(0xA2CF64), null, Geometry.Parse("M9,9 L13,7 17,9 13,11 Z M17,12 L21,10 23,11 19,13 Z"));
        draw.DrawGeometry(Brush(0xBB8353), null, Geometry.Parse("M6,19 L9,20.5 9,22.5 6,21 Z M11,23 L14,24.5 14,26.5 11,25 Z"));
        draw.DrawGeometry(Brush(0x925C3B), null, Geometry.Parse("M18,24 L21,22.5 21,24.5 18,26 Z M23,20 L26,18.5 26,20.5 23,22 Z"));
    }

    private static SolidColorBrush Brush(int rgb) =>
        new(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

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
