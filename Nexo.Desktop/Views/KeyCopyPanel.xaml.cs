using Nexo.Core.Minecraft;
using System.Windows;

namespace Nexo.Desktop.Views;

internal sealed partial class KeyCopyPanel : WorkspacePanel
{
    private readonly GameKeyBindings _document;
    private readonly Func<bool> _canWrite;
    internal int Copied { get; private set; }

    internal KeyCopyPanel(GameKeyBindings document, GameKeyBindings.CopyTarget[] targets, Func<bool> canWrite)
        : base("CopyKeysTo")
    {
        _document = document;
        _canWrite = canWrite;
        InitializeComponent();
        Rows.ItemsSource = targets;
        Apply.IsEnabled = false;
        if (document.Bindings.Any(b => b.Changed)) Notice.Text = UiText.Get("包含当前未保存的按键修改。");
    }

    private void Dismiss(object sender, RoutedEventArgs e) => Close();

    private void Selection(object sender, RoutedEventArgs e) => Apply.IsEnabled = Rows.SelectedItems.Count > 0;
    private void Toggle(object sender, RoutedEventArgs e)
    {
        if (((System.Windows.Controls.CheckBox)sender).IsChecked == true) Rows.SelectAll();
        else Rows.UnselectAll();
    }

    private async void Copy(object sender, RoutedEventArgs e)
    {
        if (!_canWrite()) { Notice.Text = UiText.Get("请先退出游戏并等待下载完成。"); return; }
        var targets = Rows.SelectedItems.Cast<GameKeyBindings.CopyTarget>().ToArray();
        if (targets.Length == 0) return;
        using var operation = TrackOperation();
        IsEnabled = false;
        try
        {
            Copied = await _document.CopyToAsync(targets, Lifetime);
            if (!Lifetime.IsCancellationRequested) Complete();
        }
        catch (Exception ex) { Notice.Text = UiText.Get(ex.Message); }
        finally { IsEnabled = true; }
    }
}
