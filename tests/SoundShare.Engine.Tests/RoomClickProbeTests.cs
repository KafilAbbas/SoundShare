using System.Buffers.Binary;
using System.Net.WebSockets;
using NAudio.Wave;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Network;
using SoundShare.Engine.Spatial;
using Xunit;

namespace SoundShare.Engine.Tests;

public sealed class RoomClickProbeTests
{
    [Fact]
    public void Analyze_RemovesSlotSpacingAndFindsRelativeAcousticArrivalTimes()
    {
        const int rate = 48000;
        const int origin = rate / 4;
        var first = origin + rate * RoomClickProbe.LeadInMs / 1000;
        var second = first + rate * RoomClickProbe.SlotMs / 1000;
        var recording = new float[second + rate * 2];
        var click = LatencyMeasurer.BuildChirp(rate, RoomClickProbe.ClickDurationMs, 300, 3500);
        click.CopyTo(recording, first + rate * 125 / 1000);
        click.CopyTo(recording, second + rate * 169 / 1000);

        var local = RoomClickProbe.Analyze(new RoomClickTarget("local", "Speaker", false), recording, rate, first);
        var relay = RoomClickProbe.Analyze(new RoomClickTarget("relay", "Phone", true), recording, rate, second);

        Assert.True(local.Success, local.Error);
        Assert.True(relay.Success, relay.Error);
        Assert.InRange(relay.LatencyMs - local.LatencyMs, 43.8, 44.2);
        Assert.False(RoomClickProbe.Analyze(new RoomClickTarget("missing", "Headphones", false),
            recording, rate, second + rate * RoomClickProbe.SlotMs / 1000).Success);
    }

    [Fact]
    public void Fill_SeparatesEachOutputAtSlotBoundaries()
    {
        const int rate = 8000;
        RoomClickTarget[] targets = [new("local", "Speaker", false), new("relay", "Phone", true)];
        var probe = new RoomClickProbe(new WaveFormat(rate, 2), targets, new SinkPipeline?[2], together: false);
        var frames = rate * RoomClickProbe.SlotMs / 1000;
        var buffer = new float[frames * 2];

        Assert.Equal(rate * RoomClickProbe.LeadInMs / 1000, probe.Fill(buffer, frames, 2, out var lead));
        Assert.Equal(-1, lead);
        Assert.Equal(frames, probe.Fill(buffer, frames, 2, out var local));
        Assert.Equal(0, local);
        Assert.Contains(buffer, sample => sample != 0);
        Assert.Equal(frames, probe.Fill(buffer, frames, 2, out var relay));
        Assert.Equal(1, relay);
        Assert.True(probe.Finished);
    }

    [Fact]
    public void ComputeClickSyncDelays_AccountsForPreviouslyAppliedDelay()
    {
        var first = RoomPlacementHelper.ComputeClickSyncDelays([("local", 150, 20), ("relay", 200, 5)]);
        Assert.Equal(65, first["local"]);
        Assert.Equal(0, first["relay"]);

        var verified = RoomPlacementHelper.ComputeClickSyncDelays([("local", 195, 65), ("relay", 195, 0)]);
        Assert.Equal(first["local"], verified["local"]);
        Assert.Equal(first["relay"], verified["relay"]);
    }

    [Fact]
    public void RelaySyncDelay_PreservesStereoAcrossBlocks()
    {
        var delay = new RelaySyncDelay(8000);
        var first = new float[16];
        first[0] = 0.5f;
        first[1] = -0.25f;
        delay.Process(first, delayMs: 1);
        Assert.All(first, sample => Assert.Equal(0f, sample));

        var next = new float[16];
        delay.Process(next, delayMs: 1);
        Assert.Equal(0.5f, next[0]);
        Assert.Equal(-0.25f, next[1]);
    }

    [Fact]
    public async Task RelayProbe_SendsClicksOnlyToTheSelectedClientAndHonorsItsDelay()
    {
        const string password = "RoomClickTest";
        using var relay = new RelayServer();
        relay.Start(0, password);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var first = new ClientWebSocket();
        using var second = new ClientWebSocket();
        var endpoint = new Uri($"ws://127.0.0.1:{relay.BoundPort}/ws");
        first.Options.SetRequestHeader("X-SoundShare-Password", password);
        await first.ConnectAsync(endpoint, timeout.Token);
        while (relay.ClientCount < 1) await Task.Delay(5, timeout.Token);
        var firstId = Assert.Single(relay.GetStats().Clients).Id;

        second.Options.SetRequestHeader("X-SoundShare-Password", password);
        await second.ConnectAsync(endpoint, timeout.Token);
        while (relay.ClientCount < 2) await Task.Delay(5, timeout.Token);
        var secondId = Assert.Single(relay.GetStats().Clients, c => c.Id != firstId).Id;
        Assert.True(relay.SetClientSyncDelay(secondId, 1));

        var click = new float[16];
        click[0] = click[1] = 0.5f;
        relay.BroadcastRoomClickSamples(click, click.Length, 8000, 2, firstId, null);
        Assert.True(await GetFirstSampleAsync(first, timeout.Token) > 0);
        Assert.Equal(0, await GetFirstSampleAsync(second, timeout.Token));

        relay.BroadcastRoomClickSamples(click, click.Length, 8000, 2, secondId, null);
        Assert.Equal(0, await GetFirstSampleAsync(first, timeout.Token));
        Assert.Equal(0, await GetFirstSampleAsync(second, timeout.Token));

        relay.BroadcastRoomClickSamples(new float[16], click.Length, 8000, 2, null, null);
        Assert.Equal(0, await GetFirstSampleAsync(first, timeout.Token));
        Assert.True(await GetFirstSampleAsync(second, timeout.Token) > 0);
    }

    private static async Task<short> GetFirstSampleAsync(ClientWebSocket socket, CancellationToken token)
    {
        var bytes = new byte[AudioStreamServer.MaxPacketBytes];
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(bytes.AsMemory(), token);
        }
        while (result.MessageType == WebSocketMessageType.Text);

        Assert.True(result.EndOfMessage);
        Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
        Assert.True(AudioStreamServer.TryParseHeader(bytes, result.Count, out _));
        return BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(AudioStreamServer.HeaderSize));
    }
}
