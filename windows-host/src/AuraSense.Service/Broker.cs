using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using AuraSense.Core;

namespace AuraSense.Service;

/// <summary>
/// The service's brain: answers the tray app, gates every security-sensitive change on the Windows
/// account password, and turns an unlock request into credentials for the lock screen.
/// </summary>
internal sealed class Broker
{
    private const double PresenceFreshSeconds = 12;
    private static readonly TimeSpan UnlockTimeout = TimeSpan.FromSeconds(8);

    private readonly SessionTracker _sessions = new();
    private readonly UserStore _users = new();
    private readonly VerificationLimiter _limiter = new();
    private readonly LogonChannel _logon = new();
    private readonly AppPipeServer _app;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastAuraUnlock = new();
    private readonly ConcurrentDictionary<string, (bool Present, string Device, DateTimeOffset At)> _presence = new();
    private readonly ConcurrentDictionary<string, PendingUnlock> _pending = new();
    private readonly ConcurrentDictionary<int, byte> _unlockInFlight = new();
    private readonly Watchdog _watchdog;
    private readonly string _version;
    private CancellationTokenSource? _cts;

    private sealed class PendingUnlock
    {
        public required string Sid;
        public required int SessionId;
        public readonly TaskCompletionSource<(string Result, string? Message)> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Broker()
    {
        _version = typeof(Broker).Assembly.GetName().Version?.ToString(3) ?? "1.4.0";
        _app = new AppPipeServer(HandleAsync);
        _watchdog = new Watchdog(_sessions, _users, AppPath);
        _logon.Connected += c => _ = PushStateAsync(c);
        _logon.PullRequested += (c, req, sid) => _ = HandlePullAsync(c, req, sid);
        _logon.ResultReceived += OnResult;
        _sessions.LockChanged += OnLockChanged;
    }

    public static string AppPath => Path.Combine(AppContext.BaseDirectory, "AuraSense.exe");

    public void Start()
    {
        try { ServicePaths.EnsureProtected(); }
        catch (Exception ex) { ServiceLog.Write($"Could not secure {ServicePaths.Root}: {ex.Message}"); }
        ServiceLog.Write($"AuraSense service {_version} starting");
        _sessions.Refresh();
        _cts = new CancellationTokenSource();
        _ = _app.RunAsync(_cts.Token);
        _ = _logon.RunAsync(_cts.Token);
        _watchdog.Start(_cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        ServiceLog.Write("AuraSense service stopping");
    }

    public void OnSessionChange(int sessionId, System.ServiceProcess.SessionChangeReason reason)
    {
        _sessions.OnSessionChange(sessionId, reason);
        if (reason == System.ServiceProcess.SessionChangeReason.SessionLogon) _watchdog.NoteLogon(sessionId);
    }

    // MARK: - App requests

    private async Task<ServiceResponse> HandleAsync(ServiceRequest req, PipeCaller caller)
    {
        if (caller.User is null) return ServiceResponse.Fail("Could not identify the caller.");
        if (!IsTrustedApp(caller))
        {
            ServiceLog.Write($"Refused '{req.Op}' from untrusted client {caller.ImagePath ?? "?"} (pid {caller.ProcessId})");
            return ServiceResponse.Fail("Only the installed AuraSense app may use this service.");
        }
        var sid = caller.User.Value;
        AccountVerifier.Identity identity;
        try { identity = AccountVerifier.Resolve(caller.User); }
        catch (Exception) { return ServiceResponse.Fail("Could not resolve your Windows account."); }

        switch (req.Op)
        {
            case ServiceOps.Status:
                return new ServiceResponse { Ok = true, Status = StatusFor(identity, caller.SessionId) };

            case ServiceOps.VerifyPassword:
                return Verify(identity, req.Password, out var err) ? ServiceResponse.Success() : ServiceResponse.Fail(err);

            case ServiceOps.SetPassword:
            {
                // A password Windows accepts for this account proves it's the account owner, so it is
                // its own authorization (the macOS build asked for the password first, then saved it).
                if (!Verify(identity, req.Password, out var e)) return ServiceResponse.Fail(e);
                try
                {
                    SecretVault.Store(sid, req.Password);
                    ServiceLog.Write($"Saved the unlock password for {identity.Display}");
                    _ = PushStateForSidAsync(sid);
                    return ServiceResponse.Success();
                }
                catch (Exception ex) { return ServiceResponse.Fail($"Windows could not store the password: {ex.Message}"); }
            }

            case ServiceOps.ClearPassword:
                if (!Verify(identity, req.AuthPassword, out var ce)) return ServiceResponse.Fail(ce);
                try
                {
                    SecretVault.Delete(sid);
                    ServiceLog.Write($"Removed the unlock password for {identity.Display}");
                    _ = PushStateForSidAsync(sid);
                    return ServiceResponse.Success();
                }
                catch (Exception ex) { return ServiceResponse.Fail(ex.Message); }

            case ServiceOps.SetBinding:
            {
                if (req.Binding is null || string.IsNullOrWhiteSpace(req.Binding.Id)) return ServiceResponse.Fail("No device given.");
                var current = _users.Get(sid).Binding;
                if (current is not null && current.Id != req.Binding.Id)
                {
                    // Same rules as macOS: a fresh AuraSense unlock (≤ 2 min) and the account password.
                    if (!RecentAuraUnlock(sid))
                        return ServiceResponse.Fail("Changing the linked device needs a fresh AuraSense unlock. Lock the PC, unlock it with AuraSense, then try again within 2 minutes.");
                    if (!Verify(identity, req.AuthPassword, out var be)) return ServiceResponse.Fail(be);
                }
                _users.Update(sid, r => r.Binding = req.Binding);
                ServiceLog.Write($"Trusted device for {identity.Display} is now '{req.Binding.Name}'");
                return ServiceResponse.Success();
            }

            case ServiceOps.ClearBinding:
                if (_users.Get(sid).Binding is null) return ServiceResponse.Success();
                if (!RecentAuraUnlock(sid))
                    return ServiceResponse.Fail("Removing the linked device needs a fresh AuraSense unlock. Lock the PC, unlock it with AuraSense, then try again within 2 minutes.");
                if (!Verify(identity, req.AuthPassword, out var cbe)) return ServiceResponse.Fail(cbe);
                _users.Update(sid, r => r.Binding = null);
                return ServiceResponse.Success();

            case ServiceOps.SetKeepRunning:
                if (req.Enabled == false && !Verify(identity, req.AuthPassword, out var ke)) return ServiceResponse.Fail(ke);
                _users.Update(sid, r => r.KeepRunning = req.Enabled ?? true);
                return ServiceResponse.Success();

            case ServiceOps.StopCompletely:
            {
                if (!Verify(identity, req.AuthPassword, out var se)) return ServiceResponse.Fail(se);
                var s = _sessions.Get(caller.SessionId);
                if (s is not null) s.StoppedUntilLogoff = true;
                else _watchdog.SuppressSession(caller.SessionId);
                ServiceLog.Write($"{identity.Display} stopped AuraSense until next sign-in");
                return ServiceResponse.Success();
            }

            case ServiceOps.SetSkipLockScreen:
                if (!Verify(identity, req.AuthPassword, out var le)) return ServiceResponse.Fail(le);
                try { MachineSettings.SkipLockScreen = req.Enabled == true; return ServiceResponse.Success(); }
                catch (Exception ex) { return ServiceResponse.Fail(ex.Message); }

            case ServiceOps.Presence:
                _presence[sid] = (req.Present == true, req.DeviceName ?? "", DateTimeOffset.UtcNow);
                if (!_users.Get(sid).HasLaunchedApp) _users.Update(sid, r => r.HasLaunchedApp = true);
                _watchdog.NoteAppAlive(caller.SessionId);
                _ = PushStateForSidAsync(sid);
                return ServiceResponse.Success();

            case ServiceOps.Unlock:
                return await UnlockAsync(sid, caller.SessionId, req.Trigger ?? "proximity");

            default:
                return ServiceResponse.Fail($"Unknown operation '{req.Op}'.");
        }
    }

    private static bool IsTrustedApp(PipeCaller caller)
    {
        if (MachineSettings.AllowAnyClient) return true;
        return caller.ImagePath is not null && string.Equals(Path.GetFullPath(caller.ImagePath), Path.GetFullPath(AppPath), StringComparison.OrdinalIgnoreCase);
    }

    private bool Verify(AccountVerifier.Identity id, string? password, out string error)
    {
        if (_limiter.LockedOutFor(id.Sid) is { } wait)
        {
            error = $"Too many attempts. Try again in {(int)Math.Ceiling(wait.TotalSeconds)} seconds.";
            return false;
        }
        if (string.IsNullOrEmpty(password))
        {
            error = "Type your Windows account password.";
            return false;
        }
        var ok = AccountVerifier.Verify(id, password);
        _limiter.Record(id.Sid, ok);
        error = ok ? "" : "Windows didn't accept that password. Use your account password (not your PIN).";
        return ok;
    }

    private bool RecentAuraUnlock(string sid) =>
        _lastAuraUnlock.TryGetValue(sid, out var at) && (DateTimeOffset.UtcNow - at).TotalSeconds <= ProximityEngine.DeviceChangeWindowSeconds;

    private ServiceStatus StatusFor(AccountVerifier.Identity id, int sessionId)
    {
        var record = _users.Get(id.Sid);
        return new ServiceStatus
        {
            Version = _version,
            AccountName = id.Display,
            HasPassword = SecretVault.Exists(id.Sid),
            Binding = record.Binding,
            KeepRunning = record.KeepRunning,
            ProviderRegistered = MachineSettings.ProviderRegistered,
            LogonUiConnected = _logon.ForSession(sessionId) is not null,
            SessionLocked = _sessions.IsLocked(sessionId),
            SecondsSinceAuraUnlock = _lastAuraUnlock.TryGetValue(id.Sid, out var at) ? (DateTimeOffset.UtcNow - at).TotalSeconds : null,
            SkipLockScreen = MachineSettings.SkipLockScreen,
        };
    }

    // MARK: - Unlock brokering

    private async Task<ServiceResponse> UnlockAsync(string sid, int sessionId, string trigger)
    {
        var session = _sessions.Get(sessionId);
        if (!_sessions.IsLocked(sessionId)) return ServiceResponse.Success(UnlockResults.AlreadyUnlocked);
        if (session?.Sid is { } owner && owner != sid)
            return ServiceResponse.Fail("This session belongs to another account.", UnlockResults.Failed);
        if (!SecretVault.Exists(sid)) return ServiceResponse.Fail("No saved password.", UnlockResults.MissingPassword);
        var client = _logon.ForSession(sessionId);
        if (client is null)
            return ServiceResponse.Fail("The lock screen hasn't loaded AuraSense yet (is the credential provider installed?).", UnlockResults.ProviderUnavailable);
        if (!_unlockInFlight.TryAdd(sessionId, 0)) return ServiceResponse.Fail("Another unlock is in progress.", UnlockResults.Busy);

        try
        {
            var requestId = "s" + Guid.NewGuid().ToString("N")[..12];
            var pending = new PendingUnlock { Sid = sid, SessionId = sessionId };
            _pending[requestId] = pending;
            if (!await SendCredentialsAsync(client, requestId, sid))
            {
                _pending.TryRemove(requestId, out _);
                return ServiceResponse.Fail("Lost contact with the lock screen.", UnlockResults.ProviderUnavailable);
            }
            ServiceLog.Write($"Unlock requested by {trigger} (session {sessionId})");
            var done = await Task.WhenAny(pending.Done.Task, Task.Delay(UnlockTimeout));
            _pending.TryRemove(requestId, out _);
            if (done != pending.Done.Task)
            {
                // Windows may still be finishing; one last look at the real state.
                if (!_sessions.IsLocked(sessionId)) { RecordAuraUnlock(sid); return ServiceResponse.Success(UnlockResults.Unlocked); }
                return ServiceResponse.Fail("The lock screen did not respond in time (it may still be showing the clock picture).", UnlockResults.Timeout);
            }
            var (result, message) = pending.Done.Task.Result;
            if (result == UnlockResults.Unlocked) RecordAuraUnlock(sid);
            return result == UnlockResults.Unlocked ? ServiceResponse.Success(result) : ServiceResponse.Fail(message ?? "Unlock failed.", result);
        }
        finally
        {
            _unlockInFlight.TryRemove(sessionId, out _);
        }
    }

    private void RecordAuraUnlock(string sid)
    {
        _lastAuraUnlock[sid] = DateTimeOffset.UtcNow;
        ServiceLog.Write("Unlock confirmed by Windows");
    }

    private async Task<bool> SendCredentialsAsync(LogonChannel.Client client, string requestId, string sid)
    {
        var secret = SecretVault.RetrieveUtf16(sid);
        if (secret is null) return false;
        try
        {
            return await _logon.SendAsync(client, $"UNLOCK {requestId} {sid} {Convert.ToBase64String(secret)}");
        }
        finally { Array.Clear(secret); }
    }

    private void OnResult(string requestId, uint status, uint subStatus)
    {
        // Results for tile presses (PULL) aren't awaited by anyone; they only matter for the log.
        if (!_pending.TryGetValue(requestId, out var p))
        {
            if (status == 0) { /* confirmed via the lock change event */ }
            else ServiceLog.Write($"Tile unlock refused by Windows: 0x{status:X8}/0x{subStatus:X8}");
            return;
        }
        if (status == 0)
        {
            // LogonUI accepted the serialization; the session unlock event normally follows within ~1 s.
            _ = ConfirmUnlockAsync(p);
            return;
        }
        var message = status switch
        {
            0xC000006D or 0xC000006A => "Windows rejected the saved password",
            0xC0000234 => "The account is locked out",
            0xC0000071 or 0xC0000224 => "The account password has expired",
            0xC0000072 => "The account is disabled",
            _ => $"Windows refused the unlock (0x{status:X8})",
        };
        ServiceLog.Write($"Unlock refused: 0x{status:X8}/0x{subStatus:X8}");
        p.Done.TrySetResult((UnlockResults.Failed, message));
    }

    private async Task ConfirmUnlockAsync(PendingUnlock p)
    {
        for (var i = 0; i < 20; i++)
        {
            if (!_sessions.IsLocked(p.SessionId)) { p.Done.TrySetResult((UnlockResults.Unlocked, null)); return; }
            await Task.Delay(150);
        }
    }

    private void OnLockChanged(int sessionId, bool locked)
    {
        if (!locked)
        {
            foreach (var p in _pending.Values.Where(p => p.SessionId == sessionId))
                p.Done.TrySetResult((UnlockResults.Unlocked, null));
        }
        foreach (var c in _logon.AllForSession(sessionId)) _ = PushStateAsync(c);
    }

    private async Task HandlePullAsync(LogonChannel.Client client, string requestId, string sid)
    {
        var session = _sessions.Get(client.SessionId);
        if (session?.Sid is { } owner && owner != sid)
        {
            await _logon.SendAsync(client, $"DENY {requestId} {Utf16.B64("This tile belongs to another account.")}");
            return;
        }
        var present = _presence.TryGetValue(sid, out var pr) && pr.Present && (DateTimeOffset.UtcNow - pr.At).TotalSeconds <= PresenceFreshSeconds;
        if (!present)
        {
            await _logon.SendAsync(client, $"DENY {requestId} {Utf16.B64("Your device isn't nearby. Bring it closer, or use your PIN or password.")}");
            return;
        }
        if (!SecretVault.Exists(sid))
        {
            await _logon.SendAsync(client, $"DENY {requestId} {Utf16.B64("No password is saved in AuraSense.")}");
            return;
        }
        var pending = new PendingUnlock { Sid = sid, SessionId = client.SessionId };
        _pending[requestId] = pending;
        if (await SendCredentialsAsync(client, requestId, sid))
        {
            ServiceLog.Write("Unlock requested from the lock-screen tile");
            var done = await Task.WhenAny(pending.Done.Task, Task.Delay(UnlockTimeout));
            if (done == pending.Done.Task && pending.Done.Task.Result.Result == UnlockResults.Unlocked) RecordAuraUnlock(sid);
        }
        _pending.TryRemove(requestId, out _);
    }

    // MARK: - Lock-screen tile state

    private async Task PushStateForSidAsync(string sid)
    {
        foreach (var s in _sessions.All().Where(s => s.Sid == sid))
            foreach (var c in _logon.AllForSession(s.Id))
                await PushStateAsync(c);
    }

    private async Task PushStateAsync(LogonChannel.Client client)
    {
        var sid = _sessions.Get(client.SessionId)?.Sid;
        if (sid is null)
        {
            _sessions.Refresh();
            sid = _sessions.Get(client.SessionId)?.Sid;
        }
        // Sessions that haven't signed in yet (the boot sign-in screen) get no AuraSense tile.
        if (sid is null) { await _logon.SendAsync(client, "RESET\nEND"); return; }
        var has = SecretVault.Exists(sid);
        var present = _presence.TryGetValue(sid, out var pr) && pr.Present && (DateTimeOffset.UtcNow - pr.At).TotalSeconds <= PresenceFreshSeconds;
        var device = _users.Get(sid).Binding?.Name ?? (pr.Device ?? "");
        // One write per snapshot, so concurrent pushes can't interleave; the provider swaps it in on END.
        await _logon.SendAsync(client, $"RESET\nUSER {sid} {(has ? 1 : 0)} {(present ? 1 : 0)} {Utf16.B64(device.Length == 0 ? "your device" : device)}\nEND");
    }
}

/// <summary>
/// Keeps AuraSense.exe running in every signed-in session whose owner left "Keep AuraSense running" on
/// (the Windows counterpart of the macOS LaunchAgent with KeepAlive). Stop Completely suppresses it
/// until the next sign-in.
/// </summary>
internal sealed class Watchdog
{
    private readonly SessionTracker _sessions;
    private readonly UserStore _users;
    private readonly string _appPath;
    private readonly ConcurrentDictionary<int, List<DateTimeOffset>> _launches = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _logonAt = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _suppressed = new();

    public Watchdog(SessionTracker sessions, UserStore users, string appPath)
    {
        _sessions = sessions;
        _users = users;
        _appPath = appPath;
    }

    public void Start(CancellationToken ct) => _ = LoopAsync(ct);

    public void NoteLogon(int sessionId)
    {
        _logonAt[sessionId] = DateTimeOffset.UtcNow;
        _suppressed.TryRemove(sessionId, out _);
    }

    public void NoteAppAlive(int sessionId) { }

    public void SuppressSession(int sessionId) => _suppressed[sessionId] = DateTimeOffset.UtcNow;

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) { return; }
            try { Check(); }
            catch (Exception ex) { ServiceLog.Write($"Watchdog: {ex.Message}"); }
        }
    }

    private void Check()
    {
        if (!File.Exists(_appPath)) return;
        _sessions.Refresh();
        foreach (var s in _sessions.All())
        {
            if (s.Sid is null || s.StoppedUntilLogoff || _suppressed.ContainsKey(s.Id)) continue;
            var record = _users.Get(s.Sid);
            // Only accounts that have used AuraSense, and only once the Run key had a chance to start it.
            if (!record.KeepRunning || !record.HasLaunchedApp) continue;
            var since = _logonAt.TryGetValue(s.Id, out var at) ? at : s.LoggedOnAt;
            if ((DateTimeOffset.UtcNow - since).TotalSeconds < 25) continue;
            if (IsAppRunning(s.Id)) continue;

            var history = _launches.GetOrAdd(s.Id, _ => new List<DateTimeOffset>());
            lock (history)
            {
                history.RemoveAll(t => (DateTimeOffset.UtcNow - t).TotalMinutes > 5);
                // Crash-loop guard: at most 3 relaunches in 5 minutes.
                if (history.Count >= 3) continue;
                history.Add(DateTimeOffset.UtcNow);
            }
            Launch(s.Id);
        }
    }

    private bool IsAppRunning(int sessionId)
    {
        var name = Path.GetFileNameWithoutExtension(_appPath);
        foreach (var p in Process.GetProcessesByName(name))
        {
            using (p)
            {
                if (p.SessionId == sessionId) return true;
            }
        }
        return false;
    }

    private void Launch(int sessionId)
    {
        if (!Native.WTSQueryUserToken(sessionId, out var token))
        {
            ServiceLog.Write($"Watchdog: no user token for session {sessionId}");
            return;
        }
        IntPtr env = IntPtr.Zero;
        try
        {
            Native.CreateEnvironmentBlock(out env, token, false);
            var si = new Native.STARTUPINFO { cb = System.Runtime.InteropServices.Marshal.SizeOf<Native.STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            var cmd = new StringBuilder($"\"{_appPath}\" --launched-by-service");
            if (Native.CreateProcessAsUserW(token, _appPath, cmd, IntPtr.Zero, IntPtr.Zero, false,
                    Native.CREATE_UNICODE_ENVIRONMENT | Native.NORMAL_PRIORITY_CLASS, env, Path.GetDirectoryName(_appPath), ref si, out var pi))
            {
                Native.CloseHandle(pi.hThread);
                Native.CloseHandle(pi.hProcess);
                ServiceLog.Write($"Watchdog relaunched AuraSense in session {sessionId}");
            }
            else
            {
                ServiceLog.Write($"Watchdog could not relaunch AuraSense: error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            }
        }
        finally
        {
            if (env != IntPtr.Zero) Native.DestroyEnvironmentBlock(env);
            Native.CloseHandle(token);
        }
    }
}
