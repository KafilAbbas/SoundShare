using SoundShare.Engine.Dsp;
using Xunit;

namespace SoundShare.Engine.Tests;

public sealed class DspSettingsTests
{
    [Theory]
    [InlineData(AudioProfile.Flat, true)]
    [InlineData(AudioProfile.Music, false)]
    [InlineData(AudioProfile.Movie, false)]
    [InlineData(AudioProfile.Game, false)]
    [InlineData(AudioProfile.VoiceNight, false)]
    public void ForProfile_Transparency_MatchesExpected(AudioProfile profile, bool expectedTransparent)
    {
        var settings = DspSettings.ForProfile(profile);

        Assert.Equal(expectedTransparent, settings.IsTransparent);
    }

    [Fact]
    public void Clamped_OutOfRangeAndNaN_ClampsSafely()
    {
        var raw = new DspSettings(true, AudioProfile.Custom, 99f, float.NaN, -50f, float.PositiveInfinity, true);

        var clamped = raw.Clamped();

        Assert.Equal(DspSettings.MaxToneDb, clamped.BassDb);
        Assert.Equal(0f, clamped.DialogueDb);
        Assert.Equal(DspSettings.MinToneDb, clamped.TrebleDb);
        Assert.Equal(1f, clamped.StereoWidth);
    }
}

public sealed class BiquadFilterTests
{
    [Fact]
    public void Process_SilenceInput_RemainsZero()
    {
        var filter = new BiquadFilter(2);
        filter.Configure(BiquadKind.LowShelf, 48000, 100, 0.75, 6.0);

        for (var i = 0; i < 1000; i++)
        {
            Assert.Equal(0f, filter.Process(0f, 0));
            Assert.Equal(0f, filter.Process(0f, 1));
        }
    }

    [Fact]
    public void Process_LowShelfBoost_IncreasesLowFrequencyRms()
    {
        const int rate = 48000;
        const int frames = 4800;
        var boost = new BiquadFilter(1);
        boost.Configure(BiquadKind.LowShelf, rate, 120, 0.75, 6.0);

        var inEnergy = 0.0;
        var outEnergy = 0.0;
        for (var i = 0; i < frames; i++)
        {
            var x = (float)(0.25 * Math.Sin(2.0 * Math.PI * 60.0 * i / rate));
            var y = boost.Process(x, 0);
            if (i >= frames / 2)
            {
                inEnergy += x * x;
                outEnergy += y * y;
            }
        }

        Assert.True(outEnergy > inEnergy * 2.5);
    }

    [Fact]
    public void Process_PeakingCut_DecreasesTargetBandRms()
    {
        const int rate = 48000;
        const int frames = 4800;
        var cut = new BiquadFilter(1);
        cut.Configure(BiquadKind.Peaking, rate, 2200, 1.1, -6.0);

        var inEnergy = 0.0;
        var outEnergy = 0.0;
        for (var i = 0; i < frames; i++)
        {
            var x = (float)(0.25 * Math.Sin(2.0 * Math.PI * 2200.0 * i / rate));
            var y = cut.Process(x, 0);
            if (i >= frames / 2)
            {
                inEnergy += x * x;
                outEnergy += y * y;
            }
        }

        Assert.True(outEnergy < inEnergy * 0.4);
    }

    [Fact]
    public void Process_NaNInput_RecoversToFiniteOutput()
    {
        var filter = new BiquadFilter(1);
        filter.Configure(BiquadKind.HighShelf, 48000, 8000, 0.75, 4.0);

        Assert.Equal(0f, filter.Process(float.NaN, 0));
        var next = filter.Process(0.1f, 0);
        Assert.True(float.IsFinite(next));
    }
}

public sealed class StereoProcessorTests
{
    [Fact]
    public void ProcessFrame_ZeroWidth_CollapsesToMono()
    {
        float[] frame = [0.8f, -0.2f];

        StereoProcessor.ProcessFrame(frame, 0f);

        Assert.Equal(frame[0], frame[1], 5);
        Assert.Equal(0.3f, frame[0], 5);
    }

    [Fact]
    public void ProcessFrame_DoubleWidth_PreservesMidAndExpandsSide()
    {
        float[] frame = [0.6f, 0.2f]; // mid = 0.4, side = 0.2

        StereoProcessor.ProcessFrame(frame, 2.0f);

        Assert.Equal(0.4f, 0.5f * (frame[0] + frame[1]), 5);
        Assert.Equal(0.8f, frame[0], 5);
        Assert.Equal(0.0f, frame[1], 5);
    }
}

public sealed class DynamicsProcessorTests
{
    [Fact]
    public void ProcessFrame_LoudSignal_ReducesPeakRelativeToMakeupGain()
    {
        var dyn = new DynamicsProcessor(48000);
        float[] loud = [0.9f, 0.9f];

        for (var i = 0; i < 4800; i++)
        {
            loud[0] = 0.9f;
            loud[1] = 0.9f;
            dyn.ProcessFrame(loud);
        }

        Assert.True(float.IsFinite(loud[0]));
        Assert.True(loud[0] < 0.9f);
    }

    [Fact]
    public void ProcessFrame_QuietSignal_IsLiftedByMakeupGain()
    {
        var dyn = new DynamicsProcessor(48000);
        float[] quiet = [0.02f, 0.02f];

        dyn.ProcessFrame(quiet);

        Assert.True(quiet[0] > 0.025f);
    }
}

public sealed class DspChainTests
{
    [Fact]
    public void ProcessInterleaved_FlatProfile_IsTransparent()
    {
        var chain = new DspChain(48000, 2);
        chain.SetSettings(DspSettings.ForProfile(AudioProfile.Flat));
        float[] buffer = [0.2f, -0.3f, 0.4f, -0.1f];
        var expected = (float[])buffer.Clone();

        chain.ProcessInterleaved(buffer, 2);

        Assert.Equal(expected, buffer);
    }

    [Theory]
    [InlineData(44100, AudioProfile.Music)]
    [InlineData(48000, AudioProfile.Movie)]
    [InlineData(96000, AudioProfile.Game)]
    [InlineData(48000, AudioProfile.VoiceNight)]
    public void ProcessInterleaved_AllPresetsAndSampleRates_StayFiniteAndBounded(int sampleRate, AudioProfile profile)
    {
        var chain = new DspChain(sampleRate, 2);
        chain.SetSettings(DspSettings.ForProfile(profile));
        var buffer = new float[2048];
        for (var i = 0; i < 1024; i++)
        {
            buffer[i * 2] = (float)(0.8 * Math.Sin(2.0 * Math.PI * 100.0 * i / sampleRate));
            buffer[i * 2 + 1] = (float)(0.8 * Math.Sin(2.0 * Math.PI * 2200.0 * i / sampleRate));
        }

        chain.ProcessInterleaved(buffer, 1024);

        foreach (var sample in buffer)
        {
            Assert.True(float.IsFinite(sample));
            Assert.InRange(sample, -1.0f, 1.0f);
        }
    }

    [Fact]
    public void SoftLimit_ExtremeInput_StaysStrictlyBelowOne()
    {
        Assert.InRange(DspChain.SoftLimit(50f), 0.99f, 1.0f);
        Assert.InRange(DspChain.SoftLimit(-50f), -1.0f, -0.99f);
        Assert.Equal(0.5f, DspChain.SoftLimit(0.5f), 6);
        Assert.Equal(0f, DspChain.SoftLimit(float.NaN));
    }
}
