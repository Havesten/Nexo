using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Nexo.Desktop.Controls;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Nexo.Desktop.Views;

internal sealed partial class DialogCard : System.Windows.Controls.UserControl
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<bool> Result => _result.Task;
    internal UIElement? PreviousFocus { get; set; }
    internal Action? Dismiss { get; init; }
    internal Action? RequestDismiss { get; init; }
    internal void RequestClose() => (RequestDismiss ?? Close)();
    internal MainWindow? Host { get; set; }

    internal const double DefaultWidth = 440;

    internal DialogCard(string title, FrameworkElement content, double width = DefaultWidth)
    {
        InitializeComponent();
        Width = width;
        Heading.Text = title;
        Body.Content = content;
    }

    internal void Close() => Host?.RemoveDialog(this, false, true);
    internal void Accept() => Host?.RemoveDialog(this, true, false);
    internal void Finish(bool accepted) => _result.TrySetResult(accepted);

    internal static Task<bool> AskAsync(DependencyObject source, string title, string message,
        string label, bool destructive = false)
    {
        if (Window.GetWindow(source) is not MainWindow owner) return Task.FromResult(false);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,20,0,0) };
        var cancel = new Button { Content = UiText.Get("取消"), MinWidth = 74 };
        cancel.SetResourceReference(StyleProperty, "WinUiSecondaryButton");
        var accept = new Button { Content = UiText.Get(label), MinWidth = 74, Margin = new Thickness(9,0,0,0) };
        accept.SetResourceReference(StyleProperty, destructive ? "WinUiDangerButton" : "WinUiPrimaryButton");
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        var root = new StackPanel();
        root.Children.Add(new ScrollViewer { MaxHeight = 270, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 } });
        root.Children.Add(actions);
        var card = new DialogCard(UiText.Get(title), root);
        cancel.Click += (_, _) => card.Close();
        accept.Click += (_, _) => card.Accept();
        return owner.PresentDialog(card);
    }
}

public sealed partial class MainWindow
{
    private readonly List<DialogCard> _dialogs = [];
    internal DialogCard? ActiveDialog => _dialogs.Count == 0 ? null : _dialogs[^1];

    internal Task<bool> PresentDialog(DialogCard card)
    {
        if (!IsLoaded || Dispatcher.HasShutdownStarted || _waitingForTools) return Task.FromResult(false);
        card.PreviousFocus = Keyboard.FocusedElement as UIElement;
        if (ActiveDialog is { } parent) parent.Visibility = Visibility.Collapsed;
        else
        {
            Shell.IsHitTestVisible = false;
            KeyboardNavigation.SetTabNavigation(Shell, KeyboardNavigationMode.None);
            DialogLayer.Visibility = Visibility.Visible;
            var from = DialogLayer.Children.Count == 0 ? 0 : DialogLayer.Opacity;
            DialogLayer.BeginAnimation(OpacityProperty, ControlMotion.Transition(from, 1, 155));
        }
        _dialogs.Add(card);
        card.Host = this;
        DialogLayer.Children.Add(card);
        card.Focus();
        NexoAnimator.MoveDialog(card, false);
        return card.Result;
    }

    internal void RemoveDialog(DialogCard card, bool accepted, bool dismiss)
    {
        int index = _dialogs.IndexOf(card);
        if (index < 0) return;
        bool current = card == ActiveDialog;
        if (!current) _dialogs[index + 1].PreviousFocus = card.PreviousFocus;
        _dialogs.RemoveAt(index);
        card.Host = null;
        void Detach()
        {
            DialogLayer.Children.Remove(card);
            card.Body.Content = null;
            if (DialogLayer.Children.Count == 0) DialogLayer.Visibility = Visibility.Collapsed;
        }
        var fade = current && IsLoaded ? ControlMotion.Transition(card.Opacity, 0, 135) : null;
        if (fade != null)
        {
            card.IsHitTestVisible = false;
            NexoAnimator.MoveDialog(card, true);
            card.Focusable = false;
            KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.None);
            fade.Completed += (_, _) => Detach();
            card.Opacity = 0;
            card.BeginAnimation(OpacityProperty, fade);
            if (ActiveDialog == null)
            {
                var dim = ControlMotion.Transition(DialogLayer.Opacity, 0, 135);
                if (dim != null) dim.FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd;
                DialogLayer.BeginAnimation(OpacityProperty, dim);
            }
        }
        else Detach();
        if (current)
        {
            if (ActiveDialog is { } previous)
            {
                previous.Visibility = Visibility.Visible;
                NexoAnimator.MoveDialog(previous, false, true);
            }
            else
            {
                Shell.IsHitTestVisible = true;
                Shell.ClearValue(KeyboardNavigation.TabNavigationProperty);
            }
            if (card.PreviousFocus is not { IsVisible: true, IsEnabled: true } focus || !focus.Focus())
                ActiveDialog?.Focus();
        }
        card.PreviousFocus = null;
        card.Finish(accepted);
        if (dismiss) card.Dismiss?.Invoke();
    }

    private void CancelDialogs()
    {
        while (ActiveDialog is { } dialog) dialog.Close();
    }
}
