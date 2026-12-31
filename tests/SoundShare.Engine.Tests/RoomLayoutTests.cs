using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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

        Assert.True(server.DisconnectClient(client.Id));
        Assert.False(server.DisconnectClient(client.Id));
        Assert.False(server.DisconnectClient("nonexistent"));
        Assert.Equal(0, server.ClientCount);
        Assert.Empty(server.GetStats().Clients);
    }
}
