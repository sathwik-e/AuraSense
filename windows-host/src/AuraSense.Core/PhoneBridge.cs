using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AuraSense.Core;

/// <summary>
/// Phone → PC unlock bridge (port of the macOS <c>FaceIdKeychainBridgeService</c>).
///
/// A small HTTP listener on the LAN (port 8765) lets the paired phone ask AuraSense to unlock the PC,
/// either from a Home Screen bookmark or an iOS Shortcut / Android HTTP shortcut. Every request that
/// can trigger an unlock must carry the per-install pairing token (header <c>X-AuraSense-Token</c> or
/// query parameter <c>t=</c>), and unlocks only happen on POST. A GET merely serves the page, and only
/// to a request that already presented the valid token.
/// </summary>
public static class PairingToken
{
    public const string HeaderName = "x-aurasense-token";

    /// <summary>32 random bytes, base64url without padding (43 characters).</summary>
    public static string Generate()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool IsWellFormed(string? token) =>
        token is { Length: >= 43 } && token.All(c => c < 128 && (char.IsLetterOrDigit(c) || c == '-' || c == '_'));

    /// <summary>Constant-time comparison.</summary>
    public static bool Matches(string expected, string? presented)
    {
        if (string.IsNullOrEmpty(presented)) return false;
        var e = Encoding.UTF8.GetBytes(expected);
        var g = Encoding.UTF8.GetBytes(presented);
        var diff = g.Length == e.Length ? 0 : 1;
        for (var i = 0; i < e.Length; i++)
        {
            var gi = i < g.Length ? g[i] : (byte)0;
            diff |= gi ^ e[i];
        }
        return diff == 0;
    }
}

public sealed record HttpRequest(string Method, string Path, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers);

public abstract record ParseResult
{
    public sealed record Incomplete : ParseResult;
    public sealed record Complete(HttpRequest Request) : ParseResult;
    public sealed record Invalid(string Status) : ParseResult;
}

/// <summary>Strict, bounded HTTP/1.x request parser (identical rules to the macOS build).</summary>
public static class HttpRequestParser
{
    public const int MaxRequestBytes = 16 * 1024;
    private static readonly HashSet<string> SingleHeaders = new() { "host", "origin", "content-length", PairingToken.HeaderName };

    public static ParseResult Parse(ReadOnlySpan<byte> buffer)
    {
        var headerEnd = buffer.IndexOf("\r\n\r\n"u8);
        if (headerEnd < 0)
            return buffer.Length > MaxRequestBytes ? new ParseResult.Invalid("431 Request Header Fields Too Large") : new ParseResult.Incomplete();

        var headerText = Encoding.UTF8.GetString(buffer[..headerEnd]);
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0) return new ParseResult.Invalid("400 Bad Request");
        var parts = lines[0].Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || !parts[1].StartsWith('/'))
            return new ParseResult.Invalid("400 Bad Request");

        var method = parts[0];
        var target = parts[1];
        string path;
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var uri = new Uri("http://localhost" + target);
            path = Uri.UnescapeDataString(uri.AbsolutePath);
            var q = uri.Query.TrimStart('?');
            if (q.Length > 0)
            {
                foreach (var pair in q.Split('&'))
                {
                    if (pair.Length == 0) continue;
                    var eq = pair.IndexOf('=');
                    var name = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
                    var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                    query.TryAdd(name, value);
                }
            }
        }
        catch (UriFormatException)
        {
            return new ParseResult.Invalid("400 Bad Request");
        }

        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            if (colon < 0) return new ParseResult.Invalid("400 Bad Request");
            var name = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();
            if (headers.ContainsKey(name) && SingleHeaders.Contains(name)) return new ParseResult.Invalid("400 Bad Request");
            headers[name] = value;
        }

        if (headers.ContainsKey("transfer-encoding")) return new ParseResult.Invalid("411 Length Required");
        var bodyLength = 0;
        if (headers.TryGetValue("content-length", out var cl))
        {
            if (!int.TryParse(cl, out bodyLength) || bodyLength < 0) return new ParseResult.Invalid("400 Bad Request");
        }
        var bodyStart = headerEnd + 4;
        if ((long)bodyStart + bodyLength > MaxRequestBytes) return new ParseResult.Invalid("413 Payload Too Large");
        if (buffer.Length - bodyStart < bodyLength) return new ParseResult.Incomplete();
        return new ParseResult.Complete(new HttpRequest(method, path, query, headers));
    }
}

public enum FillStatus { Filled, Throttled, Blocked }

public sealed record FillOutcome(FillStatus Status, string Message);

public sealed record HttpResponse(string Status, string? ContentType, byte[] Body, IReadOnlyList<string> ExtraHeaders)
{
    public byte[] Serialize()
    {
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(Status).Append("\r\n");
        if (ContentType is not null) head.Append("Content-Type: ").Append(ContentType).Append("\r\n");
        head.Append("Cache-Control: no-store, no-cache, must-revalidate\r\n");
        head.Append("X-Content-Type-Options: nosniff\r\n");
        head.Append("X-Frame-Options: DENY\r\n");
        head.Append("Referrer-Policy: no-referrer\r\n");
        foreach (var h in ExtraHeaders) head.Append(h).Append("\r\n");
        head.Append("Content-Length: ").Append(Body.Length).Append("\r\nConnection: close\r\n\r\n");
        var headBytes = Encoding.UTF8.GetBytes(head.ToString());
        var all = new byte[headBytes.Length + Body.Length];
        headBytes.CopyTo(all, 0);
        Body.CopyTo(all, headBytes.Length);
        return all;
    }

    public static HttpResponse Text(string status, string body) =>
        new(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(body), Array.Empty<string>());

    public static HttpResponse Json(string status, bool ok, string message) =>
        new(status, "application/json; charset=utf-8",
            JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["ok"] = ok, ["message"] = message }),
            Array.Empty<string>());

    public static HttpResponse Html(string status, string html) =>
        new(status, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), new[]
        {
            "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
        });
}

/// <summary>Routes bridge requests. Pure logic: the TCP plumbing lives in <see cref="PhoneBridgeServer"/>.</summary>
public sealed class PhoneBridgeRouter
{
    private static readonly HashSet<string> FillPaths = new() { "/api/v1/faceid-autofill", "/api/v1/unlock", "/api/v1/passkey-assert", "/faceid" };
    private static readonly HashSet<string> PagePaths = new() { "/", "/faceid", "/unlock", "/api/v1/faceid-autofill", "/api/v1/unlock" };

    private readonly Func<string> _token;
    private readonly Func<string, Task<FillOutcome>> _fill;

    public PhoneBridgeRouter(Func<string> token, Func<string, Task<FillOutcome>> fill)
    {
        _token = token;
        _fill = fill;
    }

    public async Task<HttpResponse> RouteAsync(HttpRequest request)
    {
        switch (request.Method)
        {
            case "GET":
                if (request.Path == "/favicon.ico") return new HttpResponse("204 No Content", null, Array.Empty<byte>(), Array.Empty<string>());
                if (!PagePaths.Contains(request.Path)) return HttpResponse.Text("404 Not Found", "Not found");
                // GET never unlocks. Only a request that already holds the token gets the page.
                if (!PairingToken.Matches(_token(), request.Query.GetValueOrDefault("t")))
                    return HttpResponse.Html("401 Unauthorized", BridgePages.Unauthorized());
                return HttpResponse.Html("200 OK", BridgePages.Trigger(_token()));

            case "POST":
                if (!FillPaths.Contains(request.Path)) return HttpResponse.Text("404 Not Found", "Not found");
                if (request.Headers.TryGetValue("origin", out var origin))
                {
                    var host = request.Headers.GetValueOrDefault("host") ?? "";
                    if (host.Length == 0 || !string.Equals(origin, "http://" + host, StringComparison.OrdinalIgnoreCase))
                        return HttpResponse.Json("403 Forbidden", false, "Cross-origin requests are not allowed.");
                }
                var presented = request.Headers.GetValueOrDefault(PairingToken.HeaderName) ?? request.Query.GetValueOrDefault("t");
                if (!PairingToken.Matches(_token(), presented))
                    return HttpResponse.Json("401 Unauthorized", false,
                        "Missing or invalid AuraSense pairing token. Re-add the bookmark or Shortcut from AuraSense on your PC.");
                var outcome = await _fill($"Phone Bridge (POST {request.Path})");
                var status = outcome.Status switch
                {
                    FillStatus.Filled => "200 OK",
                    FillStatus.Throttled => "429 Too Many Requests",
                    _ => "409 Conflict",
                };
                return HttpResponse.Json(status, outcome.Status == FillStatus.Filled, outcome.Message);

            default:
                return new HttpResponse("405 Method Not Allowed", "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("Method not allowed"), new[] { "Allow: GET, POST" });
        }
    }
}

/// <summary>Bounded TCP listener in front of <see cref="PhoneBridgeRouter"/>.</summary>
public sealed class PhoneBridgeServer : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private readonly PhoneBridgeRouter _router;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public int Port { get; private set; }
    public bool IsListening => _listener is not null;
    public event Action<string>? StatusChanged;

    public PhoneBridgeServer(PhoneBridgeRouter router) => _router = router;

    public bool Start(int port, IPAddress? bindAddress = null)
    {
        Stop();
        try
        {
            var listener = new TcpListener(bindAddress ?? IPAddress.Any, port);
            listener.Start(16);
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _ = AcceptLoopAsync(listener, _cts.Token);
            StatusChanged?.Invoke($"Listening on port {Port}");
            return true;
        }
        catch (SocketException ex)
        {
            _listener = null;
            StatusChanged?.Invoke($"Port {port} failed to start: {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        try { _listener?.Stop(); } catch (SocketException) { }
        if (_listener is not null) StatusChanged?.Invoke("Stopped");
        _listener = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { if (ct.IsCancellationRequested) return; continue; }
            _ = HandleAsync(client, ct);
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(RequestTimeout);
                var stream = client.GetStream();
                var buffer = new byte[HttpRequestParser.MaxRequestBytes + 1024];
                var length = 0;
                HttpResponse? response = null;
                while (response is null)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(length, Math.Min(8192, buffer.Length - length)), timeout.Token);
                    if (n == 0) return;
                    length += n;
                    switch (HttpRequestParser.Parse(buffer.AsSpan(0, length)))
                    {
                        case ParseResult.Complete c:
                            response = await _router.RouteAsync(c.Request);
                            break;
                        case ParseResult.Invalid inv:
                            response = HttpResponse.Text(inv.Status, inv.Status);
                            break;
                        default:
                            if (length >= buffer.Length) response = HttpResponse.Text("413 Payload Too Large", "413 Payload Too Large");
                            break;
                    }
                }
                var bytes = response.Serialize();
                await stream.WriteAsync(bytes, ct);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
        }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// This PC's IPv4 address on the local network. Wi-Fi and Ethernet win over VPN and virtual
    /// adapters; with no network it falls back to loopback instead of inventing an address.
    /// </summary>
    public static string ResolveLocalIPAddress()
    {
        string? preferred = null, fallback = null;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                var isVirtual = desc.Contains("virtual") || desc.Contains("vpn") || desc.Contains("hyper-v") || desc.Contains("vmware")
                                || desc.Contains("vethernet") || desc.Contains("tap") || desc.Contains("wsl") || desc.Contains("docker");
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var s = addr.Address.ToString();
                    if (s.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                    var physical = nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet
                                   or NetworkInterfaceType.GigabitEthernet;
                    if (physical && !isVirtual) { preferred ??= s; }
                    else fallback ??= s;
                }
            }
        }
        catch (NetworkInformationException) { }
        return preferred ?? fallback ?? "127.0.0.1";
    }
}

/// <summary>
/// Apple Continuity "Nearby Info" (type 0x10) parser. The bound iPhone flips its unlocked flag when
/// Face ID unlocks it; AuraSense uses that edge as an "I'm here" signal (port of the macOS logic).
/// </summary>
public static class ContinuityNearbyInfo
{
    /// <summary>Returns the phone's unlocked state from Apple manufacturer data, or null if absent.</summary>
    public static bool? ParseUnlocked(ReadOnlySpan<byte> mfg)
    {
        if (mfg.Length < 6) return null;
        var company = mfg[0] | (mfg[1] << 8);
        if (company != 0x004C) return null;
        var idx = 2;
        while (idx + 2 <= mfg.Length)
        {
            var type = mfg[idx];
            var len = mfg[idx + 1];
            var start = idx + 2;
            var end = start + len;
            if (end > mfg.Length) break;
            if (type == 0x10 && len >= 2)
            {
                var activity = mfg[start] & 0x0F;
                var flags = mfg[start + 1];
                return (flags & 0x08) != 0 || activity >= 0x07;
            }
            idx = end;
        }
        return null;
    }
}

public static class BridgePages
{
    /// <summary>Served to any GET without a valid token. Contains no token or endpoint secrets.</summary>
    public static string Unauthorized() => """
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"/>
        <meta name="viewport" content="width=device-width,initial-scale=1"/>
        <title>AuraSense</title>
        <style>
          :root { color-scheme: dark; }
          body { margin: 0; padding: 32px 16px; background: #02040a; color: #f5f9ff;
                 font-family: -apple-system, "Segoe UI", Roboto, sans-serif; text-align: center; }
          p { max-width: 380px; margin: 12px auto; font-size: 14px; color: rgba(255,255,255,0.78); line-height: 1.5; }
        </style></head>
        <body>
          <h1 style="font-size:18px;">Pairing token required</h1>
          <p>This link is missing a valid AuraSense pairing token. On your PC, open AuraSense › Phone Unlock and re-add the bookmark or Shortcut from there.</p>
        </body></html>
        """;

    /// <summary>Served only to a GET that already presented the valid token; embeds it so the page can POST.</summary>
    public static string Trigger(string token)
    {
        var safeToken = PairingToken.IsWellFormed(token) ? token : "";
        return """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8"/>
        <meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no"/>
        <meta name="referrer" content="no-referrer"/>
        <title>AuraSense</title>
        <style>
          :root { color-scheme: dark; }
          * { box-sizing: border-box; }
          body { margin: 0; padding: 24px 16px 40px; background: #02040a; color: #f5f9ff;
                 font-family: -apple-system, "Segoe UI", Roboto, sans-serif; display: flex; flex-direction: column; align-items: center; }
          .container { width: 100%; max-width: 420px; }
          .hero { text-align: center; padding: 26px 18px 22px; border-radius: 24px;
                  background: radial-gradient(circle at 50% 35%, #071936 0%, #03060e 75%);
                  border: 1px solid rgba(56, 214, 255, 0.35); box-shadow: 0 0 36px rgba(34, 150, 255, 0.18); margin-bottom: 16px; }
          .wordmark { font-size: 18px; font-weight: 300; letter-spacing: 5px; margin: 0 0 8px; }
          .wordmark .sense { color: #38d6ff; }
          .sub { font-size: 13px; color: rgba(255,255,255,0.72); margin: 0 0 16px; }
          .btn-post { width: 100%; padding: 15px 18px; border-radius: 14px; border: none;
                      background: linear-gradient(135deg, #1f5eff 0%, #29c4ff 60%, #38f2ee 100%);
                      color: #020610; font-size: 15px; font-weight: 700; cursor: pointer; }
          .btn-post:disabled { opacity: 0.55; }
          #status { margin-top: 12px; padding: 9px 12px; border-radius: 10px; background: rgba(56, 214, 255, 0.10);
                    color: #38f2ee; font-size: 13px; font-weight: 600; }
          .card { background: rgba(255,255,255,0.03); border: 1px solid rgba(255,255,255,0.10); border-radius: 18px; padding: 16px; }
          .card h2 { font-size: 14px; margin: 0 0 10px; color: #38d6ff; letter-spacing: 0.5px; }
          ol { margin: 0; padding-left: 18px; font-size: 13px; line-height: 1.55; color: rgba(255,255,255,0.85); }
          ol li { margin-bottom: 7px; }
        </style>
        </head>
        <body>
          <div class="container">
            <div class="hero">
              <svg viewBox="0 0 120 120" width="112" height="112" style="margin:0 auto 14px;display:block">
                <defs>
                  <linearGradient id="g" x1="0%" y1="100%" x2="100%" y2="0%">
                    <stop offset="0%" stop-color="#1f5eff"/><stop offset="55%" stop-color="#38d6ff"/><stop offset="100%" stop-color="#38f2ee"/>
                  </linearGradient>
                </defs>
                <circle cx="60" cy="60" r="52" fill="none" stroke="url(#g)" stroke-width="2.5"/>
                <path d="M 34 62 A 28 28 0 1 1 86 62 A 26.5 26.5 0 1 0 34 62 Z" fill="url(#g)"/>
              </svg>
              <div class="wordmark"><span>ΛURΛ</span><span class="sense">SENSE</span></div>
              <p class="sub">Opening this page unlocks your PC once, if it is on the Windows lock screen.</p>
              <button id="fillBtn" class="btn-post" onclick="sendUnlock('manual_button')">Unlock PC Again</button>
              <div id="status">Unlocking PC...</div>
            </div>
            <div class="card">
              <h2>Quick Setup</h2>
              <ol>
                <li><strong>Home Screen icon</strong>: iPhone Safari <strong>Share › Add to Home Screen</strong>, or Chrome on Android <strong>⋮ › Add to Home screen</strong>. Opening the icon unlocks your PC once.</li>
                <li><strong>Shortcut (POST)</strong>: add <strong>Get Contents of URL</strong> with the API URL shown in AuraSense, Method <strong>POST</strong>, and a header <strong>X-AuraSense-Token</strong> set to the pairing token.</li>
                <li>If you regenerate the token in AuraSense, re-add the icon and Shortcut.</li>
              </ol>
            </div>
          </div>
          <script>
          const AURA_TOKEN = "__TOKEN__";
          let inFlight = false;
          async function sendUnlock(trigger) {
            if (inFlight) return;
            inFlight = true;
            const st = document.getElementById('status');
            const btn = document.getElementById('fillBtn');
            btn.disabled = true;
            st.style.color = '#38f2ee';
            st.textContent = 'Unlocking PC...';
            try {
              const res = await fetch('/api/v1/unlock', {
                method: 'POST', cache: 'no-store',
                headers: { 'Content-Type': 'application/json', 'X-AuraSense-Token': AURA_TOKEN },
                body: JSON.stringify({ trigger: trigger, ts: Date.now() })
              });
              const data = await res.json();
              st.style.color = data.ok ? '#38f2ee' : '#ff6b81';
              st.textContent = data.ok ? 'PC unlocked.' : (data.message || 'Request refused.');
            } catch (e) {
              st.style.color = '#ff6b81';
              st.textContent = 'Connection error: ' + e.message;
            } finally {
              inFlight = false;
              btn.disabled = false;
            }
          }
          // Exactly one automatic unlock per page open; further unlocks need the button.
          let autoDone = false;
          function autoOnce() { if (autoDone) return; autoDone = true; sendUnlock('auto_open'); }
          if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', autoOnce, { once: true });
          else autoOnce();
          </script>
        </body>
        </html>
        """.Replace("__TOKEN__", safeToken);
    }
}
