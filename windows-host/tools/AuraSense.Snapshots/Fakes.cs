using System.ComponentModel;
using AuraSense.Core;
using AuraSense.UI;

namespace AuraSense.Snapshots;

sealed class Scheduler : IScheduler
{
    sealed class Nop : IDisposable { public void Dispose() { } }
    public IDisposable Every(TimeSpan interval, Action action) => new Nop();
    public IDisposable After(TimeSpan delay, Action action) => new Nop();
}

sealed class Platform : IProximityPlatform
{
    public bool IsScreenLocked => false;
    public bool RefreshScreenLockState() => false;
    public double SecondsSinceUserInput => 300;
    public LockOutcome LockWorkstation(bool sleepDisplay, bool playChime) => new(LockResultKind.Locked);
    public Task<UnlockOutcome> UnlockAsync(string? deviceName, bool playChime, string trigger) => Task.FromResult(UnlockOutcome.Success);
    public void WakeDisplay() { }
    public void PlayCalibrationComplete() { }
    public DateTimeOffset LastAuraSenseUnlock => DateTimeOffset.MinValue;
    public string LastActionSummary => "";
}

sealed class Scanner : IBleScanner
{
    public event Action<BleReading>? ReadingReceived;
    public event Action? StateChanged;
    public BluetoothRadioState State => BluetoothRadioState.On;
    public bool IsScanning => true;
    public void Start() => StateChanged?.Invoke();
    public void Stop() { }
    public void Emit(BleReading r) => ReadingReceived?.Invoke(r);
}

sealed class Authority : ITrustAuthority
{
    public bool IsAvailable => true;
    public Task<AuthorityResult> SetBindingAsync(TrustedDeviceRecord record, string? authPassword) => Task.FromResult(AuthorityResult.Success);
    public Task<AuthorityResult> ClearBindingAsync(string authPassword) => Task.FromResult(AuthorityResult.Success);
}

sealed class Tokens : ITokenStore
{
    public string? Load() => "Zq3v9Kp1mXo2Lr8Tn4Yb6Wc0Ad5Sf7Gh1Jk3Lm5Np7Q";
    public string? Save(string token) => null;
}

sealed class Sounds : ISoundLibrary
{
    public event Action? Changed;
    public IReadOnlyList<SoundOption> All { get; } = new[]
    {
        SoundOption.None, new SoundOption("aura:bloom", "Aura Bloom", "AuraSense"), new SoundOption("aura:orbit", "Orbit Rise", "AuraSense"),
        new SoundOption("windows:Windows Navigation Start", "Windows Navigation Start", "Windows"),
        new SoundOption("custom:a.mp3", "Interstellar Theme", "Your Sounds"),
    };
    public IReadOnlyList<SoundOption> Custom => new[] { All[^1] };
    public void Play(string id) { }
    public void PlayUnlock() { }
    public void PlayLock() { }
    public string Import(string path) => "custom:x";
    public void Delete(string id) => Changed?.Invoke();
}

sealed class Updates : IUpdateService
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string StatusText => "AuraSense 1.4.0 is up to date.";
    public bool IsBusy => false;
    public bool AutoCheck { get; set; } = true;
    public Task CheckAsync(bool userInitiated) => Task.CompletedTask;
}

sealed class Host : IAuraHost
{
    public string Version => "1.4.0";
    public ServiceState Service { get; } = new()
    {
        Reachable = true,
        Status = new ServiceStatus { Version = "1.4.0", AccountName = "MicrosoftAccount\\sathwik@outlook.com", HasPassword = true, ProviderRegistered = true, KeepRunning = true },
    };
    public ISoundLibrary Sounds { get; } = new Sounds();
    public IUpdateService Updates { get; } = new Updates();
    public bool ReduceMotion => false;
    public bool LaunchAtLogin { get; set; } = true;
    public bool LightTaskbar => false;
    public Task<string?> SavePasswordAsync(string password) => Task.FromResult<string?>(null);
    public Task<string?> RemovePasswordAsync(string authPassword) => Task.FromResult<string?>(null);
    public Task<string?> VerifyPasswordAsync(string password) => Task.FromResult<string?>(null);
    public Task<string?> SetKeepRunningAsync(bool enabled, string? authPassword) => Task.FromResult<string?>(null);
    public Task<string?> StopCompletelyAsync(string authPassword) => Task.FromResult<string?>(null);
    public Task<string?> SetSkipLockScreenAsync(bool enabled, string authPassword) => Task.FromResult<string?>(null);
    public void RefreshServiceStatus() { }
    public void OpenBluetoothSettings() { }
    public void OpenUrl(string url) { }
    public void PrepareOverlayWindow(Avalonia.Controls.Window window) { }
    public void ExitApplication() { }
}
