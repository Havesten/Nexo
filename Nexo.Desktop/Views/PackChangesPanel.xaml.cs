using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using static Nexo.Core.Content.PackRecognition;

namespace Nexo.Desktop.Views;

internal sealed partial class PackChangesPanel : WorkspacePanel
{
    internal sealed class Row(PackChange item, PackChanges set)
    {
        public PackChange Item => item;
        public bool Previewable => InstanceContentService.CanPreviewConfig(set, item);
        public bool VersionConflict => item.Modified && !item.Disabled && item.Previous is { } previous &&
            previous.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) && InstanceContentService.IsModFile(previous) &&
            previous.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
        public bool KeepFile => item.CanKeep && !VersionConflict;
        public int Choice { get; set; } = item.CanKeep ? 0 : 1;
        public bool Keep { get => Choice == 0; set => Choice = value ? 0 : 1; }
        public string Note => UiText.Get(item.Extra ? "本地新增" : item.Modified ? "已修改" : item.Disabled ? "已禁用" : "");
        public string Action => UiText.Get(item.Kind switch
        {
            PackChangeKind.Add => "添加", PackChangeKind.Update => "更新", _ => "删除"
        });
    }

    private readonly GameInstance _game;
    private readonly IInstanceContentService _content;
    private readonly IDownloadCenterService _downloads;
    private readonly ReleaseCache _releases;
    private readonly Func<bool> _canWrite;
    private CancellationTokenSource? _work;
    private PackChanges? _changes;
    private PackOrigin? _origin;
    private Hint? _hint;
    private string _initialQuery = "";
    private Row[] _rows = [];
    private bool _committed;

    internal PackChangesPanel(GameInstance game, IInstanceContentService content, IDownloadCenterService downloads, Func<bool> canWrite)
        : base("PackManage")
    {
        _game = game;
        _content = content;
        _downloads = downloads;
        _releases = new(downloads);
        _canWrite = canWrite;
        InitializeComponent();
        Header.Text = string.Join(" ", new[] { game.Name, game.ModpackVersion, $"（Minecraft {game.GameVersion}）" }.Where(s => !string.IsNullOrEmpty(s)));
        Query.Text = game.Modpack?.Title ?? CleanName(game.Name);
        Summary.Text = UiText.Get("存档、截图和个人设置不变。");
        UpdateButtons();
        Loaded += async (_, _) => await Work(async (_, ct) =>
        {
            _origin = await _content.GetPackOriginAsync(_game.Id, ct);
            _hint = await LocalHintAsync(_game, ct);
            Query.Text = _initialQuery = _origin?.Name is { Length: > 0 } title ? title : game.Modpack?.Title ?? _hint.Name;
            if (game.Modpack is not { } link) return;
            var item = await _downloads.GetProjectAsync(new(link.Source, "modpack", link.Id), ct);
            if (item is not { Loader: "modpack" }) throw new IOException(UiText.Get("未找到此整合包。"));
            Projects.ItemsSource = new Project[] { new(item) };
            Projects.SelectedIndex = 0;
            await LoadReleases(ct);
        });
        Closed += (_, _) => _changes?.Dispose();
    }

    private async Task Work(Func<IProgress<OperationProgress>, CancellationToken, Task> run)
    {
        if (_work is not null || Lifetime.IsCancellationRequested) return;
        using var operation = TrackOperation();
        using var active = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _work = active;
        Progress.IsIndeterminate = true;
        Notice.Text = "";
        UpdateButtons();
        try
        {
            var progress = new Progress<OperationProgress>(p =>
            {
                if (_work != active) return;
                Progress.IsIndeterminate = p.Ratio is null;
                Progress.Value = p.Ratio ?? 0;
                Notice.Text = p.Message ?? p.Stage;
            });
            await run(progress, active.Token);
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested) { Notice.Text = UiText.Get("已取消"); }
        catch (Exception ex) { Notice.Text = ex.Message; }
        finally { _work = null; UpdateButtons(); }
        if (_committed && !Lifetime.IsCancellationRequested) Complete();
    }

    private void UpdateButtons()
    {
        var ready = _work is null;
        Selectors.IsEnabled = Rows.IsEnabled = Filters.IsEnabled = ready;
        Stop.Content = UiText.Get(ready ? "关闭" : "取消");
        Progress.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        Compare.IsEnabled = ready && Versions.SelectedItem is Release;
        Restore.IsEnabled = ready && _origin is not null;
        Restore.ToolTip = _origin == null ? UiText.Get("请先识别并关联已安装的整合包版本。") :
            UiText.Get(_game.Modpack == null ? "选择安装时使用的原始整合包。" : "还原当前版本");
        Apply.IsEnabled = ready && _changes is { LinkOnly: false };
        Apply.Visibility = _changes is { LinkOnly: true } ? Visibility.Collapsed : Visibility.Visible;
        Link.Visibility = _changes is { Restore: false, Project: not null, Matched: > 0 } set && set.Game == _game.GameVersion
            ? Visibility.Visible : Visibility.Collapsed;
        Link.IsEnabled = ready;
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (Rows.HasItems) return;
        var key = _work != null ? "Loading" : _rows.Length != 0 ? "PackFilterEmpty" :
            _changes is { LinkOnly: true } ? "PackLinkHint" : _changes != null ? "PackFilesSame" : Projects.HasItems ? "PackPickCompare" : "PackVersionHint";
        EmptyHint.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "Ui." + key);
    }

    private void Dismiss(object sender, RoutedEventArgs e)
    {
        if (_work == null) Close();
        else _work.Cancel();
    }

    private void ResetPlan()
    {
        ClosePreview();
        _changes?.Dispose();
        _changes = null;
        _rows = [];
        Rows.ItemsSource = null;
        Filters.Visibility = Visibility.Collapsed;
        Summary.Text = UiText.Get("存档、截图和个人设置不变。");
        UpdateButtons();
    }

    private async Task LoadReleases(CancellationToken ct)
    {
        Versions.ItemsSource = null;
        if (Projects.SelectedItem is not Project project) return;
        var choices = await _releases.GetAsync(project, ct);
        if (choices.Length == 0) throw new IOException(UiText.Get("未找到此整合包。"));
        Versions.ItemsSource = choices;
        var assigned = _game.Modpack;
        var installed = assigned?.Source == project.Item.Source && assigned.Id == project.Item.Id
            ? choices.FirstOrDefault(x => Matches(x, _origin, _game.ModpackVersion)) : null;
        var preferred = project.Preferred(choices, _game);
        Versions.SelectedItem = preferred;
        if (preferred == null)
        {
            Notice.Text = UiText.Get(project.RequestedRelease != null ? "链接中的版本不可用，请手动选择。" : "未找到兼容版本。");
            return;
        }
        if (installed == null)
            Notice.Text = assigned != null && _origin?.FileId == null
                ? UiText.Get("请先识别并关联已安装的整合包版本。") : "";
        else
            Notice.Text = UiText.Text(preferred == installed ? "已安装 {0}" : "已安装 {0}，可切换至 {1}。",
                installed.File.DisplayName, preferred.File.DisplayName);
    }

    private void SearchKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Search(sender, e);
    }

    private async void Search(object sender, RoutedEventArgs e) => await Find(false);
    private async void Identify(object sender, RoutedEventArgs e) => await Find(true);

    private Task Find(bool identify) => Work(async (progress, ct) =>
    {
        ResetPlan();
        Versions.ItemsSource = Projects.ItemsSource = null;
        var query = Query.Text.Trim();
        var hint = identify && query.Equals(_initialQuery, StringComparison.OrdinalIgnoreCase) ? _hint : null;
        var projects = await ProjectsAsync(_downloads, query, identify ? _game.GameVersion : null, ct,
            hint == null ? null : _game.Modpack ?? hint.Project, hint == null ? null : _origin);
        if (projects.Length == 0) throw new IOException(UiText.Get("未找到此整合包。"));
        Projects.ItemsSource = projects;
        Projects.SelectedIndex = 0;
        if (identify && await IdentifyAsync(_content, _downloads, _game, projects, _origin, progress, ct, hint, _releases) is { } match)
        {
            Projects.SelectedItem = match.Project;
            Versions.ItemsSource = match.Choices;
            Versions.SelectedItem = match.Selected;
            Present(match.Changes);
            Notice.Text = UiText.Get(match.Exact ? "已核对整合包来源。" : "已按本地文件匹配，请核对项目和版本。");
            return;
        }
        await LoadReleases(ct);
        if (identify && Versions.SelectedItem != null) Notice.Text = UiText.Get("未匹配到已安装的文件，请手动选择版本。");
    });

    private async void ProjectChanged(object sender, RoutedEventArgs e)
    {
        if (_work != null) return;
        ResetPlan();
        await Work((_, ct) => LoadReleases(ct));
    }

    private void VersionChanged(object sender, RoutedEventArgs e)
    {
        if (_work is null) { ResetPlan(); Notice.Text = ""; }
    }

    private async void CompareFiles(object sender, RoutedEventArgs e)
    {
        if (Projects.SelectedItem is Project item && Versions.SelectedItem is Release version)
            await Prepare(version.Select(item), null, false);
    }

    private async void PickArchive(object sender, RoutedEventArgs e) => await PickLocal(false);

    private async Task PickLocal(bool restore)
    {
        var dialog = new LauncherPicker(PickerMode.Open) { Filter = "Modrinth / CurseForge|*.mrpack;*.zip" };
        if (await dialog.ShowAsync(this) != true) return;
        await Prepare(null, dialog.FileName, restore);
    }

    private async void RestoreCurrent(object sender, RoutedEventArgs e)
    {
        if (_origin is null) return;
        if (_game.Modpack is not { } assigned) { await PickLocal(true); return; }
        await Work(async (progress, ct) =>
        {
            ResetPlan();
            var item = await _downloads.GetProjectAsync(new(assigned.Source, "modpack", assigned.Id), ct);
            if (item is not { Loader: "modpack" }) throw new IOException(UiText.Get("未找到此整合包。"));
            var project = new Project(item);
            var choices = await _releases.GetAsync(project, ct);
            var version = choices.FirstOrDefault(x => Matches(x, _origin, _game.ModpackVersion))
                ?? throw new IOException(UiText.Get("找不到已安装的发行版本，请重新识别。"));
            Projects.ItemsSource = new[] { project };
            Projects.SelectedItem = project;
            Versions.ItemsSource = choices;
            Versions.SelectedItem = version;
            using var preview = await _content.PreviewPackAsync(version.Select(project), progress, ct);
            Present(await _content.ComparePackAsync(_game.Id, preview, true, progress, ct));
        });
    }

    private Task Prepare(ResourceSearchItem? remote, string? path, bool restore) => Work(async (progress, ct) =>
    {
        ResetPlan();
        if (remote is null) Versions.SelectedIndex = -1;
        using var preview = remote is not null ? await _content.PreviewPackAsync(remote, progress, ct) :
            await _content.PreviewPackAsync(path!, ct);
        Present(await _content.ComparePackAsync(_game.Id, preview, restore, progress, ct));
    });

    private void Present(PackChanges changes)
    {
        _changes = changes;
        _rows = changes.Items.Select(i => new Row(i, changes)).ToArray();
        Keep.IsChecked = true;
        Edits.IsChecked = false;
        Keep.IsEnabled = Edits.IsEnabled = changes.Items.Any(i => i.CanKeep);
        PathQuery.Clear();
        Filters.Visibility = _rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var title = changes.Restore ? UiText.Get("还原当前版本") : changes.Origin.Name;
        Summary.Text = string.Join(" ", new[] { title, changes.Origin.Version, $"（Minecraft {changes.Game}）" }
            .Concat(changes.Loaders.Where(l => l.Type != LoaderType.Vanilla).Select(l => $"{l.Type} {l.Version}"))
            .Where(s => !string.IsNullOrEmpty(s))) + "\n" +
            UiText.Text("新增 {0}，更新 {1}，删除 {2}，匹配 {3}/{4}", changes.Items.Count(i => i.Kind == PackChangeKind.Add),
                changes.Items.Count(i => i.Kind == PackChangeKind.Update), changes.Items.Count(i => i.Kind == PackChangeKind.Remove),
                changes.Matched, changes.Targets.Count);
        if (changes.LinkOnly)
            Summary.Text = title + " " + changes.Origin.Version + "\n" +
                UiText.Text("本地文件匹配 {0}/{1}", changes.Matched, changes.Targets.Count);
        Notice.Text = UiText.Get(_rows.Length == 0 && !changes.RuntimeChanged ? "文件已是当前版本。" : "存档、截图和个人设置不变。");
        Filter(this, new());
    }

    private void ClosePreview()
    {
        PreviewPane.Visibility = Visibility.Collapsed;
        PreviewText.Text = "";
    }

    private async void PreviewConfig(object sender, RoutedEventArgs e)
    {
        if (_changes is not { } changes || sender is not FrameworkElement { DataContext: Row row }) return;
        await Work(async (_, ct) =>
        {
            var content = await InstanceContentService.PreviewConfigAsync(changes, row.Item, ct);
            if (Lifetime.IsCancellationRequested) return;
            PreviewTitle.Text = row.Item.Name;
            PreviewText.Text = content.Length == 0 ? UiText.Get("文件已是当前版本。") : content;
            PreviewText.ScrollToHome();
            PreviewPane.Visibility = Visibility.Visible;
        });
    }

    private void ClosePreviewClick(object sender, RoutedEventArgs e) => ClosePreview();

    private void Filter(object sender, RoutedEventArgs e)
    {
        if (Rows is null) return;
        ClosePreview();
        var query = PathQuery.Text.Trim();
        Rows.ItemsSource = _rows.Where(r => (Edits.IsChecked != true || r.Item.CanKeep) &&
            r.Item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        UpdateEmptyState();
    }

    private void ToggleKeep(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows.Where(r => r.Item.CanKeep)) row.Keep = Keep.IsChecked == true;
        Rows.Items.Refresh();
    }

    private async void Commit(object sender, RoutedEventArgs e)
    {
        if (_changes is not { } changes) return;
        var link = sender == Link;
        if (!_canWrite()) { Notice.Text = UiText.Get("请先退出游戏并等待下载完成。"); return; }
        var keep = _rows.Where(r => r.Keep).Select(r => r.Item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        changes.DisablePrevious.Clear();
        foreach (var row in _rows.Where(r => r.VersionConflict && r.Choice == 2)) changes.DisablePrevious.Add(row.Item.Path);
        var label = UiText.Get(link ? "仅关联" : changes.Restore ? "还原当前版本" : "应用更改");
        var detail = link ? UiText.Get("只记录项目和版本，不更改游戏文件。") :
            UiText.Text("保留 {0} 项本地修改。", keep.Count) + " " + UiText.Get("存档、截图和个人设置不变。");
        if (!link && changes.RuntimeChanged)
            detail += "\n" + UiText.Get("游戏或加载器版本有变化。打开旧存档前请先备份。");
        if (!await DialogCard.AskAsync(this, label, _game.Name + "\n" + Summary.Text + "\n\n" + detail, label)) return;
        await Work(async (progress, ct) =>
        {
            if (!_canWrite()) throw new IOException(UiText.Get("请先退出游戏并等待下载完成。"));
            await _content.ApplyPackAsync(changes, keep, link, progress, ct);
            _committed = true;
        });
    }
}
