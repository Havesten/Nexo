using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Nexo.Core.Contracts.Content;
using MediaColor = System.Windows.Media.Color;

namespace Nexo.Desktop.Controls;

public sealed class ServerMessage : TextBlock
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(ServerEntry), typeof(ServerMessage), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty DarkThemeProperty = DependencyProperty.Register(
        nameof(DarkTheme), typeof(bool), typeof(ServerMessage), new PropertyMetadata(false, Changed));
    public ServerEntry? Entry { get => (ServerEntry?)GetValue(EntryProperty); set => SetValue(EntryProperty, value); }
    public bool DarkTheme { get => (bool)GetValue(DarkThemeProperty); set => SetValue(DarkThemeProperty, value); }

    private readonly List<(Run Run, string Text)> _obfuscated = [];
    private DispatcherTimer? _timer;

    public ServerMessage()
    {
        IsVisibleChanged += (_, _) => UpdateAnimation();
        Loaded += (_, _) => UpdateAnimation();
        Unloaded += (_, _) => _timer?.Stop();
    }

    private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((ServerMessage)d).RenderText();

    private void RenderText()
    {
        _timer?.Stop();
        _obfuscated.Clear();
        Inlines.Clear();
        if (Entry is not { } entry) return;
        if (entry.Motd.IsDefaultOrEmpty)
        {
            Inlines.Add(new Run(entry.DetailsLabel));
            return;
        }
        if (!string.IsNullOrWhiteSpace(entry.Version)) Inlines.Add(new Run(entry.Version + "　"));
        foreach (var part in entry.Motd)
        {
            var run = new Run(part.Text);
            var style = part.Style;
            if (part.Color is { } color) run.Foreground = ContrastBrush(color, DarkTheme);
            if (style.HasFlag(ServerTextStyle.Bold)) run.FontWeight = FontWeights.Bold;
            if (style.HasFlag(ServerTextStyle.Italic)) run.FontStyle = FontStyles.Italic;
            var underline = style.HasFlag(ServerTextStyle.Underline);
            var strike = style.HasFlag(ServerTextStyle.Strikethrough);
            if (strike || underline)
            {
                var decorations = new TextDecorationCollection();
                if (underline) decorations.Add(System.Windows.TextDecorations.Underline[0]);
                if (strike) decorations.Add(System.Windows.TextDecorations.Strikethrough[0]);
                decorations.Freeze();
                run.TextDecorations = decorations;
            }
            if (style.HasFlag(ServerTextStyle.Obfuscated)) _obfuscated.Add((run, part.Text));
            Inlines.Add(run);
        }
        UpdateAnimation();
    }

    // Keep the hue of RGB and legacy colors while retaining contrast on both card backgrounds.
    internal static SolidColorBrush ContrastBrush(int rgb, bool dark)
    {
        double r = (byte)(rgb >> 16), g = (byte)(rgb >> 8), b = (byte)rgb;
        static double Linear(double c) => c <= 10.31475 ? c / 3294.6 : Math.Pow((c / 255 + .055) / 1.055, 2.4);
        var direction = dark ? 255 : 0;
        for (var i = 0; i < 12; i++)
        {
            var lum = .2126 * Linear(r) + .7152 * Linear(g) + .0722 * Linear(b);
            if (dark ? lum >= .29 : lum <= .18) break;
            r += (direction - r) * .16;
            g += (direction - g) * .16;
            b += (direction - b) * .16;
        }
        var brush = new SolidColorBrush(MediaColor.FromRgb((byte)r, (byte)g, (byte)b));
        brush.Freeze();
        return brush;
    }

    private void UpdateAnimation()
    {
        if (_obfuscated.Count == 0 || !IsVisible || !IsLoaded)
        {
            _timer?.Stop();
            return;
        }
        Scramble();
        if (NexoAnimator.IsReduced) return;
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(145), DispatcherPriority.Background, (_, _) =>
        {
            if (!IsVisible || !IsLoaded || NexoAnimator.IsReduced) _timer?.Stop();
            else Scramble();
        }, Dispatcher);
        _timer.Start();
    }

    private void Scramble()
    {
        foreach (var (run, source) in _obfuscated)
            run.Text = string.Create(source.Length, source, static (span, text) =>
            {
                const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ0123456789";
                for (var i = 0; i < text.Length; i++)
                    span[i] = char.IsWhiteSpace(text[i]) ? text[i] : alphabet[Random.Shared.Next(alphabet.Length)];
            });
    }
}

public sealed class ServerSignal : System.Windows.Controls.Control
{
    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
        nameof(Level), typeof(int), typeof(ServerSignal), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));
    public int Level { get => (int)GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    protected override void OnRender(DrawingContext dc)
    {
        var step = ActualWidth / 5;
        for (var i = 0; i < 5; i++)
        {
            var height = ActualHeight * (i + 1) / 5;
            dc.DrawRoundedRectangle(i < Level ? Foreground : Background, null,
                new Rect(i * step, ActualHeight - height, step * .7, height), .5, .5);
        }
    }
}
