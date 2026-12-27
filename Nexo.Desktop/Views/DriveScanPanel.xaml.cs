using System.ComponentModel;
using CheckBox = System.Windows.Controls.CheckBox;
using System.IO;
using System.Windows;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Storage;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Desktop.Views;

internal sealed partial class DriveScanPanel : WorkspacePanel
{
    private sealed record Entry(GameLocation Location)
    {
        public string Path => Location.Path;
        public string Title => Location.Java ? "Java" : Location.Versions == 0 ? MinecraftFolder.DefaultName(Path) :
            UiText.Text("{0}（{1} 个版本）", MinecraftFolder.DefaultName(Path), Location.Versions);
    }

    private readonly List<CheckBox> _drives = [];
    private readonly Func<bool> _canCopy;
    private readonly IInstanceService _instances;
    private List<GameLocation> _results;
    private CancellationTokenSource? _work;
    internal GameLocation? Choice { get; private set; }

    internal DriveScanPanel(IEnumerable<MinecraftFolder> current, IInstanceService instances, Func<bool> canCopy) : base("DriveScan")
    {
        _canCopy = canCopy;
        _instances = instances;
        InitializeComponent();
        Loaded += LoadDrives;
        _results = current.Select(f => new GameLocation(f.Path, false, 0)).ToList();
        FilterChanged(this, new());
        Notice.Text = UiText.Get("可直接迁移已添加的目录。搜索会跳过链接和无权访问的目录。");
        UpdateButtons();
    }

    private async void LoadDrives(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadDrives;
        try
        {
            var drives = await Task.Run(() =>
            {
                var ready = new List<string>();
                foreach (var drive in DriveInfo.GetDrives())
                {
                    Lifetime.ThrowIfCancellationRequested();
                    try
                    {
                        if (drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady) ready.Add(drive.Name);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                }
                return ready;
            }, Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            foreach (var path in drives)
            {
                var check = new CheckBox { Content = path, Tag = path, IsChecked = true, Margin = new Thickness(0,6,12,6) };
                check.Click += (_, _) => { AllDrives.IsChecked = _drives.All(d => d.IsChecked == true); UpdateButtons(); };
                Drives.Children.Add(check);
                _drives.Add(check);
            }
            AllDrives.IsChecked = drives.Count > 0;
            UpdateButtons();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!Lifetime.IsCancellationRequested && _work == null) Notice.Text = ex.Message; }
    }

    private void SelectDrives(object sender, RoutedEventArgs e)
    {
        foreach (var item in _drives) item.IsChecked = AllDrives.IsChecked;
        UpdateButtons();
    }

    private async void ChooseRoot(object sender, RoutedEventArgs e)
    {
        var dialog = new LauncherPicker(PickerMode.Folder);
        if (await dialog.ShowAsync(this) != true) return;
        await SearchRoots([dialog.FolderName]);
    }

    private void Selection(object sender, RoutedEventArgs e) => UpdateButtons();
    private void UpdateButtons()
    {
        var busy = _work is not null;
        var selected = (Results.SelectedItem as Entry)?.Location;
        Scan.IsEnabled = !busy && _drives.Any(d => d.IsChecked == true);
        AllDrives.IsEnabled = !busy && _drives.Count > 0;
        Kind.IsEnabled = Choose.IsEnabled = Filter.IsEnabled = Drives.IsEnabled = Results.IsEnabled = !busy;
        Use.IsEnabled = !busy && selected is not null;
        Copy.IsEnabled = !busy && selected is { Java: false };
        Use.Content = UiText.Get(selected?.Java == true ? "导入 Java" : "添加并切换");
        Stop.Content = UiText.Get(busy ? "取消" : "关闭");
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Empty.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, busy ? "Ui.Loading" : "Ui.ScanNothing");
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (_results is null) return;
        Results.ItemsSource = _results.Where(x => (Kind.SelectedIndex == 0 || (Kind.SelectedIndex == 2) == x.Java) &&
            x.Path.Contains(Filter.Text.Trim(), StringComparison.OrdinalIgnoreCase)).Select(x => new Entry(x)).ToArray();
        Results.SelectedIndex = 0;
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        if (_work is null) Close();
        else _work.Cancel();
    }

    private async Task Work(Func<IProgress<OperationProgress>, CancellationToken, Task> run)
    {
        if (_work is not null) return;
        using var operation = TrackOperation();
        using var active = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _work = active;
        UpdateButtons();
        try
        {
            var progress = new Progress<OperationProgress>(p =>
            {
                if (_work != active || active.IsCancellationRequested) return;
                Notice.Text = p.Stage == "搜索" ? UiText.Text("已搜索 {0:N0} 个目录", p.Completed) + "　" + p.Message :
                    p.Stage == "复制" ? UiText.Text("已复制 {0:N0} 个文件", p.Completed) : p.Message;
            });
            await run(progress, active.Token);
        }
        catch (OperationCanceledException) { Notice.Text = UiText.Get("已取消"); }
        catch (Exception ex) { Notice.Text = ex.Message; }
        finally { _work = null; UpdateButtons(); }
        if (Choice is not null && !Lifetime.IsCancellationRequested) Complete();
    }

    private async void RunScan(object sender, RoutedEventArgs e)
    {
        await SearchRoots(_drives.Where(d => d.IsChecked == true).Select(d => (string)d.Tag).ToArray());
    }

    private async Task SearchRoots(string[] roots)
    {
        await Work(async (progress, ct) =>
        {
            var running = new List<GameLocation>();
            var lastUpdate = 0L;
            var found = new Progress<GameLocation>(location =>
            {
                if (_work?.Token != ct || ct.IsCancellationRequested) return;
                running.Add(location);
                if (running.Count > 1 && Environment.TickCount64 < lastUpdate) return;
                _results = running;
                lastUpdate = Environment.TickCount64 + 240;
                FilterChanged(this, new());
            });
            Filter.Clear();
            try { _results = await GameTransfer.ScanAsync(roots, progress, ct, found); }
            finally { FilterChanged(this, new()); }
            Notice.Text = UiText.Text("找到 {0} 个游戏目录，{1} 个 Java。", _results.Count(x => !x.Java), _results.Count(x => x.Java));
        });
    }

    private void Add(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not Entry { Location: var item }) return;
        Choice = item;
        Complete();
    }

    private async void Migrate(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not Entry { Location: { Java: false } item }) return;
        if (!_canCopy()) { Notice.Text = UiText.Get("请先退出游戏并等待下载完成。"); return; }
        var dialog = new LauncherPicker(PickerMode.Folder) { Title = UiText.Get("选择目标位置，将在其中新建 .minecraft 目录") };
        if (await dialog.ShowAsync(this) != true) return;
        var target = Path.Combine(dialog.FolderName, ".minecraft");
        if (target.IndexOfAny([';', '!']) >= 0) { Notice.Text = UiText.Get("目标路径不能包含 ! 或 ;。"); return; }
        if (!await DialogCard.AskAsync(this, "迁移游戏", $"{item.Path}\n→  {target}\n\n" +
            UiText.Get("复制游戏版本、运行库、模组、设置、存档和截图，保留原目录。"), "复制并切换")) return;
        await Work(async (progress, ct) =>
        {
            var path = await _instances.MigrateMinecraftDirectoryAsync(item.Path, target, progress, ct);
            Choice = new(path, false, item.Versions);
        });
    }
}
