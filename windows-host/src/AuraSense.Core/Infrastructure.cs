using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AuraSense.Core;

/// <summary>Minimal INotifyPropertyChanged base used by every view model.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

/// <summary>Wall clock, injectable so the engine can be driven deterministically in tests.</summary>
public interface IClock
{
    DateTimeOffset Now { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    public DateTimeOffset Now => DateTimeOffset.Now;
}

/// <summary>
/// Runs callbacks on the engine's thread. The Windows app backs this with UI-thread timers;
/// tests use a manual scheduler that advances virtual time.
/// </summary>
public interface IScheduler
{
    IDisposable Every(TimeSpan interval, Action action);
    IDisposable After(TimeSpan delay, Action action);
}

/// <summary>Persisted user settings (the Windows counterpart of the macOS UserDefaults keys).</summary>
public sealed class AuraSettings
{
    // Proximity
    public bool MonitoringEnabled { get; set; } = true;
    public string SelectedDeviceId { get; set; } = "";
    public string SelectedDeviceName { get; set; } = "";
    public string SelectedDeviceCategory { get; set; } = nameof(DeviceCategory.Phone);
    public double UnlockThresholdRssi { get; set; } = -62.0;
    public double LockThresholdRssi { get; set; } = -76.0;
    public int NotedDeskRssi { get; set; } = -56;
    public bool HasNotedDeskRssi { get; set; }
    public double NotedDeskJitterDb { get; set; } = 2.1;
    public double LockGracePeriodSeconds { get; set; } = 15.0;
    public double UnlockCooldownSeconds { get; set; } = 5.0;
    public double SignalLossTimeoutSeconds { get; set; } = 30.0;
    public bool LockOnlyWhenIdle { get; set; } = true;
    public double SmoothingFactor { get; set; } = 0.32;
    public bool AutoUnlockEnabled { get; set; } = true;
    public bool AutoLockEnabled { get; set; } = true;
    public bool SleepDisplayOnLock { get; set; }
    public bool WakeDisplayOnApproach { get; set; } = true;
    public bool PlaySoundEffects { get; set; } = true;
    public bool OnlyShowNamedDevices { get; set; }
    public bool HasCompletedOnboarding { get; set; }
    public bool MigratedTimingsV13 { get; set; }

    // Behaviour
    public bool LaunchAtLogin { get; set; } = true;
    public bool CloseToTray { get; set; } = true;

    // Sound & animation
    public string UnlockSoundId { get; set; } = "aura:bloom";
    public string LockSoundId { get; set; } = "windows:Windows Navigation Start";
    public double SoundVolume { get; set; } = 0.8;
    public double SoundMaxPlaybackSeconds { get; set; } = 8;
    public bool ShowUnlockAnimation { get; set; } = true;
    public bool CelebrateManualUnlocks { get; set; }
    public string UnlockAnimationStyle { get; set; } = "eclipse";

    // Phone bridge
    public bool BridgeEnabled { get; set; } = true;
    public bool BridgeRequireDeviceInRange { get; set; } = true;
    public bool AllowContinuityWake { get; set; } = true;
    public int BridgePort { get; set; } = 8765;

    // Updates
    public bool AutoCheckUpdates { get; set; } = true;
    public DateTimeOffset? LastUpdateCheck { get; set; }
    public string? SkippedVersion { get; set; }
}

/// <summary>Loads and atomically saves <see cref="AuraSettings"/> as JSON.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string FilePath { get; }

    public SettingsStore(string filePath) => FilePath = filePath;

    public AuraSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<AuraSettings>(json, Options) ?? new AuraSettings();
            }
        }
        catch (Exception)
        {
            // A corrupt file falls back to defaults; the next save rewrites it.
        }
        return new AuraSettings();
    }

    public void Save(AuraSettings settings)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
