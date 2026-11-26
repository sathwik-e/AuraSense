using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AuraSense.UI.Views;

/// <summary>The menu-bar popover of the macOS build, as a Windows tray flyout above the taskbar.</summary>
public partial class TrayFlyout : Window
{
    public event Action? OpenRequested;
    public event Action? QuitRequested;

    public TrayFlyout()
    {
        InitializeComponent();
        this.FindControl<Button>("OpenButton")!.Click += (_, _) => { Hide(); OpenRequested?.Invoke(); };
        this.FindControl<Button>("QuitButton")!.Click += (_, _) => { Hide(); QuitRequested?.Invoke(); };
        Deactivated += (_, _) => Hide();
    }

    /// <summary>Shows the flyout in the bottom-right corner of the primary screen's work area (above the tray).</summary>
    public void ShowNearTray()
    {
        Show();
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is not null)
        {
            var area = screen.WorkingArea;
            var scale = screen.Scaling;
            var w = (int)(Bounds.Width * scale);
            var h = (int)(Bounds.Height * scale);
            Position = new PixelPoint(area.Right - w - (int)(12 * scale), area.Bottom - h - (int)(12 * scale));
        }
        Activate();
    }
}
