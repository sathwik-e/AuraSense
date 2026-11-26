namespace AuraSense.Core;

// Interfaces the proximity engine needs from the operating system. The Windows app implements
// them with Win32/WinRT and the AuraSense service; the tests implement them with fakes.

public enum LockResultKind { Locked, AlreadyLocked, Failed }

public sealed record LockOutcome(LockResultKind Kind, string Message = "");

public enum UnlockResultKind
{
    UnlockedSuccessfully,
    AlreadyUnlocked,
    /// <summary>The AuraSense service or its lock-screen component is not available (macOS: Accessibility missing).</summary>
    ServiceUnavailable,
    /// <summary>No Windows password is saved for this account (macOS: Keychain empty).</summary>
    MissingPassword,
    /// <summary>Nothing was submitted. Not evidence that the stored password is wrong.</summary>
    Skipped,
    /// <summary>The password was submitted but Windows did not confirm the unlock.</summary>
    Failed,
}

public sealed record UnlockOutcome(UnlockResultKind Kind, string Message = "")
{
    public static readonly UnlockOutcome Success = new(UnlockResultKind.UnlockedSuccessfully);
}

public interface IProximityPlatform
{
    /// <summary>Last known lock state (cheap).</summary>
    bool IsScreenLocked { get; }

    /// <summary>Re-reads the real session lock state and returns it.</summary>
    bool RefreshScreenLockState();

    /// <summary>Seconds since the last keyboard or mouse input in this session.</summary>
    double SecondsSinceUserInput { get; }

    LockOutcome LockWorkstation(bool sleepDisplay, bool playChime);

    /// <summary>Asks the AuraSense service to unlock the lock screen. Completes once Windows confirms or refuses.</summary>
    Task<UnlockOutcome> UnlockAsync(string? deviceName, bool playChime, string trigger);

    /// <summary>Wakes sleeping displays (including external monitors) before an unlock.</summary>
    void WakeDisplay();

    void PlayCalibrationComplete();

    /// <summary>When AuraSense itself last unlocked this session (as confirmed by the service).</summary>
    DateTimeOffset LastAuraSenseUnlock { get; }

    string LastActionSummary { get; }
}

public sealed record AuthorityResult(bool Ok, string? Error = null, bool Unreachable = false)
{
    public static readonly AuthorityResult Success = new(true);
}

/// <summary>
/// Holds the tamper-resistant trusted-device binding. On Windows this is the AuraSense service:
/// it keeps the record where only SYSTEM can write and re-verifies the account password itself.
/// </summary>
public interface ITrustAuthority
{
    bool IsAvailable { get; }
    Task<AuthorityResult> SetBindingAsync(TrustedDeviceRecord record, string? authPassword);
    Task<AuthorityResult> ClearBindingAsync(string authPassword);
}

public enum ProtectedActionKind
{
    ChangeTrustedDevice,
    UnbindTrustedDevice,
    StopAuraSenseCompletely,
    DisableBackgroundProtection,
    ChangeStoredPassword,
    RemoveStoredPassword,
    ChangeLockScreenSetting,
}

/// <summary>Security-sensitive actions that require the user to type their Windows account password.</summary>
public sealed record ProtectedAction(ProtectedActionKind Kind, string? From = null, string? To = null)
{
    public static ProtectedAction ChangeDevice(string from, string to) => new(ProtectedActionKind.ChangeTrustedDevice, from, to);
    public static ProtectedAction Unbind(string name) => new(ProtectedActionKind.UnbindTrustedDevice, name);

    public string Title => Kind switch
    {
        ProtectedActionKind.ChangeTrustedDevice => "Change Trusted Device",
        ProtectedActionKind.UnbindTrustedDevice => "Remove Trusted Device",
        ProtectedActionKind.StopAuraSenseCompletely => "Stop AuraSense Completely",
        ProtectedActionKind.DisableBackgroundProtection => "Turn Off Background Protection",
        ProtectedActionKind.ChangeStoredPassword => "Change Saved Password",
        ProtectedActionKind.RemoveStoredPassword => "Remove Saved Password",
        _ => "Change Lock Screen Setting",
    };

    public string Explanation => Kind switch
    {
        ProtectedActionKind.ChangeTrustedDevice => $"Replace “{From}” with “{To}” as the device that locks and unlocks this PC.",
        ProtectedActionKind.UnbindTrustedDevice => $"Stop using “{From}” to lock and unlock this PC.",
        ProtectedActionKind.StopAuraSenseCompletely => "Quit AuraSense fully. Proximity lock and unlock stop until AuraSense is opened again.",
        ProtectedActionKind.DisableBackgroundProtection => "AuraSense will no longer keep running after Quit or relaunch itself if it is closed.",
        ProtectedActionKind.ChangeStoredPassword => "Confirm it's you before replacing the password AuraSense uses to unlock this PC.",
        ProtectedActionKind.RemoveStoredPassword => "Confirm it's you before removing the password AuraSense uses to unlock this PC.",
        _ => "This changes how the Windows lock screen behaves for everyone on this PC.",
    };

    public string ConfirmLabel => Kind switch
    {
        ProtectedActionKind.ChangeTrustedDevice => "Change Device",
        ProtectedActionKind.UnbindTrustedDevice => "Remove Device",
        ProtectedActionKind.StopAuraSenseCompletely => "Stop AuraSense",
        ProtectedActionKind.DisableBackgroundProtection => "Turn Off",
        ProtectedActionKind.ChangeStoredPassword => "Continue",
        ProtectedActionKind.RemoveStoredPassword => "Remove Password",
        _ => "Apply",
    };
}

/// <summary>Dialogs the engine needs. Implemented by the Windows UI.</summary>
public interface IEngineUi
{
    /// <summary>Shows the hardened password panel. Returns the password only after Windows verified it, otherwise null.</summary>
    Task<string?> RequestAccountPasswordAsync(ProtectedAction action);

    /// <summary>Explains the "fresh AuraSense unlock" rule. Returns true if the user chose Lock Now.</summary>
    Task<bool> ExplainDeviceChangeAsync(string action, string deviceName);

    /// <summary>Asks whether the Windows password changed (shown after the user unlocked by hand).</summary>
    void ShowPasswordRejectedPrompt();
}

public enum BluetoothRadioState { Unknown, On, Off, Unsupported, Unauthorized }

/// <summary>One Bluetooth reading: an advertisement or a signal-strength update of a paired device.</summary>
public sealed record BleReading(
    string Id,
    string Name,
    bool HasName,
    int Rssi,
    int? TxPower = null,
    bool IsConnected = false,
    bool IsPaired = false,
    string? ManufacturerSummary = null,
    byte[]? ManufacturerData = null);

public interface IBleScanner
{
    event Action<BleReading>? ReadingReceived;
    event Action? StateChanged;

    BluetoothRadioState State { get; }
    bool IsScanning { get; }
    void Start();
    void Stop();
}

public static class BluetoothStateText
{
    public static string Describe(BluetoothRadioState s, bool scanning) => s switch
    {
        BluetoothRadioState.On => scanning ? "Powered On & Scanning" : "Powered On",
        BluetoothRadioState.Off => "Bluetooth Turned Off",
        BluetoothRadioState.Unauthorized => "Bluetooth Access Denied",
        BluetoothRadioState.Unsupported => "Bluetooth LE Unsupported",
        _ => "Starting Bluetooth…",
    };
}
