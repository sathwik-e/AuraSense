using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using AuraSense.Core;
using AuraSense.UI.Controls;
using AuraSense.UI.ViewModels;
using AuraSense.UI.Views;

namespace AuraSense.UI;

/// <summary>Transparent, click-through overlays on every display for the unlock animation.</summary>
public sealed class UnlockOverlayPresenter
{
    private readonly IAuraHost _host;
    private readonly List<Window> _windows = new();
    private DispatcherTimer? _dismiss;

    public UnlockOverlayPresenter(IAuraHost host) => _host = host;

    public void Present(Window anchor, string? deviceName, UnlockAnimationStyle style)
    {
        Dismiss();
        // Windows "Animation effects" off gets the calm Eclipse, whatever style is chosen.
        var reduce = _host.ReduceMotion;
        var effective = reduce ? UnlockAnimationStyle.Eclipse : style;
        var primary = anchor.Screens.Primary;
        foreach (var screen in anchor.Screens.All)
        {
            var scene = new SceneControl
            {
                StyleKind = effective,
                DeviceName = deviceName,
                ShowCaption = screen.Equals(primary),
                ReduceMotion = reduce,
                IsHitTestVisible = false,
            };
            var w = new Window
            {
                SystemDecorations = SystemDecorations.None,
                ShowInTaskbar = false,
                Topmost = true,
                CanResize = false,
                ShowActivated = false,
                Background = Brushes.Transparent,
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
                Content = scene,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Position = screen.Bounds.Position,
                Width = screen.Bounds.Width / screen.Scaling,
                Height = screen.Bounds.Height / screen.Scaling,
                IsHitTestVisible = false,
            };
            w.Opened += (_, _) =>
            {
                _host.PrepareOverlayWindow(w);
                scene.Restart();
            };
            _windows.Add(w);
            w.Show();
        }
        _dismiss = new DispatcherTimer { Interval = TimeSpan.FromSeconds(effective.Duration() + 0.15) };
        _dismiss.Tick += (_, _) => Dismiss();
        _dismiss.Start();
    }

    public void Dismiss()
    {
        _dismiss?.Stop();
        _dismiss = null;
        foreach (var w in _windows) w.Close();
        _windows.Clear();
    }
}

/// <summary>
/// Builds the dashboard window, the tray icon and flyout, and hooks dialogs and animations into the
/// engine. Called by the Windows host once the engine and platform services exist.
/// </summary>
public sealed class AuraShell : IDisposable
{
    public MainWindow Window { get; }
    public MainViewModel ViewModel { get; }
    public UnlockOverlayPresenter Overlay { get; }
    private readonly TrayIcon _tray;
    private readonly TrayFlyout _flyout;
    private readonly IAuraHost _host;

    public AuraShell(Application app, MainViewModel vm, IAuraHost host, Action quit, bool startHidden)
    {
        ViewModel = vm;
        _host = host;
        Overlay = new UnlockOverlayPresenter(host);
        Window = new MainWindow { DataContext = vm, CloseHidesToTray = () => vm.Engine.Settings.CloseToTray };
        vm.AttachDialogs(Window);
        vm.PreviewAnimationRequested += style => Overlay.Present(Window, vm.Engine.SelectedDeviceName, style);

        _flyout = new TrayFlyout { DataContext = vm };
        _flyout.OpenRequested += ShowDashboard;
        _flyout.QuitRequested += quit;

        var menu = new NativeMenu();
        menu.Add(Item("Open AuraSense…", ShowDashboard));
        menu.Add(Item("Lock Now", () => vm.Engine.TriggerManualLock()));
        menu.Add(Item("Pause 30 minutes", () => vm.Engine.PauseMonitoring(30)));
        menu.Add(Item("Resume", () => vm.Engine.ResumeMonitoring()));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(Item("Check for Updates…", () => _ = host.Updates.CheckAsync(true)));
        menu.Add(Item("Quit AuraSense", quit));
        menu.Add(Item("Stop AuraSense Completely…", () => vm.StopCompletelyCommand.Execute(null)));

        _tray = new TrayIcon { ToolTipText = "AuraSense", Menu = menu, Icon = TrayIconFor(vm.TrayState) };
        _tray.Clicked += (_, _) => { if (_flyout.IsVisible) _flyout.Hide(); else _flyout.ShowNearTray(); };
        TrayIcon.SetIcons(app, new TrayIcons { _tray });
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.TrayState)) _tray.Icon = TrayIconFor(vm.TrayState);
            if (e.PropertyName == nameof(MainViewModel.StateTitle)) _tray.ToolTipText = $"AuraSense — {vm.StateTitle}";
        };

        if (!startHidden) Window.Show();
    }

    private static NativeMenuItem Item(string header, Action action)
    {
        var item = new NativeMenuItem(header);
        item.Click += (_, _) => action();
        return item;
    }

    private WindowIcon TrayIconFor(string state)
    {
        var theme = _host.LightTaskbar ? "light" : "dark";
        return new WindowIcon(AssetLoader.Open(new Uri($"avares://AuraSense.UI/Assets/tray-{state}-{theme}.ico")));
    }

    public void ShowDashboard() => Window.ShowAndActivate();

    public void ShowSection(Page page)
    {
        ViewModel.Navigate(page);
        ShowDashboard();
    }

    /// <summary>Plays the unlock celebration overlay.</summary>
    public void PlayAnimation(string? deviceName, UnlockAnimationStyle style) => Overlay.Present(Window, deviceName, style);

    public void Dispose()
    {
        _tray.IsVisible = false;
        _tray.Dispose();
        Overlay.Dismiss();
    }
}
