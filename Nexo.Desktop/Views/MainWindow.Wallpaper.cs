using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Nexo.Desktop.Views;

public sealed partial class MainWindow
{
    private MediaElement? _wallpaperVideo;
    private bool _playingVideo;
    private int _wallpaperBrushMode = -1;

    private static int EffectiveWallpaperMode(BitmapSource image, int requested, double width, double height) =>
        requested == 0 ? image.Width < width / 2 && image.Height < height / 2 ? 4 : 2 : requested;

    internal static ImageBrush CreateWallpaperBrush(BitmapSource image, int requested, double width, double height)
    {
        var mode = EffectiveWallpaperMode(image, requested, width, height);
        var brush = new ImageBrush(image) { Stretch = mode switch { 2 => Stretch.UniformToFill, 3 => Stretch.Fill, _ => Stretch.None } };
        if (mode == 4)
        {
            brush.TileMode = TileMode.Tile;
            brush.ViewportUnits = BrushMappingMode.Absolute;
            brush.Viewport = new Rect(0, 0, image.Width, image.Height);
        }
        else if (mode is >= 5 and <= 8)
        {
            brush.AlignmentX = mode is 5 or 7 ? AlignmentX.Left : AlignmentX.Right;
            brush.AlignmentY = mode is 5 or 6 ? AlignmentY.Top : AlignmentY.Bottom;
        }
        brush.Freeze();
        return brush;
    }

    private void RefreshWallpaperBrush()
    {
        var image = _vm?.CustomBackgroundBitmap;
        if (image is null)
        {
            WallpaperLayer.Background = null;
            return;
        }
        var mode = EffectiveWallpaperMode(image, _vm!.BackgroundMode, WallpaperLayer.ActualWidth, WallpaperLayer.ActualHeight);
        if (_wallpaperBrushMode == mode && WallpaperLayer.Background is ImageBrush existing &&
            ReferenceEquals(existing.ImageSource, image)) return;
        _wallpaperBrushMode = mode;
        WallpaperLayer.Background = CreateWallpaperBrush(image, mode, WallpaperLayer.ActualWidth, WallpaperLayer.ActualHeight);
    }

    private void RefreshWallpaperEffect()
    {
        var radius = _vm?.BackgroundBlur ?? 0;
        if (radius == 0 || _vm?.HasCustomBackground != true || _vm.LowLoadMode || _vm.IsGameRunning)
        {
            WallpaperLayer.Effect = null;
            WallpaperLayer.Margin = default;
            return;
        }
        if (WallpaperLayer.Effect is BlurEffect current && current.Radius == radius) return;
        var effect = new BlurEffect { Radius = radius, RenderingBias = RenderingBias.Performance };
        effect.Freeze();
        WallpaperLayer.Effect = effect;
        WallpaperLayer.Margin = new Thickness(-radius / 1.8);
    }

    private void RefreshWallpaper()
    {
        RefreshWallpaperBrush();
        RefreshWallpaperEffect();
        var source = _vm?.LowLoadMode == true ? null : _vm?.BackgroundVideo;
        if (source == _wallpaperVideo?.Source) return;
        CloseWallpaperVideo();
        if (source is null) return;
        var video = new MediaElement
        {
            LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
            IsMuted = true, Stretch = Stretch.UniformToFill, IsHitTestVisible = false
        };
        video.MediaEnded += OnWallpaperEnded;
        video.MediaFailed += OnWallpaperFailed;
        _wallpaperVideo = video;
        WallpaperLayer.Child = video;
        video.Source = source;
        UpdateVideoPlayback();
    }

    private void OnWallpaperEnded(object? sender, RoutedEventArgs e)
    {
        if (_wallpaperVideo is not { } video || sender != video) return;
        video.Position = TimeSpan.Zero;
        if (_playingVideo) video.Play();
    }

    private void OnWallpaperFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        if (sender != _wallpaperVideo) return;
        CloseWallpaperVideo();
        if (_vm is null) return;
        _vm.BackgroundVideo = null;
        _vm.ShowToast(UiText.Get("无法播放背景视频，请检查文件或更换格式。"), true);
    }

    internal static bool ShouldPlayBackground(bool visible, bool minimized, bool gaming, bool autoPause) =>
        visible && !minimized && (!gaming || !autoPause);

    private void UpdateVideoPlayback()
    {
        if (_wallpaperVideo is not { } video || _vm is null) return;
        var play = ShouldPlayBackground(IsVisible, WindowState == WindowState.Minimized, _vm.IsGameRunning, _vm.PauseVideoInGame);
        if (play == _playingVideo) return;
        _playingVideo = play;
        if (play) video.Play();
        else video.Pause();
    }

    private void CloseWallpaperVideo()
    {
        if (_wallpaperVideo is not { } video) return;
        _wallpaperVideo = null;
        _playingVideo = false;
        video.MediaEnded -= OnWallpaperEnded;
        video.MediaFailed -= OnWallpaperFailed;
        video.Close();
        WallpaperLayer.Child = null;
    }
}
