using AuraSense.Core;
using Avalonia.Threading;

namespace AuraSense.Windows;

/// <summary>
/// Locking, lock state, idle time and display wake for the proximity engine (the Windows side of the
/// macOS <c>MacLockUnlockController</c>). Unlocking goes through the AuraSense service, which hands the
/// credentials to the lock-screen component; nothing is ever typed.
/// </summary>
internal sealed class WindowsPlatform : IProximityPlatform
{
    private readonly ServiceClient _service;
    private readonly UnlockCelebration _celebration;
    private readonly Action _playLock;
    private readonly Action _playCalibration;
    private bool _locked;
    private DateTimeOffset _lockChimeUntil = DateTimeOffset.MinValue;

    public WindowsPlatform(ServiceClient service, UnlockCelebration celebration, Action playLock, Action playCalibration)
    {
        _playCalibration = playCalibration;
        _service = service;
        _celebration = celebration;
        _playLock = playLock;
        _locked = Win32.IsSessionLocked() ?? false;
    }

    public bool IsScreenLocked => _locked;
    public string LastActionSummary { get; private set; } = "Ready";
    public DateTimeOffset LastAuraSenseUnlock { get; private set; } = DateTimeOffset.MinValue;

    public bool RefreshScreenLockState()
    {
        if (Win32.IsSessionLocked() is bool l) _locked = l;
        return _locked;
    }

    public double SecondsSinceUserInput => Win32.SecondsSinceLastInput();

    /// <summary>Session notifications (SystemEvents) arrive here.</summary>
    public void OnSessionLocked()
    {
        _locked = true;
        // The lock sound plays only once Windows confirms a lock AuraSense asked for.
        if (DateTimeOffset.Now <= _lockChimeUntil)
        {
            _lockChimeUntil = DateTimeOffset.MinValue;
            _playLock();
        }
    }

    public void OnSessionUnlocked() => _locked = false;

    /// <summary>The service also confirms AuraSense unlocks (tile and phone); keep the newest.</summary>
    public void NoteAuraUnlock(DateTimeOffset at)
    {
        if (at > LastAuraSenseUnlock) LastAuraSenseUnlock = at;
    }

    public LockOutcome LockWorkstation(bool sleepDisplay, bool playChime)
    {
        if (RefreshScreenLockState())
        {
            if (sleepDisplay) DispatcherTimer.RunOnce(Win32.TurnOffDisplays, TimeSpan.FromSeconds(0.4));
            return new LockOutcome(LockResultKind.AlreadyLocked);
        }
        if (playChime) _lockChimeUntil = DateTimeOffset.Now.AddSeconds(4);
        if (!Win32.LockWorkStation())
        {
            _lockChimeUntil = DateTimeOffset.MinValue;
            LastActionSummary = "Windows refused LockWorkStation.";
            return new LockOutcome(LockResultKind.Failed, $"Windows refused to lock (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}).");
        }
        LastActionSummary = "Locked via LockWorkStation.";
        if (sleepDisplay) DispatcherTimer.RunOnce(Win32.TurnOffDisplays, TimeSpan.FromSeconds(1.0));
        return new LockOutcome(LockResultKind.Locked);
    }

    public void WakeDisplay()
    {
        // On the lock screen the AuraSense credential provider wakes the displays itself.
        if (!_locked) Win32.WakeDisplays();
    }

    public void PlayCalibrationComplete() => _playCalibration();

    public async Task<UnlockOutcome> UnlockAsync(string? deviceName, bool playChime, string trigger)
    {
        if (!RefreshScreenLockState()) return new UnlockOutcome(UnlockResultKind.AlreadyUnlocked);

        // Sound + animation play once Windows confirms the unlock (not merely on submit).
        _celebration.ExpectAuraUnlock(deviceName);
        var resp = await _service.SendAsync(new ServiceRequest { Op = ServiceOps.Unlock, Trigger = trigger, DeviceName = deviceName },
            TimeSpan.FromSeconds(14));
        if (resp is null)
        {
            _celebration.CancelExpectedAuraUnlock();
            LastActionSummary = "Unlock blocked: service unavailable";
            return new UnlockOutcome(UnlockResultKind.ServiceUnavailable, _service.LastError ?? "");
        }
        var message = resp.Error ?? "";
        switch (resp.Result)
        {
            case UnlockResults.Unlocked:
                LastAuraSenseUnlock = DateTimeOffset.Now;
                LastActionSummary = "Unlocked via proximity (confirmed by Windows)";
                _locked = false;
                return UnlockOutcome.Success;
            case UnlockResults.AlreadyUnlocked:
                _celebration.CancelExpectedAuraUnlock();
                return new UnlockOutcome(UnlockResultKind.AlreadyUnlocked);
            case UnlockResults.MissingPassword:
                _celebration.CancelExpectedAuraUnlock();
                return new UnlockOutcome(UnlockResultKind.MissingPassword, message);
            case UnlockResults.ProviderUnavailable:
                _celebration.CancelExpectedAuraUnlock();
                return new UnlockOutcome(UnlockResultKind.ServiceUnavailable, message);
            case UnlockResults.Failed:
                // Windows can confirm a correct unlock late: keep crediting AuraSense briefly only.
                _celebration.LimitExpectedAuraUnlock(4);
                LastActionSummary = "Unlock attempt failed: still locked";
                return new UnlockOutcome(UnlockResultKind.Failed, message);
            default:
                _celebration.CancelExpectedAuraUnlock();
                return new UnlockOutcome(UnlockResultKind.Skipped, message.Length > 0 ? message : "The lock screen didn't respond.");
        }
    }
}

/// <summary>Bridge pairing token, protected with DPAPI for the current user.</summary>
internal sealed class DpapiTokenStore : ITokenStore
{
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AuraSense", "bridge-token.bin");
    private static readonly byte[] Entropy = "AuraSense.BridgeToken.v1"u8.ToArray();

    public string? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            var bytes = System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy,
                System.Security.Cryptography.DataProtectionScope.CurrentUser);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (Exception) { return null; }
    }

    public string? Save(string token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var bytes = System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(token), Entropy,
                System.Security.Cryptography.DataProtectionScope.CurrentUser);
            File.WriteAllBytes(_path, bytes);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }
}

/// <summary>UI-thread timers for the engine.</summary>
internal sealed class DispatcherScheduler : IScheduler
{
    private sealed class Handle : IDisposable
    {
        public DispatcherTimer? Timer;
        public void Dispose() { Timer?.Stop(); Timer = null; }
    }

    public IDisposable Every(TimeSpan interval, Action action)
    {
        var h = new Handle();
        h.Timer = new DispatcherTimer(interval, DispatcherPriority.Normal, (_, _) => action());
        h.Timer.Start();
        return h;
    }

    public IDisposable After(TimeSpan delay, Action action)
    {
        var h = new Handle();
        h.Timer = new DispatcherTimer(delay, DispatcherPriority.Normal, (_, _) => { h.Dispose(); action(); });
        h.Timer.Start();
        return h;
    }
}
