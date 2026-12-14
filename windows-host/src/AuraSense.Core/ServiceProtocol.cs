using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AuraSense.Core;

/// <summary>
/// Wire protocol between AuraSense.exe (the user's tray app) and the AuraSense service (SYSTEM).
/// One UTF-8 JSON object per line: the app writes a request, the service answers with one response
/// and closes the pipe. The password travels app → service only when the user saves it or proves
/// it for a protected action; it never travels back.
/// </summary>
public static class ServicePipe
{
    /// <summary>\\.\pipe\AuraSense.Service — interactive users may connect; the service checks who.</summary>
    public const string AppPipeName = "AuraSense.Service";
    /// <summary>\\.\pipe\AuraSense.Logon — SYSTEM only; used by the lock-screen credential provider.</summary>
    public const string LogonPipeName = "AuraSense.Logon";
    /// <summary>The Windows service name the installer registers (sc.exe create AuraSenseService).</summary>
    public const string ServiceName = "AuraSenseService";
    public const int ProtocolVersion = 1;
    public const int MaxMessageBytes = 64 * 1024;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Encode<T>(T message)
    {
        var json = JsonSerializer.Serialize(message, Json);
        return Encoding.UTF8.GetBytes(json + "\n");
    }

    public static T? Decode<T>(string line) => JsonSerializer.Deserialize<T>(line, Json);

    /// <summary>Reads one newline-terminated message, refusing anything larger than <see cref="MaxMessageBytes"/>.</summary>
    public static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new List<byte>(512);
        var one = new byte[1024];
        while (true)
        {
            var n = await stream.ReadAsync(one, ct);
            if (n == 0) return buffer.Count == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
            for (var i = 0; i < n; i++)
            {
                if (one[i] == (byte)'\n') return Encoding.UTF8.GetString(buffer.ToArray());
                buffer.Add(one[i]);
                if (buffer.Count > MaxMessageBytes) throw new InvalidDataException("Message too large.");
            }
        }
    }
}

public static class ServiceOps
{
    public const string Status = "status";
    public const string VerifyPassword = "verifyPassword";
    public const string SetPassword = "setPassword";
    public const string ClearPassword = "clearPassword";
    public const string SetBinding = "setBinding";
    public const string ClearBinding = "clearBinding";
    public const string SetKeepRunning = "setKeepRunning";
    public const string StopCompletely = "stopCompletely";
    public const string Presence = "presence";
    public const string Unlock = "unlock";
    public const string SetSkipLockScreen = "setSkipLockScreen";
}

public static class UnlockResults
{
    public const string Unlocked = "unlocked";
    public const string AlreadyUnlocked = "alreadyUnlocked";
    public const string MissingPassword = "missingPassword";
    public const string ProviderUnavailable = "providerUnavailable";
    public const string Failed = "failed";
    public const string Timeout = "timeout";
    public const string Busy = "busy";
}

public sealed class ServiceRequest
{
    public string Op { get; set; } = "";
    public int Version { get; set; } = ServicePipe.ProtocolVersion;
    public string? Password { get; set; }
    public string? AuthPassword { get; set; }
    public TrustedDeviceRecord? Binding { get; set; }
    public bool? Enabled { get; set; }
    public string? DeviceName { get; set; }
    public string? Trigger { get; set; }
    public bool? Present { get; set; }
    public int? Rssi { get; set; }
}

public sealed class ServiceStatus
{
    public string Version { get; set; } = "";
    public string AccountName { get; set; } = "";
    public bool HasPassword { get; set; }
    public TrustedDeviceRecord? Binding { get; set; }
    public bool KeepRunning { get; set; } = true;
    public bool ProviderRegistered { get; set; }
    public bool LogonUiConnected { get; set; }
    public bool SessionLocked { get; set; }
    /// <summary>Seconds since the service last confirmed an AuraSense unlock for this account, or null.</summary>
    public double? SecondsSinceAuraUnlock { get; set; }
    public bool SkipLockScreen { get; set; }
}

public sealed class ServiceResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    /// <summary>For <c>unlock</c>: one of <see cref="UnlockResults"/>.</summary>
    public string? Result { get; set; }
    public ServiceStatus? Status { get; set; }

    public static ServiceResponse Success(string? result = null) => new() { Ok = true, Result = result };
    public static ServiceResponse Fail(string error, string? result = null) => new() { Ok = false, Error = error, Result = result };
}
