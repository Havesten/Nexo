using System.Collections.Immutable;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media.Imaging;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Nexo.Desktop.Controls;

namespace Nexo.Desktop.Views;

internal partial class ScreenshotPanel
{
    private readonly Func<CancellationToken, Task<ImmutableArray<ProjectPicture>>>? _gallery;
    private readonly HttpClient? _http;
    private ProjectPicture[] _photos = [];
    private bool Remote => _gallery != null;
    private int Total => Remote ? _photos.Length : _files.Length;
    private CancellationTokenSource? _currentDownload;

    internal ScreenshotPanel(string caption, HttpClient http,
        Func<CancellationToken, Task<ImmutableArray<ProjectPicture>>> gallery) : this(new ListImages())
    {
        _gallery = gallery;
        Files.SetResourceReference(TagProperty, "WebNote");
        _http = http;
        _images.WebThumbnail = item => DownloadPictureAsync(http, item.Preview, true, Lifetime);
        Caption.Text = caption;
        Trash.Visibility = Folder.Visibility = SaveImage.Visibility = Visibility.Collapsed;
        Original.Visibility = Visibility.Visible;
        ShowFiles.IsEnabled = Original.IsEnabled = false;
        Status.Text = UiText.Get("正在读取截图…");
    }

    private async Task LoadGalleryAsync()
    {
        if (_refreshing || _gallery == null) return;
        _refreshing = true;
        try
        {
            Status.Text = UiText.Get("正在读取截图…");
            _photos = [.. await _gallery(Lifetime)];
            if (Lifetime.IsCancellationRequested) return;
            if (_photos.Length == 0) { Status.Text = UiText.Get("该项目暂无截图。"); return; }
            ShowFiles.IsEnabled = Original.IsEnabled = true;
            Prev.IsEnabled = Next.IsEnabled = _photos.Length > 1;
            AdaptSidebar();
            _refreshing = false;
            await ChangeAsync(0);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception) { Status.Text = UiText.Get("截图加载失败，按 F5 重试。"); }
        finally { _refreshing = false; }
    }

    internal static async Task<BitmapSource> DownloadPictureAsync(HttpClient http, Uri url, bool small, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ProjectPicture.IsAllowed(url)) throw new InvalidDataException("无效的图片地址。");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(SettingsAwareHttpMessageHandler.NoRedirect, true);
        request.Options.Set(DownloadNetworkPolicy.DirectAddress, true);
        request.Headers.UserAgent.ParseAdd(global::Nexo.Core.LauncherRelease.UserAgent);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(small ? 10 : 24));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri is { } final && !ProjectPicture.IsAllowed(final))
            throw new InvalidDataException("无效的图片地址。");
        var limit = (small ? 6 : 24) * 1024 * 1024;
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("图片过大。");
        await response.Content.LoadIntoBufferAsync(limit, timeout.Token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            // Validate image signatures before handing a remote stream to Windows image codecs.
            Span<byte> header = stackalloc byte[12];
            stream.ReadExactly(header);
            if (!(header.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                header[0] == 255 && header[1] == 216 && header[2] == 255 ||
                header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8) ||
                header.StartsWith("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8)))
                throw new InvalidDataException("无法读取图片。");
            stream.Position = 0;
            return LocalImage.Decode(stream, small ? 160 : 16384, small ? 96 : 16384, 48_000_000);
        }, timeout.Token).ConfigureAwait(false);
    }
}
