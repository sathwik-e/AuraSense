using System.ComponentModel;
using AuraSense.Core;

namespace AuraSense.UI;

/// <summary>A sound the user can pick for unlock or lock.</summary>
public sealed record SoundOption(string Id, string Name, string Group)
{
    public static readonly SoundOption None = new("none", "No Sound", "");
    public override string ToString() => Name;
}

/// <summary>Lists, imports and plays sounds (Windows: C:\Windows\Media, AuraSense chimes, imported files).</summary>
public interface ISoundLibrary
{
    event Action? Changed;
    IReadOnlyList<SoundOption> All { get; }
    IReadOnlyList<SoundOption> Custom { get; }
    void Play(string id);
    void PlayUnlock();
    void PlayLock();
    /// <summary>Copies an audio file into AuraSense's folder. Returns the new id, or throws with a readable message.</summary>
    string Import(string path);
    void Delete(string id);
}

/// <summary>Background update checks against GitHub Releases.</summary>
public interface IUpdateService : INotifyPropertyChanged
{
    string StatusText { get; }
    bool IsBusy { get; }
    bool AutoCheck { get; set; }
    Task CheckAsync(bool userInitiated);
}

/// <summary>What the app last heard from the AuraSense service.</summary>
public sealed class ServiceState : ObservableObject
{
    private bool _reachable;
    public bool Reachable { get => _reachable; set { if (SetProperty(ref _reachable, value)) Raise(); } }

    private ServiceStatus? _status;
    public ServiceStatus? Status { get => _status; set { _status = value; OnPropertyChanged(); Raise(); } }

    private string? _error;
    public string? Error { get => _error; set => SetProperty(ref _error, value); }

    public bool HasPassword => Status?.HasPassword == true;
    public bool ProviderReady => Status?.ProviderRegistered == true;
    public bool KeepRunning => Status?.KeepRunning ?? true;
    public bool SkipLockScreen => Status?.SkipLockScreen == true;
    public string AccountName => Status?.AccountName ?? Environment.UserName;

    private void Raise()
    {
        OnPropertyChanged(nameof(HasPassword));
        OnPropertyChanged(nameof(ProviderReady));
        OnPropertyChanged(nameof(KeepRunning));
        OnPropertyChanged(nameof(SkipLockScreen));
        OnPropertyChanged(nameof(AccountName));
    }
}

/// <summary>Everything the UI needs from Windows. Implemented in AuraSense.Windows; faked for screenshots.</summary>
public interface IAuraHost
{
    string Version { get; }
    ServiceState Service { get; }
    ISoundLibrary Sounds { get; }
    IUpdateService Updates { get; }
    bool ReduceMotion { get; }
    bool LaunchAtLogin { get; set; }
    bool LightTaskbar { get; }

    /// <summary>All of these return null on success or a readable error.</summary>
    Task<string?> SavePasswordAsync(string password);
    Task<string?> RemovePasswordAsync(string authPassword);
    Task<string?> VerifyPasswordAsync(string password);
    Task<string?> SetKeepRunningAsync(bool enabled, string? authPassword);
    Task<string?> StopCompletelyAsync(string authPassword);
    Task<string?> SetSkipLockScreenAsync(bool enabled, string authPassword);

    void RefreshServiceStatus();
    void OpenBluetoothSettings();
    void OpenUrl(string url);
    /// <summary>Makes an overlay window click-through, non-activating and hidden from Alt+Tab.</summary>
    void PrepareOverlayWindow(Avalonia.Controls.Window window);
    void ExitApplication();
}
