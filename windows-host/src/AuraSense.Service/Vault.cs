using System.Runtime.InteropServices;
using System.Text;

namespace AuraSense.Service;

/// <summary>
/// Keeps each account's Windows password as an LSA private ("L$") secret. Only code running as
/// SYSTEM on this PC can read L$ secrets; they are encrypted by LSA and never leave the machine.
/// (The macOS build kept it in the login Keychain.)
/// </summary>
internal static class SecretVault
{
    private static string KeyFor(string sid) => "L$AuraSense_" + sid;

    private static IntPtr OpenPolicy()
    {
        var attrs = new Native.LSA_OBJECT_ATTRIBUTES { Length = Marshal.SizeOf<Native.LSA_OBJECT_ATTRIBUTES>() };
        var status = Native.LsaOpenPolicy(IntPtr.Zero, ref attrs,
            Native.POLICY_GET_PRIVATE_INFORMATION | Native.POLICY_CREATE_SECRET, out var handle);
        if (status != 0) throw new System.ComponentModel.Win32Exception(Native.LsaNtStatusToWinError(status));
        return handle;
    }

    private sealed class PinnedString : IDisposable
    {
        public Native.LSA_UNICODE_STRING Value;
        private readonly IntPtr _buffer;
        private readonly int _bytes;

        public PinnedString(ReadOnlySpan<char> text)
        {
            _bytes = text.Length * 2;
            _buffer = Marshal.AllocHGlobal(Math.Max(_bytes, 2));
            unsafe
            {
                fixed (char* p = text) Buffer.MemoryCopy(p, (void*)_buffer, _bytes, _bytes);
            }
            Value = new Native.LSA_UNICODE_STRING { Length = (ushort)_bytes, MaximumLength = (ushort)_bytes, Buffer = _buffer };
        }

        public void Dispose()
        {
            unsafe { new Span<byte>((void*)_buffer, Math.Max(_bytes, 2)).Clear(); }
            Marshal.FreeHGlobal(_buffer);
        }
    }

    public static void Store(string sid, ReadOnlySpan<char> password)
    {
        if (password.Length == 0 || password.Length > 256) throw new ArgumentException("Password length is not valid.");
        var policy = OpenPolicy();
        try
        {
            using var key = new PinnedString(KeyFor(sid));
            using var data = new PinnedString(password);
            var dataPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Native.LSA_UNICODE_STRING>());
            try
            {
                Marshal.StructureToPtr(data.Value, dataPtr, false);
                var k = key.Value;
                var status = Native.LsaStorePrivateData(policy, ref k, dataPtr);
                if (status != 0) throw new System.ComponentModel.Win32Exception(Native.LsaNtStatusToWinError(status));
            }
            finally { Marshal.FreeHGlobal(dataPtr); }
        }
        finally { Native.LsaClose(policy); }
    }

    public static void Delete(string sid)
    {
        var policy = OpenPolicy();
        try
        {
            using var key = new PinnedString(KeyFor(sid));
            var k = key.Value;
            var status = Native.LsaStorePrivateData(policy, ref k, IntPtr.Zero);
            if (status != 0 && status != Native.STATUS_OBJECT_NAME_NOT_FOUND)
                throw new System.ComponentModel.Win32Exception(Native.LsaNtStatusToWinError(status));
        }
        finally { Native.LsaClose(policy); }
    }

    /// <summary>Returns the secret as UTF-16 bytes (caller must clear the array), or null if none is stored.</summary>
    public static byte[]? RetrieveUtf16(string sid)
    {
        var policy = OpenPolicy();
        try
        {
            using var key = new PinnedString(KeyFor(sid));
            var k = key.Value;
            var status = Native.LsaRetrievePrivateData(policy, ref k, out var dataPtr);
            if (status == Native.STATUS_OBJECT_NAME_NOT_FOUND) return null;
            if (status != 0) throw new System.ComponentModel.Win32Exception(Native.LsaNtStatusToWinError(status));
            try
            {
                var s = Marshal.PtrToStructure<Native.LSA_UNICODE_STRING>(dataPtr);
                if (s.Length == 0 || s.Buffer == IntPtr.Zero) return null;
                var bytes = new byte[s.Length];
                Marshal.Copy(s.Buffer, bytes, 0, s.Length);
                unsafe { new Span<byte>((void*)s.Buffer, s.Length).Clear(); }
                return bytes;
            }
            finally { Native.LsaFreeMemory(dataPtr); }
        }
        finally { Native.LsaClose(policy); }
    }

    public static bool Exists(string sid)
    {
        try
        {
            var bytes = RetrieveUtf16(sid);
            if (bytes is null) return false;
            Array.Clear(bytes);
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// Checks a typed password against Windows itself (LogonUser), never against the stored copy.
/// Tries the local account name and, for Microsoft-account–linked accounts, MicrosoftAccount\email.
/// </summary>
internal static class AccountVerifier
{
    public sealed record Identity(string Sid, string Domain, string User, string? MicrosoftAccount)
    {
        public string Display => MicrosoftAccount ?? $"{Domain}\\{User}";
    }

    public static Identity Resolve(System.Security.Principal.SecurityIdentifier sid)
    {
        var account = ((System.Security.Principal.NTAccount)sid.Translate(typeof(System.Security.Principal.NTAccount))).Value;
        var slash = account.IndexOf('\\');
        var domain = slash > 0 ? account[..slash] : Environment.MachineName;
        var user = slash > 0 ? account[(slash + 1)..] : account;
        return new Identity(sid.Value, domain, user, MicrosoftAccountFor(user));
    }

    /// <summary>The Microsoft account e-mail linked to a local account (USER_INFO_24), or null.</summary>
    private static string? MicrosoftAccountFor(string localUser)
    {
        try
        {
            if (Native.NetUserGetInfo(null, localUser, 24, out var buf) != 0 || buf == IntPtr.Zero) return null;
            try
            {
                var info = Marshal.PtrToStructure<Native.USER_INFO_24>(buf);
                return info.usri24_internet_identity && !string.IsNullOrWhiteSpace(info.usri24_internet_principal_name)
                    ? info.usri24_internet_principal_name
                    : null;
            }
            finally { Native.NetApiBufferFree(buf); }
        }
        catch (Exception) { return null; }
    }

    /// <summary>True when Windows accepts <paramref name="password"/> for the account.</summary>
    public static bool Verify(Identity id, string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length > 256) return false;
        var candidates = new List<(string User, string? Domain)> { (id.User, id.Domain) };
        if (id.MicrosoftAccount is { } msa) candidates.Add((msa, "MicrosoftAccount"));

        var pw = Marshal.StringToHGlobalUni(password);
        try
        {
            foreach (var (user, domain) in candidates)
            {
                // Network logon first (no side effects); interactive also accepts cached credentials offline.
                foreach (var type in new[] { Native.LOGON32_LOGON_NETWORK, Native.LOGON32_LOGON_INTERACTIVE })
                {
                    if (Native.LogonUserW(user, domain, pw, type, Native.LOGON32_PROVIDER_DEFAULT, out var token))
                    {
                        Native.CloseHandle(token);
                        return true;
                    }
                }
            }
            return false;
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(pw);
        }
    }
}

/// <summary>Remembers failed verifications per account: 5 failures lock prompts out for 30 s (as on macOS).</summary>
internal sealed class VerificationLimiter
{
    private readonly Dictionary<string, (int Failures, DateTimeOffset Until)> _state = new();
    private readonly object _gate = new();

    public TimeSpan? LockedOutFor(string sid)
    {
        lock (_gate)
        {
            if (_state.TryGetValue(sid, out var s) && s.Until > DateTimeOffset.UtcNow) return s.Until - DateTimeOffset.UtcNow;
            return null;
        }
    }

    public void Record(string sid, bool ok)
    {
        lock (_gate)
        {
            if (ok) { _state.Remove(sid); return; }
            var cur = _state.TryGetValue(sid, out var s) ? s : (0, DateTimeOffset.MinValue);
            var failures = cur.Item1 + 1;
            _state[sid] = failures >= 5 ? (0, DateTimeOffset.UtcNow.AddSeconds(30)) : (failures, cur.Item2);
        }
    }
}

internal static class Utf16
{
    public static string ToBase64(byte[] utf16) => Convert.ToBase64String(utf16);
    public static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
}
