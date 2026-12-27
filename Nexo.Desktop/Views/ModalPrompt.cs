using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;

namespace Nexo.Desktop.Views;

/// <summary>Creates a prompt on demand and keeps the originating view model's commands and state.</summary>
[ContentProperty(nameof(Template))]
public sealed class ModalPrompt : FrameworkElement
{
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(nameof(IsOpen), typeof(bool),
        typeof(ModalPrompt), new PropertyMetadata(false, (d, _) => ((ModalPrompt)d).Sync()));
    public static readonly DependencyProperty DismissCommandProperty = DependencyProperty.Register(nameof(DismissCommand),
        typeof(ICommand), typeof(ModalPrompt));
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(nameof(Header), typeof(string),
        typeof(ModalPrompt));
    public bool IsOpen { get => (bool)GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }
    public ICommand? DismissCommand { get => (ICommand?)GetValue(DismissCommandProperty); set => SetValue(DismissCommandProperty, value); }
    public string? Header { get => (string?)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public string? DismissParameter { get; set; }
    public DataTemplate? Template { get; set; }
    private DialogCard? _card;
    public double CardWidth { get; set; } = DialogCard.DefaultWidth;
    private DispatcherOperation? _pending;

    public ModalPrompt()
    {
        Width = Height = 0;
        IsVisibleChanged += (_, _) => Sync();
        Loaded += (_, _) => Sync();
        Unloaded += (_, _) => Sync();
        DataContextChanged += (_, _) => Sync();
    }

    private void Sync()
    {
        if (_pending?.Status == DispatcherOperationStatus.Pending || Dispatcher.HasShutdownStarted) return;
        // Wait for the template's bindings and visibility to settle before creating its view.
        _pending = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _pending = null;
            var owner = Window.GetWindow(this) as MainWindow;
            var context = DataContext;
            if (_card is { } shown && (!IsLoaded || !IsVisible || !IsOpen ||
                shown.Host != owner || !ReferenceEquals(shown.DataContext, context)))
            {
                _card = null;
                shown.Host?.RemoveDialog(shown, false, IsOpen);
            }
            if (_card != null || !IsLoaded || !IsVisible || !IsOpen || context == null ||
                owner is not { IsVisible: true }) return;
            var dismiss = DismissCommand;
            var card = _card = new DialogCard(Header ?? "", new ContentControl
            {
                Content = context, ContentTemplate = Template, HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch
            }, CardWidth)
            {
                DataContext = context,
                Dismiss = () =>
                {
                    _card = null;
                    if (IsOpen && ReferenceEquals(context, DataContext) && dismiss?.CanExecute(DismissParameter) == true)
                        dismiss.Execute(DismissParameter);
                }
            };
            card.Heading.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Header)) { Source = this });
            _ = owner.PresentDialog(card);
        });
    }
}
