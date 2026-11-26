using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AuraSense.Core;
using Microsoft.Win32;

namespace AuraSense.Service;

/// <summary>%ProgramData%\AuraSense, readable and writable only by SYSTEM and Administrators.</summary>
internal static class ServicePaths
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AuraSense");
    public static string Users => Path.Combine(Root, "Users");
    public static string LogFile => Path.Combine(Root, "service.log");

    public static void EnsureProtected()
    {
        Directory.CreateDirectory(Users);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Root).SetAccessControl(security);
    }
}

internal static class ServiceLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var path = ServicePaths.LogFile;
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000)
                    File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Per-account state the user must not be able to edit (the trusted-device binding and keep-running choice).</summary>
internal sealed class UserRecord
{
    public TrustedDeviceRecord? Binding { get; set; }
    public bool KeepRunning { get; set; } = true;
    public bool HasLaunchedApp { get; set; }
}

internal sealed class UserStore
{
    private readonly Dictionary<string, UserRecord> _cache = new();
    private readonly object _gate = new();

    private static string PathFor(string sid) => Path.Combine(ServicePaths.Users, sid + ".json");

    public UserRecord Get(string sid)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(sid, out var r)) return r;
            try
            {
                var p = PathFor(sid);
                r = File.Exists(p) ? JsonSerializer.Deserialize<UserRecord>(File.ReadAllText(p), ServicePipe.Json) ?? new UserRecord() : new UserRecord();
            }
            catch (Exception) { r = new UserRecord(); }
            _cache[sid] = r;
            return r;
        }
    }

    public void Update(string sid, Action<UserRecord> change)
    {
        lock (_gate)
        {
            var r = Get(sid);
            change(r);
            var p = PathFor(sid);
            File.WriteAllText(p + ".tmp", JsonSerializer.Serialize(r, ServicePipe.Json));
            File.Move(p + ".tmp", p, overwrite: true);
        }
    }
}

/// <summary>Machine-wide settings that live in the registry.</summary>
internal static class MachineSettings
{
    public const string CredentialProviderClsid = "{5C2B6E3A-7A41-4D8E-9F1B-AE5A3C0D1E77}";
    private const string PersonalizationPolicy = @"SOFTWARE\Policies\Microsoft\Windows\Personalization";
    /// <summary>Exists while the NoLockScreen policy was turned on by AuraSense (so uninstall can undo it).</summary>
    public static string LockScreenMarker => Path.Combine(ServicePaths.Root, "set-nolockscreen");

    public static bool ProviderRegistered
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\" + CredentialProviderClsid);
            if (key is null) return false;
            return key.GetValue("Disabled") is not int d || d == 0;
        }
    }

    /// <summary>Windows "Do not display the lock screen" policy (removes the picture curtain before the sign-in tiles).</summary>
    public static bool SkipLockScreen
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(PersonalizationPolicy);
            return key?.GetValue("NoLockScreen") is int v && v == 1;
        }
        set
        {
            using var key = Registry.LocalMachine.CreateSubKey(PersonalizationPolicy, writable: true);
            if (value)
            {
                key.SetValue("NoLockScreen", 1, RegistryValueKind.DWord);
                File.WriteAllText(LockScreenMarker, "AuraSense enabled the NoLockScreen policy.");
            }
            else
            {
                key.DeleteValue("NoLockScreen", throwOnMissingValue: false);
                File.Delete(LockScreenMarker);
            }
        }
    }

    /// <summary>Developer escape hatch (admin-only): accept pipe clients outside the install folder.</summary>
    public static bool AllowAnyClient
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\AuraSense");
            return key?.GetValue("AllowAnyClient") is int v && v == 1;
        }
    }
}

/// <summary>Tracks which user is in which session and whether it is locked.</summary>
internal sealed class SessionTracker
{
    internal sealed class SessionInfo
    {
        public int Id;
        public string? Sid;
        public bool Locked;
        public bool Active;
        public DateTimeOffset LoggedOnAt = DateTimeOffset.UtcNow;
        public bool StoppedUntilLogoff;
    }

    private readonly Dictionary<int, SessionInfo> _sessions = new();
    private readonly object _gate = new();
    public event Action<int, bool>? LockChanged;

    public void Refresh()
    {
        if (!Native.WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buf, out var count)) return;
        try
        {
            var size = Marshal.SizeOf<Native.WTS_SESSION_INFO>();
            var seen = new HashSet<int>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<Native.WTS_SESSION_INFO>(buf + i * size);
                if (info.SessionId == 0) continue;
                seen.Add(info.SessionId);
                var sid = QuerySid(info.SessionId);
                var locked = QueryLocked(info.SessionId);
                lock (_gate)
                {
                    if (!_sessions.TryGetValue(info.SessionId, out var s))
                        _sessions[info.SessionId] = s = new SessionInfo { Id = info.SessionId };
                    if (s.Sid != sid) { s.Sid = sid; s.LoggedOnAt = DateTimeOffset.UtcNow; s.StoppedUntilLogoff = false; }
                    s.Active = info.State == Native.WTS_CONNECTSTATE_CLASS.Active;
                    if (locked is bool l) s.Locked = l;
                }
            }
            lock (_gate)
            {
                foreach (var gone in _sessions.Keys.Where(k => !seen.Contains(k)).ToList()) _sessions.Remove(gone);
            }
        }
        finally { Native.WTSFreeMemory(buf); }
    }

    public void OnSessionChange(int sessionId, System.ServiceProcess.SessionChangeReason reason)
    {
        switch (reason)
        {
            case System.ServiceProcess.SessionChangeReason.SessionLock:
                SetLocked(sessionId, true);
                break;
            case System.ServiceProcess.SessionChangeReason.SessionUnlock:
                SetLocked(sessionId, false);
                break;
            case System.ServiceProcess.SessionChangeReason.SessionLogoff:
                lock (_gate) _sessions.Remove(sessionId);
                break;
            default:
                Refresh();
                break;
        }
    }

    private void SetLocked(int sessionId, bool locked)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var s))
                _sessions[sessionId] = s = new SessionInfo { Id = sessionId, Sid = QuerySid(sessionId) };
            s.Locked = locked;
        }
        LockChanged?.Invoke(sessionId, locked);
    }

    public SessionInfo? Get(int sessionId)
    {
        lock (_gate) return _sessions.TryGetValue(sessionId, out var s) ? s : null;
    }

    public List<SessionInfo> All()
    {
        lock (_gate) return _sessions.Values.ToList();
    }

    public bool IsLocked(int sessionId)
    {
        var live = QueryLocked(sessionId);
        if (live is bool l) return l;
        return Get(sessionId)?.Locked ?? false;
    }

    private static bool? QueryLocked(int sessionId)
    {
        if (!Native.WTSQuerySessionInformationW(IntPtr.Zero, sessionId, Native.WTS_INFO_CLASS.WTSSessionInfoEx, out var buf, out _))
            return null;
        try
        {
            // WTSINFOEX { DWORD Level; (8-byte aligned) WTSINFOEX_LEVEL1 { ULONG SessionId; INT SessionState; LONG SessionFlags; ... } }
            var flags = Marshal.ReadInt32(buf, 16);
            return flags switch
            {
                Native.WTS_SESSIONSTATE_LOCK => true,
                Native.WTS_SESSIONSTATE_UNLOCK => false,
                _ => null,
            };
        }
        finally { Native.WTSFreeMemory(buf); }
    }

    private static string? QuerySid(int sessionId)
    {
        var user = QueryString(sessionId, Native.WTS_INFO_CLASS.WTSUserName);
        if (string.IsNullOrEmpty(user)) return null;
        var domain = QueryString(sessionId, Native.WTS_INFO_CLASS.WTSDomainName);
        try
        {
            var account = new NTAccount(string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}");
            return ((SecurityIdentifier)account.Translate(typeof(SecurityIdentifier))).Value;
        }
        catch (IdentityNotMappedException) { return null; }
        catch (SystemException) { return null; }
    }

    private static string? QueryString(int sessionId, Native.WTS_INFO_CLASS cls)
    {
        if (!Native.WTSQuerySessionInformationW(IntPtr.Zero, sessionId, cls, out var buf, out _)) return null;
        try { return Marshal.PtrToStringUni(buf); }
        finally { Native.WTSFreeMemory(buf); }
    }
}
