using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.DependencyInjection;
using Nexo.Core.Storage;
using Nexo.Desktop.Controls;
using Nexo.Desktop.ViewModels;
using Nexo.Desktop.Views;
using Forms = System.Windows.Forms;
using MediaColor = System.Windows.Media.Color;
using MediaBrush = System.Windows.Media.SolidColorBrush;
using MediaFontFamily = System.Windows.Media.FontFamily;

namespace Nexo.Desktop;

public sealed partial class App : System.Windows.Application
{
    public IServiceProvider? Services { get; private set; }
    private Forms.NotifyIcon? _trayIcon;
    private MainWindowViewModel? _vm;
    private MainWindow? _mainWindow;
    private bool? _appliedDark;
    private bool? _appliedGlass;
    private bool _monochrome;
    private string? _appliedFont;
    private string? _appliedMotdFont;
    private AccentTint? _appliedAccent;
    private Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _ipcCts;
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string _instanceSuffix = "";
    private static string SingleInstanceMutexName => @"Local\NexoOpenLauncherSingleInstanceMutex_v4" + _instanceSuffix;
    private static string SingleInstancePipeName => "NexoOpenLauncherIpc_v4" + _instanceSuffix;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    internal static string? ParseLaunchTargetArg(string[]? args)
    {
        if (args is null || args.Length == 0) return null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--launch", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1].Trim();
            if (arg.StartsWith("--launch=", StringComparison.OrdinalIgnoreCase))
                return arg["--launch=".Length..].Trim().Trim('"');
        }
        return null;
    }

    private static bool TryForwardToRunningInstance(string? launchTarget)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", SingleInstancePipeName, PipeDirection.Out);
            client.Connect(1200);
            var payload = string.IsNullOrWhiteSpace(launchTarget) ? "ACTIVATE" : "LAUNCH:" + launchTarget;
            var bytes = Encoding.UTF8.GetBytes(payload + "\n");
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void StartSingleInstanceIpcListener()
    {
        _ipcCts?.Cancel();
        _ipcCts = new CancellationTokenSource();
        var ct = _ipcCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        SingleInstancePipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (line.StartsWith("LAUNCH:", StringComparison.Ordinal))
                        await _initialized.Task.WaitAsync(ct).ConfigureAwait(false);

                    WpfUiHelper.Post(() =>
                    {
                        _mainWindow?.RestoreFromTray();
                        if (line.StartsWith("LAUNCH:", StringComparison.Ordinal) && _vm is not null)
                        {
                            var target = line["LAUNCH:".Length..].Trim();
                            if (!string.IsNullOrWhiteSpace(target))
                                _ = _vm.HandleExternalLaunchRequestAsync(target);
                        }
                    });
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(250, ct).ConfigureAwait(false); }
            }
        }, ct);
    }

    internal static long FirstFrameMs { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instanceSuffix = NexoPaths.ConfigureDataRoot(Environment.GetEnvironmentVariable("NEXO_DATA_ROOT"));

        var launchTarget = ParseLaunchTargetArg(e.Args);
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            var forwarded = TryForwardToRunningInstance(launchTarget);
            Shutdown(forwarded ? 0 : 1);
            return;
        }

        string? imported;
        try
        {
            imported = await Task.Run(LegacyLauncherImport.OnStartup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or DllNotFoundException)
        {
            ShowStorageError(ex);
            return;
        }

        var sc = new ServiceCollection();
        sc.AddNexoCore();
        sc.AddSingleton<JavaInstallerPrompt>((requirement, ct) =>
            Dispatcher.InvokeAsync(() => _vm?.ConfirmInstallerJavaAsync(requirement, ct) ?? Task.FromResult(false),
                System.Windows.Threading.DispatcherPriority.Normal, ct).Task.Unwrap());
        sc.AddSingleton<MainWindowViewModel>();
        Services = sc.BuildServiceProvider();

        _vm = Services.GetRequiredService<MainWindowViewModel>();
        _vm.AppearanceChanged += ApplyAppearance;
        var initialAppearance = _vm.CurrentAppearance;
        try
        {
            var initialSettings = await Services.GetRequiredService<IGlobalSettingsService>().GetAsync();
            initialAppearance = initialSettings.Appearance;
            UiText.Apply(initialSettings.Language, initialSettings.FormatCulture);
            if (initialSettings.Network.DisableHardwareAcceleration)
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }
        catch (Exception ex)
        {
            ShowStorageError(ex);
            return;
        }

        _vm.CurrentAppearance = initialAppearance;
        ApplyAppearance(initialAppearance);
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

        _mainWindow = new MainWindow { DataContext = _vm };
        MainWindow = _mainWindow;
        _mainWindow.SourceInitialized += (_, _) => ApplyWindowDwmAttributes(_mainWindow, _vm.IsDarkTheme);

        SetupTrayIcon(_mainWindow);
        StartSingleInstanceIpcListener();

        _mainWindow.ContentRendered += (_, _) =>
        {
            if (FirstFrameMs != 0) return;
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            FirstFrameMs = (long)(DateTime.Now - process.StartTime).TotalMilliseconds;
        };
        _mainWindow.Show();
        if (imported != null) _vm.ShowToast(imported);
        _ = InitializeAndHandleStartupArgsAsync(launchTarget);
    }

    private void ShowStorageError(Exception error)
    {
        var message = error switch
        {
            UnauthorizedAccessException => "请将启动器和数据文件放在可写入的目录。",
            IOException io when io.Source == "Nexo.Core" => io.Message,
            _ => "请检查目录权限、数据文件和 Windows 账户。"
        };
        var body = new System.Windows.Controls.StackPanel();
        body.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = message + "\n请保留 Nexo.Open.db 和 Nexo.Open.db.key，恢复后重新启动。",
            TextWrapping = TextWrapping.Wrap
        });
        var close = new System.Windows.Controls.Button
        {
            Content = "关闭", Margin = new Thickness(0, 20, 0, 0), IsDefault = true,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        close.SetResourceReference(FrameworkElement.StyleProperty, "WinUiPrimaryButton");
        close.Click += (_, _) => Shutdown(1);
        body.Children.Add(close);
        MainWindow = new Window
        {
            Title = "Nexo Open", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new DialogCard("无法加载启动器数据", body)
        };
        MainWindow.Show();
    }

    private async Task InitializeAndHandleStartupArgsAsync(string? launchTarget)
    {
        if (_vm is null) return;
        try { await _vm.InitializeAsync(); }
        finally { _initialized.TrySetResult(); }
        if (!string.IsNullOrWhiteSpace(launchTarget))
            await _vm.HandleExternalLaunchRequestAsync(launchTarget);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (e.ApplicationExitCode == 0)
        {
            _vm?.FlushPendingPreferences();
        }
        _vm?.StopPendingOperations();
        try { _ipcCts?.Cancel(); _ipcCts?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        _singleInstanceMutex = null;
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        if (Services is not null)
        {
            try
            {
                if (Services is IAsyncDisposable asyncServices)
                    asyncServices.DisposeAsync().AsTask().GetAwaiter().GetResult();
                else if (Services is IDisposable disposableServices)
                    disposableServices.Dispose();
            }
            catch { }
        }
        LauncherStore.Close();
        base.OnExit(e);
    }

    private void OnSystemPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_vm != null) WpfUiHelper.Post(() =>
        {
            ApplyAppearance(_vm.CurrentAppearance);
        });
    }

    private void SetupTrayIcon(MainWindow window)
    {
        try
        {
            var iconStream = GetResourceStream(new Uri("pack://application:,,,/Assets/nexo.ico"))?.Stream;
            var icon = iconStream is not null ? new Icon(iconStream) : SystemIcons.Application;
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add(UiText.Get("打开 Nexo Open"), null, (_, _) => WpfUiHelper.Post(window.RestoreFromTray));
            menu.Items.Add(UiText.Get("退出"), null, (_, _) => WpfUiHelper.Post(window.Close));

            _trayIcon = new Forms.NotifyIcon
            {
                Icon = icon,
                Text = "Nexo Open",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (_, _) => WpfUiHelper.Post(window.RestoreFromTray);
        }
        catch { }
    }

    internal void RefreshTrayLabels()
    {
        if (_trayIcon?.ContextMenuStrip?.Items is not { Count: >= 2 } items) return;
        items[0].Text = UiText.Get("打开 Nexo Open");
        items[1].Text = UiText.Get("退出");
    }

    private static MediaBrush Brush(string hex)
    {
        var b = new MediaBrush((MediaColor)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public void ApplyAppearance(AppearanceSettings appearance)
    {
        var gaming = _vm?.IsGameRunning == true;
        NexoAnimator.Configure(appearance.Animation, gaming || appearance.LowLoadMode ? 30 : appearance.AnimationTick);

        static MediaFontFamily LocalFamily(string key) => new(key switch
        {
            "System" => "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI",
            "Microsoft YaHei UI" => key,
            _ => key + ", Microsoft YaHei UI"
        });
        var fontKey = AppearanceSettings.LocalFont(appearance.FontFamily);
        if (_appliedFont != fontKey)
        {
            Resources["NexoFontFamily"] = LocalFamily(fontKey);
            _appliedFont = fontKey;
        }
        var motdFont = AppearanceSettings.LocalFont(appearance.MotdFontFamily);
        if (_appliedMotdFont != motdFont)
        {
            Resources["NexoMotdFontFamily"] = LocalFamily(motdFont);
            _appliedMotdFont = motdFont;
        }

        var isDark = appearance.Theme switch
        {
            ThemePreference.Dark => true,
            ThemePreference.System => WpfUiHelper.IsWindowsDarkMode(),
            _ => false
        };

        if (_vm is not null) _vm.IsDarkTheme = isDark;
        var themeChanged = _appliedDark != isDark || _monochrome != appearance.Monochrome;
        _monochrome = appearance.Monochrome;
        var glass = !_monochrome && !gaming && !appearance.LowLoadMode && !SystemParameters.HighContrast;
        if (!themeChanged && _appliedAccent == appearance.Accent && _appliedGlass == glass) return;
        if (themeChanged || _appliedGlass != glass)
        {
            ApplyPalette(Resources, isDark, glass);
            _appliedGlass = glass;
            _appliedDark = isDark;
            if (_mainWindow is not null) ApplyWindowDwmAttributes(_mainWindow, isDark);
        }
        ApplyAccent(Resources, appearance.Accent, isDark, _monochrome);
        _appliedAccent = appearance.Accent;
    }

    internal static void ApplyPalette(ResourceDictionary resources, bool isDark, bool glass = true)
    {
        if (isDark)
        {
            resources["NexoWindowBgBrush"] = Brush("#202020");
            resources["NexoHeaderBgBrush"] = Brush("#1C1C1C");
            resources["NexoPaneBgBrush"] = Brush("#252525");
            resources["NexoCardBrush"] = Brush("#2B2B2B");
            resources["NexoCardSecondaryBrush"] = Brush("#262626");
            resources["NexoDialogBrush"] = Brush("#2C2C2C");
            resources["NexoControlFillBrush"] = Brush("#333333");
            resources["NexoControlHoverBrush"] = Brush("#3B3B3B");
            resources["NexoControlPressedBrush"] = Brush("#2A2A2A");
            resources["NexoSubtleFillBrush"] = Brush("#14FFFFFF");
            resources["NexoSubtleHoverBrush"] = Brush("#18FFFFFF");
            resources["NexoSelectedFillBrush"] = Brush("#1DFFFFFF");

            resources["NexoBorderBrush"] = Brush("#1CFFFFFF");
            resources["NexoBorderStrongBrush"] = Brush("#2BFFFFFF");
            resources["NexoSeparatorBrush"] = Brush("#18FFFFFF");

            resources["NexoTextPrimaryBrush"] = Brush("#FFFFFF");
            resources["NexoTextSecondaryBrush"] = Brush("#C5FFFFFF");
            resources["NexoTextMutedBrush"] = Brush("#8CFFFFFF");

            resources["NexoGreenBrush"] = Brush("#6CCB5F");
            resources["NexoGreenSoftBrush"] = Brush("#266CCB5F");
            resources["NexoRedBrush"] = Brush("#FF99A4");
            resources["NexoRedSoftBrush"] = Brush("#26FF99A4");
            resources["NexoAmberBrush"] = Brush("#FCE100");
            resources["NexoAmberSoftBrush"] = Brush("#24FCE100");
            resources["NexoOverlayScrimBrush"] = Brush("#7A000000");
        }
        else
        {
            resources["NexoWindowBgBrush"] = Brush("#F3F3F3");
            resources["NexoHeaderBgBrush"] = Brush("#EFEFEF");
            resources["NexoPaneBgBrush"] = Brush("#F7F7F7");
            resources["NexoCardBrush"] = Brush("#FFFFFF");
            resources["NexoCardSecondaryBrush"] = Brush("#FBFBFB");
            resources["NexoDialogBrush"] = Brush("#FFFFFF");
            resources["NexoControlFillBrush"] = Brush("#FFFFFF");
            resources["NexoControlHoverBrush"] = Brush("#F9F9F9");
            resources["NexoControlPressedBrush"] = Brush("#F0F0F0");
            resources["NexoSubtleFillBrush"] = Brush("#0A000000");
            resources["NexoSubtleHoverBrush"] = Brush("#0F000000");
            resources["NexoSelectedFillBrush"] = Brush("#12000000");

            resources["NexoBorderBrush"] = Brush("#14000000");
            resources["NexoBorderStrongBrush"] = Brush("#24000000");
            resources["NexoSeparatorBrush"] = Brush("#12000000");

            resources["NexoTextPrimaryBrush"] = Brush("#E4000000");
            resources["NexoTextSecondaryBrush"] = Brush("#9E000000");
            resources["NexoTextMutedBrush"] = Brush("#72000000");

            resources["NexoGreenBrush"] = Brush("#0F7B0F");
            resources["NexoGreenSoftBrush"] = Brush("#1A0F7B0F");
            resources["NexoRedBrush"] = Brush("#C42B1C");
            resources["NexoRedSoftBrush"] = Brush("#1AC42B1C");
            resources["NexoAmberBrush"] = Brush("#9D5D00");
            resources["NexoAmberSoftBrush"] = Brush("#1C9D5D00");
            resources["NexoOverlayScrimBrush"] = Brush("#48000000");
        }
        if (glass) GlassPalette.Apply(resources, isDark);
        else resources["NexoDialogShadow"] = null;
    }

    internal static void ApplyAccent(ResourceDictionary resources, AccentTint tint, bool isDark, bool monochrome = false)
    {
        var (accent, accentHover, accentPressed, accentSoft, accentFg) = (tint, isDark) switch
        {
            (AccentTint.Pine, false) => ("#0F7B0F", "#0D6B0D", "#0A5A0A", "#180F7B0F", "#FFFFFF"),
            (AccentTint.Pine, true) => ("#6CCB5F", "#7ED672", "#58B94B", "#266CCB5F", "#0A1B0A"),
            (AccentTint.Graphite, false) => ("#4A5568", "#3B4454", "#2E3642", "#184A5568", "#FFFFFF"),
            (AccentTint.Graphite, true) => ("#D4D8E0", "#E8EBF0", "#BAC0CA", "#24D4D8E0", "#141619"),
            (_, false) => ("#0067C0", "#005FB8", "#005099", "#180067C0", "#FFFFFF"),
            (_, true) => ("#60CDFF", "#7AD7FF", "#47B8ED", "#2860CDFF", "#000000"),
        };

        if (monochrome)
            (accent, accentHover, accentPressed, accentSoft, accentFg) = isDark
                ? ("#F5F5F5", "#E5E5E5", "#CECECE", "#24FFFFFF", "#171717")
                : ("#202020", "#343434", "#474747", "#12000000", "#FFFFFF");

        resources["NexoAccentBrush"] = Brush(accent);
        resources["NexoAccentHoverBrush"] = Brush(accentHover);
        resources["NexoAccentPressedBrush"] = Brush(accentPressed);
        resources["NexoAccentSoftBrush"] = Brush(accentSoft);
        resources["NexoAccentFgBrush"] = Brush(accentFg);
    }

    private static void ApplyWindowDwmAttributes(Window window, bool isDark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int darkVal = isDark ? 1 : 0;
            // DWMWA_USE_IMMERSIVE_DARK_MODE = 20
            _ = DwmSetWindowAttribute(hwnd, 20, ref darkVal, sizeof(int));
            // DWMWA_WINDOW_CORNER_PREFERENCE = 33 (DWMWCP_ROUND = 2)
            int corner = 2;
            _ = DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int));
        }
        catch { }
    }
}
