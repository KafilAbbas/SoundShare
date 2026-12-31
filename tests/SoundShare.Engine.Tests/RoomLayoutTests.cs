using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Network;
using SoundShare.Engine.Spatial;
using Xunit;

namespace SoundShare.Engine.Tests;

public sealed class RoomLayoutTests
{
    [Fact]
    public void PresetAndInferRole_MapCornersTopSubAndCenterCorrectly()
    {
        var (fl, flRole) = RoomPlacementHelper.Preset(RoomZone.FrontLeft);
        Assert.True(fl.X < 0 && fl.Y > 0);
        Assert.Equal(OutputRole.Front, flRole);
        Assert.Equal(OutputRole.Front, RoomPlacementHelper.InferRole(fl));

        var (rl, rlRole) = RoomPlacementHelper.Preset(RoomZone.RearLeft);
        Assert.Equal(OutputRole.Surround, rlRole);
        Assert.Equal(OutputRole.Surround, RoomPlacementHelper.InferRole(rl));

        var (top, topRole) = RoomPlacementHelper.Preset(RoomZone.HeightLeft);
        Assert.Equal(OutputRole.Height, topRole);
        Assert.Equal(OutputRole.Height, RoomPlacementHelper.InferRole(top));

        var (sub, subRole) = RoomPlacementHelper.Preset(RoomZone.Sub);
        Assert.Equal(OutputRole.Sub, subRole);
        Assert.Equal(OutputRole.Sub, RoomPlacementHelper.InferRole(sub));

        var (center, centerRole) = RoomPlacementHelper.Preset(RoomZone.Center);
        Assert.Equal(OutputRole.Center, centerRole);
        Assert.Equal(OutputRole.Center, RoomPlacementHelper.InferRole(center));

        Assert.Equal(OutputRole.Mirror, RoomPlacementHelper.InferRole(new RoomCoordinate(0f, 0f, 0f)));
    }

    [Fact]
    public void ComputeSpatialGains_TiltsTowardPhysicalSideAndKeepsMirrorTransparent()
    {
        RoomPlacementHelper.ComputeSpatialGains(OutputRole.Mirror, new RoomCoordinate(-1f, 0f, 0f), out var ml, out var mr);
        Assert.Equal(1f, ml);
        Assert.Equal(1f, mr);

        RoomPlacementHelper.ComputeSpatialGains(OutputRole.Front, new RoomCoordinate(-0.9f, 0.7f, 0f), out var ll, out var lr);
        Assert.True(ll > lr);

        RoomPlacementHelper.ComputeSpatialGains(OutputRole.Front, new RoomCoordinate(0.9f, 0.7f, 0f), out var rl, out var rr);
        Assert.True(rr > rl);

        RoomPlacementHelper.ComputeSpatialGains(OutputRole.Center, new RoomCoordinate(0f, 0.9f, 0f), out var cl, out var cr);
        Assert.Equal(cl, cr, 5);
    }

    [Fact]
    public void ComputeSyncDelays_AnchorsSlowestAtZeroAndClampsMax()
    {
        var delays = RoomPlacementHelper.ComputeSyncDelays([
            new RoomNodeMeasurement("wired", 20),
            new RoomNodeMeasurement("wifi-fast", 95),
            new RoomNodeMeasurement("bt-slow", 240),
            new RoomNodeMeasurement("ultra-late", 800)
        ]);

        Assert.Equal(0, delays["ultra-late"]);
        Assert.Equal(500, delays["wired"]); // clamped to MaxSyncDelayMs = 500
        Assert.Equal(500, delays["wifi-fast"]);
        Assert.Equal(500, delays["bt-slow"]);

        var normal = RoomPlacementHelper.ComputeSyncDelays([
            new RoomNodeMeasurement("wired", 20),
            new RoomNodeMeasurement("wifi-fast", 95),
            new RoomNodeMeasurement("bt-slow", 240)
        ]);
        Assert.Equal(220, normal["wired"]);
        Assert.Equal(145, normal["wifi-fast"]);
        Assert.Equal(0, normal["bt-slow"]);
    }

    [Fact]
    public void BuildPlayerHtml_IncludesSyncDelayNudgesAndRoleControlHandler()
    {
        var html = RelayServer.BuildPlayerHtml();
        Assert.Contains("id=\"syncDelay\"", html);
        Assert.Contains("id=\"roleBadge\"", html);
        Assert.Contains("id=\"devName\"", html);
        Assert.Contains("-10 ms", html);
        Assert.Contains("+10 ms", html);
        Assert.Contains("handleControlMessage", html);
        Assert.Contains("sendHello", html);
    }

    [Fact]
    public async Task RelayServer_DeliversSpatialAndSyncControlFramesAndAcceptsHello()
    {
        using var server = new RelayServer();
        server.Start(port: 0, password: "RoomTestPassword");
        var port = server.BoundPort;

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
            "X-SoundShare-Password: RoomTestPassword\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(req));

        var respBuf = new byte[512];
        var respLen = await stream.ReadAsync(respBuf);
        Assert.StartsWith("HTTP/1.1 101", Encoding.ASCII.GetString(respBuf, 0, respLen));

        // Send masked hello text frame from client.
        var helloBytes = Encoding.UTF8.GetBytes("{\"type\":\"hello\",\"name\":\"Corner Phone L\"}");
        var mask = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var frame = new byte[2 + 4 + helloBytes.Length];
        frame[0] = 0x81; // FIN + text
        frame[1] = (byte)(0x80 | helloBytes.Length);
        Buffer.BlockCopy(mask, 0, frame, 2, 4);
        for (var i = 0; i < helloBytes.Length; i++)
        {
            frame[6 + i] = (byte)(helloBytes[i] ^ mask[i & 3]);
        }
        await stream.WriteAsync(frame);

        // Wait briefly for server to register hello.
        RelayClientInfo client = default;
        for (var i = 0; i < 20; i++)
        {
            var stats = server.GetStats().Clients;
            if (stats.Count == 1 && stats[0].DisplayName == "Corner Phone L")
            {
                client = stats[0];
                break;
            }
            await Task.Delay(25);
        }
        Assert.Equal("Corner Phone L", client.DisplayName);

        Assert.True(server.SetClientSpatial(client.Id, OutputRole.Surround, -0.8f, -0.7f, 0f));
        Assert.True(server.SetClientSyncDelay(client.Id, 135));
        Assert.True(server.SetClientGain(client.Id, 1.25f));

        var readBuf = new byte[512];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var got = new StringBuilder();
        while (!cts.IsCancellationRequested && (!got.ToString().Contains("\"type\":\"role\"") || !got.ToString().Contains("\"delayMs\":135")))
        {
            var n = await stream.ReadAsync(readBuf, cts.Token);
            Assert.True(n > 0);
            got.Append(Encoding.UTF8.GetString(readBuf, 0, n));
        }

        Assert.Contains("\"type\":\"role\"", got.ToString());
        Assert.Contains("\"type\":\"sync\"", got.ToString());
        Assert.Contains("\"delayMs\":135", got.ToString());

        var updated = server.GetStats().Clients.Single();
        Assert.Equal(OutputRole.Surround, updated.Role);
        Assert.Equal(135, updated.SyncDelayMs);
        Assert.Equal(1.25f, updated.GainTrim, 2);

        Assert.True(server.DisconnectClient(client.Id));
        Assert.False(server.DisconnectClient(client.Id));
        Assert.False(server.DisconnectClient("nonexistent"));
        Assert.Equal(0, server.ClientCount);
        Assert.Empty(server.GetStats().Clients);
    }

    [Fact]
    public void OptimizeRoom_AlignsDelaysBalancesGainAdjustsRingsAndRecommendsEq()
    {
        var profiles = new[]
        {
            // Close loud fast speaker (thin bass, unplaced center)
            new RoomAcousticProfile(
                "fast", LatencyMs: 40, Level: 0.20, Confidence: 0.9,
                LowDb: -4.0, MidDb: 0, HighDb: 0.5,
                EstimatedPanX: -0.7, HasStereoAngle: true,
                CurrentX: 0, CurrentY: 0, CurrentZ: 0, CurrentRole: OutputRole.Mirror),
            // Far quiet slow phone speaker (muffled highs, unplaced center)
            new RoomAcousticProfile(
                "slow", LatencyMs: 140, Level: 0.05, Confidence: 0.85,
                LowDb: -2.0, MidDb: 0, HighDb: -4.5,
                EstimatedPanX: 0.8, HasStereoAngle: true,
                CurrentX: 0, CurrentY: 0, CurrentZ: 0, CurrentRole: OutputRole.Mirror)
        };

        var result = RoomPlacementHelper.OptimizeRoom(profiles);
        Assert.Equal(2, result.Nodes.Count);
        Assert.True(result.AfterScore > result.BeforeScore);

        var fast = result.Nodes.Single(n => n.Key == "fast");
        var slow = result.Nodes.Single(n => n.Key == "slow");

        // Slowest anchors at 0 ms; fast waits 100 ms.
        Assert.Equal(0, slow.DelayMs);
        Assert.Equal(100, fast.DelayMs);

        // Far quiet speaker gets boosted relative to loud close speaker.
        Assert.True(slow.GainTrim > fast.GainTrim);
        Assert.True(slow.EstimatedMeters > fast.EstimatedMeters);

        // Stereo mic angle placed fast on the left (-X) and slow on the right (+X).
        Assert.True(fast.NewX < 0f);
        Assert.True(slow.NewX > 0f);

        // Outer ring for farther speaker.
        var fastR = MathF.Sqrt(fast.NewX * fast.NewX + fast.NewY * fast.NewY);
        var slowR = MathF.Sqrt(slow.NewX * slow.NewX + slow.NewY * slow.NewY);
        Assert.True(slowR > fastR);

        // Thin bass + muffled highs produce gentle positive Bass & Clarity/Treble recommendations.
        Assert.True(result.RecommendedBassDb > 0f);
        Assert.True(result.RecommendedTrebleDb > 0f);
        Assert.True(result.RecommendedDialogueDb > 0f);
    }

    [Fact]
    public void LatencyMeasurer_StereoPanAndSpectralBands_DetectDirectionAndTilt()
    {
        var chirp = LatencyMeasurer.BuildChirp(8000, 350, 300, 3500);
        // Flat identical recording => near 0 dB across bands.
        LatencyMeasurer.MeasureSpectralBands(chirp, chirp, 8000, 0, out var lowDb, out var midDb, out var highDb);
        Assert.InRange(lowDb, -0.5, 0.5);
        Assert.Equal(0.0, midDb);
        Assert.InRange(highDb, -0.5, 0.5);

        // Louder right channel => positive pan X.
        var left = chirp.Select(s => s * 0.25f).ToArray();
        var right = chirp.Select(s => s * 0.90f).ToArray();
        Assert.True(LatencyMeasurer.TryEstimateStereoPan(left, right, 0, chirp.Length, out var panR));
        Assert.True(panR > 0.5);

        // Louder left channel => negative pan X.
        Assert.True(LatencyMeasurer.TryEstimateStereoPan(right, left, 0, chirp.Length, out var panL));
        Assert.True(panL < -0.5);

        // Centered equal signal => returns false (no steering).
        Assert.False(LatencyMeasurer.TryEstimateStereoPan(chirp, chirp, 0, chirp.Length, out _));
    }

    [Theory]
    [InlineData(OutputRole.Front)]
    [InlineData(OutputRole.Surround)]
    [InlineData(OutputRole.Height)]
    public void RouteClientChunk_StrictOppositeSideIsolation_SilencesOppositeSpeaker(OutputRole role)
    {
        const int frames = 128;
        var leftOnly = new float[frames * 2];
        var rightOnly = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            leftOnly[i * 2] = 0.8f;
            leftOnly[i * 2 + 1] = 0f;
            rightOnly[i * 2] = 0f;
            rightOnly[i * 2 + 1] = 0.8f;
        }

        var leftCoord = new RoomCoordinate(-0.85f, role == OutputRole.Front ? 0.7f : -0.7f, role == OutputRole.Height ? 0.8f : 0f);
        var rightCoord = new RoomCoordinate(0.85f, role == OutputRole.Front ? 0.7f : -0.7f, role == OutputRole.Height ? 0.8f : 0f);
        var proc = new RoleMatrixProcessor(48000, 2);
        proc.SetRole(role);

        var outLeft = new float[frames * 2];
        var outRight = new float[frames * 2];

        // Play LEFT-only audio: Left speaker plays full signal, Right speaker MUST be completely silent!
        RoomPlacementHelper.RouteClientChunk(leftOnly, 2, role, leftCoord, outLeft, proc);
        RoomPlacementHelper.RouteClientChunk(leftOnly, 2, role, rightCoord, outRight, proc);

        Assert.True(outLeft.Max(MathF.Abs) > 0.7f, $"Expected loud output on LEFT {role}");
        Assert.Equal(0f, outRight.Max(MathF.Abs), 5);

        // Play RIGHT-only audio: Right speaker plays full signal, Left speaker MUST be completely silent!
        RoomPlacementHelper.RouteClientChunk(rightOnly, 2, role, leftCoord, outLeft, proc);
        RoomPlacementHelper.RouteClientChunk(rightOnly, 2, role, rightCoord, outRight, proc);

        Assert.Equal(0f, outLeft.Max(MathF.Abs), 5);
        Assert.True(outRight.Max(MathF.Abs) > 0.7f, $"Expected loud output on RIGHT {role}");
    }

    [Fact]
    public void MatchesTestZone_IsolatesAllSevenDirectionsStrictly()
    {
        var (fl, flRole) = RoomPlacementHelper.Preset(RoomZone.FrontLeft);
        var (fr, frRole) = RoomPlacementHelper.Preset(RoomZone.FrontRight);
        var (rl, rlRole) = RoomPlacementHelper.Preset(RoomZone.RearLeft);
        var (rr, rrRole) = RoomPlacementHelper.Preset(RoomZone.RearRight);
        var (tl, tlRole) = RoomPlacementHelper.Preset(RoomZone.HeightLeft);
        var (sub, subRole) = RoomPlacementHelper.Preset(RoomZone.Sub);
        var (ctr, ctrRole) = RoomPlacementHelper.Preset(RoomZone.Center);
        var (mir, mirRole) = RoomPlacementHelper.Preset(RoomZone.FullMirror);

        // Left / Right
        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Left, flRole, fl));
        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Left, rlRole, rl));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Left, frRole, fr));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Left, rrRole, rr));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Left, ctrRole, ctr));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Left, subRole, sub));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Left, mirRole, mir));

        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Right, frRole, fr));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Right, flRole, fl));

        // Front / Back
        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Front, flRole, fl));
        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Front, ctrRole, ctr));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Front, rlRole, rl));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Front, subRole, sub));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Front, tlRole, tl));

        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Back, rlRole, rl));
        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Back, rrRole, rr));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Back, flRole, fl));

        // Top / Bottom / Center
        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Top, tlRole, tl));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Top, flRole, fl));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Top, subRole, sub));

        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Bottom, subRole, sub));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Bottom, tlRole, tl));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Bottom, flRole, fl));

        Assert.True(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Center, ctrRole, ctr));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Center, flRole, fl));
        Assert.False(RoomPlacementHelper.MatchesTestZone(RoomTestZone.Center, mirRole, mir));
    }
}
