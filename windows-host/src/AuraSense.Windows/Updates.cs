using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using AuraSense.Core;
using AuraSense.UI;

namespace AuraSense.Windows;

/// <summary>
/// Checks GitHub Releases for a newer AuraSense and runs its Windows installer
/// (port of <c>UpdateManager</c>; the macOS build swaps AuraSense.app instead).
/// </summary>
internal sealed class UpdateService : IUpdateService
{
    private const string Repository = "sathwik-e/AuraSense";
    private const string AssetName = "AuraSense-Setup.exe";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    private readonly AuraSettings _s;
    private readonly Action _save;
    private readonly Func<string, string, string, Task<bool>> _confirm;
    private readonly Func<string, string, Task> _info;
    private readonly Func<bool> _isLocked;
    private readonly Action _exit;

    public event PropertyChangedEventHandler? PropertyChanged;

    public UpdateService(AuraSettings settings, Action save, Func<string, string, string, Task<bool>> confirm,
        Func<string, string, Task> info, Func<bool> isLocked, Action exit)
    {
        _s = settings;
        _save = save;
        _confirm = confirm;
        _info = info;
        _isLocked = isLocked;
        _exit = exit;
    }

    public static string CurrentVersion => typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "0";

    private string _status = "";
    public string StatusText { get => _status; private set { _status = value; Raise(); } }
    private bool _busy;
    public bool IsBusy { get => _busy; private set { _busy = value; Raise(); } }

    public bool AutoCheck
    {
        get => _s.AutoCheckUpdates;
        set { _s.AutoCheckUpdates = value; _save(); Raise(); }
    }

    private void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    private sealed class Release
    {
        [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("assets")] public List<Asset> Assets { get; set; } = new();
    }

    private sealed class Asset
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("browser_download_url")] public string Url { get; set; } = "";
    }

    /// <summary>Called hourly; checks at most once a day and never while the PC is locked.</summary>
    public void BackgroundCheckIfDue()
    {
        if (!AutoCheck || IsBusy || _isLocked()) return;
        if (_s.LastUpdateCheck is { } last && DateTimeOffset.Now - last < CheckInterval) return;
        _ = CheckAsync(false);
    }

    public async Task CheckAsync(bool userInitiated)
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusText = "Checking for updates…";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"AuraSense-Windows/{CurrentVersion}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            var release = await http.GetFromJsonAsync<Release>($"https://api.github.com/repos/{Repository}/releases/latest");
            _s.LastUpdateCheck = DateTimeOffset.Now;
            _save();
            if (release is null) throw new InvalidOperationException("GitHub sent an empty answer.");
            var latest = AppVersion.Normalized(release.TagName);
            if (release.Draft || release.Prerelease || !AppVersion.IsNewer(latest, CurrentVersion))
            {
                StatusText = $"AuraSense {CurrentVersion} is up to date.";
                if (userInitiated) await _info("You're up to date", $"AuraSense {CurrentVersion} is the latest version.");
                return;
            }
            if (!userInitiated && _s.SkippedVersion == latest)
            {
                StatusText = $"Version {latest} skipped.";
                return;
            }
            var asset = release.Assets.FirstOrDefault(a => a.Name.Equals(AssetName, StringComparison.OrdinalIgnoreCase));
            if (asset is null)
            {
                StatusText = $"Version {latest} has no Windows download yet.";
                if (userInitiated) await _info("Update not ready", $"Version {latest} was found, but its Windows installer isn't attached yet. Try again later.");
                return;
            }
            StatusText = $"Version {latest} is available.";
            var notes = string.IsNullOrWhiteSpace(release.Body) ? "" : "\n\n" + Trim(release.Body!, 600);
            var install = await _confirm($"AuraSense {latest} is available",
                $"You have {CurrentVersion}. The installer will update AuraSense and restart it.{notes}", "Install Update");
            if (!install)
            {
                _s.SkippedVersion = latest;
                _save();
                return;
            }
            await DownloadAndRunAsync(http, asset.Url, latest);
        }
        catch (Exception ex)
        {
            StatusText = "Couldn't check for updates.";
            if (userInitiated) await _info("Couldn't check for updates", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DownloadAndRunAsync(HttpClient http, string url, string version)
    {
        if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The download link doesn't point at GitHub.");
        StatusText = $"Downloading AuraSense {version}…";
        var path = Path.Combine(Path.GetTempPath(), $"AuraSense-Setup-{version}.exe");
        await using (var src = await http.GetStreamAsync(url))
        await using (var dst = File.Create(path))
            await src.CopyToAsync(dst);
        StatusText = "Starting the installer…";
        // The installer asks for administrator rights, stops this copy and the service, and relaunches AuraSense.
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Arguments = "/UPDATE" });
        _exit();
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
