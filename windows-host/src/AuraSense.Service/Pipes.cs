using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AuraSense.Core;

namespace AuraSense.Service;

/// <summary>Who is on the other end of a pipe connection.</summary>
internal sealed record PipeCaller(int ProcessId, int SessionId, string? ImagePath, SecurityIdentifier? User, bool IsSystem);

internal static class PipeIdentity
{
    public static PipeCaller Identify(NamedPipeServerStream pipe)
    {
        var pid = 0;
        Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out pid);
        var session = -1;
        if (pid != 0) Native.ProcessIdToSessionId(pid, out session);
        SecurityIdentifier? user = null;
        var isSystem = false;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var id = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                user = id.User;
                isSystem = id.IsSystem;
            });
        }
        catch (Exception) { }
        return new PipeCaller(pid, session, pid != 0 ? Native.ProcessImagePath(pid) : null, user, isSystem);
    }

    public static PipeSecurity Security(bool allowUsers)
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        if (allowUsers)
        {
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }
        return ps;
    }

    public static NamedPipeServerStream Create(string name, bool allowUsers, bool first) =>
        NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            4096, 4096, Security(allowUsers));
}

/// <summary>\\.\pipe\AuraSense.Service: one JSON request and one JSON response per connection.</summary>
internal sealed class AppPipeServer
{
    private readonly Func<ServiceRequest, PipeCaller, Task<ServiceResponse>> _handler;

    public AppPipeServer(Func<ServiceRequest, PipeCaller, Task<ServiceResponse>> handler) => _handler = handler;

    public async Task RunAsync(CancellationToken ct)
    {
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = PipeIdentity.Create(ServicePipe.AppPipeName, allowUsers: true, first);
                first = false;
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                ServiceLog.Write($"App pipe error: {ex.Message}");
                await Task.Delay(1000, ct).ContinueWith(_ => { });
                continue;
            }
            _ = ServeAsync(pipe, ct);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var line = await ServicePipe.ReadLineAsync(pipe, timeout.Token);
                if (line is null) return;
                var caller = PipeIdentity.Identify(pipe);
                ServiceResponse response;
                try
                {
                    var request = ServicePipe.Decode<ServiceRequest>(line) ?? new ServiceRequest();
                    response = await _handler(request, caller);
                }
                catch (System.Text.Json.JsonException)
                {
                    response = ServiceResponse.Fail("Malformed request.");
                }
                await pipe.WriteAsync(ServicePipe.Encode(response), timeout.Token);
                await pipe.FlushAsync(timeout.Token);
                pipe.WaitForPipeDrain();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException)
            {
            }
        }
    }
}

/// <summary>
/// \\.\pipe\AuraSense.Logon: long-lived connections from the credential provider running inside
/// LogonUI (SYSTEM). Line protocol (fields separated by spaces, strings base64):
/// <code>
/// CP → svc  HELLO &lt;session&gt; &lt;scenario&gt; &lt;version&gt;
/// svc → CP  RESET / USER &lt;sid&gt; &lt;hasSecret 0|1&gt; &lt;present 0|1&gt; &lt;b64 device name&gt; / END   (one state snapshot)
/// svc → CP  UNLOCK &lt;request&gt; &lt;sid&gt; &lt;b64 UTF-16LE password&gt;
/// svc → CP  DENY &lt;request&gt; &lt;b64 message&gt;
/// CP → svc  PULL &lt;request&gt; &lt;sid&gt;           (the user pressed the AuraSense tile)
/// CP → svc  RESULT &lt;request&gt; &lt;ntstatus hex&gt; &lt;substatus hex&gt;
/// </code>
/// </summary>
internal sealed class LogonChannel
{
    internal sealed class Client
    {
        public required NamedPipeServerStream Pipe;
        public int SessionId;
        public string Scenario = "unlock";
        public DateTimeOffset ConnectedAt = DateTimeOffset.UtcNow;
        public readonly SemaphoreSlim WriteLock = new(1, 1);
    }

    private readonly List<Client> _clients = new();
    private readonly object _gate = new();

    public event Action<Client>? Connected;
    public event Action<Client, string, string>? PullRequested;
    public event Action<string, uint, uint>? ResultReceived;

    public async Task RunAsync(CancellationToken ct)
    {
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = PipeIdentity.Create(ServicePipe.LogonPipeName, allowUsers: false, first);
                first = false;
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                ServiceLog.Write($"Logon pipe error: {ex.Message}");
                await Task.Delay(1000, ct).ContinueWith(_ => { });
                continue;
            }
            _ = ServeAsync(pipe, ct);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        Client? client = null;
        try
        {
            var caller = PipeIdentity.Identify(pipe);
            if (!caller.IsSystem)
            {
                ServiceLog.Write($"Refused logon channel from non-SYSTEM pid {caller.ProcessId}");
                return;
            }
            using (var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                helloTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                var hello = await ServicePipe.ReadLineAsync(pipe, helloTimeout.Token);
                var parts = hello?.Trim().Split(' ');
                if (parts is null || parts.Length < 3 || parts[0] != "HELLO" || !int.TryParse(parts[1], out var session)
                    || session != caller.SessionId)
                {
                    ServiceLog.Write("Refused logon channel: bad HELLO");
                    return;
                }
                client = new Client { Pipe = pipe, SessionId = session, Scenario = parts[2] };
            }
            lock (_gate) _clients.Add(client);
            ServiceLog.Write($"Lock screen component connected (session {client.SessionId}, {client.Scenario}, {Path.GetFileName(caller.ImagePath)})");
            Connected?.Invoke(client);

            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var line = await ServicePipe.ReadLineAsync(pipe, ct);
                if (line is null) break;
                var p = line.Trim().Split(' ');
                if (p.Length == 3 && p[0] == "PULL") PullRequested?.Invoke(client, p[1], p[2]);
                else if (p.Length >= 3 && p[0] == "RESULT"
                         && uint.TryParse(p[2], System.Globalization.NumberStyles.HexNumber, null, out var status))
                {
                    var sub = p.Length >= 4 && uint.TryParse(p[3], System.Globalization.NumberStyles.HexNumber, null, out var s) ? s : 0;
                    ResultReceived?.Invoke(p[1], status, sub);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ObjectDisposedException) { }
        finally
        {
            if (client is not null)
            {
                lock (_gate) _clients.Remove(client);
                ServiceLog.Write($"Lock screen component disconnected (session {client.SessionId})");
            }
            await pipe.DisposeAsync();
        }
    }

    /// <summary>The newest lock-screen (unlock scenario) connection for a session.</summary>
    public Client? ForSession(int sessionId)
    {
        lock (_gate)
            return _clients.Where(c => c.SessionId == sessionId && c.Scenario == "unlock" && c.Pipe.IsConnected)
                .OrderByDescending(c => c.ConnectedAt).FirstOrDefault();
    }

    public List<Client> AllForSession(int sessionId)
    {
        lock (_gate) return _clients.Where(c => c.SessionId == sessionId && c.Pipe.IsConnected).ToList();
    }

    public async Task<bool> SendAsync(Client client, string line)
    {
        await client.WriteLock.WaitAsync();
        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            await client.Pipe.WriteAsync(bytes);
            await client.Pipe.FlushAsync();
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
        finally { client.WriteLock.Release(); }
    }
}
