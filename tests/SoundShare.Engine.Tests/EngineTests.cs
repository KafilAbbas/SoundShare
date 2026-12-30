using NAudio.Wave;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Models;
using Xunit;

namespace SoundShare.Engine.Tests;

public sealed class PcmConvertTests
{
    [Fact]
    public void ToFloat_Float32_RoundTripsSamples()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var source = new byte[16];
        PcmConvert.WriteSample(source, 0, format, 0.5f);
        PcmConvert.WriteSample(source, 4, format, -0.25f);
        PcmConvert.WriteSample(source, 8, format, 1.5f);
        PcmConvert.WriteSample(source, 12, format, float.NaN);

        var dest = new float[4];
        var count = PcmConvert.ToFloat(source, source.Length, format, dest);

        Assert.Equal(4, count);
        Assert.Equal(0.5f, dest[0], 5);
        Assert.Equal(-0.25f, dest[1], 5);
        Assert.Equal(1.0f, dest[2], 5);
        Assert.Equal(0.0f, dest[3], 5);
    }

    [Fact]
    public void ToFloat_Pcm16_PreservesSignAndScale()
    {
        var format = new WaveFormat(48000, 16, 2);
        var source = new byte[4];
        PcmConvert.WriteSample(source, 0, format, 0.5f);
        PcmConvert.WriteSample(source, 2, format, -0.5f);

        var dest = new float[2];
        var count = PcmConvert.ToFloat(source, source.Length, format, dest);

        Assert.Equal(2, count);
        Assert.InRange(dest[0], 0.499f, 0.501f);
        Assert.InRange(dest[1], -0.501f, -0.499f);
    }

    [Fact]
    public void ToFloat_Pcm24_HandlesNegativeSignExtension()
    {
        var format = new WaveFormat(48000, 24, 1);
        var source = new byte[3];
        PcmConvert.WriteSample(source, 0, format, -0.5f);

        var dest = new float[1];
        var count = PcmConvert.ToFloat(source, source.Length, format, dest);

        Assert.Equal(1, count);
        Assert.InRange(dest[0], -0.501f, -0.499f);
    }

    [Fact]
    public void ToFloat_ShortDestination_ClampsToDestinationCapacity()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var source = new byte[32];
        var dest = new float[2];

        var count = PcmConvert.ToFloat(source, source.Length, format, dest);

        Assert.Equal(2, count);
    }

    [Fact]
    public void ToFloat_EmptyOrInvalidByteCount_ReturnsZero()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var source = new byte[16];
        var dest = new float[4];

        Assert.Equal(0, PcmConvert.ToFloat(source, 0, format, dest));
        Assert.Equal(0, PcmConvert.ToFloat(source, -4, format, dest));
    }
}

public sealed class AudioDeviceCatalogTests
{
    [Theory]
    [InlineData("BTHENUM\\DEV_1", "Headphones (Sony WH-1000XM5)", "BTHENUM", AudioEndpointKind.BluetoothHeadphones)]
    [InlineData("BTHHFENUM\\DEV_2", "Headset (AirPods Hands-Free)", "BTHHFENUM", AudioEndpointKind.Headset)]
    [InlineData("SWD\\MMDEVAPI", "CABLE Input (VB-Audio Virtual Cable)", "", AudioEndpointKind.Virtual)]
    [InlineData("SWD\\MMDEVAPI", "SoundShare Virtual Audio", "", AudioEndpointKind.Virtual)]
    [InlineData("USB\\VID_1234", "Speakers (USB Audio)", "", AudioEndpointKind.Usb)]
    [InlineData("HDAUDIO\\FUNC_01", "LG UltraGear (NVIDIA High Definition Audio)", "", AudioEndpointKind.Hdmi)]
    [InlineData("HDAUDIO\\FUNC_01", "Speakers (Realtek(R) Audio)", "", AudioEndpointKind.Speakers)]
    public void Classify_KnownEndpoints_ReturnsExpectedKind(string id, string name, string enumerator, AudioEndpointKind expected)
    {
        var actual = AudioDeviceCatalog.Classify(id, name, enumerator);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("Headphones (Sony WH-1000XM5)", "Sony WH-1000XM5")]
    [InlineData("Speakers (Realtek(R) Audio)", "Realtek(R) Audio")]
    [InlineData("Plain Device", "Plain Device")]
    public void CoreName_ExtractsParentheticalName(string input, string expected)
    {
        var actual = AudioDeviceCatalog.CoreName(input);

        Assert.Equal(expected, actual);
    }
}

public sealed class LatencyMeasurerTests
{
    [Fact]
    public void Analyze_SyntheticDelayedChirp_RecoversExpectedLatency()
    {
        const int sampleRate = 48000;
        const int startFrames = 4800; // 100 ms
        const int injectedDelayMs = 150;
        var chirp = LatencyMeasurer.BuildChirp(sampleRate, 350, 300, 3500);
        var recording = new float[sampleRate * 2];
        var lag = startFrames + sampleRate * injectedDelayMs / 1000;
        Array.Copy(chirp, 0, recording, lag, chirp.Length);

        var result = LatencyMeasurer.Analyze("dev-1", "Test Speaker", recording, sampleRate, startFrames);

        Assert.True(result.Success);
        Assert.InRange(result.LatencyMs, injectedDelayMs - 5, injectedDelayMs + 5);
        Assert.True(result.Confidence > 0.8);
    }

    [Fact]
    public void Analyze_SilentRecording_FailsWithQuietMessage()
    {
        var recording = new float[48000 * 2];

        var result = LatencyMeasurer.Analyze("dev-1", "Silent", recording, 48000, 4800);

        Assert.False(result.Success);
    }

    [Fact]
    public void Analyze_InvalidSampleRate_FailsGracefully()
    {
        var result = LatencyMeasurer.Analyze("dev-1", "Bad", new float[100], 0, 0);

        Assert.False(result.Success);
        Assert.Equal("Invalid sample rate", result.Error);
    }

    [Fact]
    public void Fft_RoundTrip_PreservesSignal()
    {
        double[] re = [1, -2, 3.5, 0, -1.25, 4, 0.5, -3];
        var original = (double[])re.Clone();
        var im = new double[re.Length];

        LatencyMeasurer.Fft(re, im, inverse: false);
        LatencyMeasurer.Fft(re, im, inverse: true);

        for (var i = 0; i < re.Length; i++)
        {
            Assert.Equal(original[i], re[i], 9);
            Assert.Equal(0.0, im[i], 9);
        }
    }
}

public sealed class SinkPipelineMathTests
{
    [Fact]
    public void CatmullRom_AtEndpoints_ReturnsExactControlPoints()
    {
        Assert.Equal(1.0f, SinkPipeline.CatmullRom(0f, 1f, 2f, 3f, 0f), 5);
        Assert.Equal(2.0f, SinkPipeline.CatmullRom(0f, 1f, 2f, 3f, 1f), 5);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(1025, 2048)]
    public void NextPowerOfTwo_ReturnsSmallestPowerNotLessThanValue(int input, int expected)
    {
        Assert.Equal(expected, SinkPipeline.NextPowerOfTwo(input));
    }
}
