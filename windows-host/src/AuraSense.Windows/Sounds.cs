using AuraSense.Core;
using AuraSense.UI;
using Avalonia.Threading;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace AuraSense.Windows;

/// <summary>
/// Unlock and lock sounds: AuraSense's synthesized chimes, the Windows sounds in C:\Windows\Media,
/// and files the user imported into %APPDATA%\AuraSense\Sounds\Custom. Long files fade out after
/// the configured time (port of <c>UnlockSoundLibrary</c>).
/// </summary>
internal sealed class SoundLibrary : ISoundLibrary
{
    private const long MaxImportBytes = 60 * 1024 * 1024;
    private static readonly string[] Extensions = { ".mp3", ".m4a", ".wav", ".wma", ".aac", ".aiff", ".aif" };

    private readonly AuraSettings _s;
    private readonly string _customDir;
    private readonly string _generatedDir;
    private MediaPlayer? _player;
    private DispatcherTimer? _fade;
    private List<SoundOption> _system = new();
    private List<SoundOption> _custom = new();

    public event Action? Changed;

    public SoundLibrary(AuraSettings settings)
    {
        _s = settings;
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _customDir = Path.Combine(appData, "AuraSense", "Sounds", "Custom");
        _generatedDir = Path.Combine(local, "AuraSense", "Sounds", "Generated");
        LoadSystem();
        LoadCustom();
    }

    public IReadOnlyList<SoundOption> All =>
        new[] { SoundOption.None }
            .Concat(Enum.GetValues<AuraChime>().Select(c => new SoundOption(c.Id(), c.DisplayName(), "AuraSense")))
            .Concat(_system)
            .Concat(_custom)
            .ToList();

    public IReadOnlyList<SoundOption> Custom => _custom;

    private void LoadSystem()
    {
        var media = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");
        try
        {
            _system = Directory.Exists(media)
                ? Directory.EnumerateFiles(media, "*.wav")
                    .Select(f => Path.GetFileNameWithoutExtension(f))
                    .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                    .Select(n => new SoundOption("windows:" + n, n, "Windows"))
                    .ToList()
                : new List<SoundOption>();
        }
        catch (Exception) { _system = new(); }
    }

    private void LoadCustom()
    {
        try
        {
            _custom = Directory.Exists(_customDir)
                ? Directory.EnumerateFiles(_customDir)
                    .Where(f => Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                    .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
                    .Select(f => new SoundOption("custom:" + Path.GetFileName(f), DisplayName(f), "Your Sounds"))
                    .ToList()
                : new List<SoundOption>();
        }
        catch (Exception) { _custom = new(); }
    }

    /// <summary>Stored files are named "&lt;name&gt;-&lt;8 hex&gt;.ext"; show just the name.</summary>
    private static string DisplayName(string path)
    {
        var n = Path.GetFileNameWithoutExtension(path);
        var dash = n.LastIndexOf('-');
        return dash > 0 && n.Length - dash == 9 ? n[..dash] : n;
    }

    public string Import(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (!Extensions.Contains(ext)) throw new InvalidOperationException("Choose an MP3, M4A, WAV, WMA or AIFF file.");
        var info = new FileInfo(path);
        if (!info.Exists) throw new InvalidOperationException("That file doesn't exist any more.");
        if (info.Length > MaxImportBytes) throw new InvalidOperationException("That file is larger than 60 MB.");
        Directory.CreateDirectory(_customDir);
        var safe = string.Concat(Path.GetFileNameWithoutExtension(path).Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
        if (safe.Length == 0) safe = "Sound";
        var dest = Path.Combine(_customDir, $"{safe}-{Guid.NewGuid().ToString("N")[..8]}{ext}");
        File.Copy(path, dest);
        LoadCustom();
        Changed?.Invoke();
        return "custom:" + Path.GetFileName(dest);
    }

    public void Delete(string id)
    {
        if (!id.StartsWith("custom:", StringComparison.Ordinal)) return;
        var file = Path.Combine(_customDir, Path.GetFileName(id[7..]));
        try { File.Delete(file); } catch (IOException) { }
        if (_s.UnlockSoundId == id) _s.UnlockSoundId = "aura:bloom";
        if (_s.LockSoundId == id) _s.LockSoundId = "none";
        LoadCustom();
        Changed?.Invoke();
    }

    public void PlayUnlock() => Play(_s.UnlockSoundId);
    public void PlayLock() => Play(_s.LockSoundId);

    private string? Resolve(string id)
    {
        if (id.StartsWith("aura:", StringComparison.Ordinal))
        {
            var chime = Enum.GetValues<AuraChime>().FirstOrDefault(c => c.Id() == id);
            return AuraChimes.RenderedFile(chime, _generatedDir);
        }
        if (id.StartsWith("windows:", StringComparison.Ordinal))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", id[8..] + ".wav");
        if (id.StartsWith("custom:", StringComparison.Ordinal))
            return Path.Combine(_customDir, Path.GetFileName(id[7..]));
        return null;
    }

    public void Play(string id)
    {
        var path = Resolve(id);
        if (path is null || !File.Exists(path)) return;
        try
        {
            StopPlayback();
            _player = new MediaPlayer { Volume = Math.Clamp(_s.SoundVolume, 0, 1), AudioCategory = MediaPlayerAudioCategory.SoundEffects };
            _player.Source = MediaSource.CreateFromUri(new Uri(path));
            _player.Play();
            var limit = TimeSpan.FromSeconds(Math.Max(1, _s.SoundMaxPlaybackSeconds));
            var started = DateTime.UtcNow;
            _fade = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _fade.Tick += (_, _) =>
            {
                var elapsed = DateTime.UtcNow - started;
                if (_player is null) { _fade?.Stop(); return; }
                if (elapsed >= limit) { StopPlayback(); return; }
                var remaining = (limit - elapsed).TotalSeconds;
                if (remaining < 1.2) _player.Volume = Math.Clamp(_s.SoundVolume, 0, 1) * remaining / 1.2;
            };
            _fade.Start();
        }
        catch (Exception) { }
    }

    private void StopPlayback()
    {
        _fade?.Stop();
        _fade = null;
        if (_player is not null)
        {
            try { _player.Pause(); _player.Dispose(); } catch (Exception) { }
            _player = null;
        }
    }
}
