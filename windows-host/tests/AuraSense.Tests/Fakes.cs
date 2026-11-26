using AuraSense.Core;

namespace AuraSense.Tests;

/// <summary>Virtual time: timers fire only when the test advances the clock.</summary>
public sealed class FakeTime : IClock, IScheduler
{
    private sealed class Timer : IDisposable
    {
        public DateTimeOffset Due;
        public TimeSpan? Interval;
        public required Action Action;
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    private readonly List<Timer> _timers = new();
    public DateTimeOffset Now { get; private set; } = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    public IDisposable Every(TimeSpan interval, Action action)
    {
        var t = new Timer { Due = Now + interval, Interval = interval, Action = action };
        _timers.Add(t);
        return t;
    }

    public IDisposable After(TimeSpan delay, Action action)
    {
        var t = new Timer { Due = Now + delay, Action = action };
        _timers.Add(t);
        return t;
    }

    public void Advance(TimeSpan span)
    {
        var end = Now + span;
        while (true)
        {
            _timers.RemoveAll(t => t.Disposed);
            var next = _timers.Where(t => t.Due <= end).OrderBy(t => t.Due).FirstOrDefault();
            if (next is null) break;
            Now = next.Due;
            if (next.Interval is { } i) next.Due = Now + i; else next.Disposed = true;
            next.Action();
        }
        Now = end;
    }

    public void AdvanceSeconds(double s) => Advance(TimeSpan.FromSeconds(s));
}

public sealed class FakePlatform : IProximityPlatform
{
    private readonly FakeTime _time;
    public FakePlatform(FakeTime time) => _time = time;

    public bool Locked;
    public double IdleSeconds = 600;
    public int LockCalls;
    public int UnlockCalls;
    public Func<UnlockOutcome> UnlockBehaviour = () => UnlockOutcome.Success;
    public DateTimeOffset LastUnlock = DateTimeOffset.MinValue;

    public bool IsScreenLocked => Locked;
    public bool RefreshScreenLockState() => Locked;
    public double SecondsSinceUserInput => IdleSeconds;
    public string LastActionSummary => "Locked via LockWorkStation.";
    public DateTimeOffset LastAuraSenseUnlock => LastUnlock;

    public LockOutcome LockWorkstation(bool sleepDisplay, bool playChime)
    {
        if (Locked) return new LockOutcome(LockResultKind.AlreadyLocked);
        LockCalls++;
        Locked = true;
        return new LockOutcome(LockResultKind.Locked);
    }

    public Task<UnlockOutcome> UnlockAsync(string? deviceName, bool playChime, string trigger)
    {
        UnlockCalls++;
        var r = UnlockBehaviour();
        if (r.Kind == UnlockResultKind.UnlockedSuccessfully)
        {
            Locked = false;
            LastUnlock = _time.Now;
        }
        return Task.FromResult(r);
    }

    public void WakeDisplay() { }
    public void PlayCalibrationComplete() { }
}

public sealed class FakeScanner : IBleScanner
{
    public event Action<BleReading>? ReadingReceived;
    public event Action? StateChanged;
    public BluetoothRadioState State { get; set; } = BluetoothRadioState.On;
    public bool IsScanning { get; private set; }
    public void Start() { IsScanning = true; StateChanged?.Invoke(); }
    public void Stop() => IsScanning = false;
    public void Emit(string id, int rssi, string name = "Sathwik's iPhone", byte[]? mfg = null) =>
        ReadingReceived?.Invoke(new BleReading(id, name, true, rssi, IsPaired: true, ManufacturerSummary: "Apple Inc.", ManufacturerData: mfg));
}

public sealed class FakeAuthority : ITrustAuthority
{
    public bool IsAvailable { get; set; } = true;
    public TrustedDeviceRecord? Record;
    public string? LastAuthPassword;
    public int SetCalls;

    public Task<AuthorityResult> SetBindingAsync(TrustedDeviceRecord record, string? authPassword)
    {
        SetCalls++;
        LastAuthPassword = authPassword;
        if (Record is not null && authPassword != "correct horse")
            return Task.FromResult(new AuthorityResult(false, "Password required"));
        Record = record;
        return Task.FromResult(AuthorityResult.Success);
    }

    public Task<AuthorityResult> ClearBindingAsync(string authPassword)
    {
        if (authPassword != "correct horse") return Task.FromResult(new AuthorityResult(false, "Wrong password"));
        Record = null;
        return Task.FromResult(AuthorityResult.Success);
    }
}

public sealed class FakeUi : IEngineUi
{
    public string? PasswordToReturn = "correct horse";
    public int PasswordPrompts;
    public int Explanations;
    public bool ChooseLockNow;
    public int RejectedPrompts;

    public Task<string?> RequestAccountPasswordAsync(ProtectedAction action)
    {
        PasswordPrompts++;
        return Task.FromResult(PasswordToReturn);
    }

    public Task<bool> ExplainDeviceChangeAsync(string action, string deviceName)
    {
        Explanations++;
        return Task.FromResult(ChooseLockNow);
    }

    public void ShowPasswordRejectedPrompt() => RejectedPrompts++;
}

public sealed class Rig
{
    public readonly FakeTime Time = new();
    public readonly FakePlatform Platform;
    public readonly FakeScanner Scanner = new();
    public readonly FakeAuthority Authority = new();
    public readonly FakeUi Ui = new();
    public readonly AuraSettings Settings = new() { MigratedTimingsV13 = true };
    public readonly ProximityEngine Engine;

    public const string PhoneId = "aep:BluetoothLE#BluetoothLE00:11:22:33:44:55-aa:bb:cc:dd:ee:ff";

    public Rig(bool bind = true)
    {
        Platform = new FakePlatform(Time);
        Engine = new ProximityEngine(Settings, Platform, Scanner, Authority, Time, Time);
        Engine.Start(Ui);
        if (bind)
        {
            Scanner.Emit(PhoneId, -50);
            var dev = Engine.DiscoveredDevices.Single(d => d.Id == PhoneId);
            Assert.True(Engine.BindDeviceAsync(dev).Result);
        }
    }

    /// <summary>Feeds one reading per second for <paramref name="seconds"/> seconds.</summary>
    public void Hold(int rssi, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            Scanner.Emit(PhoneId, rssi);
            Time.AdvanceSeconds(1);
        }
    }
}
