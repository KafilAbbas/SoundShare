using SoundShare.Engine.Dsp;
using SoundShare.Engine.Spatial;
using Xunit;

namespace SoundShare.Engine.Tests;

public sealed class VirtualSpeakerLayoutsTests
{
    [Theory]
    [InlineData(SpatialMode.Off, 0)]
    [InlineData(SpatialMode.StereoRoom, 2)]
    [InlineData(SpatialMode.Virtual51, 5)]
    [InlineData(SpatialMode.Virtual71, 7)]
    [InlineData(SpatialMode.Virtual714, 11)]
    public void ForMode_ReturnsExpectedSpeakerCount(SpatialMode mode, int expectedCount)
    {
        var layout = VirtualSpeakerLayouts.ForMode(mode);

        Assert.Equal(expectedCount, layout.Count);
    }

    [Fact]
    public void ForMode_Virtual714_ContainsFourElevatedHeightSpeakers()
    {
        var layout = VirtualSpeakerLayouts.ForMode(SpatialMode.Virtual714);

        var heights = layout.Count(s => s.ElevationDeg > 10f);
        Assert.Equal(4, heights);
    }

    [Fact]
    public void SpatialSettings_Clamped_HandlesUndefinedModeAndNaNRoom()
    {
        var raw = new SpatialSettings(true, (SpatialMode)999, float.NaN);

        var clamped = raw.Clamped();

        Assert.Equal(SpatialMode.Off, clamped.Mode);
        Assert.Equal(0.35f, clamped.RoomSize);
        Assert.True(clamped.IsTransparent);
    }
}

public sealed class HrtfEarFilterTests
{
    [Fact]
    public void ComputeWoodworthItdSeconds_CenterAndSides_MatchesPhysics()
    {
        var center = HrtfEarFilter.ComputeWoodworthItdSeconds(0);
        var right = HrtfEarFilter.ComputeWoodworthItdSeconds(90);
        var left = HrtfEarFilter.ComputeWoodworthItdSeconds(-90);

        Assert.Equal(0.0, center, 9);
        Assert.Equal(right, left, 9);
        Assert.InRange(right * 1000.0, 0.60, 0.72); // ~0.655 ms for 8.75 cm head radius
    }

    [Fact]
    public void Process_RightSpeakerImpulse_ArrivesLouderAndEarlierAtRightEar()
    {
        const int rate = 48000;
        var filter = new HrtfEarFilter(new SpeakerPosition(SpeakerRole.SideRight, "SR", 90f, 0f), rate);

        var peakLeft = 0f;
        var peakRight = 0f;
        var idxLeft = -1;
        var idxRight = -1;

        for (var i = 0; i < 256; i++)
        {
            filter.Process(i == 0 ? 1f : 0f, out var l, out var r);
            if (MathF.Abs(l) > peakLeft) { peakLeft = MathF.Abs(l); idxLeft = i; }
            if (MathF.Abs(r) > peakRight) { peakRight = MathF.Abs(r); idxRight = i; }
        }

        Assert.True(peakRight > peakLeft);
        Assert.True(idxRight < idxLeft);
    }

    [Fact]
    public void Process_ElevatedVsEarLevel_ProducesDifferentSpectralOutput()
    {
        const int rate = 48000;
        var ear = new HrtfEarFilter(new SpeakerPosition(SpeakerRole.FrontLeft, "FL", -30f, 0f), rate);
        var height = new HrtfEarFilter(new SpeakerPosition(SpeakerRole.FrontHeightLeft, "FHL", -30f, 42f), rate);

        var maxDiff = 0f;
        for (var i = 0; i < 512; i++)
        {
            var x = (float)(0.5 * Math.Sin(2.0 * Math.PI * 7500.0 * i / rate));
            ear.Process(x, out var el, out _);
            height.Process(x, out var hl, out _);
            maxDiff = MathF.Max(maxDiff, MathF.Abs(el - hl));
        }

        Assert.True(maxDiff > 0.05f);
    }
}

public sealed class RoomReflectionsTests
{
    [Fact]
    public void Process_ZeroRoomSize_IsTransparent()
    {
        var room = new RoomReflections(48000);

        room.Process(0.4f, -0.2f, 0f, out var l, out var r);

        Assert.Equal(0.4f, l, 6);
        Assert.Equal(-0.2f, r, 6);
    }

    [Fact]
    public void Process_ImpulseWithRoom_ProducesDecayingReflections()
    {
        var room = new RoomReflections(48000);
        var energy = 0.0;

        for (var i = 0; i < 4000; i++)
        {
            room.Process(i == 0 ? 1f : 0f, 0f, 0.8f, out var l, out var r);
            Assert.True(float.IsFinite(l) && float.IsFinite(r));
            if (i > 10)
            {
                energy += l * l + r * r;
            }
        }

        Assert.True(energy > 0.01);
    }
}

public sealed class BinauralRendererTests
{
    [Fact]
    public void ProcessInterleaved_Disabled_IsBitTransparent()
    {
        var renderer = new BinauralRenderer(48000);
        renderer.SetSettings(new SpatialSettings(false, SpatialMode.Virtual714, 0.5f));
        float[] buffer = [0.25f, -0.35f, 0.6f, -0.1f];
        var expected = (float[])buffer.Clone();

        renderer.ProcessInterleaved(buffer, 2, 2);

        Assert.Equal(expected, buffer);
    }

    [Theory]
    [InlineData(44100, SpatialMode.StereoRoom)]
    [InlineData(48000, SpatialMode.Virtual51)]
    [InlineData(48000, SpatialMode.Virtual71)]
    [InlineData(48000, SpatialMode.Virtual714)]
    [InlineData(96000, SpatialMode.Virtual714)]
    public void ProcessInterleaved_AllModesAndRates_StayFiniteAndBounded(int sampleRate, SpatialMode mode)
    {
        var renderer = new BinauralRenderer(sampleRate);
        renderer.SetSettings(new SpatialSettings(true, mode, 0.6f));
        var buffer = new float[2048];
        for (var i = 0; i < 1024; i++)
        {
            buffer[i * 2] = (float)(0.7 * Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate));
            buffer[i * 2 + 1] = (float)(0.7 * Math.Sin(2.0 * Math.PI * 660.0 * i / sampleRate + 0.8));
        }

        renderer.ProcessInterleaved(buffer, 1024, 2);

        foreach (var sample in buffer)
        {
            Assert.True(float.IsFinite(sample));
            Assert.InRange(sample, -1.0f, 1.0f);
        }
    }

    [Fact]
    public void ProcessInterleaved_OversizedFrameCount_ClampsSafely()
    {
        var renderer = new BinauralRenderer(48000);
        renderer.SetSettings(new SpatialSettings(true, SpatialMode.Virtual51, 0.4f));
        float[] buffer = [0.1f, -0.1f, 0.2f, -0.2f];

        renderer.ProcessInterleaved(buffer, 1000, 2);

        Assert.All(buffer, s => Assert.True(float.IsFinite(s)));
    }

    [Fact]
    public void DspChain_MovieToFlatTransition_StaysFinite()
    {
        var chain = new DspChain(48000, 2);
        var buffer = new float[512];
        for (var i = 0; i < 256; i++)
        {
            buffer[i * 2] = 0.5f;
            buffer[i * 2 + 1] = -0.5f;
        }

        chain.SetSettings(DspSettings.ForProfile(AudioProfile.Movie));
        chain.ProcessInterleaved(buffer, 256);

        chain.SetSettings(DspSettings.ForProfile(AudioProfile.Flat));
        chain.ProcessInterleaved(buffer, 256);

        Assert.All(buffer, s => Assert.True(float.IsFinite(s)));
    }
}
