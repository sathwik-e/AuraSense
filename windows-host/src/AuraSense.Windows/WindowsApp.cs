using System.Diagnostics;
using AuraSense.Core;
using AuraSense.UI;
using AuraSense.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Microsoft.Win32;

namespace AuraSense.Windows;

/// <summary>Windows implementation of what the UI needs.</summary>
internal sealed class WindowsHost : IAuraHost
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly ServiceClient _client;
    private readonly Action _exit;

    public WindowsHost(ServiceClient client, ISoundLibrary sounds, Action exit)
    {
        _client = client;
        Sounds = sounds;
        _exit = exit;
    }

    public string Version => UpdateService.CurrentVersion;
    public ServiceState Service { get; } = new();
    public ISoundLibrary Sounds { get; }
    public IUpdateService Updates { get; set; } = null!;
    public bool ReduceMotion => !Win32.AnimationsEnabled();

    public bool LightTaskbar
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }
    }

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AuraSense.exe");

    public bool LaunchAtLogin
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("AuraSense") is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (value) key.SetValue("AuraSense", $"\"{ExePath}\" --minimized");
            else key.DeleteValue("AuraSense", throwOnMissingValue: false);
        }
    }

    public Task<string?> SavePasswordAsync(string password) =>
        _client.RunAsync(new ServiceRequest { Op = ServiceOps.SetPassword, Password = password });

    public Task<string?> RemovePasswordAsync(string authPassword) =>
        _client.RunAsync(new ServiceRequest { Op = ServiceOps.ClearPassword, AuthPassword = authPassword });

    public Task<string?> VerifyPasswordAsync(string password) =>
        _client.RunAsync(new ServiceRequest { Op = ServiceOps.VerifyPassword, Password = password });

    public Task<string?> SetKeepRunningAsync(bool enabled, string? authPassword) =>
        _client.RunAsync(new ServiceRequest { Op = ServiceOps.SetKeepRunning, Enabled = enabled, AuthPassword = authPassword });

    public Task<string?> StopCompletelyAsync(string authPassword) =>
        _client.RunAsync(new ServiceRequest { Op = ServiceOps.StopCompletely, AuthPassword = authPassword });

    public Task<string?> SetSkipLockScreenAsync(bool enabled, string authPassword) =>
        _client.RunAsync(new ServiceRequest { Op = ServiceOps.SetSkipLockScreen, Enabled = enabled, AuthPassword = authPassword });

    public event Action? RefreshRequested;
    public void RefreshServiceStatus() => RefreshRequested?.Invoke();

    public void OpenBluetoothSettings() => OpenUrl("ms-settings:bluetooth");

    public void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    public void PrepareOverlayWindow(Window window)
    {
        if (window.TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero) Win32.MakeClickThrough(hwnd);
    }

    public void ExitApplication() => _exit();
}

/// <summary>Composition root: builds the engine, platform services and UI, and runs the background loops.</summary>
internal sealed class WindowsApp : IDisposable
{
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly SettingsStore _store;
    private readonly AuraSettings _settings;
    private readonly ServiceClient _client = new();
    private readonly ServiceTrustAuthority _authority;
    private readonly SoundLibrary _sounds;
    private readonly BleScanner _scanner;
    private readonly UnlockCelebration _celebration;
    private readonly WindowsPlatform _platform;
    private readonly ProximityEngine _engine;
    private readonly PhoneUnlockBridge _bridge;
    private readonly WindowsHost _host;
    private readonly UpdateService _updates;
    private readonly AuraShell _shell;
    private readonly List<DispatcherTimer> _timers = new();
    private DispatcherTimer? _saveTimer;
    private bool? _lastPresence;
    private DateTimeOffset _lastPresenceSent = DateTimeOffset.MinValue;
    private bool _exiting;

    public static WindowsApp? Current { get; private set; }

    public WindowsApp(IClassicDesktopStyleApplicationLifetime desktop, App app, LaunchOptions options)
    {
        Current = this;
        _desktop = desktop;
        var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AuraSense");
        _store = new SettingsStore(Path.Combine(dataDir, "settings.json"));
        _settings = _store.Load();

        _authority = new ServiceTrustAuthority(_client);
        _sounds = new SoundLibrary(_settings);
        _scanner = new BleScanner(a => Dispatcher.UIThread.Post(a));
        AuraShell? shellRef = null;
        _celebration = new UnlockCelebration(_settings, _sounds.PlayUnlock,
            (name, style) => DispatcherTimer.RunOnce(() => shellRef?.PlayAnimation(name, style), TimeSpan.FromSeconds(0.25)));
        _platform = new WindowsPlatform(_client, _celebration, _sounds.PlayLock, () => _sounds.Play("aura:halo"));
        _engine = new ProximityEngine(_settings, _platform, _scanner, _authority, new DispatcherScheduler());
        _engine.SaveRequested += ScheduleSave;
        _bridge = new PhoneUnlockBridge(_settings, _engine, _platform, new DpapiTokenStore(), a => Dispatcher.UIThread.Post(a));
        _bridge.SaveRequested += ScheduleSave;
        _host = new WindowsHost(_client, _sounds, Exit);
        _host.RefreshRequested += () => _ = RefreshServiceAsync();

        var vm = new MainViewModel(_engine, _bridge, _celebration, _host, ScheduleSave);
        _updates = new UpdateService(_settings, ScheduleSave,
            (title, msg, primary) => vm.Host is null ? Task.FromResult(false) : DialogsConfirm(title, msg, primary),
            (title, msg) => DialogsInfo(title, msg), () => _platform.IsScreenLocked, Exit);
        _host.Updates = _updates;

        if (options.OpenSetup) vm.ShowSetup = true;
        var startHidden = (options.Minimized || options.LaunchedByService) && !options.OpenSetup && _engine.HasCompletedOnboarding;
        _shell = new AuraShell(app, vm, _host, Quit, startHidden);
        shellRef = _shell;
        _engine.Start(new EngineUi(_shell.Window, () => _shell.ShowSection(Page.Password)));
        _bridge.ApplyEnabledState();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        Every(TimeSpan.FromSeconds(1.5), () => _platform.RefreshScreenLockState());
        Every(TimeSpan.FromSeconds(5), () => _ = RefreshServiceAsync());
        Every(TimeSpan.FromSeconds(2), () => _ = ReportPresenceAsync());
        Every(TimeSpan.FromSeconds(10), _bridge.RefreshNetwork);
        Every(TimeSpan.FromHours(1), _updates.BackgroundCheckIfDue);
        DispatcherTimer.RunOnce(_updates.BackgroundCheckIfDue, TimeSpan.FromSeconds(45));
        _ = RefreshServiceAsync();

        if (!_settings.HasCompletedOnboarding && !_host.LaunchAtLogin) _host.LaunchAtLogin = true;
    }

    private Task<bool> DialogsConfirm(string title, string message, string primary) => _shell.Window.ConfirmAsync(title, message, primary, "Later");
    private Task DialogsInfo(string title, string message) => _shell.Window.InfoAsync(title, message);

    private void Every(TimeSpan interval, Action action)
    {
        var t = new DispatcherTimer(interval, DispatcherPriority.Background, (_, _) => action());
        t.Start();
        _timers.Add(t);
    }

    public void ShowDashboard() => _shell.ShowDashboard();

    private void ScheduleSave()
    {
        _saveTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
        {
            _saveTimer?.Stop();
            try { _store.Save(_settings); } catch (Exception) { }
        });
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (e.Reason)
            {
                case SessionSwitchReason.SessionLock:
                    _platform.OnSessionLocked();
                    _engine.NoteUserInitiatedLock();
                    break;
                case SessionSwitchReason.SessionUnlock:
                    _platform.OnSessionUnlocked();
                    if (_celebration.HandleSystemUnlocked()) _platform.NoteAuraUnlock(DateTimeOffset.Now);
                    _engine.NoteSessionUnlocked();
                    _ = RefreshServiceAsync();
                    break;
            }
        });
    }

    private async Task RefreshServiceAsync()
    {
        var resp = await _client.SendAsync(new ServiceRequest { Op = ServiceOps.Status }, TimeSpan.FromSeconds(4));
        _host.Service.Reachable = resp?.Ok == true;
        _host.Service.Error = resp is null ? _client.LastError : resp.Error;
        _authority.IsAvailable = resp?.Ok == true;
        if (resp?.Status is { } status)
        {
            _host.Service.Status = status;
            _engine.LoadTrustedBinding(status.Binding);
            if (status.SecondsSinceAuraUnlock is double secs) _platform.NoteAuraUnlock(DateTimeOffset.Now.AddSeconds(-secs));
        }
    }

    /// <summary>Tells the service whether the bound device is here, so the lock-screen tile can offer an unlock.</summary>
    private async Task ReportPresenceAsync()
    {
        if (!_host.Service.Reachable) return;
        var present = _engine.MonitoringEnabled && _engine.IsBoundDevicePresent;
        if (_lastPresence == present && DateTimeOffset.Now - _lastPresenceSent < TimeSpan.FromSeconds(6)) return;
        _lastPresence = present;
        _lastPresenceSent = DateTimeOffset.Now;
        await _client.SendAsync(new ServiceRequest
        {
            Op = ServiceOps.Presence,
            Present = present,
            DeviceName = _engine.SelectedDeviceName,
            Rssi = _engine.TrackedDevice?.RawRssi,
        }, TimeSpan.FromSeconds(3));
    }

    /// <summary>Quit hides AuraSense; protection keeps running from the tray (as on macOS).</summary>
    private void Quit()
    {
        if (_host.Service.KeepRunning && _host.Service.Reachable)
        {
            _shell.Window.Hide();
            return;
        }
        Exit();
    }

    private void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        try { _store.Save(_settings); } catch (Exception) { }
        _shell.Window.AllowClose = true;
        _desktop.Shutdown(0);
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        foreach (var t in _timers) t.Stop();
        _engine.Stop();
        _bridge.Dispose();
        _scanner.Dispose();
        _shell.Dispose();
        try { _store.Save(_settings); } catch (Exception) { }
    }
}
