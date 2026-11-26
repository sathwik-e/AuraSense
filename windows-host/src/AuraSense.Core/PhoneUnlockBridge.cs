namespace AuraSense.Core;

/// <summary>Stores the bridge pairing token (DPAPI-protected file on Windows).</summary>
public interface ITokenStore
{
    string? Load();
    /// <summary>Returns an error message, or null on success.</summary>
    string? Save(string token);
}

/// <summary>
/// The phone-unlock feature: pairing token, the LAN listener, the unlock policy (throttle, device-in-range
/// gate) and Continuity wake. Windows only allows the lock screen to be unlocked this way; it does not let
/// apps fill its secure password prompts (UAC, Windows Security), so a request on an unlocked PC is refused.
/// </summary>
public sealed class PhoneUnlockBridge : ObservableObject, IDisposable
{
    private const double FillThrottleSeconds = 1.5;

    private readonly AuraSettings _s;
    private readonly ProximityEngine _engine;
    private readonly IProximityPlatform _platform;
    private readonly ITokenStore _tokens;
    private readonly IClock _clock;
    private readonly Action<Action> _post;
    private readonly PhoneBridgeServer _server;
    private DateTimeOffset _lastFill = DateTimeOffset.MinValue;
    private bool _continuityWasUnlocked;

    public event Action? SaveRequested;

    /// <param name="post">Marshals work onto the engine thread (the listener runs on the thread pool).</param>
    public PhoneUnlockBridge(AuraSettings settings, ProximityEngine engine, IProximityPlatform platform, ITokenStore tokens,
        Action<Action> post, IClock? clock = null)
    {
        _s = settings;
        _engine = engine;
        _platform = platform;
        _tokens = tokens;
        _post = post;
        _clock = clock ?? SystemClock.Instance;

        var stored = tokens.Load();
        if (PairingToken.IsWellFormed(stored))
        {
            _token = stored!;
        }
        else
        {
            _token = PairingToken.Generate();
            var err = tokens.Save(_token);
            if (err is not null) LastEvent = $"Pairing token could not be saved ({err}); it will change on next launch.";
        }

        var router = new PhoneBridgeRouter(() => _token, trigger =>
        {
            var tcs = new TaskCompletionSource<FillOutcome>();
            _post(async () =>
            {
                try { tcs.SetResult(await PerformFillAsync(trigger)); }
                catch (Exception ex) { tcs.SetResult(new FillOutcome(FillStatus.Blocked, ex.Message)); }
            });
            return tcs.Task;
        });
        _server = new PhoneBridgeServer(router);
        _server.StatusChanged += s => _post(() => ListenerStatus = s);
        _engine.BoundReading += OnReading;
        LocalIPAddress = PhoneBridgeServer.ResolveLocalIPAddress();
    }

    private string _token;
    public string Token => _token;

    private string _localIp = "127.0.0.1";
    public string LocalIPAddress
    {
        get => _localIp;
        private set
        {
            if (!SetProperty(ref _localIp, value)) return;
            OnPropertyChanged(nameof(PageUrl));
            OnPropertyChanged(nameof(ApiUrl));
            OnPropertyChanged(nameof(ApiBaseUrl));
        }
    }

    private string _listenerStatus = "Stopped";
    public string ListenerStatus { get => _listenerStatus; private set => SetProperty(ref _listenerStatus, value); }

    private string _lastEvent = "Ready — waiting for a tokenized request from your phone";
    public string LastEvent { get => _lastEvent; private set => SetProperty(ref _lastEvent, value); }

    private bool _continuityUnlocked;
    public bool ContinuityPhoneUnlocked { get => _continuityUnlocked; private set => SetProperty(ref _continuityUnlocked, value); }

    public bool IsListening => _server.IsListening;
    public int Port => _s.BridgePort;
    private string BaseUrl => $"http://{LocalIPAddress}:{Port}";
    /// <summary>Tokenized page URL for the phone's Home Screen bookmark.</summary>
    public string PageUrl => $"{BaseUrl}/unlock?t={_token}";
    /// <summary>Tokenized POST endpoint for an iOS Shortcut / Android HTTP shortcut.</summary>
    public string ApiUrl => $"{BaseUrl}/api/v1/unlock?t={_token}";
    /// <summary>POST endpoint without the token, for Shortcuts that send the header instead.</summary>
    public string ApiBaseUrl => $"{BaseUrl}/api/v1/unlock";

    public bool IsEnabled
    {
        get => _s.BridgeEnabled;
        set
        {
            if (_s.BridgeEnabled == value) return;
            _s.BridgeEnabled = value;
            OnPropertyChanged();
            SaveRequested?.Invoke();
            ApplyEnabledState();
        }
    }

    public bool RequireDeviceInRange
    {
        get => _s.BridgeRequireDeviceInRange;
        set { if (_s.BridgeRequireDeviceInRange == value) return; _s.BridgeRequireDeviceInRange = value; OnPropertyChanged(); SaveRequested?.Invoke(); }
    }

    public bool AllowContinuityWake
    {
        get => _s.AllowContinuityWake;
        set { if (_s.AllowContinuityWake == value) return; _s.AllowContinuityWake = value; OnPropertyChanged(); SaveRequested?.Invoke(); }
    }

    public void ApplyEnabledState()
    {
        if (_s.BridgeEnabled)
        {
            if (!_server.IsListening) _server.Start(_s.BridgePort);
        }
        else
        {
            _server.Stop();
            LastEvent = $"Phone Unlock paused — port {_s.BridgePort} closed.";
        }
        OnPropertyChanged(nameof(IsListening));
    }

    /// <summary>Re-reads the LAN address (it changes with the network). Call every ~10 s.</summary>
    public void RefreshNetwork()
    {
        LocalIPAddress = PhoneBridgeServer.ResolveLocalIPAddress();
        if (_s.BridgeEnabled && !_server.IsListening) _server.Start(_s.BridgePort);
        OnPropertyChanged(nameof(IsListening));
    }

    /// <summary>Replaces the pairing token. Existing bookmarks and Shortcuts stop working.</summary>
    public void RegenerateToken()
    {
        var fresh = PairingToken.Generate();
        var err = _tokens.Save(fresh);
        LastEvent = err is null
            ? "Pairing token regenerated. Re-add the phone bookmark / Shortcut."
            : $"New pairing token is active for this session only (save failed: {err}).";
        _token = fresh;
        OnPropertyChanged(nameof(Token));
        OnPropertyChanged(nameof(PageUrl));
        OnPropertyChanged(nameof(ApiUrl));
    }

    // MARK: - Continuity wake

    private void OnReading(BleReading r)
    {
        if (!_engine.HasBoundDevice || r.Id != _engine.SelectedDeviceId || r.ManufacturerData is null) return;
        var unlocked = ContinuityNearbyInfo.ParseUnlocked(r.ManufacturerData);
        if (unlocked is null) return;
        var was = _continuityWasUnlocked;
        _continuityWasUnlocked = unlocked.Value;
        ContinuityPhoneUnlocked = unlocked.Value;
        if (IsEnabled && AllowContinuityWake && !was && unlocked.Value
            && r.Rssi >= (int)_engine.UnlockThresholdRssi && _platform.RefreshScreenLockState())
        {
            _ = PerformFillAsync("iPhone Continuity BLE Wake");
        }
    }

    // MARK: - Unlock policy

    private FillOutcome Blocked(string msg)
    {
        LastEvent = msg;
        return new FillOutcome(FillStatus.Blocked, msg);
    }

    public async Task<FillOutcome> PerformFillAsync(string trigger)
    {
        if (!IsEnabled) return new FillOutcome(FillStatus.Blocked, "Phone Unlock is paused.");
        if ((_clock.Now - _lastFill).TotalSeconds <= FillThrottleSeconds)
            return new FillOutcome(FillStatus.Throttled, "Throttled – try again in a moment.");
        if (RequireDeviceInRange && !_engine.IsBoundDevicePresent)
            return Blocked("Blocked: bound Bluetooth device is not in range (or no device is bound).");
        if (!_platform.RefreshScreenLockState())
            return Blocked("PC is already unlocked — nothing to do. Windows doesn't let apps fill its secure password prompts.");

        _lastFill = _clock.Now;
        var result = await _platform.UnlockAsync(_engine.TrackedDevice?.Name ?? _engine.SelectedDeviceName, _engine.PlaySoundEffects, trigger);
        switch (result.Kind)
        {
            case UnlockResultKind.UnlockedSuccessfully:
                var ok = $"Unlocked the Windows lock screen via {trigger}";
                LastEvent = ok;
                _engine.AppendLog(EventKind.Unlocked, $"PC Unlocked ({trigger})", ok, _engine.TrackedDevice?.RawRssi);
                return new FillOutcome(FillStatus.Filled, ok);
            case UnlockResultKind.AlreadyUnlocked:
                return Blocked("PC was already unlocked — nothing to do.");
            case UnlockResultKind.ServiceUnavailable:
                return Blocked("Blocked: the AuraSense service isn't ready. " + result.Message);
            case UnlockResultKind.MissingPassword:
                return Blocked("Blocked: save your Windows password in AuraSense › Password first.");
            case UnlockResultKind.Skipped:
                return Blocked("Unlock skipped: " + result.Message);
            default:
                return Blocked("Unlock failed: " + result.Message);
        }
    }

    public void Dispose()
    {
        _engine.BoundReading -= OnReading;
        _server.Dispose();
    }
}
