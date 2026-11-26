namespace AuraSense.Core;

/// <summary>
/// AuraSense's signature tones, rendered once to WAV with additive synthesis so the app ships its
/// own sounds without bundling audio (byte-for-byte the same recipe as the macOS build).
/// </summary>
public enum AuraChime { Bloom, Orbit, Eclipse, Halo }

public static class AuraChimes
{
    public static string DisplayName(this AuraChime c) => c switch
    {
        AuraChime.Bloom => "Aura Bloom",
        AuraChime.Orbit => "Orbit Rise",
        AuraChime.Eclipse => "Eclipse Bell",
        _ => "Soft Halo",
    };

    public static string Id(this AuraChime c) => "aura:" + c.ToString().ToLowerInvariant();

    /// <summary>(frequency Hz, start s, duration s, gain)</summary>
    private static (double F, double Start, double Dur, double Gain)[] Notes(AuraChime c) => c switch
    {
        // bright major arpeggio, C6-E6-G6-C7
        AuraChime.Bloom => new[] { (1046.5, 0.00, 0.9, 0.42), (1318.5, 0.07, 0.9, 0.36), (1568.0, 0.14, 1.0, 0.32), (2093.0, 0.22, 1.2, 0.24) },
        // rising fifth glide feel, A5-E6-A6
        AuraChime.Orbit => new[] { (880.0, 0.00, 0.6, 0.40), (1318.5, 0.12, 0.7, 0.34), (1760.0, 0.26, 1.1, 0.30) },
        // bell with inharmonic partials
        AuraChime.Eclipse => new[] { (659.3, 0.00, 1.8, 0.45), (1648.0, 0.00, 1.2, 0.18), (2637.0, 0.00, 0.7, 0.10) },
        // gentle two-note chord
        _ => new[] { (784.0, 0.00, 1.4, 0.32), (1174.7, 0.05, 1.4, 0.26) },
    };

    /// <summary>Writes the chime to <paramref name="directory"/> once and returns its path.</summary>
    public static string? RenderedFile(AuraChime c, string directory)
    {
        var path = System.IO.Path.Combine(directory, $"{c.ToString().ToLowerInvariant()}-v1.wav");
        if (File.Exists(path)) return path;
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(path, RenderWav(c));
            return path;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static byte[] RenderWav(AuraChime c)
    {
        const double sampleRate = 44_100.0;
        var notes = Notes(c);
        var totalSeconds = notes.Max(n => n.Start + n.Dur) + 0.05;
        var frameCount = (int)(totalSeconds * sampleRate);
        var samples = new double[frameCount];

        foreach (var (freq, start, duration, gain) in notes)
        {
            var startFrame = (int)(start * sampleRate);
            var length = (int)(duration * sampleRate);
            for (var i = 0; i < length && startFrame + i < frameCount; i++)
            {
                var t = i / sampleRate;
                var attack = Math.Min(1, t / 0.008);
                var decay = Math.Exp(-t * (3.2 / duration) * 1.6);
                var env = attack * decay;
                var tone = Math.Sin(2 * Math.PI * freq * t) + 0.18 * Math.Sin(2 * Math.PI * freq * 2 * t);
                samples[startFrame + i] += tone * env * gain;
            }
        }

        var peak = Math.Max(samples.Max(Math.Abs), 0.0001);
        var scale = 0.85 / peak;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        var pcmBytes = frameCount * 2;
        w.Write("RIFF"u8);
        w.Write((uint)(36 + pcmBytes));
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16u);           // PCM header size
        w.Write((ushort)1);     // PCM
        w.Write((ushort)1);     // mono
        w.Write(44_100u);       // sample rate
        w.Write(44_100u * 2);   // byte rate
        w.Write((ushort)2);     // block align
        w.Write((ushort)16);    // bits per sample
        w.Write("data"u8);
        w.Write((uint)pcmBytes);
        foreach (var s in samples)
            w.Write((short)(Math.Clamp(s * scale, -1, 1) * short.MaxValue));
        w.Flush();
        return ms.ToArray();
    }
}

/// <summary>Semantic-version helpers for the GitHub update check.</summary>
public static class AppVersion
{
    public static string Normalized(string tag)
    {
        var t = tag.Trim();
        if (t.StartsWith("windows-v", StringComparison.OrdinalIgnoreCase)) t = t[9..];
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        return t;
    }

    public static bool IsNewer(string candidate, string current)
    {
        static int[] Parts(string v) => Normalized(v).Split('.', '-', '+')
            .TakeWhile(p => p.All(char.IsDigit) && p.Length > 0).Select(int.Parse).ToArray();
        var a = Parts(candidate);
        var b = Parts(current);
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }
}
