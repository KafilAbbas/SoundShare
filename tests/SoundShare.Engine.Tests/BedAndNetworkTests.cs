using System.Buffers.Binary;
using SoundShare.Engine.Network;
using SoundShare.Engine.Spatial;
using Xunit;

namespace SoundShare.Engine.Tests;

public sealed class BedRouterTests
{
    [Fact]
    public void RouteFrame_51DiscreteRoles_ExtractExactChannels()
    {
        // FL, FR, FC, LFE, BL(SL), BR(SR)
        float[] source = [0.1f, 0.2f, 0.7f, 0.9f, -0.4f, 0.5f];
        float[] dest = new float[2];

        Assert.True(BedRouter.RouteFrame(source, 6, OutputRole.Front, dest));
        Assert.Equal(0.1f, dest[0], 5);
        Assert.Equal(0.2f, dest[1], 5);

        Assert.True(BedRouter.RouteFrame(source, 6, OutputRole.Center, dest));
        Assert.Equal(0.7f, dest[0], 5);
        Assert.Equal(0.7f, dest[1], 5);

        Assert.True(BedRouter.RouteFrame(source, 6, OutputRole.Sub, dest));
        Assert.Equal(0.9f, dest[0], 5);
        Assert.Equal(0.9f, dest[1], 5);

        Assert.True(BedRouter.RouteFrame(source, 6, OutputRole.Surround, dest));
        Assert.Equal(-0.4f, dest[0], 5);
        Assert.Equal(0.5f, dest[1], 5);
    }

    [Fact]
    public void RouteFrame_712HeightRole_ExtractsDiscreteTopChannels()
    {
        // FL, FR, FC, LFE, BL, BR, SL, SR, TFL, TFR
        float[] source = [0, 0, 0, 0, 0, 0, 0, 0, 0.35f, -0.65f];
        float[] dest = new float[2];

        Assert.True(BedRouter.RouteFrame(source, 10, OutputRole.Height, dest));
        Assert.Equal(0.35f, dest[0], 5);
        Assert.Equal(-0.65f, dest[1], 5);
    }

    [Fact]
    public void RouteFrame_StereoInput_ReturnsFalse()
    {
        float[] source = [0.5f, -0.5f];
        float[] dest = new float[2];

        Assert.False(BedRouter.RouteFrame(source, 2, OutputRole.Center, dest));
    }

    [Fact]
    public void RouteFrame_NaNSamples_SanitizesToZero()
    {
        float[] source = [float.NaN, float.PositiveInfinity, float.NaN, 0f, 0f, 0f];
        float[] dest = new float[2];

        Assert.True(BedRouter.RouteFrame(source, 6, OutputRole.Mirror, dest));
        Assert.Equal(0f, dest[0], 5);
        Assert.Equal(0f, dest[1], 5);
    }
}

public sealed class AudioStreamServerPacketTests
{
    [Fact]
    public void EncodeAndTryParseHeader_RoundTripsAllFieldsAndSamples()
    {
        float[] input = [0.5f, -0.5f, 1.0f, -1.0f];
        var packet = new byte[AudioStreamServer.MaxPacketBytes];

        var len = AudioStreamServer.EncodePcm16Packet(
            packet,
            input,
            sourceChannels: 2,
            wireChannels: 2,
            frames: 2,
            sequence: 42,
            timestampUs: 1234567,
            sampleRate: 48000,
            role: OutputRole.Surround);

        Assert.Equal(AudioStreamServer.HeaderSize + 8, len);
        Assert.True(AudioStreamServer.TryParseHeader(packet.AsSpan(0, len), out var header));
        Assert.Equal(42u, header.Sequence);
        Assert.Equal(1234567ul, header.TimestampUs);
        Assert.Equal(48000u, header.SampleRate);
        Assert.Equal((byte)2, header.Channels);
        Assert.Equal(OutputRole.Surround, header.Role);
        Assert.Equal((ushort)2, header.FrameCount);

        var s0 = BinaryPrimitives.ReadInt16LittleEndian(packet.AsSpan(AudioStreamServer.HeaderSize, 2)) / 32767f;
        var s1 = BinaryPrimitives.ReadInt16LittleEndian(packet.AsSpan(AudioStreamServer.HeaderSize + 2, 2)) / 32767f;
        Assert.InRange(s0, 0.499f, 0.501f);
        Assert.InRange(s1, -0.501f, -0.499f);
    }

    [Fact]
    public void TryParseHeader_InvalidMagicOrTruncated_ReturnsFalse()
    {
        var bad = new byte[AudioStreamServer.HeaderSize + 8];
        bad[0] = (byte)'X';
        Assert.False(AudioStreamServer.TryParseHeader(bad, out _));
        Assert.False(AudioStreamServer.TryParseHeader(new byte[4], out _));
    }
}
