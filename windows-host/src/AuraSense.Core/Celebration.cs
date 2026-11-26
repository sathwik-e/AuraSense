namespace AuraSense.Core;

public enum UnlockAnimationStyle { Eclipse, Aperture, Stardust }

public static class UnlockAnimationStyleInfo
{
    public static readonly UnlockAnimationStyle[] All = { UnlockAnimationStyle.Eclipse, UnlockAnimationStyle.Aperture, UnlockAnimationStyle.Stardust };

    public static string DisplayName(this UnlockAnimationStyle s) => s.ToString();

    public static string Summary(this UnlockAnimationStyle s) => s switch
    {
        UnlockAnimationStyle.Eclipse => "The AuraSense ring blooms and ripples outward.",
        UnlockAnimationStyle.Aperture => "A camera iris spins open to reveal your desktop.",
        _ => "Light spirals into a ring, then bursts into sparks.",
    };

    /// <summary>How long the overlay stays on screen.</summary>
    public static double Duration(this UnlockAnimationStyle s) => s switch
    {
        UnlockAnimationStyle.Eclipse => 2.1,
        UnlockAnimationStyle.Aperture => 2.0,
        _ => 2.4,
    };

    public static UnlockAnimationStyle Parse(string? raw) =>
        Enum.TryParse<UnlockAnimationStyle>(raw, true, out var s) ? s : UnlockAnimationStyle.Eclipse;
}

/// <summary>
/// Plays the unlock "celebration" (sound + animation) once per real unlock, and only after Windows
/// confirmed it, so a wrong password never chimes (port of <c>UnlockCelebrationCoordinator</c>).
/// </summary>
public sealed class UnlockCelebration
{
    private readonly AuraSettings _s;
    private readonly IClock _clock;
    private readonly Action _playUnlockSound;
    private readonly Action<string?, UnlockAnimationStyle> _showAnimation;
    private DateTimeOffset? _pendingDeadline;
    private string? _pendingDevice;
    private DateTimeOffset _lastCelebration = DateTimeOffset.MinValue;

    public UnlockCelebration(AuraSettings settings, Action playUnlockSound, Action<string?, UnlockAnimationStyle> showAnimation, IClock? clock = null)
    {
        _s = settings;
        _playUnlockSound = playUnlockSound;
        _showAnimation = showAnimation;
        _clock = clock ?? SystemClock.Instance;
    }

    public UnlockAnimationStyle Style
    {
        get => UnlockAnimationStyleInfo.Parse(_s.UnlockAnimationStyle);
        set => _s.UnlockAnimationStyle = value.ToString().ToLowerInvariant();
    }

    /// <summary>Call right before AuraSense asks the service to unlock.</summary>
    public void ExpectAuraUnlock(string? deviceName)
    {
        _pendingDeadline = _clock.Now.AddSeconds(15);
        _pendingDevice = deviceName;
    }

    /// <summary>After an unconfirmed attempt: a late confirmation still celebrates, a later manual unlock does not.</summary>
    public void LimitExpectedAuraUnlock(double seconds)
    {
        if (_pendingDeadline is { } d)
        {
            var limit = _clock.Now.AddSeconds(seconds);
            _pendingDeadline = d < limit ? d : limit;
        }
    }

    public void CancelExpectedAuraUnlock()
    {
        _pendingDeadline = null;
        _pendingDevice = null;
    }

    /// <summary>Called when the session unlocks (Windows session notification) or the service confirms it.</summary>
    /// <returns>True if this unlock was credited to AuraSense.</returns>
    public bool HandleSystemUnlocked()
    {
        var isAura = _pendingDeadline is { } d && _clock.Now <= d;
        _pendingDeadline = null;
        if (!isAura && !_s.CelebrateManualUnlocks) return false;
        // The session event and the service confirmation can both land; celebrate once.
        if ((_clock.Now - _lastCelebration).TotalSeconds <= 3) return isAura;
        _lastCelebration = _clock.Now;
        var name = isAura ? _pendingDevice : null;
        _pendingDevice = null;
        Celebrate(name);
        return isAura;
    }

    public void Celebrate(string? deviceName, bool forcePreview = false)
    {
        if (_s.PlaySoundEffects || forcePreview) _playUnlockSound();
        if (_s.ShowUnlockAnimation || forcePreview) _showAnimation(deviceName, Style);
    }
}
