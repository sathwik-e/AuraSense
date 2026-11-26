using System.Collections.ObjectModel;

namespace AuraSense.Core;

/// <summary>
/// Windows port of the macOS <c>BLEProximityEngine</c>: tracks the bound device's RSSI with a 1D
/// Kalman + EMA filter, runs the 10-second desk calibration, and drives locking and unlocking
/// through a hysteresis state machine with a departure grace period, an idle guard, signal-loss
/// handling, manual-lock arming and a stored-password failure limit.
///
/// All members must be called on one thread (the UI thread in the app).
/// </summary>
public sealed class ProximityEngine : ObservableObject
{
    /// <summary>Minimum hysteresis deadband (dB) between the unlock and lock thresholds.</summary>
    public const double MinimumHysteresisGapDb = 6.0;
    /// <summary>Never auto-lock while the keyboard or mouse was used within this many seconds.</summary>
    public const double ActivityGuardSeconds = 20.0;
    /// <summary>How long after an AuraSense unlock the trusted device may be changed or removed.</summary>
    public const double DeviceChangeWindowSeconds = 120;

    private const double StaleDeviceAgeSeconds = 120;
    private const int MaxDiscoveredDevices = 100;
    private const double DeviceListPublishIntervalSeconds = 1.0;
    private const int MinimumCalibrationSamples = 10;
    private const int MaxConsecutiveUnlockFailures = 2;
    private const int HistoryLength = 45;
    private const int CalibrationTotalTicks = 40; // 40 × 0.25 s = 10 s

    private readonly AuraSettings _s;
    private readonly IProximityPlatform _platform;
    private readonly IBleScanner _scanner;
    private readonly ITrustAuthority _authority;
    private readonly IScheduler _scheduler;
    private readonly IClock _clock;
    private IEngineUi? _ui;

    private readonly Dictionary<string, KalmanRssiFilter> _filters = new();
    private readonly Dictionary<string, BleDevice> _store = new();
    private bool _deviceListDirty;
    private DateTimeOffset _lastDeviceListPublish = DateTimeOffset.MinValue;
    private IDisposable? _graceTimer;
    private IDisposable? _calibrationTimer;
    private readonly List<IDisposable> _timers = new();
    private readonly List<double> _calibrationBuffer = new();
    private int _calibrationTicks;
    private int _graceRemaining;
    private DateTimeOffset _lastUnlockTrigger = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAutoLock = DateTimeOffset.MinValue;
    private DateTimeOffset _lastManualLock = DateTimeOffset.MinValue;
    private readonly DateTimeOffset _engineStart;

    private bool _boundSignalLost;
    private bool _autoUnlockArmed = true;
    private bool _autoLockArmed = true;
    private bool _unlockAttemptInFlight;
    private int _consecutiveUnlockFailures;
    private bool _autoUnlockSuspended;
    private DateTimeOffset _nextUnlockAllowed = DateTimeOffset.MinValue;
    private bool _isApplyingBinding;
    private TrustedDeviceRecord? _trustedRecord;
    private bool _trustedRecordKnown;

    private string? _simulatedId;
    private BleDevice? _simulatedDevice;
    private bool _pendingPasswordChangedPrompt;

    public event Action? SaveRequested;

    public ProximityEngine(
        AuraSettings settings,
        IProximityPlatform platform,
        IBleScanner scanner,
        ITrustAuthority authority,
        IScheduler scheduler,
        IClock? clock = null)
    {
        _s = settings;
        _platform = platform;
        _scanner = scanner;
        _authority = authority;
        _scheduler = scheduler;
        _clock = clock ?? SystemClock.Instance;
        _engineStart = _clock.Now;

        AppendLog(EventKind.SystemState, "AuraSense Engine Initialized",
            "Tray proximity radar, 10s desk calibration, and display wake active.");
        MigrateTimingDefaultsIfNeeded();

        _scanner.ReadingReceived += HandleReading;
        _scanner.StateChanged += OnScannerStateChanged;
    }

    /// <summary>Starts timers and scanning. Call once the UI exists.</summary>
    public void Start(IEngineUi ui)
    {
        _ui = ui;
        _timers.Add(_scheduler.Every(TimeSpan.FromSeconds(1.5), () => PublishDiscoveredDevices(force: false)));
        _timers.Add(_scheduler.Every(TimeSpan.FromSeconds(2.0), CheckWatchdogAndPauseExpiry));
        _scanner.Start();
        EvaluateProximityState();
    }

    public void Stop()
    {
        foreach (var t in _timers) t.Dispose();
        _timers.Clear();
        _graceTimer?.Dispose();
        _calibrationTimer?.Dispose();
        _scanner.Stop();
    }

    /// <summary>v1.3: older builds locked after 8 s of weak signal / 15 s of silence. Raise stored values once.</summary>
    private void MigrateTimingDefaultsIfNeeded()
    {
        if (_s.MigratedTimingsV13) return;
        if (_s.LockGracePeriodSeconds < 15) _s.LockGracePeriodSeconds = 15;
        if (_s.SignalLossTimeoutSeconds < 30) _s.SignalLossTimeoutSeconds = 30;
        if (_s.UnlockThresholdRssi - _s.LockThresholdRssi < 14) _s.LockThresholdRssi = _s.UnlockThresholdRssi - 14;
        _s.MigratedTimingsV13 = true;
        SaveRequested?.Invoke();
    }

    // MARK: - Persisted configuration (each setter mirrors a macOS @AppStorage didSet)

    public AuraSettings Settings => _s;

    private void Persist([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        OnPropertyChanged(name);
        SaveRequested?.Invoke();
    }

    public bool MonitoringEnabled
    {
        get => _s.MonitoringEnabled;
        set { if (_s.MonitoringEnabled == value) return; _s.MonitoringEnabled = value; Persist(); EvaluateProximityState(); }
    }

    public string SelectedDeviceId => _s.SelectedDeviceId;
    public string SelectedDeviceName => _s.SelectedDeviceName;
    public DeviceCategory SelectedDeviceCategory => DeviceCategoryInfo.Parse(_s.SelectedDeviceCategory);
    public bool HasBoundDevice => !string.IsNullOrEmpty(_s.SelectedDeviceId);

    public double UnlockThresholdRssi
    {
        get => _s.UnlockThresholdRssi;
        set
        {
            if (_s.UnlockThresholdRssi == value) return;
            _s.UnlockThresholdRssi = value;
            Persist();
            if (LockThresholdRssi > value - MinimumHysteresisGapDb) LockThresholdRssi = value - MinimumHysteresisGapDb;
            EvaluateProximityState();
        }
    }

    public double LockThresholdRssi
    {
        get => _s.LockThresholdRssi;
        set
        {
            if (_s.LockThresholdRssi == value) return;
            _s.LockThresholdRssi = value;
            Persist();
            if (value > UnlockThresholdRssi - MinimumHysteresisGapDb) UnlockThresholdRssi = value + MinimumHysteresisGapDb;
            EvaluateProximityState();
        }
    }

    public int NotedDeskRssi => _s.NotedDeskRssi;
    public bool HasNotedDeskRssi => _s.HasNotedDeskRssi;
    public double NotedDeskJitterDb => _s.NotedDeskJitterDb;

    public double LockGracePeriodSeconds
    {
        get => _s.LockGracePeriodSeconds;
        set { if (_s.LockGracePeriodSeconds == value) return; _s.LockGracePeriodSeconds = value; Persist(); }
    }

    public double SignalLossTimeoutSeconds
    {
        get => _s.SignalLossTimeoutSeconds;
        set { if (_s.SignalLossTimeoutSeconds == value) return; _s.SignalLossTimeoutSeconds = value; Persist(); }
    }

    public bool LockOnlyWhenIdle
    {
        get => _s.LockOnlyWhenIdle;
        set { if (_s.LockOnlyWhenIdle == value) return; _s.LockOnlyWhenIdle = value; Persist(); }
    }

    public double SmoothingFactor
    {
        get => _s.SmoothingFactor;
        set { if (_s.SmoothingFactor == value) return; _s.SmoothingFactor = value; Persist(); }
    }

    public bool AutoUnlockEnabled
    {
        get => _s.AutoUnlockEnabled;
        set { if (_s.AutoUnlockEnabled == value) return; _s.AutoUnlockEnabled = value; Persist(); EvaluateProximityState(); }
    }

    public bool AutoLockEnabled
    {
        get => _s.AutoLockEnabled;
        set
        {
            if (_s.AutoLockEnabled == value) return;
            _s.AutoLockEnabled = value;
            Persist();
            if (!value) CancelGracePeriod("Auto-lock disabled");
            EvaluateProximityState();
        }
    }

    public bool SleepDisplayOnLock
    {
        get => _s.SleepDisplayOnLock;
        set { if (_s.SleepDisplayOnLock == value) return; _s.SleepDisplayOnLock = value; Persist(); }
    }

    public bool WakeDisplayOnApproach
    {
        get => _s.WakeDisplayOnApproach;
        set { if (_s.WakeDisplayOnApproach == value) return; _s.WakeDisplayOnApproach = value; Persist(); }
    }

    public bool PlaySoundEffects
    {
        get => _s.PlaySoundEffects;
        set { if (_s.PlaySoundEffects == value) return; _s.PlaySoundEffects = value; Persist(); }
    }

    public bool OnlyShowNamedDevices
    {
        get => _s.OnlyShowNamedDevices;
        set { if (_s.OnlyShowNamedDevices == value) return; _s.OnlyShowNamedDevices = value; Persist(); }
    }

    public bool HasCompletedOnboarding
    {
        get => _s.HasCompletedOnboarding;
        set { if (_s.HasCompletedOnboarding == value) return; _s.HasCompletedOnboarding = value; Persist(); }
    }

    // MARK: - Published runtime state

    private IReadOnlyList<BleDevice> _discoveredDevices = Array.Empty<BleDevice>();
    public IReadOnlyList<BleDevice> DiscoveredDevices { get => _discoveredDevices; private set => SetProperty(ref _discoveredDevices, value); }

    private BleDevice? _trackedDevice;
    /// <summary>The device shown in the UI: the bound device, or the in-memory simulated device. Never used for decisions.</summary>
    public BleDevice? TrackedDevice { get => _trackedDevice; private set => SetProperty(ref _trackedDevice, value); }

    private ProximityState _proximityState = ProximityState.Unconfigured;
    public ProximityState ProximityState { get => _proximityState; private set => SetProperty(ref _proximityState, value); }

    public ObservableCollection<ActivityLogEntry> ActivityLog { get; } = new();

    private DateTimeOffset? _pauseUntil;
    public DateTimeOffset? PauseUntil { get => _pauseUntil; private set => SetProperty(ref _pauseUntil, value); }

    public BluetoothRadioState BluetoothState => _scanner.State;
    public bool IsScanning => _scanner.IsScanning;
    public string BluetoothStateDescription => BluetoothStateText.Describe(_scanner.State, _scanner.IsScanning);

    private bool _isCalibrating;
    public bool IsCalibratingDeskSignal { get => _isCalibrating; private set => SetProperty(ref _isCalibrating, value); }
    private double _calibrationProgress;
    public double DeskCalibrationProgress { get => _calibrationProgress; private set => SetProperty(ref _calibrationProgress, value); }
    private int _calibrationRemaining = 10;
    public int DeskCalibrationRemainingSeconds { get => _calibrationRemaining; private set => SetProperty(ref _calibrationRemaining, value); }
    private int _calibrationSamples;
    public int DeskCalibrationSamplesCollected { get => _calibrationSamples; private set => SetProperty(ref _calibrationSamples, value); }
    private string _calibrationSummary = "Place your device on the desk and run a 10-second scan to record its baseline dBm and auto-optimize thresholds.";
    public string DeskCalibrationSummary { get => _calibrationSummary; private set => SetProperty(ref _calibrationSummary, value); }

    public bool IsAutoUnlockSuspended => _autoUnlockSuspended;

    /// <summary>
    /// True only when the bound (real, non-simulated) device has been heard within the signal-loss
    /// timeout and its smoothed signal is at or above the lock threshold. Fails closed.
    /// </summary>
    public bool IsBoundDevicePresent
    {
        get
        {
            var device = BoundRecord;
            if (device is null || _boundSignalLost) return false;
            return IsFresh(device) && device.SmoothedRssi >= LockThresholdRssi;
        }
    }

    public double SecondsSinceUserInput => _platform.SecondsSinceUserInput;
    public bool UserIsActive => LockOnlyWhenIdle && SecondsSinceUserInput < ActivityGuardSeconds;

    /// <summary>True for two minutes after AuraSense itself unlocked the PC (proximity, phone or lock-screen tile).</summary>
    public bool DeviceChangeAllowed =>
        (_clock.Now - _platform.LastAuraSenseUnlock).TotalSeconds <= DeviceChangeWindowSeconds;

    // MARK: - Simulation mode (visual preview only)

    private bool _isSimulationMode;
    public bool IsSimulationMode
    {
        get => _isSimulationMode;
        set
        {
            if (_isSimulationMode == value) return;
            _isSimulationMode = value;
            OnPropertyChanged();
            if (value)
            {
                // Simulated RSSI must never feed a calibration that persists real thresholds.
                if (IsCalibratingDeskSignal) CancelDeskCalibration();
                SetupSimulatedDeviceIfNeeded();
                ApplySimulatedRssi((int)SimulatedRssi);
                AppendLog(EventKind.Diagnostics, "Simulation Preview On",
                    "Simulated RSSI only moves the radar preview; real lock/unlock keeps following your bound device.");
            }
            else
            {
                TeardownSimulatedDevice();
                EvaluateProximityState();
            }
        }
    }

    private double _simulatedRssi = -54.0;
    public double SimulatedRssi
    {
        get => _simulatedRssi;
        set
        {
            if (!SetProperty(ref _simulatedRssi, value)) return;
            if (IsSimulationMode) ApplySimulatedRssi((int)value);
        }
    }

    // MARK: - Tamper-resistant binding

    /// <summary>Called whenever the service reports the authoritative binding (at start and on each status refresh).</summary>
    public void LoadTrustedBinding(TrustedDeviceRecord? record)
    {
        if (!_trustedRecordKnown && record is null && HasBoundDevice && _authority.IsAvailable)
        {
            // Upgrading from a build that had no service record: adopt the existing binding once.
            var adopt = new TrustedDeviceRecord(_s.SelectedDeviceId, _s.SelectedDeviceName, _s.SelectedDeviceCategory);
            _trustedRecord = adopt;
            _trustedRecordKnown = true;
            _ = _authority.SetBindingAsync(adopt, null);
            return;
        }
        _trustedRecord = record;
        _trustedRecordKnown = true;
        EnforceTrustedBinding();
    }

    /// <summary>
    /// Restores the user settings from the service's authoritative record if something outside
    /// AuraSense edited them, so the trusted device can't be swapped without the Windows password.
    /// </summary>
    private void EnforceTrustedBinding()
    {
        if (!_trustedRecordKnown) return;
        var expected = _trustedRecord?.Id ?? "";
        if (_s.SelectedDeviceId == expected) return;
        var tampered = _s.SelectedDeviceId;
        _isApplyingBinding = true;
        _s.SelectedDeviceId = expected;
        _s.SelectedDeviceName = _trustedRecord?.Name ?? "";
        if (_trustedRecord?.Category is { } cat) _s.SelectedDeviceCategory = cat;
        _isApplyingBinding = false;
        NotifyBindingChanged();
        RefreshTrackedDevice();
        AppendLog(EventKind.Permission, "Trusted Device Setting Restored",
            $"The saved trusted device was changed outside AuraSense (to “{(tampered.Length == 0 ? "none" : Truncate(tampered, 12))}”). " +
            "It was restored; changing it requires your Windows password.");
    }

    private void NotifyBindingChanged()
    {
        OnPropertyChanged(nameof(SelectedDeviceId));
        OnPropertyChanged(nameof(SelectedDeviceName));
        OnPropertyChanged(nameof(SelectedDeviceCategory));
        OnPropertyChanged(nameof(HasBoundDevice));
        SaveRequested?.Invoke();
    }

    private void OnScannerStateChanged()
    {
        OnPropertyChanged(nameof(BluetoothState));
        OnPropertyChanged(nameof(IsScanning));
        OnPropertyChanged(nameof(BluetoothStateDescription));
        if (_scanner.State == BluetoothRadioState.Off)
        {
            AppendLog(EventKind.Permission, "Bluetooth Turned Off",
                "Turn Bluetooth on in Settings › Bluetooth & devices so AuraSense can see your device.");
        }
    }

    // MARK: - 10-second desk signal calibration

    /// <summary>
    /// Samples the bound device for 10 s while it rests on the desk, records the baseline (median and σ),
    /// and optimises the unlock/lock thresholds, smoothing and grace period.
    /// </summary>
    public void StartTenSecondDeskCalibration()
    {
        if (IsCalibratingDeskSignal) return;
        if (IsSimulationMode)
        {
            DeskCalibrationSummary = "Turn off Sim Mode first: calibration needs real readings from your device.";
            return;
        }
        // Calibration never binds anything: the trusted device must be chosen explicitly.
        if (!HasBoundDevice)
        {
            DeskCalibrationSummary = "Bind your device first: choose your phone or watch in Device, then run the desk calibration.";
            AppendLog(EventKind.Diagnostics, "Desk Calibration Needs a Bound Device",
                "No trusted device is bound. Bind your device in Device before calibrating.");
            return;
        }

        _scanner.Start();
        _calibrationTimer?.Dispose();
        _calibrationBuffer.Clear();
        _calibrationTicks = 0;
        DeskCalibrationSamplesCollected = 0;
        DeskCalibrationProgress = 0;
        DeskCalibrationRemainingSeconds = 10;
        IsCalibratingDeskSignal = true;
        DeskCalibrationSummary = "Scanning desk signal strength (10s)… Keep your device resting in its normal desk spot.";
        AppendLog(EventKind.Diagnostics, "Started 10-Second Desk Signal Calibration",
            "Sampling BLE RSSI on desk to record baseline dBm and optimize lock/unlock hysteresis.");

        _calibrationTimer = _scheduler.Every(TimeSpan.FromSeconds(0.25), TickCalibration);
    }

    public void CancelDeskCalibration()
    {
        _calibrationTimer?.Dispose();
        _calibrationTimer = null;
        IsCalibratingDeskSignal = false;
        DeskCalibrationProgress = 0;
        DeskCalibrationSummary = "Desk calibration cancelled.";
    }

    private void TickCalibration()
    {
        _calibrationTicks++;
        DeskCalibrationProgress = Math.Min((double)_calibrationTicks / CalibrationTotalTicks, 1.0);
        DeskCalibrationRemainingSeconds = Math.Max((int)Math.Ceiling((CalibrationTotalTicks - _calibrationTicks) * 0.25), 0);
        // Real samples are collected only in HandleReading (fresh readings from the bound device).
        if (_calibrationTicks >= CalibrationTotalTicks) FinishCalibration();
    }

    private void FinishCalibration()
    {
        _calibrationTimer?.Dispose();
        _calibrationTimer = null;
        IsCalibratingDeskSignal = false;
        DeskCalibrationProgress = 1.0;
        DeskCalibrationRemainingSeconds = 0;

        var samples = _calibrationBuffer.ToArray();
        var name = SelectedDeviceName.Length == 0 ? "your bound device" : SelectedDeviceName;
        if (samples.Length < MinimumCalibrationSamples)
        {
            DeskCalibrationSummary = $"Calibration failed: no signal from {name} ({samples.Length} samples). Settings were not changed.";
            AppendLog(EventKind.Diagnostics, "Desk Calibration Failed",
                $"Only {samples.Length} readings from {name} in 10s (need {MinimumCalibrationSamples}). " +
                "Make sure Bluetooth is on and the device is nearby, then retry.");
            EvaluateProximityState();
            return;
        }

        var result = DeskCalibration.Compute(samples);
        _s.NotedDeskRssi = result.BaselineRssi;
        _s.HasNotedDeskRssi = true;
        _s.NotedDeskJitterDb = result.JitterDb;
        OnPropertyChanged(nameof(NotedDeskRssi));
        OnPropertyChanged(nameof(HasNotedDeskRssi));
        OnPropertyChanged(nameof(NotedDeskJitterDb));

        UnlockThresholdRssi = result.UnlockThreshold;
        LockThresholdRssi = result.LockThreshold;
        SmoothingFactor = result.SmoothingFactor;
        LockGracePeriodSeconds = result.GracePeriodSeconds;
        SaveRequested?.Invoke();

        if (PlaySoundEffects) _platform.PlayCalibrationComplete();

        DeskCalibrationSummary =
            $"Noted Desk Signal: {result.BaselineRssi} dBm (±{result.JitterDb:0.0} dB) • Optimized Unlock ≥ {(int)result.UnlockThreshold} dBm, " +
            $"Lock ≤ {(int)result.LockThreshold} dBm, α = {SmoothingFactor:0.00}";
        AppendLog(EventKind.Diagnostics, $"10s Desk Calibration Complete ({result.BaselineRssi} dBm)", DeskCalibrationSummary, result.BaselineRssi);
        EvaluateProximityState();
    }

    // MARK: - Public controls

    public void StartScanning() => _scanner.Start();

    /// <summary>
    /// Binds <paramref name="device"/> as the trusted key. Replacing an already-bound device requires a
    /// fresh AuraSense unlock (within 2 minutes) and the Windows account password, typed by hand.
    /// </summary>
    public async Task<bool> BindDeviceAsync(BleDevice device)
    {
        if (_simulatedId is not null && device.Id == _simulatedId)
        {
            AppendLog(EventKind.Permission, "Simulated Device Cannot Be Bound",
                "The Sim Mode preview device is not a real key. Bind your phone or watch instead.");
            return false;
        }
        if (device.Id == _s.SelectedDeviceId) return true;

        var record = new TrustedDeviceRecord(device.Id, device.Name, device.Category.ToString());
        if (_trustedRecord is null && !HasBoundDevice)
        {
            var first = await _authority.SetBindingAsync(record, null);
            if (!first.Ok && !first.Unreachable)
            {
                AppendLog(EventKind.Permission, "Trusted Device Not Saved", first.Error ?? "The AuraSense service refused the change.");
                return false;
            }
            CommitBind(device, savedByService: first.Ok);
            return true;
        }

        var currentName = SelectedDeviceName.Length == 0 ? "the current device" : SelectedDeviceName;
        if (!DeviceChangeAllowed)
        {
            await ExplainDeviceChangeStepsAsync("change the linked device");
            return false;
        }
        if (_ui is null) return false;
        var password = await _ui.RequestAccountPasswordAsync(ProtectedAction.ChangeDevice(currentName, device.Name));
        if (password is null)
        {
            AppendLog(EventKind.Permission, "Trusted Device Change Cancelled",
                $"Windows password was not verified; {currentName} remains the trusted device.");
            return false;
        }
        var res = await _authority.SetBindingAsync(record, password);
        if (!res.Ok && !res.Unreachable)
        {
            AppendLog(EventKind.Permission, "Trusted Device Change Refused", res.Error ?? "The AuraSense service refused the change.");
            return false;
        }
        CommitBind(device, savedByService: res.Ok);
        return true;
    }

    private async Task ExplainDeviceChangeStepsAsync(string action)
    {
        AppendLog(EventKind.Permission, "Device Change Needs a Fresh AuraSense Unlock",
            $"Lock the PC, unlock it with AuraSense, then {action} within 2 minutes.");
        if (_ui is null) return;
        var lockNow = await _ui.ExplainDeviceChangeAsync(action, SelectedDeviceName.Length == 0 ? "your device" : SelectedDeviceName);
        if (lockNow)
        {
            TriggerManualLock();
            // This lock exists to be undone by AuraSense, so let proximity unlock it right away.
            _autoUnlockArmed = true;
        }
    }

    private void CommitBind(BleDevice device, bool savedByService)
    {
        var previous = _s.SelectedDeviceId;
        _isApplyingBinding = true;
        IsSimulationMode = false;
        if (previous.Length > 0 && previous != device.Id) _filters.Remove(previous);
        if (!_store.ContainsKey(device.Id)) _store[device.Id] = device;
        _s.SelectedDeviceId = device.Id;
        _s.SelectedDeviceName = device.Name;
        _s.SelectedDeviceCategory = device.Category.ToString();
        _trustedRecord = new TrustedDeviceRecord(device.Id, device.Name, device.Category.ToString());
        _trustedRecordKnown = savedByService || _trustedRecordKnown;
        _isApplyingBinding = false;
        NotifyBindingChanged();
        if (!savedByService)
        {
            AppendLog(EventKind.Permission, "Trusted Device Record Not Saved",
                "The AuraSense service isn't running, so the tamper-resistant record wasn't written. The binding applies to this session.");
        }

        _boundSignalLost = false;
        _autoUnlockArmed = true;
        _autoLockArmed = true;
        _lastAutoLock = DateTimeOffset.MinValue;
        ResetAutoUnlockFailures($"Bound {device.Name}");
        CancelGracePeriod($"Bound {device.Name}");
        RefreshTrackedDevice();
        _deviceListDirty = true;
        PublishDiscoveredDevices(force: true);
        AppendLog(EventKind.DeviceBound, $"Bound {device.Name} as Aura Key",
            $"Identifier {Truncate(device.Id, 16)} • Current signal {device.RawRssi} dBm", device.RawRssi);
        EvaluateProximityState();
    }

    /// <summary>Removes the trusted device after a fresh AuraSense unlock and the Windows password.</summary>
    public async Task<bool> UnbindDeviceAsync()
    {
        if (!HasBoundDevice) return true;
        var name = SelectedDeviceName.Length == 0 ? "the current device" : SelectedDeviceName;
        if (!DeviceChangeAllowed)
        {
            await ExplainDeviceChangeStepsAsync("remove the linked device");
            return false;
        }
        if (_ui is null) return false;
        var password = await _ui.RequestAccountPasswordAsync(ProtectedAction.Unbind(name));
        if (password is null)
        {
            AppendLog(EventKind.Permission, "Trusted Device Removal Cancelled",
                $"Windows password was not verified; {name} remains the trusted device.");
            return false;
        }
        var res = await _authority.ClearBindingAsync(password);
        if (!res.Ok && !res.Unreachable)
        {
            AppendLog(EventKind.Permission, "Trusted Device Removal Refused", res.Error ?? "The AuraSense service refused the change.");
            return false;
        }
        CommitUnbind();
        return true;
    }

    private void CommitUnbind()
    {
        var previousName = SelectedDeviceName;
        var previous = _s.SelectedDeviceId;
        _isApplyingBinding = true;
        IsSimulationMode = false;
        CancelGracePeriod(null);
        _s.SelectedDeviceId = "";
        _s.SelectedDeviceName = "";
        _trustedRecord = null;
        _isApplyingBinding = false;
        NotifyBindingChanged();
        if (previous.Length > 0) _filters.Remove(previous);
        _boundSignalLost = false;
        _autoUnlockArmed = true;
        _autoLockArmed = true;
        _consecutiveUnlockFailures = 0;
        _autoUnlockSuspended = false;
        _nextUnlockAllowed = DateTimeOffset.MinValue;
        RefreshTrackedDevice();
        _deviceListDirty = true;
        PublishDiscoveredDevices(force: true);
        ProximityState = ProximityState.Unconfigured;
        if (previousName.Length > 0)
            AppendLog(EventKind.DeviceBound, $"Unbound {previousName}", "Proximity lock/unlock paused until a new device is selected.");
    }

    public void ApplyPreset(ProximityPreset preset)
    {
        if (preset == ProximityPreset.Custom) return;
        UnlockThresholdRssi = preset.UnlockRssi();
        LockThresholdRssi = preset.LockRssi();
        LockGracePeriodSeconds = preset.GracePeriod();
        AppendLog(EventKind.Diagnostics, $"Applied '{preset.DisplayName()}' Preset",
            $"Unlock ≥ {(int)preset.UnlockRssi()} dBm • Lock ≤ {(int)preset.LockRssi()} dBm • Grace {(int)preset.GracePeriod()}s");
    }

    public void PauseMonitoring(int minutes)
    {
        var resume = _clock.Now.AddMinutes(minutes);
        PauseUntil = resume;
        CancelGracePeriod(null);
        ProximityState = ProximityState.Paused($"Until {resume.ToLocalTime():t}");
        AppendLog(EventKind.SystemState, $"Paused Aura Protection for {minutes}m", $"Will automatically resume at {resume.ToLocalTime():t}.");
    }

    public void ResumeMonitoring()
    {
        PauseUntil = null;
        EvaluateProximityState();
        AppendLog(EventKind.SystemState, "Resumed Aura Protection", "Active BLE proximity monitoring restored.");
    }

    // MARK: - Manual & diagnostic actions

    public void TriggerManualLock()
    {
        var result = _platform.LockWorkstation(SleepDisplayOnLock, PlaySoundEffects);
        switch (result.Kind)
        {
            case LockResultKind.Locked:
                // Do not undo a deliberate lock while the device is still nearby: auto-unlock
                // re-arms only after the bound device has left the Aura.
                _autoUnlockArmed = false;
                _lastManualLock = _clock.Now;
                CancelGracePeriod(null);
                ProximityState = ProximityState.Locked(_boundSignalLost ? null : BoundRecord?.RawRssi);
                AppendLog(EventKind.Locked, "Manual Lock Triggered",
                    _platform.LastActionSummary + " Auto-unlock resumes after your device leaves and returns.", BoundRecord?.RawRssi);
                break;
            case LockResultKind.AlreadyLocked:
                AppendLog(EventKind.Diagnostics, "PC Already Locked", "Session was already in locked state.");
                break;
            default:
                AppendLog(EventKind.Permission, "Lock Action Blocked", result.Message);
                break;
        }
    }

    /// <summary>Called by the platform when the user (not AuraSense) locked the session, e.g. Win+L.</summary>
    public void NoteUserInitiatedLock()
    {
        if ((_clock.Now - _lastAutoLock).TotalSeconds < 5) return;
        // Idle and screen-timeout locks behave as on macOS (AuraSense may unlock them while you are here).
        // A lock that follows a key press (Win+L, Ctrl+Alt+Del › Lock) is deliberate.
        if (SecondsSinceUserInput > 3) { EvaluateProximityState(); return; }
        // Treat Win+L like Lock Now: a deliberate lock is not undone while the device is still here.
        if (IsBoundDevicePresent && BoundRecord!.SmoothedRssi >= UnlockThresholdRssi)
        {
            _autoUnlockArmed = false;
            _lastManualLock = _clock.Now;
        }
        CancelGracePeriod(null);
        EvaluateProximityState();
    }

    /// <summary>Called by the platform when the session was unlocked (by anyone).</summary>
    public void NoteSessionUnlocked()
    {
        if (_pendingPasswordChangedPrompt)
        {
            _pendingPasswordChangedPrompt = false;
            // Let the desktop settle after unlocking before showing the prompt.
            _scheduler.After(TimeSpan.FromSeconds(1.5), () => _ui?.ShowPasswordRejectedPrompt());
        }
        EvaluateProximityState();
    }

    public void ClearActivityLog()
    {
        ActivityLog.Clear();
        AppendLog(EventKind.Diagnostics, "Activity Log Cleared", "Started fresh telemetry session.");
    }

    /// <summary>Called after the stored password was saved or removed.</summary>
    public void NotePasswordChanged() => ResetAutoUnlockFailures("Stored password changed");

    // MARK: - Simulation helpers

    private void SetupSimulatedDeviceIfNeeded()
    {
        _simulatedId ??= "sim:" + Guid.NewGuid().ToString("N")[..8];
        if (_simulatedDevice is not null) return;
        var rssi = (int)SimulatedRssi;
        _filters[_simulatedId] = new KalmanRssiFilter(SimulatedRssi);
        _simulatedDevice = new BleDevice
        {
            Id = _simulatedId,
            Name = "Phone (Aura Sim Preview)",
            HasAdvertisedName = true,
            Category = DeviceCategory.Phone,
            RawRssi = rssi,
            SmoothedRssi = SimulatedRssi,
            TxPower = -59,
            IsConnected = true,
            ManufacturerSummary = "Simulated",
            LastSeen = _clock.Now,
            RssiHistory = new[] { new RssiSample(_clock.Now, rssi, SimulatedRssi) },
        };
        RefreshTrackedDevice();
    }

    private void TeardownSimulatedDevice()
    {
        if (_simulatedId is not null) _filters.Remove(_simulatedId);
        _simulatedDevice = null;
        _simulatedId = null;
        RefreshTrackedDevice();
    }

    private void ApplySimulatedRssi(int raw)
    {
        if (_simulatedId is null || _simulatedDevice is null) return;
        var filter = _filters.TryGetValue(_simulatedId, out var f) ? f : new KalmanRssiFilter(raw);
        var smoothed = filter.Update(raw, SmoothingFactor);
        _filters[_simulatedId] = filter;
        _simulatedDevice = _simulatedDevice with
        {
            RawRssi = raw,
            SmoothedRssi = smoothed,
            LastSeen = _clock.Now,
            RssiHistory = AppendHistory(_simulatedDevice.RssiHistory, new RssiSample(_clock.Now, raw, smoothed)),
        };
        RefreshTrackedDevice();
    }

    // MARK: - Bound device helpers

    /// <summary>The real bound device's latest record (never the simulated device).</summary>
    private BleDevice? BoundRecord =>
        HasBoundDevice && _store.TryGetValue(_s.SelectedDeviceId, out var d) ? d : null;

    private bool IsFresh(BleDevice d) => (_clock.Now - d.LastSeen).TotalSeconds < SignalLossTimeoutSeconds;

    private void RefreshTrackedDevice() =>
        TrackedDevice = IsSimulationMode && _simulatedDevice is not null ? _simulatedDevice : BoundRecord;

    private void ResetAutoUnlockFailures(string reason)
    {
        var wasSuspended = _autoUnlockSuspended;
        _consecutiveUnlockFailures = 0;
        _autoUnlockSuspended = false;
        _nextUnlockAllowed = DateTimeOffset.MinValue;
        OnPropertyChanged(nameof(IsAutoUnlockSuspended));
        if (wasSuspended)
        {
            AppendLog(EventKind.SystemState, "Auto-Unlock Re-enabled",
                $"{reason}. AuraSense will try unlocking again when your device is in range.");
            EvaluateProximityState();
        }
    }

    // MARK: - Device list maintenance

    private void PublishDiscoveredDevices(bool force)
    {
        if (!_deviceListDirty) return;
        var now = _clock.Now;
        if (!force && (now - _lastDeviceListPublish).TotalSeconds < DeviceListPublishIntervalSeconds) return;
        _lastDeviceListPublish = now;
        _deviceListDirty = false;
        var bound = _s.SelectedDeviceId;
        DiscoveredDevices = _store.Values
            .OrderByDescending(d => d.Id == bound)
            .ThenByDescending(d => d.IsPaired)
            .ThenByDescending(d => d.HasAdvertisedName)
            .ThenByDescending(d => d.SmoothedRssi)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Removes devices not heard for a while (BLE addresses rotate) and caps the list size. Keeps the bound device.</summary>
    private void PruneStaleDevices()
    {
        var now = _clock.Now;
        var bound = _s.SelectedDeviceId;
        var removed = _store.Values
            .Where(d => d.Id != bound && (now - d.LastSeen).TotalSeconds > StaleDeviceAgeSeconds)
            .Select(d => d.Id)
            .ToList();
        foreach (var id in removed) _store.Remove(id);

        if (_store.Count > MaxDiscoveredDevices)
        {
            var overflow = _store.Values.Where(d => d.Id != bound).OrderBy(d => d.LastSeen)
                .Take(_store.Count - MaxDiscoveredDevices).Select(d => d.Id).ToList();
            foreach (var id in overflow) _store.Remove(id);
            removed.AddRange(overflow);
        }
        foreach (var id in _filters.Keys.ToList())
        {
            if (id != bound && id != _simulatedId && !_store.ContainsKey(id)) _filters.Remove(id);
        }
        if (removed.Count > 0) _deviceListDirty = true;
    }

    // MARK: - Watchdog

    private void CheckWatchdogAndPauseExpiry()
    {
        PruneStaleDevices();
        PublishDiscoveredDevices(force: false);

        if (PauseUntil is { } until && _clock.Now >= until)
        {
            PauseUntil = null;
            AppendLog(EventKind.SystemState, "Scheduled Pause Ended", "Proximity monitoring is active again.");
            EvaluateProximityState();
        }

        if (!HasBoundDevice)
        {
            if (MonitoringEnabled && PauseUntil is null) ProximityState = ProximityState.Unconfigured;
            return;
        }

        // Signal loss uses the last real reading, or the engine start if the device was never seen.
        var id = _s.SelectedDeviceId;
        var lastSeen = _store.TryGetValue(id, out var rec) ? rec.LastSeen : _engineStart;
        var elapsed = (_clock.Now - lastSeen).TotalSeconds;
        if (elapsed <= SignalLossTimeoutSeconds) return;

        if (!_boundSignalLost)
        {
            _boundSignalLost = true;
            // The device has left: a manual lock no longer blocks auto-unlock on its return.
            _autoUnlockArmed = true;
            var floor = LockThresholdRssi - 10;
            if (rec is not null)
            {
                _store[id] = rec with { SmoothedRssi = floor };
                if (_filters.TryGetValue(id, out var f)) { f.Reset(floor); _filters[id] = f; }
                _deviceListDirty = true;
                RefreshTrackedDevice();
            }
            var name = SelectedDeviceName.Length == 0 ? "the bound device" : SelectedDeviceName;
            AppendLog(EventKind.SystemState, "Bound Device Signal Lost",
                rec is null
                    ? $"{name} has not been detected for {(int)elapsed}s since AuraSense started."
                    : $"No signal from {name} for {(int)elapsed}s.");
        }

        if (!MonitoringEnabled || PauseUntil is not null || IsCalibratingDeskSignal) return;
        if (_graceTimer is not null) return;

        var isLocked = _platform.RefreshScreenLockState();
        if (AutoLockEnabled && _autoLockArmed && !isLocked)
            StartGracePeriod((int)(LockThresholdRssi - 8), $"Signal lost for {(int)elapsed}s");
        else
            EvaluateProximityState();
    }

    // MARK: - RSSI processing & hysteresis state machine

    private void HandleReading(BleReading r)
    {
        if (r.Rssi >= 0 || r.Rssi <= -115) return;
        var isBound = r.Id == _s.SelectedDeviceId && HasBoundDevice;

        if (IsCalibratingDeskSignal && isBound && !IsSimulationMode)
        {
            _calibrationBuffer.Add(r.Rssi);
            DeskCalibrationSamplesCollected = _calibrationBuffer.Count;
        }

        var filter = _filters.TryGetValue(r.Id, out var f) ? f : new KalmanRssiFilter(r.Rssi);
        var smoothed = filter.Update(r.Rssi, SmoothingFactor);
        _filters[r.Id] = filter;

        var now = _clock.Now;
        var sample = new RssiSample(now, r.Rssi, smoothed);
        var isNew = !_store.TryGetValue(r.Id, out var existing);

        if (existing is not null)
        {
            var name = existing.Name;
            var hasName = existing.HasAdvertisedName;
            var category = existing.Category;
            if (r.HasName || existing.Name.StartsWith("BLE Device", StringComparison.Ordinal))
            {
                name = r.Name;
                hasName = existing.HasAdvertisedName || r.HasName;
                category = DeviceCategoryInfo.Infer(r.Name, r.ManufacturerSummary ?? existing.ManufacturerSummary);
            }
            _store[r.Id] = existing with
            {
                Name = name,
                HasAdvertisedName = hasName,
                Category = category,
                RawRssi = r.Rssi,
                SmoothedRssi = smoothed,
                TxPower = r.TxPower ?? existing.TxPower,
                IsConnected = r.IsConnected,
                IsPaired = existing.IsPaired || r.IsPaired,
                ManufacturerSummary = r.ManufacturerSummary ?? existing.ManufacturerSummary,
                LastSeen = now,
                RssiHistory = AppendHistory(existing.RssiHistory, sample),
            };
        }
        else
        {
            _store[r.Id] = new BleDevice
            {
                Id = r.Id,
                Name = r.Name,
                HasAdvertisedName = r.HasName,
                Category = DeviceCategoryInfo.Infer(r.Name, r.ManufacturerSummary),
                RawRssi = r.Rssi,
                SmoothedRssi = smoothed,
                TxPower = r.TxPower,
                IsConnected = r.IsConnected,
                IsPaired = r.IsPaired,
                ManufacturerSummary = r.ManufacturerSummary,
                LastSeen = now,
                RssiHistory = new[] { sample },
            };
        }
        _deviceListDirty = true;

        if (isNew && _store.Count > MaxDiscoveredDevices) PruneStaleDevices();
        PublishDiscoveredDevices(force: isNew && DiscoveredDevices.Count == 0);

        if (isBound)
        {
            _boundSignalLost = false;
            RefreshTrackedDevice();
            EvaluateProximityState();
        }
        BoundReading?.Invoke(r);
    }

    /// <summary>Raised after every reading of any device (the phone bridge watches Apple Continuity data).</summary>
    public event Action<BleReading>? BoundReading;

    private static IReadOnlyList<RssiSample> AppendHistory(IReadOnlyList<RssiSample> history, RssiSample sample)
    {
        var start = Math.Max(0, history.Count + 1 - HistoryLength);
        var list = new List<RssiSample>(HistoryLength);
        for (var i = start; i < history.Count; i++) list.Add(history[i]);
        list.Add(sample);
        return list;
    }

    public void EvaluateProximityState()
    {
        if (_isApplyingBinding) return;
        EnforceTrustedBinding();

        if (PauseUntil is { } until && _clock.Now < until)
        {
            ProximityState = ProximityState.Paused($"Until {until.ToLocalTime():t}");
            return;
        }
        if (!MonitoringEnabled)
        {
            CancelGracePeriod(null);
            ProximityState = ProximityState.Paused("Disabled by user");
            return;
        }
        if (!HasBoundDevice)
        {
            CancelGracePeriod(null);
            ProximityState = ProximityState.Unconfigured;
            return;
        }

        var deviceName = SelectedDeviceName.Length == 0 ? "your device" : SelectedDeviceName;
        var device = BoundRecord;
        if (device is null)
        {
            // Not seen since launch: never claim it is in range. The watchdog starts the
            // signal-loss grace period after the signal-loss timeout.
            if (_graceTimer is not null) return;
            ProximityState = _platform.IsScreenLocked
                ? ProximityState.Locked(null)
                : ProximityState.Paused($"Searching for {deviceName}…");
            return;
        }

        var fresh = IsFresh(device) && !_boundSignalLost;
        var smoothed = device.SmoothedRssi;
        var current = Rnd(smoothed);
        var isLocked = _platform.RefreshScreenLockState();

        if (fresh && !isLocked && smoothed > LockThresholdRssi)
        {
            // Present (even in the deadband) with the PC unlocked: re-arm so the next departure auto-locks again.
            _autoLockArmed = true;
        }
        if (!isLocked && !_autoUnlockArmed && (_clock.Now - _lastManualLock).TotalSeconds > 5)
        {
            // The user unlocked by hand after a manual lock; later (e.g. idle) locks may auto-unlock again.
            _autoUnlockArmed = true;
        }

        // Case 1: at or above the unlock threshold -> inside the Aura.
        if (smoothed >= UnlockThresholdRssi)
        {
            if (_graceTimer is not null) CancelGracePeriod($"Signal recovered to {current} dBm");
            if (fresh) _autoLockArmed = true;

            if (!isLocked)
            {
                ProximityState = ProximityState.Unlocked(current);
                return;
            }

            if (!AutoUnlockEnabled)
                ProximityState = ProximityState.Paused("Auto-unlock is off");
            else if (_autoUnlockSuspended)
                ProximityState = ProximityState.Paused("Auto-unlock stopped: stored password was rejected");
            else if (!_autoUnlockArmed)
                ProximityState = ProximityState.Paused($"Locked manually – auto-unlock resumes after {deviceName} leaves");
            else
            {
                ProximityState = ProximityState.Unlocked(current);
                var now = _clock.Now;
                if (fresh && !_unlockAttemptInFlight && now >= _nextUnlockAllowed
                    && (now - _lastUnlockTrigger).TotalSeconds >= _s.UnlockCooldownSeconds)
                {
                    AttemptAutoUnlock(device.Name, current);
                }
            }
            return;
        }

        // Case 2: at or below the lock threshold -> outside the Aura.
        if (smoothed <= LockThresholdRssi)
        {
            _autoUnlockArmed = true;
            int? shown = _boundSignalLost ? null : current;
            var justAutoLocked = (_clock.Now - _lastAutoLock).TotalSeconds < 5;

            if (isLocked || justAutoLocked)
            {
                CancelGracePeriod(null);
                ProximityState = ProximityState.Locked(shown);
            }
            else if (_graceTimer is not null)
                ProximityState = ProximityState.Grace(_graceRemaining, current);
            else if (AutoLockEnabled && _autoLockArmed)
                StartGracePeriod(current, _boundSignalLost
                    ? $"Signal lost from {deviceName}"
                    : $"Signal dropped to {current} dBm (≤ {(int)LockThresholdRssi} dBm)");
            else if (AutoLockEnabled)
                ProximityState = ProximityState.Paused($"Auto-lock resumes when {deviceName} returns");
            else
                ProximityState = ProximityState.Paused("Auto-lock is off");
            return;
        }

        // Case 3: in the hysteresis deadband.
        if (_graceTimer is not null)
            ProximityState = ProximityState.Grace(_graceRemaining, current);
        else if (isLocked)
            ProximityState = ProximityState.Locked(current);
        else
            ProximityState = ProximityState.Unlocked(current);
    }

    // MARK: - Auto-unlock attempts

    private async void AttemptAutoUnlock(string deviceName, int rssi)
    {
        _unlockAttemptInFlight = true;
        _lastUnlockTrigger = _clock.Now;
        if (WakeDisplayOnApproach) _platform.WakeDisplay();
        AppendLog(EventKind.Unlocked, $"Aura Entry Detected ({rssi} dBm)",
            $"Device '{deviceName}' crossed unlock threshold ({(int)UnlockThresholdRssi} dBm). Waking display & unlocking PC...", rssi);
        UnlockOutcome result;
        try
        {
            result = await _platform.UnlockAsync(deviceName, PlaySoundEffects, "proximity");
        }
        catch (Exception ex)
        {
            result = new UnlockOutcome(UnlockResultKind.Skipped, ex.Message);
        }
        _unlockAttemptInFlight = false;
        HandleAutoUnlockResult(result);
    }

    private void HandleAutoUnlockResult(UnlockOutcome result)
    {
        switch (result.Kind)
        {
            case UnlockResultKind.UnlockedSuccessfully:
            case UnlockResultKind.AlreadyUnlocked:
                _consecutiveUnlockFailures = 0;
                _nextUnlockAllowed = DateTimeOffset.MinValue;
                break;
            case UnlockResultKind.ServiceUnavailable:
                _nextUnlockAllowed = _clock.Now.AddSeconds(30);
                AppendLog(EventKind.Permission, "Auto-Unlock Blocked: Service Not Ready",
                    string.IsNullOrEmpty(result.Message)
                        ? "The AuraSense service or lock-screen component isn't running. Reinstall AuraSense or open Setup."
                        : result.Message);
                break;
            case UnlockResultKind.MissingPassword:
                _nextUnlockAllowed = _clock.Now.AddSeconds(30);
                AppendLog(EventKind.Permission, "Auto-Unlock Blocked: No Saved Password",
                    "Save your Windows account password on the Password page.");
                break;
            case UnlockResultKind.Skipped:
                // Nothing was submitted; retry soon without counting it against the password.
                _nextUnlockAllowed = _clock.Now.AddSeconds(5);
                AppendLog(EventKind.Diagnostics, "Auto-Unlock Skipped", result.Message);
                break;
            case UnlockResultKind.Failed:
                // Windows can confirm a correct unlock late; re-check before blaming the password.
                _unlockAttemptInFlight = true;
                _scheduler.After(TimeSpan.FromSeconds(3), () =>
                {
                    _unlockAttemptInFlight = false;
                    if (_platform.RefreshScreenLockState())
                        RecordRejectedPassword(result.Message);
                    else
                    {
                        _consecutiveUnlockFailures = 0;
                        _nextUnlockAllowed = DateTimeOffset.MinValue;
                    }
                    EvaluateProximityState();
                });
                return;
        }
        EvaluateProximityState();
    }

    private void RecordRejectedPassword(string reason)
    {
        _pendingPasswordChangedPrompt = true;
        _consecutiveUnlockFailures++;
        if (_consecutiveUnlockFailures >= MaxConsecutiveUnlockFailures)
        {
            _autoUnlockSuspended = true;
            OnPropertyChanged(nameof(IsAutoUnlockSuspended));
            AppendLog(EventKind.Permission, "Auto-Unlock Stopped: Stored Password Rejected",
                $"{reason}. The PC stayed locked after {_consecutiveUnlockFailures} attempts, so AuraSense will not submit it again. " +
                "Re-save your Windows password on the Password page (or re-bind your device) to resume.");
        }
        else
        {
            _nextUnlockAllowed = _clock.Now.AddSeconds(30);
            AppendLog(EventKind.Permission,
                $"Auto-Unlock Failed (Attempt {_consecutiveUnlockFailures} of {MaxConsecutiveUnlockFailures})",
                $"{reason}. Retrying once in 30s.");
        }
    }

    // MARK: - Grace period countdown

    private void StartGracePeriod(int triggerRssi, string reason)
    {
        _graceTimer?.Dispose();
        _graceRemaining = Math.Max(Rnd(LockGracePeriodSeconds), 1);
        ProximityState = ProximityState.Grace(_graceRemaining, triggerRssi);
        AppendLog(EventKind.GraceStarted, $"Departure Grace Timer Started ({_graceRemaining}s)", reason, triggerRssi);
        _graceTimer = _scheduler.Every(TimeSpan.FromSeconds(1), TickGracePeriod);
    }

    private void TickGracePeriod()
    {
        if (_graceTimer is null) return;

        if (!AutoLockEnabled || !MonitoringEnabled || PauseUntil is not null || !HasBoundDevice)
        {
            CancelGracePeriod(AutoLockEnabled ? null : "Auto-lock disabled");
            EvaluateProximityState();
            return;
        }

        // Only a fresh, real reading counts as "returned"; a stale strong value must not cancel the lock.
        if (BoundRecord is { } dev && !_boundSignalLost && IsFresh(dev) && dev.SmoothedRssi >= UnlockThresholdRssi)
        {
            CancelGracePeriod($"Returned within Aura ({(int)dev.SmoothedRssi} dBm)");
            EvaluateProximityState();
            return;
        }

        var latest = Rnd(BoundRecord?.SmoothedRssi ?? LockThresholdRssi);
        if (UserIsActive)
        {
            // Someone is typing or moving the mouse: they are at the PC, whatever the radio says.
            // Restart the countdown so the lock only happens after a full idle grace period.
            _graceRemaining = Math.Max(Rnd(LockGracePeriodSeconds), 1);
            ProximityState = ProximityState.Grace(_graceRemaining, latest);
            return;
        }

        _graceRemaining--;
        if (_graceRemaining > 0)
        {
            ProximityState = ProximityState.Grace(_graceRemaining, latest);
            return;
        }

        _graceTimer.Dispose();
        _graceTimer = null;
        var lockRes = _platform.LockWorkstation(SleepDisplayOnLock, PlaySoundEffects);
        int? shown = _boundSignalLost || BoundRecord is null ? null : latest;
        switch (lockRes.Kind)
        {
            case LockResultKind.Locked:
                // Lock once per departure: no further auto-lock until the device returns.
                _autoLockArmed = false;
                _lastAutoLock = _clock.Now;
                ProximityState = ProximityState.Locked(shown);
                AppendLog(EventKind.Locked, "Auto-Locked PC (Out of Aura)",
                    $"Device '{SelectedDeviceName}' stayed below {(int)LockThresholdRssi} dBm for {(int)LockGracePeriodSeconds}s.", shown);
                break;
            case LockResultKind.AlreadyLocked:
                _autoLockArmed = false;
                _lastAutoLock = _clock.Now;
                ProximityState = ProximityState.Locked(shown);
                break;
            default:
                AppendLog(EventKind.Permission, "Auto-Lock Failed", lockRes.Message, shown);
                EvaluateProximityState();
                break;
        }
    }

    private void CancelGracePeriod(string? reason)
    {
        var had = _graceTimer is not null;
        _graceTimer?.Dispose();
        _graceTimer = null;
        _graceRemaining = 0;
        if (had && reason is not null)
            AppendLog(EventKind.GraceCancelled, "Lock Countdown Cancelled", reason, BoundRecord?.RawRssi);
    }

    public bool IsGracePeriodActive => _graceTimer is not null;

    // MARK: - Activity log

    public void AppendLog(EventKind kind, string title, string detail, int? rssi = null)
    {
        ActivityLog.Insert(0, new ActivityLogEntry(_clock.Now, kind, title, detail, rssi));
        while (ActivityLog.Count > 200) ActivityLog.RemoveAt(ActivityLog.Count - 1);
    }

    private static int Rnd(double x) => (int)Math.Round(x, MidpointRounding.AwayFromZero);

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}

/// <summary>Pure maths of the desk calibration, kept separate so it can be tested on its own.</summary>
public static class DeskCalibration
{
    public sealed record Result(int BaselineRssi, double JitterDb, double UnlockThreshold, double LockThreshold, double SmoothingFactor, double GracePeriodSeconds);

    public static Result Compute(IReadOnlyList<double> samples)
    {
        var sorted = samples.OrderBy(x => x).ToArray();
        var count = (double)samples.Count;
        var mean = samples.Sum() / count;
        var median = sorted[sorted.Length / 2];
        var variance = samples.Sum(x => Math.Pow(x - mean, 2)) / Math.Max(count - 1.0, 1.0);
        var stdDev = Math.Max(Math.Sqrt(variance), 1.0);

        var baseline = (int)Math.Round(median, MidpointRounding.AwayFromZero);
        var jitter = Math.Round(stdDev * 10.0, MidpointRounding.AwayFromZero) / 10.0;

        // Unlock: 4–8 dB (1.8σ) below the desk median, so anywhere on the desk unlocks reliably.
        // Lock: 16–22 dB (4σ) below unlock, so sitting at the desk never false-locks.
        var unlockMargin = Math.Clamp(1.8 * stdDev, 4.0, 8.0);
        var gap = Math.Clamp(4.0 * stdDev, 16.0, 22.0);
        var unlock = Math.Clamp(Math.Round(median - unlockMargin, MidpointRounding.AwayFromZero), -80.0, -42.0);
        var lockT = Math.Min(Math.Max(Math.Round(unlock - gap, MidpointRounding.AwayFromZero), -94.0), unlock - 8.0);

        double alpha, grace;
        if (stdDev > 3.8) { alpha = 0.22; grace = 20.0; }
        else if (stdDev > 2.2) { alpha = 0.30; grace = 15.0; }
        else { alpha = 0.38; grace = 12.0; }

        return new Result(baseline, jitter, unlock, lockT, alpha, grace);
    }
}
