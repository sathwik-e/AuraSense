using System.Net;
using System.Net.Sockets;
using System.Text;
using AuraSense.Core;

namespace AuraSense.Tests;

public class BridgeTests
{
    private static HttpRequest ParseOk(string raw)
    {
        var r = HttpRequestParser.Parse(Encoding.UTF8.GetBytes(raw));
        return Assert.IsType<ParseResult.Complete>(r).Request;
    }

    [Fact]
    public void ParsesQueryAndLowercasesHeaders()
    {
        var req = ParseOk("GET /unlock?t=abc%2Bd&x=1 HTTP/1.1\r\nHost: 10.0.0.2:8765\r\nX-AuraSense-Token: zz\r\n\r\n");
        Assert.Equal("GET", req.Method);
        Assert.Equal("/unlock", req.Path);
        Assert.Equal("abc+d", req.Query["t"]);
        Assert.Equal("zz", req.Headers["x-aurasense-token"]);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nHost: b\r\n\r\n", "400 Bad Request")]
    [InlineData("POST / HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n", "411 Length Required")]
    [InlineData("GET nope HTTP/1.1\r\n\r\n", "400 Bad Request")]
    [InlineData("POST / HTTP/1.1\r\nContent-Length: 999999\r\n\r\n", "413 Payload Too Large")]
    public void RejectsMalformedRequests(string raw, string status)
    {
        var r = HttpRequestParser.Parse(Encoding.UTF8.GetBytes(raw));
        Assert.Equal(status, Assert.IsType<ParseResult.Invalid>(r).Status);
    }

    [Fact]
    public void WaitsForTheBody()
    {
        var r = HttpRequestParser.Parse(Encoding.UTF8.GetBytes("POST / HTTP/1.1\r\nContent-Length: 10\r\n\r\n12345"));
        Assert.IsType<ParseResult.Incomplete>(r);
    }

    [Fact]
    public void TokensAreLongRandomAndComparedExactly()
    {
        var a = PairingToken.Generate();
        var b = PairingToken.Generate();
        Assert.NotEqual(a, b);
        Assert.True(PairingToken.IsWellFormed(a));
        Assert.True(PairingToken.Matches(a, a));
        Assert.False(PairingToken.Matches(a, a[..^1]));
        Assert.False(PairingToken.Matches(a, a + "x"));
        Assert.False(PairingToken.Matches(a, null));
    }

    [Fact]
    public async Task GetNeverUnlocksAndPostNeedsTheToken()
    {
        var fills = 0;
        var token = PairingToken.Generate();
        var router = new PhoneBridgeRouter(() => token, _ => { fills++; return Task.FromResult(new FillOutcome(FillStatus.Filled, "ok")); });

        var page = await router.RouteAsync(ParseOk($"GET /unlock?t={token} HTTP/1.1\r\nHost: h\r\n\r\n"));
        Assert.StartsWith("200", page.Status);
        Assert.Contains(token, Encoding.UTF8.GetString(page.Body));
        Assert.Equal(0, fills);

        var noToken = await router.RouteAsync(ParseOk("GET /unlock HTTP/1.1\r\nHost: h\r\n\r\n"));
        Assert.StartsWith("401", noToken.Status);
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(noToken.Body));

        var bad = await router.RouteAsync(ParseOk("POST /api/v1/unlock?t=wrong HTTP/1.1\r\nHost: h\r\n\r\n"));
        Assert.StartsWith("401", bad.Status);

        var cross = await router.RouteAsync(ParseOk($"POST /api/v1/unlock HTTP/1.1\r\nHost: h\r\nOrigin: http://evil\r\nX-AuraSense-Token: {token}\r\n\r\n"));
        Assert.StartsWith("403", cross.Status);
        Assert.Equal(0, fills);

        var good = await router.RouteAsync(ParseOk($"POST /api/v1/unlock HTTP/1.1\r\nHost: h\r\nOrigin: http://h\r\nX-AuraSense-Token: {token}\r\n\r\n"));
        Assert.StartsWith("200", good.Status);
        Assert.Equal(1, fills);

        // The macOS path still works for existing Shortcuts.
        var legacy = await router.RouteAsync(ParseOk($"POST /api/v1/faceid-autofill?t={token} HTTP/1.1\r\nHost: h\r\n\r\n"));
        Assert.StartsWith("200", legacy.Status);
        Assert.Equal(2, fills);
    }

    [Fact]
    public async Task ServesRealTcpClients()
    {
        var token = PairingToken.Generate();
        var router = new PhoneBridgeRouter(() => token, _ => Task.FromResult(new FillOutcome(FillStatus.Blocked, "PC is already unlocked")));
        using var server = new PhoneBridgeServer(router);
        Assert.True(server.Start(0, IPAddress.Loopback));

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var page = await http.GetAsync($"/unlock?t={token}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());

        var msg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/unlock");
        msg.Headers.Add("X-AuraSense-Token", token);
        var post = await http.SendAsync(msg);
        Assert.Equal(HttpStatusCode.Conflict, post.StatusCode);
        Assert.Contains("already unlocked", await post.Content.ReadAsStringAsync());

        // A client that never finishes its request is dropped after the timeout.
        using var slow = new TcpClient();
        await slow.ConnectAsync(IPAddress.Loopback, server.Port);
        await slow.GetStream().WriteAsync("GET / HTTP/1.1\r\n"u8.ToArray());
        var buf = new byte[16];
        var read = await slow.GetStream().ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(0, read);
    }

    [Fact]
    public void ParsesAppleNearbyInfo()
    {
        // company 0x004C, type 0x10 len 5, activity 0x07 (unlocked), flags 0x18
        var unlocked = new byte[] { 0x4C, 0x00, 0x10, 0x05, 0x07, 0x18, 0x00, 0x00, 0x00 };
        var locked = new byte[] { 0x4C, 0x00, 0x10, 0x05, 0x01, 0x10, 0x00, 0x00, 0x00 };
        var other = new byte[] { 0x75, 0x00, 0x10, 0x05, 0x07, 0x18, 0x00, 0x00, 0x00 };
        Assert.True(ContinuityNearbyInfo.ParseUnlocked(unlocked));
        Assert.False(ContinuityNearbyInfo.ParseUnlocked(locked));
        Assert.Null(ContinuityNearbyInfo.ParseUnlocked(other));
        Assert.Null(ContinuityNearbyInfo.ParseUnlocked(new byte[] { 0x4C, 0x00, 0x10 }));
    }

    private sealed class MemoryTokens : ITokenStore
    {
        public string? Value;
        public string? Load() => Value;
        public string? Save(string token) { Value = token; return null; }
    }

    [Fact]
    public async Task BridgeRefusesWhenTheBoundDeviceIsAway()
    {
        var rig = new Rig();
        var bridge = new PhoneUnlockBridge(rig.Settings, rig.Engine, rig.Platform, new MemoryTokens(), a => a(), rig.Time);
        rig.Hold(-50, 3);
        rig.Hold(-95, 30);
        rig.Time.AdvanceSeconds(40);
        Assert.True(rig.Platform.Locked);
        var away = await bridge.PerformFillAsync("test");
        Assert.Equal(FillStatus.Blocked, away.Status);
        Assert.Equal(0, rig.Platform.UnlockCalls);

        bridge.RequireDeviceInRange = false;
        var ok = await bridge.PerformFillAsync("test");
        Assert.Equal(FillStatus.Filled, ok.Status);
        var throttled = await bridge.PerformFillAsync("test");
        Assert.Equal(FillStatus.Throttled, throttled.Status);
        bridge.Dispose();
    }
}

public class MiscTests
{
    [Fact]
    public void ChimeIsAValidWav()
    {
        var wav = AuraChimes.RenderWav(AuraChime.Bloom);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(wav.Length - 8, BitConverter.ToInt32(wav, 4));
        Assert.True(wav.Length > 44_100); // over half a second of 16-bit mono
    }

    [Theory]
    [InlineData("v1.5", "1.4.0", true)]
    [InlineData("v1.4", "1.4.0", false)]
    [InlineData("1.4.1", "1.4", true)]
    [InlineData("windows-v1.10.0", "1.9.9", true)]
    [InlineData("v1.3.9", "1.4.0", false)]
    public void ComparesVersions(string tag, string current, bool newer) =>
        Assert.Equal(newer, AppVersion.IsNewer(tag, current));

    [Fact]
    public void CelebratesOnlyConfirmedAuraUnlocksOnce()
    {
        var time = new FakeTime();
        var s = new AuraSettings();
        var sounds = 0;
        var animations = 0;
        var c = new UnlockCelebration(s, () => sounds++, (_, _) => animations++, time);
        Assert.False(c.HandleSystemUnlocked()); // manual unlock
        Assert.Equal(0, sounds);
        c.ExpectAuraUnlock("iPhone");
        Assert.True(c.HandleSystemUnlocked());
        Assert.True(c.HandleSystemUnlocked() is false || sounds == 1);
        Assert.Equal(1, sounds);
        Assert.Equal(1, animations);
        c.ExpectAuraUnlock("iPhone");
        time.AdvanceSeconds(20);
        Assert.False(c.HandleSystemUnlocked()); // expired expectation
    }

    [Fact]
    public void SettingsRoundTrip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aura-{Guid.NewGuid():N}.json");
        var store = new SettingsStore(path);
        var s = new AuraSettings { SelectedDeviceId = "aep:x", UnlockThresholdRssi = -58 };
        store.Save(s);
        var back = store.Load();
        Assert.Equal("aep:x", back.SelectedDeviceId);
        Assert.Equal(-58, back.UnlockThresholdRssi);
        File.WriteAllText(path, "{ not json");
        Assert.Equal(-62, store.Load().UnlockThresholdRssi);
        File.Delete(path);
    }

    [Fact]
    public void ServiceMessagesRoundTrip()
    {
        var req = new ServiceRequest { Op = ServiceOps.SetBinding, Binding = new TrustedDeviceRecord("aep:1", "iPhone", "Phone"), AuthPassword = "pw" };
        var line = Encoding.UTF8.GetString(ServicePipe.Encode(req)).TrimEnd('\n');
        Assert.DoesNotContain("\n", line);
        var back = ServicePipe.Decode<ServiceRequest>(line)!;
        Assert.Equal("aep:1", back.Binding!.Id);
        Assert.Equal("pw", back.AuthPassword);
    }
}
