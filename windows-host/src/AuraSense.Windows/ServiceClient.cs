using System.IO.Pipes;
using System.Security.Principal;
using AuraSense.Core;

namespace AuraSense.Windows;

/// <summary>Talks to the AuraSense service over \\.\pipe\AuraSense.Service.</summary>
internal sealed class ServiceClient
{
    public string? LastError { get; private set; }

    /// <summary>Sends one request. Returns null if the service can't be reached (LastError says why).</summary>
    public async Task<ServiceResponse?> SendAsync(ServiceRequest request, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        try
        {
            // Identification lets the service see who we are without being able to act as us.
            await using var pipe = new NamedPipeClientStream(".", ServicePipe.AppPipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(1500, cts.Token);
            if (!IsGenuineService(pipe))
            {
                LastError = "Something other than the AuraSense service answered on its pipe.";
                return null;
            }
            await pipe.WriteAsync(ServicePipe.Encode(request), cts.Token);
            await pipe.FlushAsync(cts.Token);
            var line = await ServicePipe.ReadLineAsync(pipe, cts.Token);
            if (line is null)
            {
                LastError = "The AuraSense service closed the connection.";
                return null;
            }
            LastError = null;
            return ServicePipe.Decode<ServiceResponse>(line);
        }
        catch (TimeoutException)
        {
            LastError = "The AuraSense service isn't running.";
        }
        catch (OperationCanceledException)
        {
            LastError = "The AuraSense service didn't answer in time.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            LastError = $"Couldn't talk to the AuraSense service: {ex.Message}";
        }
        return null;
    }

    /// <summary>
    /// The pipe server must be the process the Service Control Manager started for AuraSenseService.
    /// A standard user can't open a LocalSystem process (OpenProcess, ProcessIdToSessionId and
    /// QueryFullProcessImageName all fail with access denied), but anyone may ask the SCM for a
    /// service's PID, and only the SCM decides which process that is.
    /// </summary>
    private static bool IsGenuineService(NamedPipeClientStream pipe)
    {
        if (!Win32.GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid)) return false;
        return Win32.ServiceProcessId(ServicePipe.ServiceName) is int servicePid && servicePid == pid;
    }

    public async Task<string?> RunAsync(ServiceRequest request)
    {
        var r = await SendAsync(request);
        if (r is null) return LastError ?? "The AuraSense service isn't running.";
        return r.Ok ? null : r.Error ?? "The AuraSense service refused the request.";
    }
}

/// <summary>The trusted-device binding lives in the service, out of the user's reach.</summary>
internal sealed class ServiceTrustAuthority : ITrustAuthority
{
    private readonly ServiceClient _client;
    public bool IsAvailable { get; set; }

    public ServiceTrustAuthority(ServiceClient client) => _client = client;

    public async Task<AuthorityResult> SetBindingAsync(TrustedDeviceRecord record, string? authPassword)
    {
        var r = await _client.SendAsync(new ServiceRequest { Op = ServiceOps.SetBinding, Binding = record, AuthPassword = authPassword });
        if (r is null) return new AuthorityResult(false, _client.LastError, Unreachable: true);
        return r.Ok ? AuthorityResult.Success : new AuthorityResult(false, r.Error);
    }

    public async Task<AuthorityResult> ClearBindingAsync(string authPassword)
    {
        var r = await _client.SendAsync(new ServiceRequest { Op = ServiceOps.ClearBinding, AuthPassword = authPassword });
        if (r is null) return new AuthorityResult(false, _client.LastError, Unreachable: true);
        return r.Ok ? AuthorityResult.Success : new AuthorityResult(false, r.Error);
    }
}
