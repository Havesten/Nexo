using System.IO;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Downloads;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nexo.Core.Contracts.Content;
using Nexo.Desktop.ViewModels;
using Point = System.Windows.Point;

namespace Nexo.Desktop.Views;

internal sealed partial class ModGraphPanel : WorkspacePanel
{
    private const int PageSize = 7;
    private ModEntry[] _items;
    private ModEntry? _initial;
    private readonly IInstanceContentService? _content;
    private readonly GameInstance? _target;
    private readonly Func<CancellationToken, Task<ProjectRelations>>? _loadOnline;
    private bool _partial;
    private readonly string[] _incoming = [];
    private ModGraph? _graph;
    private int _page;
    private int _revision;
    private bool _filtering;
    private int _filterRevision;
    internal sealed class Cache(ModEntry[] items)
    {
        internal readonly ModEntry[] Items = items;
        internal (ModGraph Graph, ModMapLayout Layout, string Language)? Previous;
    }
    private readonly Cache? _cache;
    private readonly ListImages? _thumbnails;
    private ModEntry? _shown;
    private string? _missing;
    internal ModEntry? RequestedProject { get; private set; }
    internal string? RequestedDependency { get; private set; }
    private ModEdge[] _left = [], _right = [];

    internal ModGraphPanel(ModEntry[] items, ModEntry? selected, bool canBrowse = false, Cache? cache = null,
        ListImages? thumbnails = null) : base("ModGraph")
    {
        InitializeComponent();
        _items = items;
        _initial = selected;
        _cache = cache;
        _thumbnails = thumbnails;
        Notice.Text = UiText.Get("正在读取模组…");
        Overview.Pick += SelectMapNode;
        Overview.Missing += Missing;
        Browse.Visibility = canBrowse ? Visibility.Visible : Visibility.Collapsed;
        Loaded += Prepare;
        SizeChanged += (_, _) => ArrangeBrowser();
    }

    internal ModGraphPanel(Func<CancellationToken, Task<ProjectRelations>> load) : this([], null, true)
    {
        _loadOnline = load;
        Notice.Text = UiText.Get("正在获取模组关系…");
    }

    internal ModGraphPanel(IInstanceContentService content, GameInstance? target, string[] files)
        : this([], null)
    {
        _content = content;
        _target = target;
        _incoming = files;
        TitleKey = "PreviewMods";
        if (target is null) return;
        ImportPanel.Visibility = Visibility.Visible;
        ImportInfo.Text = UiText.Text("向「{0}」导入 {1} 个模组", target.Name, files.Length);
    }

    private bool _compact;
    private void ArrangeBrowser()
    {
        var compact = ActualWidth < 640;
        if (_compact == compact) return;
        _compact = compact;
        // When the version list is expanded the graph needs the full remaining width.
        Grid.SetRowSpan(Selectors, compact ? 1 : 2);
        Grid.SetColumnSpan(Selectors, compact ? 2 : 1);
        Selectors.Width = compact ? double.NaN : 178;
        Selectors.Margin = compact ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(Query, compact ? Dock.Left : Dock.Top);
        DockPanel.SetDock(Problems, compact ? Dock.Right : Dock.Top);
        Query.Width = compact ? Math.Clamp(ActualWidth * .36, 130, 175) : double.NaN;
        Query.Margin = compact ? new Thickness(0, 0, 8, 0) : new Thickness(0, 0, 0, 8);
        Problems.Margin = compact ? new Thickness(8, 0, 0, 0) : new Thickness(0, 0, 0, 8);
        Problems.VerticalAlignment = VerticalAlignment.Center;
        Picker.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        Mods.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Description.MaxHeight = compact ? 32 : 62;
    }

    private void Dismiss(object sender, RoutedEventArgs e) => Close();

    private void Import(object sender, RoutedEventArgs e)
    {
        var pending = _incoming.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in _items.Where(m => pending.Contains(m.FilePath)))
        {
            var file = new FileInfo(mod.FilePath);
            if (!file.Exists || file.Length != mod.SizeBytes || file.LastWriteTimeUtc != mod.ModifiedUtc)
            {
                ConfirmImport.IsEnabled = false;
                ImportInfo.Text = UiText.Get("文件已变化，请重新导入。");
                return;
            }
        }
        Complete();
    }

    private async void Prepare(object sender, RoutedEventArgs e)
    {
        Loaded -= Prepare;
        try
        {
            if (_content is not null)
            {
                var files = await _content.PreviewModsAsync(_target?.Id, _incoming, Lifetime);
                if (Lifetime.IsCancellationRequested) return;
                var pending = _incoming.ToHashSet(StringComparer.OrdinalIgnoreCase);
                _items = [..files.OrderByDescending(m => pending.Contains(m.FilePath))];
                _initial = _items.FirstOrDefault();
                var issues = _items.Count(m => pending.Contains(m.FilePath) && m.HasConflict);
                if (issues > 0) ImportInfo.Text += " (" + UiText.Text("{0} 项需要检查", issues) + ")";
            }
            var online = _loadOnline == null ? null : await _loadOnline(Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            var language = UiText.Format.Name;
            // A dragged layout belongs to one panel until it closes.
            var cached = _cache?.Previous;
            if (_cache != null) _cache.Previous = null;
            var (items, graph, layout) = cached is { } previous && previous.Language == language
                ? (_items, previous.Graph, previous.Layout)
                : await Task.Run(() =>
                {
                    var (entries, index) = online == null ? (_items, new ModGraph(_items, Lifetime)) : ModGraph.Online(online, Lifetime);
                    return (entries, index, new ModMapLayout(entries, index, Lifetime));
                }, Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            _items = items;
            if (online != null)
            {
                _initial = items[0];
                _partial = online.Partial;
            }
            _graph = graph;
            if (_cache != null) Closed += (_, _) => _cache.Previous = (graph, layout, language);
            Overview.Attach(layout, MapSurface);
            ShowMap.IsChecked = _initial == null && _items.Length > 1;
            SetMapVisibility();
            Filter(_initial);
            if (!string.IsNullOrWhiteSpace(Query.Text)) FilterChanged(Query, e);
            ConfirmImport.IsEnabled = _target != null && _incoming.Length != 0;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }

    private async void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (_filtering || _graph is not { } graph) return;
        var revision = ++_filterRevision;
        var query = Query.Text.Trim();
        var problems = Problems.IsChecked == true;
        if (query.Length == 0) { Filter(Mods?.SelectedItem as ModEntry); return; }
        try
        {
            if (sender == Query && _items.Length >= 150) await Task.Delay(85, Lifetime);
            if (_filterRevision != revision || Lifetime.IsCancellationRequested) return;
            var results = await Task.Run(() => graph.Search(query, problems, Lifetime), Lifetime);
            if (_filterRevision != revision || Lifetime.IsCancellationRequested) return;
            Filter(sender == Query ? null : Mods?.SelectedItem as ModEntry, results: results);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (_filterRevision == revision) Notice.Text = ex.Message; }
    }

    private void Filter(ModEntry? focus, bool clear = false, ModEntry[]? results = null)
    {
        if (_graph == null) return;
        _filtering = true;
        try
        {
            if (clear) { ++_filterRevision; Query.Clear(); Problems.IsChecked = false; }
            var filtered = results ?? (Problems.IsChecked == true ? _items.Where(_graph.HasProblem).ToArray() : _items);
            Mods.ItemsSource = filtered;
            Mods.SelectedItem = filtered.FirstOrDefault(m => ReferenceEquals(m, focus) || StringComparer.OrdinalIgnoreCase.Equals(m.FilePath, focus?.FilePath)) ?? filtered.FirstOrDefault();
            if (Mods.IsVisible && Mods.SelectedItem != null) Mods.ScrollIntoView(Mods.SelectedItem);
        }
        finally { _filtering = false; }
        ShowSelection(center: !clear && Query.Text.Trim().Length != 0 && Mods.Items.Count == 1);
    }

    private void OnSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_filtering) ShowSelection(center: Mods.IsKeyboardFocusWithin);
    }

    private async void ShowSelection(bool center)
    {
        ShowGraph(center);
        var mod = Mods.SelectedItem as ModEntry;
        if (ReferenceEquals(_shown, mod)) return;
        var revision = ++_revision;
        _shown = mod;
        ModIcon.Visibility = Visibility.Collapsed;
        ModIcon.Source = null;
        Requirements.Visibility = Homepage.Visibility = Visibility.Collapsed;
        if (mod == null) return;
        var site = ModWebsite(mod.Homepage);
        if (site is not null)
        {
            Homepage.ToolTip = site.AbsoluteUri;
            Homepage.Visibility = Visibility.Visible;
        }
        Requirements.Text = string.Join("　", new[]
        {
            mod.MinecraftRange is { Length: > 0 } range ? "Minecraft " + range : null,
            mod.License is { Length: > 0 } license ? UiText.Text("许可 {0}", license) : null
        }.OfType<string>());
        if (Requirements.Text.Length > 0) Requirements.Visibility = Visibility.Visible;
        Heading.Text = $"{mod.DisplayName}   {mod.Version}";
        Metadata.Text = string.Join("　", new[]{ _incoming.Contains(mod.FilePath, StringComparer.OrdinalIgnoreCase) ? UiText.Get("待导入") : null,
            mod.Id, mod.Loader, mod.Authors, mod.FileName,
            mod.IsEnabled ? null : UiText.Get("已禁用"), mod.ClientOnly ? UiText.Get("仅客户端") : null }.Where(s => !string.IsNullOrWhiteSpace(s)));
        Description.Text = string.Join(" ", new[] { mod.ConflictReason, mod.Description }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (mod.IconEntry == null) return;
        if (_thumbnails != null && _thumbnails.TryGetModIcon(mod, out var cached))
        {
            if (cached != null) { ModIcon.Source = cached; ModIcon.Visibility = Visibility.Visible; }
            return;
        }
        try
        {
            await Task.Delay(70, Lifetime);
            if (revision != _revision) return;
            var image = await Task.Run(() => LaunchModularView.ReadModIcon(mod), Lifetime);
            if (image != null && !Lifetime.IsCancellationRequested && revision == _revision)
            {
                _thumbnails?.RememberModIcon(mod, image);
                ModIcon.Source = image;
                ModIcon.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
    }

    private static Uri? ModWebsite(string? address) =>
        address is { Length: > 0 and <= 2048 } && !address.Any(char.IsControl) &&
        Uri.TryCreate(address.Trim(), UriKind.Absolute, out var url) &&
        url is { Scheme: "https", IsLoopback: false, UserInfo.Length: 0 } ? url : null;

    private void OpenHomepage(object sender, RoutedEventArgs e)
    {
        if (ModWebsite(_shown?.Homepage) is not { } site) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(site.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Notice.Text = UiText.Get(ex.Message); }
    }

    private void OptionsChanged(object sender, RoutedEventArgs e) => ShowGraph();

    private void MapMode(object sender, RoutedEventArgs e)
    {
        SetMapVisibility();
        ShowGraph();
    }

    private void SetMapVisibility()
    {
        bool map = ShowMap.IsChecked == true;
        MapSurface.Visibility = MapActions.Visibility = map ? Visibility.Visible : Visibility.Collapsed;
        Surface.Visibility = map ? Visibility.Collapsed : Visibility.Visible;
        if (map) PageActions.Visibility = Visibility.Collapsed;
    }

    private void LockChanged(object sender, RoutedEventArgs e) => Overview.Locked = LockMap.IsChecked == true;

    private void Rearrange(object sender, RoutedEventArgs e) => Overview.Reset();

    private void SelectMapNode(ModEntry mod, bool detail)
    {
        if (!Mods.Items.Contains(mod)) Filter(mod, clear: true);
        else
        {
            if (!ReferenceEquals(mod, Mods.SelectedItem)) Mods.SelectedItem = mod;
            else ResetBrowse();
            Mods.ScrollIntoView(mod);
        }
        if (!detail || ShowMap.IsChecked != true) return;
        ShowMap.IsChecked = false;
        MapMode(this, new());
    }

    private void ResetBrowse()
    {
        _missing = null;
        var selected = Mods.SelectedItem as ModEntry;
        Browse.IsEnabled = selected != null && (_loadOnline == null || !ReferenceEquals(selected, _initial));
        Browse.SetResourceReference(ContentControl.ContentProperty, selected?.ProjectSource == "MC 百科" ? "Ui.MCWiki" : "Ui.GraphBrowse");
    }

    private void Missing(string name)
    {
        _missing = name;
        Browse.IsEnabled = true;
        Browse.SetResourceReference(ContentControl.ContentProperty, "Ui.GetDependencies");
        Notice.Text = UiText.Text("缺少前置：{0}", name);
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        if (!Browse.IsVisible) return;
        RequestedDependency = _missing;
        RequestedProject = _missing == null ? Mods.SelectedItem as ModEntry : null;
        Close();
    }

    private void ShowGraph(bool center = false)
    {
        ResetBrowse();
        bool map = ShowMap.IsChecked == true;
        if (map)
        {
            Overview.Select(Mods.SelectedItem as ModEntry, Optional.IsChecked == true, Problems.IsChecked == true,
                Query.Text.Trim(), center, Mods.ItemsSource as IEnumerable<ModEntry> ?? []);
            Notice.Text = Summary(UiText.Text("{0} 个节点，分为 {1} 组。双击查看依赖，滚轮缩放。", Overview.NodeCount, Overview.GroupCount));
        }
        _page = 0;
        if (_graph == null || Mods.SelectedItem is not ModEntry mod)
        {
            Heading.Text = UiText.Get("没有匹配的模组");
            Metadata.Text = Description.Text = Page.Text = Notice.Text = "";
            ModIcon.Visibility = Visibility.Collapsed;
            Diagram.Children.Clear();
            PageActions.Visibility = Visibility.Collapsed;
            Prev.IsEnabled = Next.IsEnabled = false;
            return;
        }
        if (map) return;
        _left = _graph.Edges(mod, true, Optional.IsChecked == true, Problems.IsChecked == true);
        _right = _graph.Edges(mod, false, Optional.IsChecked == true, Problems.IsChecked == true);
        Draw();
    }

    private void ChangePage(object sender, RoutedEventArgs e)
    {
        _page += sender == Next ? 1 : -1;
        Draw();
    }

    private void Fit(object sender, RoutedEventArgs e) => (ShowMap.IsChecked == true ? MapSurface : Surface).Fit();

    private void ZoomStep(object sender, RoutedEventArgs e)
    {
        var surface = ShowMap.IsChecked == true ? MapSurface : Surface;
        surface.Zoom(surface.Scale * (sender == ZoomIn ? 1.25 : .8));
    }

    private string Summary(string text) => _partial ? UiText.Get("结果可能不完整。") + " " + text : text;

    private void Draw()
    {
        if (Mods.SelectedItem is not ModEntry mod) return;
        int pages = Math.Max(1, (Math.Max(_left.Length, _right.Length) + PageSize - 1) / PageSize);
        _page = Math.Clamp(_page, 0, pages - 1);
        PageActions.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        Page.Text = $"{_page + 1} / {pages}";
        Prev.IsEnabled = _page > 0;
        Next.IsEnabled = _page + 1 < pages;
        var left = _left.Skip(_page * PageSize).Take(PageSize).ToArray();
        var right = _right.Skip(_page * PageSize).Take(PageSize).ToArray();
        int rows = Math.Max(1, Math.Max(left.Length, right.Length));
        Diagram.Children.Clear();
        Diagram.Height = rows * 66 + 16;
        const double spacing = 50;
        var origin = left.Length > 0 ? NodeWidth + spacing : 0;
        var last = origin + NodeWidth + spacing;
        Diagram.Width = (right.Length > 0 ? last : origin) + NodeWidth;
        var center = Diagram.Height / 2;
        DrawSide(left, true);
        DrawSide(right, false);
        DrawNode(mod.DisplayName, mod.Id, "Accent", null, origin, center);
        Notice.Text = Summary(_left.Length + _right.Length == 0 ? UiText.Get("没有符合条件的关系。") :
            UiText.Text("{0} 个模组依赖此项，依赖与冲突共 {1} 项。单击节点查看详情，滚轮缩放。", _left.Length, _right.Length));

        void DrawSide(ModEdge[] side, bool incoming)
        {
            for (int i = 0; i < side.Length; ++i)
            {
                var edge = side[i];
                var y = center + (i - (side.Length - 1) / 2d) * 66;
                var start = incoming ? new Point(NodeWidth, y) : new Point(origin + NodeWidth, center);
                var end = incoming ? new Point(origin, center) : new Point(last, y);
                var line = new StreamGeometry();
                using (var ctx = line.Open())
                {
                    ctx.BeginFigure(start, false, false);
                    ctx.BezierTo(new Point(start.X + spacing / 2, start.Y), new Point(end.X - spacing / 2, end.Y), end, true, true);
                    ctx.BeginFigure(new Point(end.X - 7, end.Y - 4), false, false);
                    ctx.LineTo(end, true, false);
                    ctx.LineTo(new Point(end.X - 7, end.Y + 4), true, false);
                }
                line.Freeze();
                var path = new System.Windows.Shapes.Path { Data = line, StrokeThickness = 1.8, IsHitTestVisible = false };
                path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Nexo" + edge.Color + "Brush");
                if (edge.Optional) path.StrokeDashArray = [3, 3];
                Diagram.Children.Add(path);
                DrawNode(edge.Label, edge.Description, edge.Color, edge, incoming ? 0 : last, y);
            }
        }
    }

    private const double NodeWidth = 174;
    private void DrawNode(string caption, string detail, string accent, ModEdge? edge, double x, double y)
    {
        var title = new TextBlock { Text = caption, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold };
        var sub = new TextBlock { Text = detail, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11.5 };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "Nexo" + accent + "Brush");
        var box = new Border
        {
            Width = NodeWidth, Height = 54, CornerRadius = new(8), Padding = new(10, 6, 10, 6), BorderThickness = new(1.5),
            ToolTip = caption + "\n" + detail, Child = new StackPanel { Children = { title, sub } }
        };
        box.SetResourceReference(Border.BackgroundProperty, edge == null ? "NexoAccentSoftBrush" : "NexoWindowBgBrush");
        box.SetResourceReference(Border.BorderBrushProperty, "Nexo" + accent + "Brush");
        if (edge != null)
        {
            box.Cursor = System.Windows.Input.Cursors.Hand;
            box.MouseLeftButtonUp += (_, _) =>
            {
                if (edge.Target != null) SelectMapNode(edge.Target, false);
                else if (edge.MissingId != null) Missing(edge.Label);
                else { ResetBrowse(); Notice.Text = detail; }
            };
        }
        Canvas.SetLeft(box, x);
        Canvas.SetTop(box, y - 27);
        Diagram.Children.Add(box);
    }
}
