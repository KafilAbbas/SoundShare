using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Network;
using Xunit;

namespace SoundShare.Engine.Tests;

public sealed class RelayServerProtocolTests
{
    [Fact]
    public void RankLanAddresses_PrefersWifiAndRoutedEthernetOverHostOnlyAdapters()
    {
        var addresses = RelayServer.RankLanAddresses([
            (IPAddress.Parse("192.168.234.1"), NetworkInterfaceType.Ethernet, false),
            (IPAddress.Parse("10.0.0.5"), NetworkInterfaceType.Ethernet, true),
            (IPAddress.Parse("192.168.10.5"), NetworkInterfaceType.Wireless80211, false),
            (IPAddress.Parse("192.168.0.8"), NetworkInterfaceType.Wireless80211, true)
        ]);

        Assert.Equal(["192.168.0.8", "192.168.10.5", "10.0.0.5", "192.168.234.1"], addresses);
    }

    [Fact]
    public void RankLanAddresses_SkipsUnusableWifiAddressesAndDeduplicatesFallbacks()
    {
        var ethernet = IPAddress.Parse("10.0.0.5");
        var addresses = RelayServer.RankLanAddresses([
            (IPAddress.Parse("fe80::1"), NetworkInterfaceType.Wireless80211, true),
            (IPAddress.Parse("169.254.0.3"), NetworkInterfaceType.Wireless80211, false),
            (IPAddress.Loopback, NetworkInterfaceType.Wireless80211, false),
            (IPAddress.Any, NetworkInterfaceType.Wireless80211, false),
            (ethernet, NetworkInterfaceType.Ethernet, false),
            (ethernet, NetworkInterfaceType.Ethernet, false)
        ]);

        Assert.Equal(["10.0.0.5"], addresses);
    }

    [Fact]
    public void ComputeWebSocketAcceptKey_Rfc6455TestVector_MatchesSpec()
    {
        // Official RFC 6455 Section 1.3 example.
        var accept = RelayServer.ComputeWebSocketAcceptKey("dGhlIHNhbXBsZSBub25jZQ==");

        Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", accept);
    }

    [Fact]
    public void EncodeWebSocketFrame_ShortPayload_ProducesValidHeader()
    {
        byte[] payload = [1, 2, 3, 4, 5];
        var frame = new byte[16];

        var len = RelayServer.EncodeWebSocketFrame(frame, payload, opcode: 0x02);

        Assert.Equal(7, len);
        Assert.Equal(0x82, frame[0]);
        Assert.Equal(5, frame[1]);
        Assert.Equal(payload, frame.AsSpan(2, 5).ToArray());
    }

    [Fact]
    public void EncodeWebSocketFrame_MediumPayload_Uses16BitExtendedLength()
    {
        var payload = new byte[300];
        var frame = new byte[310];

        var len = RelayServer.EncodeWebSocketFrame(frame, payload, opcode: 0x02);

        Assert.Equal(304, len);
        Assert.Equal(0x82, frame[0]);
        Assert.Equal(126, frame[1]);
        Assert.Equal(300, (frame[2] << 8) | frame[3]);
    }

    [Fact]
    public void GeneratePassword_ReturnsExpectedLengthAndSafeCharacters()
    {
        var pwd = RelayServer.GeneratePassword(10);

        Assert.Equal(10, pwd.Length);
        Assert.All(pwd, c => Assert.True(char.IsLetterOrDigit(c)));
    }

    [Fact]
    public void Start_EmptyShortOrTooLongPassword_ThrowsArgumentException()
    {
        using var server = new RelayServer();

        Assert.Throws<ArgumentException>(() => server.Start(port: 0, password: ""));
        Assert.Throws<ArgumentException>(() => server.Start(port: 0, password: "123"));
        Assert.Throws<ArgumentException>(() => server.Start(port: 0, password: new string('a', RelayServer.MaxPasswordLength + 1)));
    }

    [Fact]
    public void HashPassword_UsesPbkdf2AndIsSalted()
    {
        var salt1 = new byte[16];
        var salt2 = new byte[16];
        salt2[0] = 1;

        var h1 = RelayServer.HashPassword("CustomPass42", salt1);
        var h2 = RelayServer.HashPassword("CustomPass42", salt2);

        Assert.Equal(32, h1.Length);
        Assert.NotEqual(h1, h2);
    }

    [Fact]
    public void BuildPlayerHtml_UsesSessionTokenFlowAndIncludesPersonalTuningControls()
    {
        var html = RelayServer.BuildPlayerHtml();

        Assert.Contains("id=\"pin\"", html);
        Assert.Contains("type=\"password\"", html);
        Assert.Contains("/auth", html);
        Assert.Contains("/ws?token=", html);
        Assert.DoesNotContain("/ws?password=", html);
        Assert.Contains("X-SoundShare-Password", html);
        Assert.Contains("createBiquadFilter", html);
        Assert.Contains("createDynamicsCompressor", html);
        Assert.Contains("data-preset=\"movie\"", html);
        Assert.Contains("localStorage", html);
        Assert.Contains("widthFactor", html);
    }

    [Theory]
    [InlineData("192.168.1.42", 48200, "ws://192.168.1.42:48200/ws")]
    [InlineData("http://192.168.1.42:49000", 48200, "ws://192.168.1.42:49000/ws")]
    [InlineData("ws://myhost:48200/ws", 48200, "ws://myhost:48200/ws")]
    [InlineData("10.0.0.5:50000", 48200, "ws://10.0.0.5:50000/ws")]
    public void NormalizeWebSocketUrl_HandlesAllFormats(string input, int port, string expected)
    {
        Assert.Equal(expected, RelayClient.NormalizeWebSocketUrl(input, port));
    }

    [Fact]
    public async Task AuthAndHealthEndpoints_EnforcePostTokenAndLockout()
    {
        using var server = new RelayServer();
        server.Start(port: 0, password: "TestPassword1");
        var port = server.BoundPort;

        Assert.True(server.VerifyPassword("TestPassword1"));
        Assert.False(server.VerifyPassword("wrong"));
        Assert.False(server.VerifyPassword(null));

        using var http = new HttpClient();
        var root = await http.GetStringAsync($"http://127.0.0.1:{port}/");
        Assert.Contains("SoundShare Listener", root);

        var health = await http.GetStringAsync($"http://127.0.0.1:{port}/health");
        using var healthDoc = JsonDocument.Parse(health);
        Assert.True(healthDoc.RootElement.GetProperty("authRequired").GetBoolean());
        Assert.True(healthDoc.RootElement.GetProperty("clockUs").TryGetUInt64(out _));

        // GET /auth is rejected with 405.
        var getAuthRes = await http.GetAsync($"http://127.0.0.1:{port}/auth");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, getAuthRes.StatusCode);

        // Wrong password returns 401.
        using var badReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/auth");
        badReq.Headers.Add("X-SoundShare-Password", "nope");
        var badRes = await http.SendAsync(badReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badRes.StatusCode);

        // Valid password returns 200 with a session token and clears failed counter.
        using var okReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/auth");
        okReq.Headers.Add("X-SoundShare-Password", "TestPassword1");
        var okRes = await http.SendAsync(okReq);
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        using var doc = JsonDocument.Parse(await okRes.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("token").GetString()));

        // 5 consecutive failures trigger 429 lockout.
        HttpStatusCode lastStatus = HttpStatusCode.OK;
        for (var i = 0; i < 5; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/auth");
            req.Headers.Add("X-SoundShare-Password", "bad-" + i);
            lastStatus = (await http.SendAsync(req)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, lastStatus);
    }

    [Fact]
    public async Task WebSocketUpgrade_EnforcesAuthRejectsQueryPasswordAndSupportsSingleUseTokenAndPingPong()
    {
        using var server = new RelayServer();
        server.Start(port: 0, password: "MyCustomPassword");
        var port = server.BoundPort;

        // Missing auth -> 401.
        var unauthStatus = await SendRawUpgradeAsync(port, "/ws", extraHeader: null);
        Assert.StartsWith("HTTP/1.1 401", unauthStatus);

        // Password in URL query string is rejected -> 401.
        var queryPwdStatus = await SendRawUpgradeAsync(port, "/ws?password=MyCustomPassword", extraHeader: null);
        Assert.StartsWith("HTTP/1.1 401", queryPwdStatus);

        // Obtain a single-use session token via POST /auth.
        using var http = new HttpClient();
        using var authReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/auth");
        authReq.Headers.Add("X-SoundShare-Password", "MyCustomPassword");
        var authRes = await http.SendAsync(authReq);
        Assert.Equal(HttpStatusCode.OK, authRes.StatusCode);
        using var doc = JsonDocument.Parse(await authRes.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString()!;

        // First use of ?token= succeeds with 101 Switching Protocols.
        var tokenUpgrade = await SendRawUpgradeAsync(port, $"/ws?token={Uri.EscapeDataString(token)}", extraHeader: null);
        Assert.StartsWith("HTTP/1.1 101", tokenUpgrade);

        // Reusing the same single-use token is rejected with 401.
        var reusedUpgrade = await SendRawUpgradeAsync(port, $"/ws?token={Uri.EscapeDataString(token)}", extraHeader: null);
        Assert.StartsWith("HTTP/1.1 401", reusedUpgrade);

        // Native header auth succeeds with 101 and replies Pong (0x8A) to masked Ping (0x89).
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        using var stream = tcp.GetStream();
        var req =
            "GET /ws HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "X-SoundShare-Password: MyCustomPassword\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(req));

        var respBuf = new byte[512];
        var respLen = await stream.ReadAsync(respBuf);
        var respText = Encoding.ASCII.GetString(respBuf, 0, respLen);
        Assert.StartsWith("HTTP/1.1 101", respText);

        // Masked client Ping frame with payload "hi".
        byte[] mask = [0x11, 0x22, 0x33, 0x44];
        byte[] ping = [0x89, 0x82, mask[0], mask[1], mask[2], mask[3], (byte)('h' ^ mask[0]), (byte)('i' ^ mask[1])];
        await stream.WriteAsync(ping);

        var pong = new byte[4];
        var got = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (got < 4)
        {
            var n = await stream.ReadAsync(pong.AsMemory(got, 4 - got), cts.Token);
            Assert.True(n > 0);
            got += n;
        }
        Assert.Equal(0x8A, pong[0]);
        Assert.Equal(2, pong[1]);
        Assert.Equal((byte)'h', pong[2]);
        Assert.Equal((byte)'i', pong[3]);
    }

    [Fact]
    public async Task StalledHttpHeader_TimesOutAndClosesSocket()
    {
        using var server = new RelayServer
        {
            HeaderReadTimeout = TimeSpan.FromMilliseconds(350)
        };
        server.Start(port: 0, password: "TimeoutTestPassword");

        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", server.BoundPort);
        using var stream = tcp.GetStream();

        // Send incomplete HTTP header (no \r\n\r\n).
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\nHost: localhost\r\n"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var buf = new byte[64];
        var read = await stream.ReadAsync(buf, cts.Token);
        Assert.Equal(0, read);
    }

    private static async Task<string> SendRawUpgradeAsync(int port, string path, string? extraHeader)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        using var stream = tcp.GetStream();

        var req =
            $"GET {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            (extraHeader is null ? string.Empty : extraHeader + "\r\n") +
            "\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
        var buf = new byte[512];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var n = await stream.ReadAsync(buf, cts.Token);
        return Encoding.ASCII.GetString(buf, 0, n);
    }
}

public sealed class RelayClockTests
{
    [Fact]
    public void EstimateDelay_AlignsClockOriginsAndIncludesThePlaybackBuffer()
    {
        var clock = new RelayClock();
        clock.RecordSample(serverClockUs: 1_000_000, sentAtMs: 45_000, receivedAtMs: 45_020);

        // At client time 45,060 ms, the host clock reads 1,050 ms.
        // The frame was captured at 1,000 ms and waits 120 ms to play.
        Assert.Equal(170, clock.EstimateDelayMs(1_000_000, queuedAtMs: 45_060, playbackBufferMs: 120));
    }

    [Fact]
    public void EstimateDelay_RequiresARecentClockSampleWithALowRoundTripTime()
    {
        var clock = new RelayClock();
        Assert.Null(clock.EstimateDelayMs(1_000_000, queuedAtMs: 45_060, playbackBufferMs: 120));

        clock.RecordSample(serverClockUs: 1_000_000, sentAtMs: 45_000, receivedAtMs: 45_020);
        clock.RecordSample(serverClockUs: 9_000_000, sentAtMs: 45_030, receivedAtMs: 45_400);
        Assert.Equal(170, clock.EstimateDelayMs(1_000_000, queuedAtMs: 45_060, playbackBufferMs: 120));
        Assert.Null(clock.EstimateDelayMs(1_000_000, queuedAtMs: 55_021, playbackBufferMs: 120));
    }
}

public sealed class BluetoothLimitTests
{
    [Fact]
    public void MaxDirectBluetoothOutputs_IsFour()
    {
        Assert.Equal(4, FanOutEngine.MaxDirectBluetoothOutputs);
    }

    [Fact]
    public void ComputeExcessTrimBytes_TrimsFrameAlignedOnlyAboveThreshold()
    {
        // Within threshold -> no trim.
        Assert.Equal(0, RelayClient.ComputeExcessTrimBytes(bufferedBytes: 12000, targetBytes: 7680, maxBytes: 14400, blockAlign: 4));

        // Above threshold -> trim excess aligned down to stereo 16-bit frame (4 bytes).
        Assert.Equal(12320, RelayClient.ComputeExcessTrimBytes(bufferedBytes: 20002, targetBytes: 7680, maxBytes: 14400, blockAlign: 4));
    }

    [Fact]
    public void BuildPlayerHtml_IncludesBalancedLatencyHintCoalescerAndQuickModes()
    {
        var html = RelayServer.BuildPlayerHtml();
        Assert.Contains("latencyHint: 'balanced'", html);
        Assert.Contains("flushCoalesced", html);
        Assert.Contains("data-buf=\"50\"", html);
        Assert.Contains("data-buf=\"80\"", html);
        Assert.Contains("targetLeadSec", html);
    }
}
