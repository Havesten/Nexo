using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Net.Http;
using System.Windows.Input;
using Nexo.Core.Content;
using Nexo.Core.Download;
using Nexo.Desktop.ViewModels;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Desktop.Views;

internal partial class PackPreviewPanel : WorkspacePanel
{
    private readonly IDownloadCenterService _downloads;
    private readonly HttpClient _http;
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase) { "mods" };
    private PackTree? _tree;
    private readonly IInstanceContentService _content;
    private ImmutableArray<PackFile> _files = [];
    private PackPreview? _preview;
    private bool _accepted;
    private bool _incomplete;
    private CancellationTokenSource? _filter;
    internal PackPreview? Result => _accepted ? _preview : null;
    internal string? InstanceName => string.IsNullOrWhiteSpace(CustomName.Text) ? null : CustomName.Text.Trim();

    internal PackPreviewPanel(IInstanceContentService content, IDownloadCenterService downloads, HttpClient http,
        string? path, ResourceSearchItem? remote)
        : base("PreviewPack")
    {
        InitializeComponent();
        _content = content;
        _downloads = downloads;
        _http = http;
        Header.Text = remote?.DisplayTitle ?? Path.GetFileName(path);
        Summary.Text = UiText.Get("正在读取整合包…");
        Loaded += async (_, _) => await LoadAsync(path, remote);
        Closed += (_, _) => { if (!_accepted) _preview?.Dispose(); };
    }

    private async Task LoadAsync(string? path, ResourceSearchItem? remote)
    {
        if (Lifetime.IsCancellationRequested) return;
        try
        {
            var progress = new Progress<OperationProgress>(p =>
            {
                if (Lifetime.IsCancellationRequested || _preview is not null) return;
                Progress.IsIndeterminate = p.Ratio is null;
                Progress.Value = p.Ratio ?? 0;
                Summary.Text = UiText.Get("正在读取整合包…") + $" {p.Completed / 1048576d:0.0} MB";
            });
            PackPreview pack;
            using (TrackOperation())
            {
                pack = remote is not null ? await _content.PreviewPackAsync(remote, progress, Lifetime)
                    : await _content.PreviewPackAsync(path!, Lifetime);
                if (Lifetime.IsCancellationRequested) { pack.Dispose(); return; }
                _preview = pack;
            }
            Header.Text = string.IsNullOrWhiteSpace(pack.Version) ? pack.Name : $"{pack.Name} {pack.Version}";
            _files = pack.Files;
            Progress.Visibility = Visibility.Collapsed;
            Install.IsEnabled = true;
            OnlyMods.IsChecked = _files.Any(f => f.IsMod);
            await RefreshFilesAsync();
            if (Lifetime.IsCancellationRequested) return;
            Search.Focus();
            if (remote != null && Resolve.IsVisible) await ResolveAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Lifetime.IsCancellationRequested) return;
            Summary.Text = ex.Message;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RefreshFilesAsync()
    {
        if (_preview is not { } pack) return;
        var files = _files;
        var tree = await Task.Run(() => new PackTree(files, Lifetime), Lifetime);
        if (Lifetime.IsCancellationRequested) return;
        _tree = tree;
        _incomplete = _files.Any(f => f.Unresolved);
        if (OnlyMods.IsChecked == true && !_files.Any(f => f.IsMod)) OnlyMods.IsChecked = false;
        Relations.IsEnabled = _files.Any(f => f.IsMod);
        OnlyMods.IsEnabled = Relations.IsEnabled;
        var available = _downloads is DownloadCenterService center ? await center.InstallFreeSpaceAsync(Lifetime) : null;
        if (Lifetime.IsCancellationRequested) return;
        var estimate = InstallEstimate.ForPack(_files, available);
        var loaders = pack.Loaders.Where(l => l.Type != LoaderType.Vanilla).Select(l => $"{l.Type} {l.Version}");
        Summary.Text = string.Join("　", new[] { pack.Format, $"Minecraft {pack.Game}" }.Concat(loaders)
            .Append(UiText.Text("共 {1} 个文件，含 {0} 个模组", _files.Count(f => f.IsMod), _files.Length)));
        var mark = estimate.Incomplete ? "≥ " : "";
        Summary.Text += "\n" + InstallEstimate.Java(pack.Game, pack.Loaders) + "  " +
            UiText.Text("包内文件下载 {0}，安装 {1}", mark + InstallEstimate.Size(estimate.Transfer), mark + InstallEstimate.Size(estimate.Total)) +
            (available is { } free ? "  " + UiText.Text("可用 {0}", InstallEstimate.Size(free)) : "");
        if (available < estimate.Total)
        {
            Install.IsEnabled = false;
            Summary.Text += "  " + UiText.Get("磁盘空间不足");
        }
        else Install.IsEnabled = true;
        Resolve.Visibility = _files.Any(f => f.CanResolve) ? Visibility.Visible : Visibility.Collapsed;
        Filter(this, new());
    }

    private async void ResolveFiles(object sender, RoutedEventArgs e) => await ResolveAsync();

    private async Task ResolveAsync()
    {
        if (!Resolve.IsEnabled || Lifetime.IsCancellationRequested) return;
        Resolve.IsEnabled = false;
        Progress.IsIndeterminate = true;
        Progress.Visibility = Visibility.Visible;
        try
        {
            var next = await _content.ResolvePackFilesAsync(_files, Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            if (!_files.Equals(next))
            {
                _files = next;
                await RefreshFilesAsync();
            }
            var described = await InstanceContentService.DescribePackFilesAsync(_downloads, next, Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            _files = described;
            await RefreshFilesAsync();
            if (Resolve.IsVisible) Status.Text = UiText.Get("部分项目未识别，仍可安装。");
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!Lifetime.IsCancellationRequested) Status.Text = ex.Message; }
        finally { Resolve.IsEnabled = true; Progress.Visibility = Visibility.Collapsed; }
    }

    private void Filter(object sender, RoutedEventArgs e) => RenderRows();

    private async void RenderRows(string? focus = null)
    {
        if (_tree is not { } tree || Lifetime.IsCancellationRequested) return;
        _filter?.Cancel();
        using var request = _filter = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        var query = Search.Text.Trim();
        var mods = OnlyMods.IsChecked == true;
        var expanded = new HashSet<string>(_expanded, StringComparer.OrdinalIgnoreCase);
        var selected = focus ?? (Rows.SelectedItem as PackTree.Row)?.Path;
        var large = _files.Length > 2000;
        PackTree.Row[] SelectRows() => tree.List(query, mods, expanded, request.Token);
        try
        {
            if (large && query.Length != 0) await Task.Delay(100, request.Token);
            var results = large ? await Task.Run(SelectRows, request.Token) : SelectRows();
            if (request.IsCancellationRequested) return;
            Rows.ItemsSource = results;
            if (selected is not null && results.FirstOrDefault(r => r.Path == selected) is { } previous)
            {
                Rows.SelectedItem = previous;
                if (focus != null) Rows.ScrollIntoView(previous);
            }
            Status.Text = UiText.Text("显示 {0} 项", results.Length) + (_incomplete ? " (" + UiText.Get("部分文件仅显示编号") + ")" : "");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (_filter == request) _filter = null; }
    }

    private void Selected(object sender, RoutedEventArgs e) =>
        Site.Visibility = Rows.SelectedItem is PackTree.Row { Site: not null } ? Visibility.Visible : Visibility.Collapsed;

    private void OpenSite(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not PackTree.Row { Site: { } url }) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Toggle(PackTree.Row folder)
    {
        if (!_expanded.Add(folder.Path)) _expanded.Remove(folder.Path);
        RenderRows(folder.Path);
    }

    private void RowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PackTree.Row { File: null } folder })
        { e.Handled = true; Toggle(folder); }
    }

    private void RowKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Rows.SelectedItem is not PackTree.Row { File: null } folder || e.IsRepeat) return;
        if (e.Key is Key.Enter or Key.Space || e.Key == Key.Left && folder.Expanded || e.Key == Key.Right && !folder.Expanded)
        { e.Handled = true; Toggle(folder); }
    }

    private async void ViewRelations(object sender, RoutedEventArgs e)
    {
        if (!Relations.IsEnabled) return;
        var selected = (Rows.SelectedItem as PackTree.Row)?.Path;
        var files = _files;
        Relations.IsEnabled = false;
        try
        {
            var mods = await Task.Run(() => PackTree.ToMods(files, Lifetime), Lifetime);
            if (Lifetime.IsCancellationRequested || mods.Length == 0) return;
            await new ModGraphPanel(mods, mods.FirstOrDefault(m => m.FilePath == selected)).OpenAsync(this);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { Relations.IsEnabled = _files.Any(f => f.IsMod); }
    }

    private void Dismiss(object sender, RoutedEventArgs e) => Close();

    private void Accept(object sender, RoutedEventArgs e)
    {
        if (_preview is null) return;
        try { if (InstanceName is { } name) VersionProfile.RequireName(name); }
        catch (InvalidDataException) { Status.Text = UiText.Get("请换一个有效的版本名称。"); CustomName.Focus(); return; }
        _accepted = true;
        Complete();
    }
}
