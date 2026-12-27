using System.IO;
using System.Windows;
using System.Windows.Controls;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Desktop.Controls;

namespace Nexo.Desktop.Views;

internal sealed partial class ShaderPackPanel : System.Windows.Controls.UserControl
{
    private readonly GameInstance _game;
    private readonly InstanceResourceEntry _item;
    private readonly DialogCard _card;
    private ShaderPackFiles? _pack;
    private CancellationTokenSource? _operation;
    private bool _loading = true, _dirty;
    private string? _selectedConfigurationPath;
    private string _original = "";
    internal bool Changed { get; private set; }

    internal ShaderPackPanel(GameInstance game, InstanceResourceEntry item)
    {
        InitializeComponent();
        (_game, _item) = (game, item);
        _card = new DialogCard("光影配置", this, 540)
        {
            Dismiss = () => _operation?.Cancel(),
            RequestDismiss = () => CloseClicked(this, new RoutedEventArgs())
        };
        PackName.Text = item.Name;
    }

    internal async Task ShowAsync(MainWindow owner)
    {
        var result = owner.PresentDialog(_card);
        if (!result.IsCompleted)
            await RunAsync("正在读取…", async ct =>
            {
                await ReloadAsync(ct);
                Status.Text = "";
            });
        await result;
        _loading = true;
    }

    private async Task ReloadAsync(CancellationToken ct)
    {
        var pack = await Task.Run(() => new ShaderPackFiles(_game, _item), ct);
        if (_selectedConfigurationPath != null && pack.ConfigurationFiles.Any(x => x.Path == _selectedConfigurationPath))
            pack.SelectConfiguration(_selectedConfigurationPath);
        ct.ThrowIfCancellationRequested();
        _pack = pack;
        _loading = true;
        Files.ItemsSource = pack.ConfigurationFiles;
        Files.SelectedValuePath = "Path";
        Files.SelectedValue = pack.SelectedConfigurationPath;
        if (Files.SelectedIndex < 0 && Files.Items.Count > 0) Files.SelectedIndex = 0;
        _selectedConfigurationPath = Files.SelectedValue as string;
        DisplayFile();
        _loading = false;
    }

    private void DisplayFile()
    {
        if (_pack == null || string.IsNullOrWhiteSpace(_selectedConfigurationPath)) return;
        _pack.SelectConfiguration(_selectedConfigurationPath);
        RefreshProfiles();
        _original = _pack.ConfigurationText(_selectedConfigurationPath);
        Editor.IsUndoEnabled = false;
        Editor.Text = _original.TrimStart('\uFEFF');
        Editor.IsUndoEnabled = true;
        _dirty = false;
        FileHint.Text = _selectedConfigurationPath.EndsWith(".lang", StringComparison.OrdinalIgnoreCase)
            ? "语言文件。请保留键名和格式。"
            : _selectedConfigurationPath.EndsWith("shaders.properties", StringComparison.OrdinalIgnoreCase)
                ? "光影设置文件。修改个人选项请优先使用 options 文件。"
                : "配置文件。保存前自动备份。";
    }

    private void UpdateState()
    {
        var ready = _pack != null && _operation == null;
        Fields.IsEnabled = ready;
        Apply.IsEnabled = ready && _dirty;
        var canRestore = ready && _pack != null && _selectedConfigurationPath != null && _pack.CanRestoreConfiguration(_selectedConfigurationPath);
        Restore.Visibility = canRestore ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.Content = _operation == null ? "关闭" : "取消";
    }

    private async Task RunAsync(string label, Func<CancellationToken, Task> work)
    {
        if (_operation != null || _card.Host == null) return;
        using var request = new CancellationTokenSource();
        _operation = request;
        Status.Text = label;
        UpdateState();
        try { await work(request.Token); }
        catch (OperationCanceledException) { Status.Text = request.IsCancellationRequested ? "已取消。" : "请求超时，请重试。"; }
        catch (InvalidDataException ex) { Status.Text = ex.Message; }
        catch (InvalidOperationException ex) when (ex.GetType() == typeof(InvalidOperationException))
        { Status.Text = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Status.Text = "读写失败，请检查文件权限或重新打开光影包。"; }
        catch (Exception) { Status.Text = "无法读取配置文件。"; }
        finally { _operation = null; UpdateState(); }
    }

    private async void FileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _pack == null || Files.SelectedIndex < 0) return;
        if (_dirty && !await DialogCard.AskAsync(this, "切换配置", "放弃未保存的修改？", "放弃", true))
        {
            _loading = true;
            Files.SelectedValue = _selectedConfigurationPath;
            _loading = false;
            return;
        }
        _loading = true;
        _selectedConfigurationPath = Files.SelectedValue as string;
        if (_selectedConfigurationPath != null) _pack.SelectConfiguration(_selectedConfigurationPath);
        DisplayFile();
        _loading = false;
        Status.Text = "";
        UpdateState();
    }

    private void Edited(object sender, TextChangedEventArgs e)
    {
        if (_loading || _dirty) return;
        _dirty = true;
        Status.Text = "";
        UpdateState();
    }

    private async void RestoreClicked(object sender, RoutedEventArgs e)
    {
        if (_pack == null || _selectedConfigurationPath == null) return;
        var archive = _pack.EditsArchiveConfiguration(_selectedConfigurationPath);
        if (!await DialogCard.AskAsync(this, "恢复备份",
            archive ? "恢复上次修改前的整个光影包？" : "恢复上次修改前的文件？", "恢复", true)) return;
        await RunAsync("正在恢复…", async ct =>
        {
            await Task.Run(() => _pack.RestoreConfiguration(_selectedConfigurationPath!, ct), ct);
            Changed = true;
            await ReloadAsync(ct);
            Status.Text = "已恢复。";
        });
    }

    private async void ApplyClicked(object sender, RoutedEventArgs e)
    {
        if (_pack == null) return;
        var text = Editor.Text;
        await RunAsync("正在保存…", async ct =>
        {
            if (_original.StartsWith('\uFEFF')) text = "\uFEFF" + text;
            text = text.ReplaceLineEndings(_original.Contains("\r\n") ? "\r\n" : "\n");
            if (_selectedConfigurationPath == null) throw new InvalidDataException("未找到配置文件。");
            await Task.Run(() => _pack.SaveConfiguration(_selectedConfigurationPath!, text, ct), ct);
            Changed = true;
            await ReloadAsync(ct);
            Status.Text = "已保存。";
        });
    }

    private async void CloseClicked(object sender, RoutedEventArgs e)
    {
        if (_operation != null) { _operation.Cancel(); return; }
        if (!_dirty || await DialogCard.AskAsync(this, "关闭配置", "放弃未保存的修改？", "放弃", true))
            _card.Close();
    }
}
