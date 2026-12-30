using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SoundShare.Engine.Audio;

public sealed record LatencyMeasurement(
    string DeviceId,
    string DeviceName,
    double LatencyMs,
    double Confidence,
    double Level,
    bool Success,
    string? Error,
    double SpreadMs = 0,
    int Samples = 0,
    bool Stable = true);

public sealed class LatencyMeasurer
{
    private const double ChirpMs = 350;
    private const double ChirpStartHz = 300;
    private const double ChirpEndHz = 3500;
    private const int AnalysisRate = 8000;
    private const double MaxLatencyMs = 1200;
    private const int LoopWarmUpMs = 1600;

    public async Task<LatencyMeasurement> MeasureAsync(
        string renderDeviceId,
        string captureDeviceId,
        CancellationToken token,
        int repetitions = 3,
        int maxAttempts = 8,
        int warmUpMs = 250)
    {
        var samples = new List<LatencyMeasurement>();
        LatencyMeasurement? lastFailure = null;
        var attempts = 0;

        while (samples.Count < repetitions && attempts < maxAttempts && !token.IsCancellationRequested)
        {
            attempts++;
            var measurement = await Task.Run(() => Measure(renderDeviceId, captureDeviceId, token, warmUpMs), token);

            if (measurement.Success)
            {
                samples.Add(measurement);
            }
            else if (lastFailure is null || measurement.Confidence > lastFailure.Confidence)
            {
                lastFailure = measurement;
            }

            if (samples.Count < repetitions && !token.IsCancellationRequested)
            {
                await Task.Delay(120, token);
            }
        }

        if (samples.Count == 0)
        {
            return lastFailure ?? new LatencyMeasurement(renderDeviceId, string.Empty, 0, 0, 0, false, "No measurement");
        }

        var ordered = samples.OrderBy(s => s.LatencyMs).ToList();

        var bestStart = 0;
        var bestCount = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            var j = i;
            while (j + 1 < ordered.Count && ordered[j + 1].LatencyMs - ordered[i].LatencyMs <= 80)
            {
                j++;
            }

            if (j - i + 1 > bestCount)
            {
                bestCount = j - i + 1;
                bestStart = i;
            }
        }

        var cluster = ordered.Skip(bestStart).Take(bestCount).ToList();
        var median = cluster.Count % 2 == 1
            ? cluster[cluster.Count / 2].LatencyMs
            : (cluster[cluster.Count / 2 - 1].LatencyMs + cluster[cluster.Count / 2].LatencyMs) / 2.0;
        var spread = cluster[^1].LatencyMs - cluster[0].LatencyMs;
        var stable = bestCount >= 2 || (samples.Count == 1 && samples[0].Confidence >= 0.35);

        return new LatencyMeasurement(
            renderDeviceId,
            cluster[0].DeviceName,
            median,
            samples.Max(s => s.Confidence),
            samples.Max(s => s.Level),
            true,
            null,
            spread,
            samples.Count,
            stable);
    }

    public Task<LatencyMeasurement> MeasureOnceAsync(string renderDeviceId, string captureDeviceId, CancellationToken token, int warmUpMs = 250) =>
        Task.Run(() => Measure(renderDeviceId, captureDeviceId, token, warmUpMs), token);

    private static LatencyMeasurement Measure(string renderDeviceId, string captureDeviceId, CancellationToken token, int warmUpMs = 250)
    {
        using var enumerator = new MMDeviceEnumerator();

        MMDevice render;
        MMDevice mic;
        string renderName;

        try
        {
            render = enumerator.GetDevice(renderDeviceId);
            renderName = render.FriendlyName;
            mic = enumerator.GetDevice(captureDeviceId);
        }
        catch (Exception ex)
        {
            return new LatencyMeasurement(renderDeviceId, "", 0, 0, 0, false, ex.Message);
        }

        float originalVolume = 1f;

        var volumeChanged = false;

        try
        {
            try
        {
                var endpointVolume = render.AudioEndpointVolume;
                originalVolume = endpointVolume.MasterVolumeLevelScalar;
                if (originalVolume < 0.99f)
                {
                    endpointVolume.MasterVolumeLevelScalar = 1f;
                    volumeChanged = true;
                }
            }
            catch
            {
            }
            
            var renderFormat = render.AudioClient.MixFormat;
            var chirp = BuildChirp(renderFormat.SampleRate, ChirpMs, ChirpStartHz, ChirpEndHz);

            var mono = new List<float>(48000 * 3);
            var gate = new object();
            var capturedFrames = 0;

            using var capture = new WasapiCapture(mic);
            var micFormat = capture.WaveFormat;

            capture.DataAvailable += (_, e) =>
            {
                var scratch = new float[e.BytesRecorded / 2 + 16];
                var sampleCount = PcmConvert.ToFloat(e.Buffer, e.BytesRecorded, micFormat, scratch);
                if (sampleCount <= 0)
                {
                    return;
                }

                var channels = micFormat.Channels;
                var frames = sampleCount / channels;

                lock (gate)
                {
                    for (var frame = 0; frame < frames; frame++)
                    {
                        var sum = 0f;
                        for (var channel = 0; channel < channels; channel++)
                        {
                            sum += scratch[frame * channels + channel];
                        }
                        mono.Add(sum / channels);
                    }
                    capturedFrames += frames;
                }
            };

            capture.StartRecording();
            Thread.Sleep(warmUpMs);

            int startFrames;
            lock (gate)
            {
                startFrames = capturedFrames;
            }

            using (var player = new WasapiOut(render, AudioClientShareMode.Shared, false, 20))
            {
                player.Init(new ChirpProvider(chirp, renderFormat));
                player.Play();
                Thread.Sleep((int)(ChirpMs + MaxLatencyMs + 300));
                player.Stop();
            }

            capture.StopRecording();

            float[] recording;
            lock (gate)
            {
                recording = mono.ToArray();
            }

            if (token.IsCancellationRequested)
            {
                return new LatencyMeasurement(renderDeviceId, renderName, 0, 0, 0, false, "Cancelled");
            }

            return Analyze(renderDeviceId, renderName, recording, micFormat.SampleRate, startFrames);
        }
        catch (Exception ex)
        {
            return new LatencyMeasurement(renderDeviceId, renderName, 0, 0, 0, false, ex.Message);
        }
        finally
        {
            if (volumeChanged)
            {
                try
                {
                    render.AudioEndpointVolume.MasterVolumeLevelScalar = originalVolume;
                }
                catch
                {
                }
            }

            render.Dispose();
            mic.Dispose();
        }
    }

    private static LatencyMeasurement Analyze(string deviceId, string deviceName, float[] recording, int micRate, int startFrames)
    {
        var decimation = Math.Max(1, (int)Math.Round(micRate / (double)AnalysisRate));
        var rate = micRate / (double)decimation;
        var rec = Decimate(recording, decimation);
        var reference = BuildChirp(rate, ChirpMs, ChirpStartHz, ChirpEndHz);
        var start = startFrames / decimation;

        if (rec.Length < reference.Length + 8)
        {
            return new LatencyMeasurement(deviceId, deviceName, 0, 0, 0, false, "Recording too short");
        }

        var energy = new double[rec.Length + 1];
        for (var i = 0; i < rec.Length; i++)
        {
            energy[i + 1] = energy[i] + rec[i] * (double)rec[i];
        }

        var referenceEnergy = 0.0;
        foreach (var sample in reference)
        {
            referenceEnergy += sample * (double)sample;
        }

        if (referenceEnergy <= 1e-9)
        {
            return new LatencyMeasurement(deviceId, deviceName, 0, 0, 0, false, "Reference signal is empty");
        }

        var minLag = Math.Max(0, start - (int)(0.05 * rate));
        var maxLag = Math.Min(rec.Length - reference.Length, start + (int)(MaxLatencyMs * rate / 1000.0));
        if (maxLag <= minLag)
        {
            return new LatencyMeasurement(deviceId, deviceName, 0, 0, 0, false, "No room for analysis");
        }

        var bestLag = -1;
        var bestScore = double.NegativeInfinity;
        var bestLevel = 0.0;

        for (var lag = minLag; lag <= maxLag; lag++)
        {
            var numerator = 0.0;
            for (var i = 0; i < reference.Length; i++)
            {
                numerator += rec[lag + i] * (double)reference[i];
            }

            var windowEnergy = energy[lag + reference.Length] - energy[lag];
            if (windowEnergy <= 1e-9)
            {
                continue;
            }

            var score = numerator / Math.Sqrt(windowEnergy * referenceEnergy);
            if (score > bestScore)
            {
                bestScore = score;
                bestLag = lag;
                bestLevel = Math.Sqrt(windowEnergy / reference.Length);
            }
        }

        if (bestLag < 0)
        {
            return new LatencyMeasurement(deviceId, deviceName, 0, 0, 0, false, "No signal detected");
        }

        var latencyMs = (bestLag - start) * 1000.0 / rate;

        if (bestLevel < 0.0004)
        {
            return new LatencyMeasurement(deviceId, deviceName, latencyMs, bestScore, bestLevel, false,
                "Signal too quiet - move the output closer to the microphone");
        }

        if (bestScore < 0.12)
        {
            return new LatencyMeasurement(deviceId, deviceName, latencyMs, bestScore, bestLevel, false,
                "Could not identify the test tone");
        }

        return new LatencyMeasurement(deviceId, deviceName, latencyMs, bestScore, bestLevel, true, null);
    }

    private static float[] BuildChirp(double sampleRate, double durationMs, double startHz, double endHz)
    {
        var count = (int)(sampleRate * durationMs / 1000.0);
        var data = new float[count];
        var phase = 0.0;

        for (var i = 0; i < count; i++)
        {
            var t = i / (double)count;
            var frequency = startHz * Math.Pow(endHz / startHz, t);
            phase += 2 * Math.PI * frequency / sampleRate;
            var envelope = Math.Sin(Math.PI * t);
            data[i] = (float)(Math.Sin(phase) * envelope * 0.9);
        }

        return data;
    }

    private static float[] Decimate(float[] source, int factor)
    {
        if (factor <= 1)
        {
            return source;
        }

        var length = source.Length / factor;
        var result = new float[length];

        for (var i = 0; i < length; i++)
        {
            var sum = 0f;
            var offset = i * factor;
            for (var j = 0; j < factor; j++)
            {
                sum += source[offset + j];
            }
            result[i] = sum / factor;
        }

        return result;
    }

    private sealed class ChirpProvider : IWaveProvider
    {
        private readonly float[] _chirp;
        private readonly WaveFormat _format;
        private int _position;

        public ChirpProvider(float[] chirp, WaveFormat format)
        {
            _chirp = chirp;
            _format = format;
        }

        public WaveFormat WaveFormat => _format;

        public int Read(byte[] buffer, int offset, int count)
        {
            var frameBytes = _format.BlockAlign;
            var frames = count / frameBytes;
            var bytesPerSample = _format.BitsPerSample / 8;

            for (var frame = 0; frame < frames; frame++)
            {
                var value = _position < _chirp.Length ? _chirp[_position] : 0f;
                for (var channel = 0; channel < _format.Channels; channel++)
                {
                    PcmConvert.WriteSample(buffer, offset + frame * frameBytes + channel * bytesPerSample, _format, value);
                }
                _position++;
            }

            return count;
        }
    }
}
