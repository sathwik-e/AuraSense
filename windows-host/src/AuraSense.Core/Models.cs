using System.Text.Json.Serialization;

namespace AuraSense.Core;

// MARK: - Device category & classification

/// <summary>What kind of Bluetooth device a reading came from (drives the icon and wording).</summary>
public enum DeviceCategory
{
    Phone,
    Watch,
    Audio,
    Tablet,
    Computer,
    SecurityKey,
    GenericBle,
}

public static class DeviceCategoryInfo
{
    public static string DisplayName(this DeviceCategory c) => c switch
    {
        DeviceCategory.Phone => "Phone",
        DeviceCategory.Watch => "Watch",
        DeviceCategory.Audio => "Earbuds / Audio",
        DeviceCategory.Tablet => "Tablet",
        DeviceCategory.Computer => "Computer",
        DeviceCategory.SecurityKey => "Security Key / Tag",
        _ => "BLE Peripheral",
    };

    /// <summary>Segoe Fluent Icons glyph for the category.</summary>
    public static string Glyph(this DeviceCategory c) => c switch
    {
        DeviceCategory.Phone => "",       // CellPhone
        DeviceCategory.Watch => "",       // Stopwatch-ish
        DeviceCategory.Audio => "",       // Headphone
        DeviceCategory.Tablet => "",      // Tablet
        DeviceCategory.Computer => "",    // DeviceLaptopNoPic
        DeviceCategory.SecurityKey => "", // Permissions (key)
        _ => "",                          // Bluetooth
    };

    /// <summary>Port of <c>DeviceCategory.infer</c>, extended for Android phones and Windows names.</summary>
    public static DeviceCategory Infer(string name, string? manufacturerSummary = null)
    {
        var lower = name.ToLowerInvariant();
        if (lower.Contains("iphone") || lower.Contains("pixel") || lower.Contains("galaxy s") || lower.Contains("galaxy z")
            || lower.Contains("oneplus") || lower.Contains("redmi") || lower.Contains("phone"))
            return DeviceCategory.Phone;
        if (lower.Contains("watch"))
            return DeviceCategory.Watch;
        if (lower.Contains("airpod") || lower.Contains("beats") || lower.Contains("buds") || lower.Contains("headphone")
            || lower.Contains("earbud") || lower.Contains("wh-") || lower.Contains("wf-"))
            return DeviceCategory.Audio;
        if (lower.Contains("ipad") || lower.Contains("tab "))
            return DeviceCategory.Tablet;
        if (lower.Contains("macbook") || lower.Contains("imac") || lower.Contains("mac ") || lower.Contains("laptop")
            || lower.Contains("desktop-") || lower.Contains("surface"))
            return DeviceCategory.Computer;
        if (lower.Contains("tag") || lower.Contains("key") || lower.Contains("tile") || lower.Contains("yubi") || lower.Contains("beacon"))
            return DeviceCategory.SecurityKey;
        var mfg = manufacturerSummary?.ToLowerInvariant();
        if (mfg is not null && (mfg.Contains("apple") || mfg.Contains("samsung") || mfg.Contains("google")))
            return DeviceCategory.Phone;
        return DeviceCategory.GenericBle;
    }

    public static DeviceCategory Parse(string? raw) =>
        Enum.TryParse<DeviceCategory>(raw, ignoreCase: true, out var c) ? c : DeviceCategory.Phone;
}

// MARK: - RSSI sample & signal filtering

public readonly record struct RssiSample(DateTimeOffset Timestamp, int RawRssi, double SmoothedRssi);

/// <summary>
/// 1D Kalman + exponential moving average filter that smooths noisy Bluetooth RSSI readings and
/// prevents rapid lock/unlock oscillation near the boundary. Identical maths to the macOS build.
/// </summary>
public struct KalmanRssiFilter
{
    private double _estimate;
    private double _errorCovariance;
    public double ProcessNoise;
    public double MeasurementNoise;

    public KalmanRssiFilter(double initialEstimate = -65.0, double processNoise = 1.2, double measurementNoise = 6.5)
    {
        _estimate = initialEstimate;
        _errorCovariance = 4.0;
        ProcessNoise = processNoise;
        MeasurementNoise = measurementNoise;
    }

    public double Estimate => _estimate;

    public double Update(double measurement, double? alphaOverride = null)
    {
        // Prediction step
        var predictedError = _errorCovariance + ProcessNoise;
        // Kalman gain
        var gain = predictedError / (predictedError + MeasurementNoise);
        var kalmanEstimate = _estimate + gain * (measurement - _estimate);
        _errorCovariance = (1.0 - gain) * predictedError;

        if (alphaOverride is double alpha)
        {
            var a = Math.Clamp(alpha, 0.05, 0.95);
            _estimate = a * measurement + (1.0 - a) * kalmanEstimate;
        }
        else
        {
            _estimate = kalmanEstimate;
        }
        return _estimate;
    }

    public void Reset(double value)
    {
        _estimate = value;
        _errorCovariance = 4.0;
    }
}

// MARK: - Discovered BLE device

/// <summary>
/// A Bluetooth device AuraSense has heard. <see cref="Id"/> is stable for paired devices
/// (<c>aep:&lt;Windows device id&gt;</c>) and for devices with a fixed address (<c>addr:&lt;hex&gt;</c>).
/// Unpaired phones rotate their address, which is why Setup asks you to pair the phone first.
/// </summary>
public sealed record BleDevice
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool HasAdvertisedName { get; init; }
    public DeviceCategory Category { get; init; }
    public int RawRssi { get; init; }
    public double SmoothedRssi { get; init; }
    public int? TxPower { get; init; }
    public bool IsConnected { get; init; }
    public bool IsPaired { get; init; }
    public string? ManufacturerSummary { get; init; }
    public DateTimeOffset LastSeen { get; init; }
    public IReadOnlyList<RssiSample> RssiHistory { get; init; } = Array.Empty<RssiSample>();

    /// <summary>Approximate distance in metres using a log-distance path-loss model.</summary>
    public double EstimatedDistanceMeters
    {
        get
        {
            var referencePower = (double)(TxPower ?? -59);
            var rssi = Math.Clamp(SmoothedRssi, -100.0, -25.0);
            const double pathLossExponent = 2.2;
            var distance = Math.Pow(10.0, (referencePower - rssi) / (10.0 * pathLossExponent));
            return Math.Clamp(distance, 0.1, 25.0);
        }
    }

    public string FormattedDistance
    {
        get
        {
            var d = EstimatedDistanceMeters;
            if (d < 1.0) return $"{d:0.0} m (Immediate)";
            if (d < 3.5) return $"{d:0.0} m (Near)";
            return $"{d:0.0} m (Far)";
        }
    }

    public int SignalQualityBars => SmoothedRssi switch
    {
        >= -58 => 4,
        >= -68 => 3,
        >= -78 => 2,
        _ => 1,
    };

    public string ShortId => Id.Length <= 12 ? Id : Id[..12] + "…";
}

// MARK: - Proximity engine state

public enum ProximityKind
{
    Unconfigured,
    Paused,
    UnlockedInRange,
    GracePeriodCountdown,
    LockedOutOfRange,
}

public sealed record ProximityState(ProximityKind Kind, string? Reason = null, int? Rssi = null, int RemainingSeconds = 0)
{
    public static readonly ProximityState Unconfigured = new(ProximityKind.Unconfigured);
    public static ProximityState Paused(string reason) => new(ProximityKind.Paused, Reason: reason);
    public static ProximityState Unlocked(int rssi) => new(ProximityKind.UnlockedInRange, Rssi: rssi);
    public static ProximityState Grace(int remaining, int rssi) => new(ProximityKind.GracePeriodCountdown, Rssi: rssi, RemainingSeconds: remaining);
    public static ProximityState Locked(int? lastRssi) => new(ProximityKind.LockedOutOfRange, Rssi: lastRssi);

    public string Title => Kind switch
    {
        ProximityKind.Unconfigured => "No device selected",
        ProximityKind.Paused => "Paused",
        ProximityKind.UnlockedInRange => "Nearby · Unlocked",
        ProximityKind.GracePeriodCountdown => $"Locking in {RemainingSeconds}s",
        _ => "Away · Locked",
    };

    public string Subtitle => Kind switch
    {
        ProximityKind.Unconfigured => "Select your phone, watch, or BLE key under Device to activate proximity security.",
        ProximityKind.Paused => $"Automatic locking and unlocking is suspended: {Reason}.",
        ProximityKind.UnlockedInRange => $"Signal strong at {Rssi} dBm. Your PC remains unlocked while you are nearby.",
        ProximityKind.GracePeriodCountdown => $"Signal dropped to {Rssi} dBm. Waiting {RemainingSeconds}s before locking your PC.",
        _ => Rssi is int r
            ? $"Signal at {r} dBm is below threshold. Approaching will automatically wake and unlock."
            : "Device signal lost. Approaching with your device will wake and unlock your PC.",
    };

    /// <summary>Segoe Fluent Icons glyph for the state.</summary>
    public string Glyph => Kind switch
    {
        ProximityKind.Unconfigured => "",       // Bluetooth
        ProximityKind.Paused => "",             // Pause
        ProximityKind.UnlockedInRange => "",    // Unlock
        ProximityKind.GracePeriodCountdown => "", // Stopwatch
        _ => "",                                // Lock
    };

    public bool IsAttention => Kind == ProximityKind.GracePeriodCountdown;
}

// MARK: - Presets & activity log

public enum ProximityPreset
{
    DeskTight,
    StandardOffice,
    StudioRoom,
    Custom,
}

public static class ProximityPresetInfo
{
    public static readonly ProximityPreset[] Selectable = { ProximityPreset.DeskTight, ProximityPreset.StandardOffice, ProximityPreset.StudioRoom };

    public static string DisplayName(this ProximityPreset p) => p switch
    {
        ProximityPreset.DeskTight => "Desk Focus (1.5m)",
        ProximityPreset.StandardOffice => "Standard Workspace (3m)",
        ProximityPreset.StudioRoom => "Studio / Room (5m)",
        _ => "Custom Calibration",
    };

    public static double UnlockRssi(this ProximityPreset p) => p switch
    {
        ProximityPreset.DeskTight => -56,
        ProximityPreset.StandardOffice => -64,
        ProximityPreset.StudioRoom => -70,
        _ => -64,
    };

    public static double LockRssi(this ProximityPreset p) => p switch
    {
        ProximityPreset.DeskTight => -74,
        ProximityPreset.StandardOffice => -82,
        ProximityPreset.StudioRoom => -90,
        _ => -82,
    };

    public static double GracePeriod(this ProximityPreset p) => p switch
    {
        ProximityPreset.DeskTight => 10,
        ProximityPreset.StandardOffice => 15,
        ProximityPreset.StudioRoom => 20,
        _ => 15,
    };

    public static string Description(this ProximityPreset p) => p switch
    {
        ProximityPreset.DeskTight => "Locks quickly as soon as you step away from your desk.",
        ProximityPreset.StandardOffice => "Balanced hysteresis gap ideal for daily phone & watch use.",
        ProximityPreset.StudioRoom => "Wider roaming radius so you can move around your room without locking.",
        _ => "Fine-tuned thresholds configured manually.",
    };
}

public enum EventKind
{
    Unlocked,
    Locked,
    GraceStarted,
    GraceCancelled,
    DeviceBound,
    Permission,
    SystemState,
    Diagnostics,
}

public static class EventKindInfo
{
    public static string DisplayName(this EventKind k) => k switch
    {
        EventKind.Unlocked => "Unlocked",
        EventKind.Locked => "Locked",
        EventKind.GraceStarted => "Grace Timer",
        EventKind.GraceCancelled => "Grace Cancelled",
        EventKind.DeviceBound => "Device Bound",
        EventKind.Permission => "Permissions",
        EventKind.SystemState => "System Event",
        _ => "Diagnostics",
    };

    public static string Glyph(this EventKind k) => k switch
    {
        EventKind.Unlocked => "",
        EventKind.Locked => "",
        EventKind.GraceStarted => "",
        EventKind.GraceCancelled => "",
        EventKind.DeviceBound => "",
        EventKind.Permission => "",
        EventKind.SystemState => "",
        _ => "",
    };

    /// <summary>Only the two states that need attention get colour (orange, red), like the macOS palette.</summary>
    public static bool IsWarning(this EventKind k) => k == EventKind.GraceStarted;
    public static bool IsError(this EventKind k) => k == EventKind.Permission;
}

public sealed record ActivityLogEntry(DateTimeOffset Timestamp, EventKind Kind, string Title, string Detail, int? Rssi = null)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm:ss");
    public string KindText => Kind.DisplayName();
    public string Glyph => Kind.Glyph();
    public string? RssiText => Rssi is int r ? $"{r} dBm" : null;
}

/// <summary>Authoritative copy of the trusted (bound) device, held by the AuraSense service.</summary>
public sealed record TrustedDeviceRecord(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("category")] string Category);
