using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace AuraSense.UI;

public partial class App : Application
{
    /// <summary>Set by the Windows host (or the screenshot tool) before Avalonia starts.</summary>
    public static Func<IClassicDesktopStyleApplicationLifetime, App, IDisposable>? Compose { get; set; }

    private IDisposable? _composition;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Segoe UI Variable is the Windows 11 system font; Inter keeps headless renders legible elsewhere.
        Resources["AuraFont"] = OperatingSystem.IsWindows()
            ? new FontFamily("Segoe UI Variable Text, Segoe UI")
            : new FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && Compose is not null)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _composition = Compose(desktop, this);
            desktop.Exit += (_, _) => _composition?.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
