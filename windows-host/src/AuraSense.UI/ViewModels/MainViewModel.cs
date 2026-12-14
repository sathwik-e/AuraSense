using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Media;
using AuraSense.Core;

namespace AuraSense.UI.ViewModels;

public enum Page { Overview, Device, Range, Password, Sound, Phone, Activity }

public sealed record NavItem(Page Page, string Title, string Icon);

/// <summary>Dialogs the view model needs (implemented by the views).</summary>
public interface IDialogs
{
    Task<string?> RequestPasswordAsync(ProtectedAction action);
    Task<bool> ConfirmAsync(string title, string message, string primary, string secondary = "Cancel");
    Task InfoAsync(string title, string message);
    Task<string?> PickAudioFileAsync();
    Task CopyAsync(string text);
}

/// <summary>Adapts the dialogs to what the proximity engine asks for.</summary>
public sealed class EngineUi : IEngineUi
{
    private readonly IDialogs _dialogs;
    private readonly Action _openPasswordPage;

    public EngineUi(IDialogs dialogs, Action openPasswordPage)
    {
        _dialogs = dialogs;
        _openPasswordPage = openPasswordPage;
    }

    public Task<string?> RequestAccountPasswordAsync(ProtectedAction action) => _dialogs.RequestPasswordAsync(action);

    public Task<bool> ExplainDeviceChangeAsync(string action, string deviceName) =>
        _dialogs.ConfirmAsync("Unlock with AuraSense first",
            $"To {action}, prove the current device and saved password still work:\n\n" +
            "1. Lock your PC (Lock Now, or Win+L).\n" +
            $"2. Unlock it with AuraSense: bring {deviceName} close, open the phone link, or press the AuraSense tile on the lock screen.\n" +
            $"3. Within 2 minutes, come back here and {action}.",
            "Lock Now");

    public async void ShowPasswordRejectedPrompt()
    {
        var yes = await _dialogs.ConfirmAsync("AuraSense couldn't unlock your PC",
            "Windows rejected the password saved in AuraSense. Did you change your Windows account password?",
            "Yes, Update Password", "No");
        if (yes) _openPasswordPage();
    }
}

public sealed class DeviceRow
{
    public required BleDevice Device { get; init; }
    public bool IsBound { get; init; }
    public string Name => Device.Name;
    public string Icon => Device.Category switch
    {
        DeviceCategory.Phone => Icons.Phone,
        DeviceCategory.Watch => Icons.Watch,
        DeviceCategory.Audio => Icons.Headphones,
        DeviceCategory.Tablet => Icons.Tablet,
        DeviceCategory.Computer => Icons.Laptop,
        DeviceCategory.SecurityKey => Icons.Key,
        _ => Icons.Bluetooth,
    };
    public string Detail => $"{(int)Math.Round(Device.SmoothedRssi)} dBm • {Device.FormattedDistance}";
    public string Secondary => $"{Device.Category.DisplayName()} • Raw {Device.RawRssi} dBm" + (Device.ManufacturerSummary is { } m ? $" • {m}" : "");
    public bool IsPaired => Device.IsPaired;
    public int Bars => Device.SignalQualityBars;
}

public sealed class MainViewModel : ObservableObject
{
    public ProximityEngine Engine { get; }
    public PhoneUnlockBridge Bridge { get; }
    public UnlockCelebration Celebration { get; }
    public IAuraHost Host { get; }
    public ServiceState Service => Host.Service;
    private readonly Action _save;
    private IDialogs? _dialogs;

    public IReadOnlyList<NavItem> NavItems { get; } = new[]
    {
        new NavItem(Page.Overview, "Overview", Icons.Home),
        new NavItem(Page.Device, "Device", Icons.Phone),
        new NavItem(Page.Range, "Range & Locking", Icons.Options),
        new NavItem(Page.Password, "Password", Icons.Key),
        new NavItem(Page.Sound, "Sound", Icons.Speaker),
        new NavItem(Page.Phone, "Phone Unlock", Icons.PhoneLink),
        new NavItem(Page.Activity, "Activity", Icons.List),
    };

    public MainViewModel(ProximityEngine engine, PhoneUnlockBridge bridge, UnlockCelebration celebration, IAuraHost host, Action save)
    {
        Engine = engine;
        Bridge = bridge;
        Celebration = celebration;
        Host = host;
        _save = save;
        _selectedNav = NavItems[0];
        _showSetup = !engine.HasCompletedOnboarding || !engine.HasNotedDeskRssi;

        Engine.PropertyChanged += OnEngineChanged;
        Service.PropertyChanged += (_, _) => RaiseStatus();
        Host.Sounds.Changed += () => { OnPropertyChanged(nameof(SoundOptions)); OnPropertyChanged(nameof(CustomSounds)); OnPropertyChanged(nameof(SelectedUnlockSound)); OnPropertyChanged(nameof(SelectedLockSound)); };
        Engine.ActivityLog.CollectionChanged += (_, _) => RefreshLog();
        Bridge.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PhoneUnlockBridge.PageUrl) or nameof(PhoneUnlockBridge.Token))
            {
                OnPropertyChanged(nameof(QrBitmap));
                OnPropertyChanged(nameof(MaskedToken));
            }
        };

        LockNowCommand = new RelayCommand(() => Engine.TriggerManualLock());
        PauseCommand = new RelayCommand(() => Engine.PauseMonitoring(30));
        ResumeCommand = new RelayCommand(() => Engine.ResumeMonitoring());
        BindCommand = new AsyncCommand(async p => { if (p is DeviceRow row) await Engine.BindDeviceAsync(row.Device); });
        UnbindCommand = new AsyncCommand(async () => await Engine.UnbindDeviceAsync());
        RefreshScanCommand = new RelayCommand(() => Engine.StartScanning());
        OpenBluetoothCommand = new RelayCommand(() => Host.OpenBluetoothSettings());
        CalibrateCommand = new RelayCommand(() => Engine.StartTenSecondDeskCalibration());
        CancelCalibrationCommand = new RelayCommand(() => Engine.CancelDeskCalibration());
        SavePasswordCommand = new AsyncCommand(SavePasswordAsync);
        RemovePasswordCommand = new AsyncCommand(RemovePasswordAsync);
        StopCompletelyCommand = new AsyncCommand(StopCompletelyAsync);
        CheckUpdatesCommand = new AsyncCommand(() => Host.Updates.CheckAsync(true));
        PreviewUnlockSoundCommand = new RelayCommand(() => Host.Sounds.Play(Engine.Settings.UnlockSoundId));
        PreviewLockSoundCommand = new RelayCommand(() => Host.Sounds.Play(Engine.Settings.LockSoundId));
        AddSoundCommand = new AsyncCommand(AddSoundAsync);
        DeleteSoundCommand = new RelayCommand(p => { if (p is SoundOption o) Host.Sounds.Delete(o.Id); });
        PreviewCelebrationCommand = new RelayCommand(() => Celebration.Celebrate(Engine.SelectedDeviceName, forcePreview: true));
        SelectAnimationCommand = new RelayCommand(p =>
        {
            if (p is UnlockAnimationStyle s) { AnimationStyle = s; PreviewAnimationRequested?.Invoke(s); }
        });
        CopyLogCommand = new AsyncCommand(CopyLogAsync);
        ClearLogCommand = new RelayCommand(() => Engine.ClearActivityLog());
        CopyPageUrlCommand = new AsyncCommand(() => Copy(Bridge.PageUrl, "Bookmark link copied."));
        CopyApiUrlCommand = new AsyncCommand(() => Copy(Bridge.ApiBaseUrl, "API address copied."));
        CopyTokenCommand = new AsyncCommand(() => Copy(Bridge.Token, "Pairing token copied. Keep it private."));
        RegenerateTokenCommand = new AsyncCommand(RegenerateTokenAsync);
        TestBridgeCommand = new AsyncCommand(async () => { var r = await Bridge.PerformFillAsync("AuraSense test button"); BridgeTestResult = r.Message; });
        OpenSetupCommand = new RelayCommand(() => { SetupStep = 0; ShowSetup = true; });
        SetupNextCommand = new RelayCommand(SetupNext);
        SetupBackCommand = new RelayCommand(() => { if (SetupStep > 0) SetupStep--; });
        FinishLaterCommand = new RelayCommand(() => ShowSetup = false);
        NavigateCommand = new RelayCommand(p => { if (p is Page page) Navigate(page); });

        RefreshDevices();
        RefreshLog();
    }

    public void AttachDialogs(IDialogs dialogs) => _dialogs = dialogs;

    /// <summary>The views play the full-screen preview when an animation tile is chosen.</summary>
    public event Action<UnlockAnimationStyle>? PreviewAnimationRequested;

    // MARK: - Navigation

    private NavItem _selectedNav;
    public NavItem SelectedNav
    {
        get => _selectedNav;
        set
        {
            if (value is null || !SetProperty(ref _selectedNav, value)) return;
            OnPropertyChanged(nameof(CurrentPage));
            OnPropertyChanged(nameof(PageTitle));
        }
    }

    public Page CurrentPage => SelectedNav.Page;
    public string PageTitle => SelectedNav.Title;

    public void Navigate(Page page)
    {
        ShowSetup = false;
        SelectedNav = NavItems.First(n => n.Page == page);
    }

    private bool _showSetup;
    public bool ShowSetup
    {
        get => _showSetup;
        set { if (SetProperty(ref _showSetup, value)) OnPropertyChanged(nameof(ShowDashboard)); }
    }
    public bool ShowDashboard => !ShowSetup;

    // MARK: - Status

    private void OnEngineChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ProximityEngine.ProximityState):
                OnPropertyChanged(nameof(StateTitle));
                OnPropertyChanged(nameof(StateSubtitle));
                OnPropertyChanged(nameof(StateIcon));
                OnPropertyChanged(nameof(StateBrush));
                OnPropertyChanged(nameof(TrayState));
                break;
            case nameof(ProximityEngine.TrackedDevice):
                OnPropertyChanged(nameof(HasTrackedDevice));
                OnPropertyChanged(nameof(TrackedName));
                OnPropertyChanged(nameof(TrackedDetail));
                OnPropertyChanged(nameof(TrackedRssi));
                OnPropertyChanged(nameof(TrackedBars));
                OnPropertyChanged(nameof(TrackedIcon));
                OnPropertyChanged(nameof(LiveRssiText));
                break;
            case nameof(ProximityEngine.DiscoveredDevices):
            case nameof(ProximityEngine.SelectedDeviceId):
            case nameof(ProximityEngine.OnlyShowNamedDevices):
                RefreshDevices();
                RaiseStatus();
                break;
            case nameof(ProximityEngine.PauseUntil):
            case nameof(ProximityEngine.MonitoringEnabled):
                OnPropertyChanged(nameof(IsPaused));
                OnPropertyChanged(nameof(IsNotPaused));
                OnPropertyChanged(nameof(TrayState));
                break;
            case nameof(ProximityEngine.IsCalibratingDeskSignal):
                OnPropertyChanged(nameof(IsNotCalibrating));
                OnPropertyChanged(nameof(TrayState));
                OnPropertyChanged(nameof(SetupCanContinue));
                break;
            case nameof(ProximityEngine.HasNotedDeskRssi):
            case nameof(ProximityEngine.NotedDeskRssi):
                OnPropertyChanged(nameof(BaselineText));
                OnPropertyChanged(nameof(SetupCanContinue));
                OnPropertyChanged(nameof(SetupDeviceHint));
                break;
            case nameof(ProximityEngine.UnlockThresholdRssi):
            case nameof(ProximityEngine.LockThresholdRssi):
                OnPropertyChanged(nameof(UnlockText));
                OnPropertyChanged(nameof(LockText));
                break;
            case nameof(ProximityEngine.LockGracePeriodSeconds):
            case nameof(ProximityEngine.SignalLossTimeoutSeconds):
                OnPropertyChanged(nameof(GraceText));
                OnPropertyChanged(nameof(SignalLossText));
                break;
            case nameof(ProximityEngine.LockOnlyWhenIdle):
                OnPropertyChanged(nameof(IdleNote));
                break;
            case nameof(ProximityEngine.BluetoothState):
            case nameof(ProximityEngine.IsScanning):
                OnPropertyChanged(nameof(BluetoothOn));
                break;
        }
    }

    private void RaiseStatus()
    {
        OnPropertyChanged(nameof(ShowBanner));
        OnPropertyChanged(nameof(BannerTitle));
        OnPropertyChanged(nameof(ServiceText));
        OnPropertyChanged(nameof(ServiceOk));
        OnPropertyChanged(nameof(ProviderText));
        OnPropertyChanged(nameof(ProviderOk));
        OnPropertyChanged(nameof(PasswordStatusText));
        OnPropertyChanged(nameof(KeepRunning));
        OnPropertyChanged(nameof(SkipLockScreen));
        OnPropertyChanged(nameof(SetupCanContinue));
        OnPropertyChanged(nameof(SidebarStatus));
        OnPropertyChanged(nameof(SidebarStatusOk));
    }

    public string StateTitle => Engine.ProximityState.Title;
    public string StateSubtitle => Engine.ProximityState.Subtitle;
    public string StateIcon => Engine.ProximityState.Kind switch
    {
        ProximityKind.Unconfigured => Icons.Bluetooth,
        ProximityKind.Paused => Icons.Pause,
        ProximityKind.UnlockedInRange => Icons.Unlock,
        ProximityKind.GracePeriodCountdown => Icons.Timer,
        _ => Icons.Lock,
    };

    public static readonly IBrush Orange = new SolidColorBrush(Color.FromRgb(0xFC, 0xA1, 0x3C));
    public static readonly IBrush Primary = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF5));
    public static readonly IBrush Secondary = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
    public IBrush StateBrush => Engine.ProximityState.Kind switch
    {
        ProximityKind.UnlockedInRange => Primary,
        ProximityKind.GracePeriodCountdown => Orange,
        _ => Secondary,
    };

    /// <summary>Tray icon name: normal, locked, scan or paused.</summary>
    public string TrayState =>
        Engine.IsCalibratingDeskSignal ? "scan"
        : !Engine.MonitoringEnabled || Engine.PauseUntil is not null ? "paused"
        : Engine.ProximityState.Kind switch
        {
            ProximityKind.LockedOutOfRange => "locked",
            ProximityKind.GracePeriodCountdown => "scan",
            ProximityKind.Paused => "paused",
            _ => "normal",
        };

    public bool IsPaused => Engine.PauseUntil is not null;
    public bool IsNotPaused => Engine.PauseUntil is null;
    public string IdleNote => Engine.LockOnlyWhenIdle
        ? "Auto-lock waits until you have stopped using the keyboard and mouse."
        : "Auto-lock follows the Bluetooth signal only.";

    public bool HasTrackedDevice => Engine.TrackedDevice is not null;
    public string TrackedName => Engine.TrackedDevice?.Name ?? "";
    public string TrackedDetail => Engine.TrackedDevice is { } d ? $"{(int)Math.Round(d.SmoothedRssi)} dBm · {d.FormattedDistance}" : "";
    public double TrackedRssi => Engine.TrackedDevice?.SmoothedRssi ?? -100;
    public int TrackedBars => Engine.TrackedDevice?.SignalQualityBars ?? 1;
    public string TrackedIcon => Engine.TrackedDevice is { } d ? new DeviceRow { Device = d }.Icon : Icons.Phone;
    public string NoDeviceText => Engine.HasBoundDevice
        ? $"Looking for {Engine.SelectedDeviceName}…"
        : "No device selected. Choose one under Device.";

    public bool ShowBanner => !Service.Reachable || !Service.HasPassword || !Engine.HasBoundDevice || !Service.ProviderReady;
    public string BannerTitle =>
        !Service.Reachable ? "The AuraSense service isn't running"
        : !Service.ProviderReady ? "The lock-screen component isn't installed"
        : !Engine.HasBoundDevice ? "No device selected"
        : "Windows password not saved";

    public string SidebarStatus => Service.Reachable ? (Service.ProviderReady ? "Service running" : "Lock screen not set up") : "Service not running";
    public bool SidebarStatusOk => Service.Reachable && Service.ProviderReady;

    // MARK: - Device page

    private string _search = "";
    public string Search { get => _search; set { if (SetProperty(ref _search, value)) RefreshDevices(); } }

    public ObservableCollection<DeviceRow> Devices { get; } = new();
    private bool _noDevices = true;
    public bool NoDevices { get => _noDevices; private set => SetProperty(ref _noDevices, value); }
    public bool BluetoothOn => Engine.BluetoothState == BluetoothRadioState.On;

    private void RefreshDevices()
    {
        var q = Search.Trim().ToLowerInvariant();
        var bound = Engine.SelectedDeviceId;
        var rows = Engine.DiscoveredDevices
            .Where(d => !Engine.OnlyShowNamedDevices || d.HasAdvertisedName || d.IsPaired || d.Id == bound)
            .Where(d => q.Length == 0 || d.Name.ToLowerInvariant().Contains(q) || d.Category.DisplayName().ToLowerInvariant().Contains(q)
                        || d.Id.ToLowerInvariant().Contains(q))
            .Select(d => new DeviceRow { Device = d, IsBound = d.Id == bound })
            .ToList();
        Devices.Clear();
        foreach (var r in rows) Devices.Add(r);
        NoDevices = rows.Count == 0;
        OnPropertyChanged(nameof(NoDeviceText));
        OnPropertyChanged(nameof(SetupCanContinue));
        OnPropertyChanged(nameof(SetupDeviceHint));
    }

    // MARK: - Range page

    public string BaselineText => Engine.HasNotedDeskRssi ? $"Baseline {Engine.NotedDeskRssi} dBm" : "";
    public bool IsNotCalibrating => !Engine.IsCalibratingDeskSignal;
    public string UnlockText => $"{(int)Engine.UnlockThresholdRssi} dBm";
    public string LockText => $"{(int)Engine.LockThresholdRssi} dBm";
    public string GraceText => $"{(int)Engine.LockGracePeriodSeconds} seconds";
    public string SignalLossText => $"{(int)Engine.SignalLossTimeoutSeconds} seconds";
    public string LiveRssiText => Engine.TrackedDevice is { } d ? $"Live: {(int)Math.Round(d.SmoothedRssi)} dBm" : "No live signal";
    public string IdleGuardText => $"Waits until the keyboard and mouse have been idle for {(int)ProximityEngine.ActivityGuardSeconds} seconds. Stops false locks when your phone is on the bed or in a pocket.";

    // MARK: - Password page

    private string _passwordInput = "";
    public string PasswordInput { get => _passwordInput; set => SetProperty(ref _passwordInput, value); }
    private bool _revealPassword;
    public bool RevealPassword { get => _revealPassword; set { if (SetProperty(ref _revealPassword, value)) OnPropertyChanged(nameof(PasswordChar)); } }
    public char PasswordChar => RevealPassword ? '\0' : '●';
    private string? _passwordMessage;
    public string? PasswordMessage { get => _passwordMessage; set { SetProperty(ref _passwordMessage, value); OnPropertyChanged(nameof(HasPasswordMessage)); } }
    public bool HasPasswordMessage => !string.IsNullOrEmpty(PasswordMessage);
    private bool _passwordMessageIsError;
    public bool PasswordMessageIsError { get => _passwordMessageIsError; set => SetProperty(ref _passwordMessageIsError, value); }

    public string PasswordStatusText => !Service.Reachable ? "Service not running"
        : Service.HasPassword ? "Saved" : "Not saved";

    public string ServiceText => Service.Reachable ? $"Running (version {Service.Status?.Version})" : (Service.Error ?? "Not running. Reinstall AuraSense to restore it.");
    public bool ServiceOk => Service.Reachable;
    public string ProviderText => !Service.Reachable ? "Unknown until AuraSense can reach its service"
        : !Service.ProviderReady ? "Not registered. Reinstall AuraSense to restore it."
        : Service.Status?.SessionLocked == true || Service.Status?.LogonUiConnected == true ? "Registered and connected" : "Registered (loads when the PC locks)";
    public bool ProviderOk => Service.ProviderReady;

    private async Task SavePasswordAsync()
    {
        if (string.IsNullOrEmpty(PasswordInput))
        {
            PasswordMessageIsError = true;
            PasswordMessage = "Type your Windows account password first.";
            return;
        }
        PasswordMessage = "Checking with Windows…";
        PasswordMessageIsError = false;
        var err = await Host.SavePasswordAsync(PasswordInput);
        PasswordInput = "";
        RevealPassword = false;
        if (err is null)
        {
            PasswordMessageIsError = false;
            PasswordMessage = "Saved. Windows confirmed the password, and AuraSense will use it to unlock this PC.";
            Engine.NotePasswordChanged();
            Engine.AppendLog(EventKind.SystemState, "Windows Password Saved", "Verified by Windows and stored as an LSA secret.");
        }
        else
        {
            PasswordMessageIsError = true;
            PasswordMessage = err;
        }
        Host.RefreshServiceStatus();
    }

    private async Task RemovePasswordAsync()
    {
        if (_dialogs is null) return;
        var auth = await _dialogs.RequestPasswordAsync(new ProtectedAction(ProtectedActionKind.RemoveStoredPassword));
        if (auth is null) return;
        var err = await Host.RemovePasswordAsync(auth);
        PasswordMessageIsError = err is not null;
        PasswordMessage = err ?? "Removed. Automatic unlock is off until you save a password again.";
        if (err is null) Engine.NotePasswordChanged();
        Host.RefreshServiceStatus();
    }

    // MARK: - Behaviour

    public bool LaunchAtLogin
    {
        get => Host.LaunchAtLogin;
        set { Host.LaunchAtLogin = value; OnPropertyChanged(); }
    }

    public bool CloseToTray
    {
        get => Engine.Settings.CloseToTray;
        set { Engine.Settings.CloseToTray = value; _save(); OnPropertyChanged(); }
    }

    public bool KeepRunning
    {
        get => Service.KeepRunning;
        set => _ = SetKeepRunningAsync(value);
    }

    private async Task SetKeepRunningAsync(bool value)
    {
        string? auth = null;
        if (!value)
        {
            if (_dialogs is null) return;
            auth = await _dialogs.RequestPasswordAsync(new ProtectedAction(ProtectedActionKind.DisableBackgroundProtection));
            if (auth is null) { OnPropertyChanged(nameof(KeepRunning)); return; }
        }
        var err = await Host.SetKeepRunningAsync(value, auth);
        if (err is not null && _dialogs is not null) await _dialogs.InfoAsync("Couldn't change background protection", err);
        Host.RefreshServiceStatus();
        OnPropertyChanged(nameof(KeepRunning));
    }

    public bool SkipLockScreen
    {
        get => Service.SkipLockScreen;
        set => _ = SetSkipLockScreenAsync(value);
    }

    private async Task SetSkipLockScreenAsync(bool value)
    {
        if (_dialogs is null) return;
        var auth = await _dialogs.RequestPasswordAsync(new ProtectedAction(ProtectedActionKind.ChangeLockScreenSetting));
        if (auth is not null)
        {
            var err = await Host.SetSkipLockScreenAsync(value, auth);
            if (err is not null) await _dialogs.InfoAsync("Couldn't change the lock screen", err);
        }
        Host.RefreshServiceStatus();
        OnPropertyChanged(nameof(SkipLockScreen));
    }

    private async Task StopCompletelyAsync()
    {
        if (_dialogs is null) return;
        var auth = await _dialogs.RequestPasswordAsync(new ProtectedAction(ProtectedActionKind.StopAuraSenseCompletely));
        if (auth is null) return;
        var err = await Host.StopCompletelyAsync(auth);
        if (err is not null && Service.Reachable)
        {
            await _dialogs.InfoAsync("Couldn't stop AuraSense", err);
            return;
        }
        Host.ExitApplication();
    }

    // MARK: - Sound page

    public IReadOnlyList<SoundOption> SoundOptions => Host.Sounds.All;
    public IReadOnlyList<SoundOption> CustomSounds => Host.Sounds.Custom;

    public SoundOption? SelectedUnlockSound
    {
        get => SoundOptions.FirstOrDefault(o => o.Id == Engine.Settings.UnlockSoundId) ?? SoundOption.None;
        set { if (value is null) return; Engine.Settings.UnlockSoundId = value.Id; _save(); OnPropertyChanged(); }
    }

    public SoundOption? SelectedLockSound
    {
        get => SoundOptions.FirstOrDefault(o => o.Id == Engine.Settings.LockSoundId) ?? SoundOption.None;
        set { if (value is null) return; Engine.Settings.LockSoundId = value.Id; _save(); OnPropertyChanged(); }
    }

    public double Volume
    {
        get => Engine.Settings.SoundVolume;
        set { Engine.Settings.SoundVolume = Math.Clamp(value, 0, 1); _save(); OnPropertyChanged(); OnPropertyChanged(nameof(VolumeText)); }
    }
    public string VolumeText => $"{(int)(Volume * 100)}%";

    public double MaxPlayback
    {
        get => Engine.Settings.SoundMaxPlaybackSeconds;
        set { Engine.Settings.SoundMaxPlaybackSeconds = value; _save(); OnPropertyChanged(); OnPropertyChanged(nameof(MaxPlaybackText)); }
    }
    public string MaxPlaybackText => $"{(int)MaxPlayback}s";

    public bool ShowUnlockAnimation
    {
        get => Engine.Settings.ShowUnlockAnimation;
        set { Engine.Settings.ShowUnlockAnimation = value; _save(); OnPropertyChanged(); }
    }

    public bool CelebrateManualUnlocks
    {
        get => Engine.Settings.CelebrateManualUnlocks;
        set { Engine.Settings.CelebrateManualUnlocks = value; _save(); OnPropertyChanged(); }
    }

    public UnlockAnimationStyle AnimationStyle
    {
        get => Celebration.Style;
        set
        {
            Celebration.Style = value;
            _save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsEclipse));
            OnPropertyChanged(nameof(IsAperture));
            OnPropertyChanged(nameof(IsStardust));
        }
    }
    public bool IsEclipse => AnimationStyle == UnlockAnimationStyle.Eclipse;
    public bool IsAperture => AnimationStyle == UnlockAnimationStyle.Aperture;
    public bool IsStardust => AnimationStyle == UnlockAnimationStyle.Stardust;

    private string? _soundMessage;
    public string? SoundMessage { get => _soundMessage; set => SetProperty(ref _soundMessage, value); }

    private async Task AddSoundAsync()
    {
        if (_dialogs is null) return;
        var path = await _dialogs.PickAudioFileAsync();
        if (path is null) return;
        try
        {
            var id = Host.Sounds.Import(path);
            Engine.Settings.UnlockSoundId = id;
            _save();
            OnPropertyChanged(nameof(SelectedUnlockSound));
            SoundMessage = $"Added “{Path.GetFileNameWithoutExtension(path)}” and set it as the unlock sound.";
        }
        catch (Exception ex)
        {
            SoundMessage = ex.Message;
        }
    }

    // MARK: - Phone page

    public Avalonia.Media.Imaging.Bitmap? QrBitmap => Controls.QrImage.For(Bridge.PageUrl);

    public string MaskedToken => Bridge.Token.Length > 8 ? Bridge.Token[..6] + new string('•', 18) + Bridge.Token[^4..] : Bridge.Token;
    private string? _bridgeTestResult;
    public string? BridgeTestResult { get => _bridgeTestResult; set => SetProperty(ref _bridgeTestResult, value); }
    private string? _copyMessage;
    public string? CopyMessage { get => _copyMessage; set => SetProperty(ref _copyMessage, value); }

    private async Task Copy(string text, string message)
    {
        if (_dialogs is null) return;
        await _dialogs.CopyAsync(text);
        CopyMessage = message;
    }

    private async Task RegenerateTokenAsync()
    {
        if (_dialogs is null) return;
        if (!await _dialogs.ConfirmAsync("Regenerate the pairing token?",
                "Existing Home Screen icons and Shortcuts stop working until you add them again with the new link.", "Regenerate"))
            return;
        Bridge.RegenerateToken();
        OnPropertyChanged(nameof(MaskedToken));
    }

    // MARK: - Activity page

    public IReadOnlyList<string> LogFilters { get; } =
        new[] { "All Events" }.Concat(Enum.GetValues<EventKind>().Select(k => k.DisplayName())).ToArray();

    private string _logFilter = "All Events";
    public string LogFilter { get => _logFilter; set { if (SetProperty(ref _logFilter, value)) RefreshLog(); } }

    public ObservableCollection<ActivityLogEntry> FilteredLog { get; } = new();
    private bool _logEmpty;
    public bool LogEmpty { get => _logEmpty; private set => SetProperty(ref _logEmpty, value); }

    private void RefreshLog()
    {
        FilteredLog.Clear();
        foreach (var e in Engine.ActivityLog.Where(e => LogFilter == "All Events" || e.Kind.DisplayName() == LogFilter))
            FilteredLog.Add(e);
        LogEmpty = FilteredLog.Count == 0;
    }

    private async Task CopyLogAsync()
    {
        if (_dialogs is null) return;
        var text = string.Join(Environment.NewLine, FilteredLog.Select(e =>
            $"{e.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}  [{e.KindText}]  {e.Title} — {e.Detail}{(e.RssiText is { } r ? $" ({r})" : "")}"));
        await _dialogs.CopyAsync(text);
    }

    // MARK: - Guided setup

    private int _setupStep;
    public int SetupStep
    {
        get => _setupStep;
        set
        {
            if (!SetProperty(ref _setupStep, value)) return;
            OnPropertyChanged(nameof(IsStep0));
            OnPropertyChanged(nameof(IsStep1));
            OnPropertyChanged(nameof(IsStep2));
            OnPropertyChanged(nameof(SetupCanContinue));
            OnPropertyChanged(nameof(SetupNextLabel));
            OnPropertyChanged(nameof(CanGoBack));
        }
    }
    public bool IsStep0 => SetupStep == 0;
    public bool IsStep1 => SetupStep == 1;
    public bool IsStep2 => SetupStep == 2;
    public bool CanGoBack => SetupStep > 0;
    public string SetupNextLabel => SetupStep == 2 ? "Finish Setup" : "Continue";

    public bool SetupCanContinue => SetupStep switch
    {
        0 => Service.Reachable && Service.ProviderReady && BluetoothOn,
        1 => Engine.HasBoundDevice && Engine.HasNotedDeskRssi && !Engine.IsCalibratingDeskSignal,
        _ => Service.HasPassword,
    };

    public string SetupDeviceHint => Engine.HasBoundDevice
        ? (Engine.HasNotedDeskRssi ? $"{Engine.SelectedDeviceName} is linked and calibrated." : "Leave the device on your desk, then run the 10-second scan.")
        : "Pick your phone below. Paired devices are listed first.";

    private void SetupNext()
    {
        if (!SetupCanContinue) return;
        if (SetupStep < 2) { SetupStep++; return; }
        Engine.HasCompletedOnboarding = true;
        ShowSetup = false;
        Navigate(Page.Overview);
    }

    // MARK: - Commands

    public ICommand LockNowCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand ResumeCommand { get; }
    public ICommand BindCommand { get; }
    public ICommand UnbindCommand { get; }
    public ICommand RefreshScanCommand { get; }
    public ICommand OpenBluetoothCommand { get; }
    public ICommand CalibrateCommand { get; }
    public ICommand CancelCalibrationCommand { get; }
    public ICommand SavePasswordCommand { get; }
    public ICommand RemovePasswordCommand { get; }
    public ICommand StopCompletelyCommand { get; }
    public ICommand CheckUpdatesCommand { get; }
    public ICommand PreviewUnlockSoundCommand { get; }
    public ICommand PreviewLockSoundCommand { get; }
    public ICommand AddSoundCommand { get; }
    public ICommand DeleteSoundCommand { get; }
    public ICommand PreviewCelebrationCommand { get; }
    public ICommand SelectAnimationCommand { get; }
    public ICommand CopyLogCommand { get; }
    public ICommand ClearLogCommand { get; }
    public ICommand CopyPageUrlCommand { get; }
    public ICommand CopyApiUrlCommand { get; }
    public ICommand CopyTokenCommand { get; }
    public ICommand RegenerateTokenCommand { get; }
    public ICommand TestBridgeCommand { get; }
    public ICommand OpenSetupCommand { get; }
    public ICommand SetupNextCommand { get; }
    public ICommand SetupBackCommand { get; }
    public ICommand FinishLaterCommand { get; }
    public ICommand NavigateCommand { get; }
}
