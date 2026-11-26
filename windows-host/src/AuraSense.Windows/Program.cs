using AuraSense.UI;
using Avalonia;
using Avalonia.Threading;

namespace AuraSense.Windows;

internal sealed record LaunchOptions(bool Minimized, bool LaunchedByService, bool OpenSetup);

internal static class Program
{
    private const string MutexName = @"Local\AuraSense.App.SingleInstance";
    private const string ShowEventName = @"Local\AuraSense.App.Show";

    [STAThread]
    private static int Main(string[] args)
    {
        var options = new LaunchOptions(
            Minimized: args.Contains("--minimized"),
            LaunchedByService: args.Contains("--launched-by-service"),
            OpenSetup: args.Contains("--setup"));

        // Only one AuraSense per session: a second launch just brings the first one forward.
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var isFirst);
        if (!isFirst)
        {
            if (!options.LaunchedByService && !options.Minimized)
            {
                try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch (WaitHandleCannotBeOpenedException) { }
            }
            return 0;
        }

        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var listener = new Thread(() =>
        {
            while (showEvent.WaitOne())
                Dispatcher.UIThread.Post(() => WindowsApp.Current?.ShowDashboard());
        }) { IsBackground = true, Name = "AuraSense show listener" };
        listener.Start();

        App.Compose = (desktop, app) => new WindowsApp(desktop, app, options);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions { CompositionMode = new[] { Win32CompositionMode.WinUIComposition, Win32CompositionMode.RedirectionSurface } })
            .LogToTrace();
}
