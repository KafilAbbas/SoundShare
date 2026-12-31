using System.Buffers;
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
    bool Stable = true,
    double LowDb = 0,
    double MidDb = 0,
    double HighDb = 0,
    double EstimatedPanX = 0,
    bool HasStereoAngle = false);

public sealed class LatencyMeasurer
{
    private const double ChirpMs = 350;
    private const double ChirpStartHz = 300;
    private const double ChirpEndHz = 3500;
    private const int AnalysisRate = 8000;
    private const double MaxLatencyMs = 1200;
    private const int MaxRecordingSeconds = 6;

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
            var measurement = await Task.Run(() => Measure(renderDeviceId, captureDeviceId, token, warmUpMs), token)
                .ConfigureAwait(false);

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
                await Task.Delay(120, token).ConfigureAwait(false);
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
        var stereoSamples = cluster.Where(s => s.HasStereoAngle).ToList();

        return new LatencyMeasurement(
            renderDeviceId,
            cluster[0].DeviceName,
            median,
            samples.Max(s => s.Confidence),
            cluster.Average(s => s.Level),
            true,
            null,
            spread,
            samples.Count,
            stable,
            cluster.Average(s => s.LowDb),
            cluster.Average(s => s.MidDb),
            cluster.Average(s => s.HighDb),
            stereoSamples.Count > 0 ? stereoSamples.Average(s => s.EstimatedPanX) : 0,
            stereoSamples.Count > 0);
    }

    public Task<LatencyMeasurement> MeasureOnceAsync(string renderDeviceId, string captureDeviceId, CancellationToken token, int warmUpMs = 250) =>
        Task.Run(() => Measure(renderDeviceId, captureDeviceId, token, warmUpMs), token);

    /// <summary>
    /// Measures true end-to-end acoustic latency of a Wi-Fi relay client (WebSocket + jitter buffer
    /// + Bluetooth codec + speaker) by streaming the reference chirp to that single client and
    /// cross-correlating the host microphone recording.
    /// </summary>
    public async Task<LatencyMeasurement> MeasureRelayClientAsync(
        SoundShare.Engine.Network.RelayServer relay,
        string clientId,
        string clientName,
        string captureDeviceId,
        CancellationToken token,
        int repetitions = 2,
        int maxAttempts = 4,
        int warmUpMs = 250)
    {
        ArgumentNullException.ThrowIfNull(relay);
        var samples = new List<LatencyMeasurement>();
        LatencyMeasurement? lastFailure = null;
        var attempts = 0;

        while (samples.Count < repetitions && attempts < maxAttempts && !token.IsCancellationRequested)
        {
            attempts++;
            var measurement = await MeasureRelayOnceAsync(relay, clientId, clientName, captureDeviceId, token, warmUpMs)
                .ConfigureAwait(false);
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
                await Task.Delay(180, token).ConfigureAwait(false);
            }
        }

        if (samples.Count == 0)
        {
            return lastFailure ?? new LatencyMeasurement(clientId, clientName, 0, 0, 0, false, "No measurement");
        }

        var ordered = samples.OrderBy(s => s.LatencyMs).ToList();
        var median = ordered.Count % 2 == 1
            ? ordered[ordered.Count / 2].LatencyMs
            : (ordered[ordered.Count / 2 - 1].LatencyMs + ordered[ordered.Count / 2].LatencyMs) / 2.0;
        var spread = ordered[^1].LatencyMs - ordered[0].LatencyMs;
        var stereoSamples = ordered.Where(s => s.HasStereoAngle).ToList();
        return new LatencyMeasurement(
            clientId,
            clientName,
            median,
            samples.Max(s => s.Confidence),
            ordered.Average(s => s.Level),
            true,
            null,
            spread,
            samples.Count,
            spread <= 90 || (samples.Count == 1 && samples[0].Confidence >= 0.35),
            ordered.Average(s => s.LowDb),
            ordered.Average(s => s.MidDb),
            ordered.Average(s => s.HighDb),
            stereoSamples.Count > 0 ? stereoSamples.Average(s => s.EstimatedPanX) : 0,
            stereoSamples.Count > 0);
    }

    private static async Task<LatencyMeasurement> MeasureRelayOnceAsync(
        SoundShare.Engine.Network.RelayServer relay,
        string clientId,
        string clientName,
        string captureDeviceId,
        CancellationToken token,
        int warmUpMs)
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice? mic = null;
        try
        {
            mic = enumerator.GetDevice(captureDeviceId);
        }
        catch (Exception ex)
        {
            mic?.Dispose();
            return new LatencyMeasurement(clientId, clientName, 0, 0, 0, false, ex.Message);
        }

        try
        {
            const int chirpRate = 48000;
            var chirp = BuildChirp(chirpRate, ChirpMs, ChirpStartHz, ChirpEndHz);
            using var capture = new WasapiCapture(mic);
            var micFormat = capture.WaveFormat;
            var maxFrames = micFormat.SampleRate * MaxRecordingSeconds;
            var mono = new List<float>(Math.Min(maxFrames, micFormat.SampleRate * 3));
            var isStereoMic = micFormat.Channels >= 2;
            var left = isStereoMic ? new List<float>(Math.Min(maxFrames, micFormat.SampleRate * 3)) : null;
            var right = isStereoMic ? new List<float>(Math.Min(maxFrames, micFormat.SampleRate * 3)) : null;
            var gate = new object();
            var capturedFrames = 0;

            capture.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded <= 0)
                {
                    return;
                }

                var rentedSize = e.BytesRecorded / Math.Max(1, micFormat.BitsPerSample / 8) + 16;
                var scratch = ArrayPool<float>.Shared.Rent(rentedSize);
                try
                {
                    var sampleCount = PcmConvert.ToFloat(e.Buffer, e.BytesRecorded, micFormat, scratch);
                    if (sampleCount <= 0)
                    {
                        return;
                    }

                    var channels = micFormat.Channels;
                    var frames = sampleCount / channels;
                    lock (gate)
                    {
                        var remaining = maxFrames - capturedFrames;
                        if (remaining <= 0)
                        {
                            return;
                        }

                        var toTake = Math.Min(frames, remaining);
                        for (var frame = 0; frame < toTake; frame++)
                        {
                            var sum = 0f;
                            var baseIndex = frame * channels;
                            for (var channel = 0; channel < channels; channel++)
                            {
                                sum += scratch[baseIndex + channel];
                            }
                            mono.Add(sum / channels);
                            if (left is not null && right is not null)
                            {
                                left.Add(scratch[baseIndex]);
                                right.Add(scratch[baseIndex + 1]);
                            }
                        }
                        capturedFrames += toTake;
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(scratch);
                }
            };

            capture.StartRecording();
            await Task.Delay(warmUpMs, token).ConfigureAwait(false);

            int startFrames;
            lock (gate)
            {
                startFrames = capturedFrames;
            }

            var sent = await relay.PlayChirpOnClientAsync(clientId, chirp, chirpRate, token, trailingSilenceMs: 250)
                .ConfigureAwait(false);
            if (!sent)
            {
                capture.StopRecording();
                return new LatencyMeasurement(clientId, clientName, 0, 0, 0, false, "Client unavailable for chirp");
            }

            await Task.Delay((int)(MaxLatencyMs + 100), token).ConfigureAwait(false);
            capture.StopRecording();

            float[] recording;
            float[]? recLeft = null;
            float[]? recRight = null;
            lock (gate)
            {
                recording = mono.ToArray();
                if (left is not null && right is not null)
                {
                    recLeft = left.ToArray();
                    recRight = right.ToArray();
                }
            }

            return Analyze(clientId, clientName, recording, micFormat.SampleRate, startFrames, recLeft, recRight);
        }
        catch (OperationCanceledException)
        {
            return new LatencyMeasurement(clientId, clientName, 0, 0, 0, false, "Cancelled");
        }
        catch (Exception ex)
        {
            return new LatencyMeasurement(clientId, clientName, 0, 0, 0, false, ex.Message);
        }
        finally
        {
            mic.Dispose();
        }
    }

    private static LatencyMeasurement Measure(string renderDeviceId, string captureDeviceId, CancellationToken token, int warmUpMs = 250)
    {
        using var enumerator = new MMDeviceEnumerator();

        MMDevice? render = null;
        MMDevice? mic = null;
        string renderName;

        try
        {
            render = enumerator.GetDevice(renderDeviceId);
            renderName = render.FriendlyName;
            mic = enumerator.GetDevice(captureDeviceId);
        }
        catch (Exception ex)
        {
            render?.Dispose();
            mic?.Dispose();
            return new LatencyMeasurement(renderDeviceId, string.Empty, 0, 0, 0, false, ex.Message);
        }

        try
        {
            var renderFormat = render.AudioClient.MixFormat;
            var chirp = BuildChirp(renderFormat.SampleRate, ChirpMs, ChirpStartHz, ChirpEndHz);

            using var capture = new WasapiCapture(mic);
            var micFormat = capture.WaveFormat;
            var maxFrames = micFormat.SampleRate * MaxRecordingSeconds;
            var mono = new List<float>(Math.Min(maxFrames, micFormat.SampleRate * 3));
            var isStereoMic = micFormat.Channels >= 2;
            var left = isStereoMic ? new List<float>(Math.Min(maxFrames, micFormat.SampleRate * 3)) : null;
            var right = isStereoMic ? new List<float>(Math.Min(maxFrames, micFormat.SampleRate * 3)) : null;
            var gate = new object();
            var capturedFrames = 0;

            capture.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded <= 0)
                {
                    return;
                }

                var rentedSize = e.BytesRecorded / Math.Max(1, micFormat.BitsPerSample / 8) + 16;
                var scratch = ArrayPool<float>.Shared.Rent(rentedSize);
                try
                {
                    var sampleCount = PcmConvert.ToFloat(e.Buffer, e.BytesRecorded, micFormat, scratch);
                    if (sampleCount <= 0)
                    {
                        return;
                    }

                    var channels = micFormat.Channels;
                    var frames = sampleCount / channels;

                    lock (gate)
                    {
                        var remaining = maxFrames - capturedFrames;
                        if (remaining <= 0)
                        {
                            return;
                        }

                        var toTake = Math.Min(frames, remaining);
                        for (var frame = 0; frame < toTake; frame++)
                        {
                            var sum = 0f;
                            var baseIndex = frame * channels;
                            for (var channel = 0; channel < channels; channel++)
                            {
                                sum += scratch[baseIndex + channel];
                            }
                            mono.Add(sum / channels);
                            if (left is not null && right is not null)
                            {
                                left.Add(scratch[baseIndex]);
                                right.Add(scratch[baseIndex + 1]);
                            }
                        }
                        capturedFrames += toTake;
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(scratch);
                }
            };

            capture.StartRecording();
            if (token.WaitHandle.WaitOne(warmUpMs))
            {
                capture.StopRecording();
                return new LatencyMeasurement(renderDeviceId, renderName, 0, 0, 0, false, "Cancelled");
            }

            int startFrames;
            lock (gate)
            {
                startFrames = capturedFrames;
            }

            using (var player = new WasapiOut(render, AudioClientShareMode.Shared, false, 20))
            {
                player.Init(new ChirpProvider(chirp, renderFormat));
                player.Play();
                _ = token.WaitHandle.WaitOne((int)(ChirpMs + MaxLatencyMs + 300));
                player.Stop();
            }

            capture.StopRecording();

            if (token.IsCancellationRequested)
            {
                return new LatencyMeasurement(renderDeviceId, renderName, 0, 0, 0, false, "Cancelled");
            }

            float[] recording;
            float[]? recLeft = null;
            float[]? recRight = null;
            lock (gate)
            {
                recording = mono.ToArray();
                if (left is not null && right is not null)
                {
                    recLeft = left.ToArray();
                    recRight = right.ToArray();
                }
            }

            return Analyze(renderDeviceId, renderName, recording, micFormat.SampleRate, startFrames, recLeft, recRight);
        }
        catch (Exception ex)
        {
            return new LatencyMeasurement(renderDeviceId, renderName, 0, 0, 0, false, ex.Message);
        }
        finally
        {
            render.Dispose();
            mic.Dispose();
        }
    }

    internal static LatencyMeasurement Analyze(
        string deviceId,
        string deviceName,
        float[] recording,
        int micRate,
        int startFrames,
        float[]? leftRecording = null,
        float[]? rightRecording = null,
        double chirpDurationMs = ChirpMs,
        bool measureAcoustics = true)
    {
        if (micRate <= 0)
        {
            return new LatencyMeasurement(deviceId, deviceName, 0, 0, 0, false, "Invalid sample rate");
        }

        var decimation = Math.Max(1, (int)Math.Round(micRate / (double)AnalysisRate));
        var rate = micRate / (double)decimation;
        var rec = Decimate(recording, decimation);
        var reference = BuildChirp(rate, chirpDurationMs, ChirpStartHz, ChirpEndHz);
        var start = startFrames / decimation;

        if (rec.Length < reference.Length + 8)
        {
            return new LatencyMeasurement(deviceId, deviceName, 0, 0, 0, false, "Recording too short");
        }

        var energy = new double[rec.Length + 1];
        for (var i = 0; i < rec.Length; i++)
        {
            var s = float.IsFinite(rec[i]) ? rec[i] : 0.0;
            energy[i + 1] = energy[i] + s * s;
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

        // O(N log N) cross-correlation via FFT: IFFT(FFT(rec) * conj(FFT(reference))).
        var fftSize = NextPowerOfTwo(rec.Length + reference.Length - 1);
        var recRe = new double[fftSize];
        var recIm = new double[fftSize];
        var refRe = new double[fftSize];
        var refIm = new double[fftSize];

        for (var i = 0; i < rec.Length; i++)
        {
            recRe[i] = float.IsFinite(rec[i]) ? rec[i] : 0.0;
        }

        for (var i = 0; i < reference.Length; i++)
        {
            refRe[i] = reference[i];
        }

        Fft(recRe, recIm, inverse: false);
        Fft(refRe, refIm, inverse: false);

        for (var k = 0; k < fftSize; k++)
        {
            var ar = recRe[k];
            var ai = recIm[k];
            var br = refRe[k];
            var bi = refIm[k];
            recRe[k] = ar * br + ai * bi;
            recIm[k] = ai * br - ar * bi;
        }

        Fft(recRe, recIm, inverse: true);

        var bestLag = -1;
        var bestScore = double.NegativeInfinity;
        var bestLevel = 0.0;

        for (var lag = minLag; lag <= maxLag; lag++)
        {
            var numerator = recRe[lag];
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

        if (!measureAcoustics)
        {
            return new LatencyMeasurement(deviceId, deviceName, latencyMs, bestScore, bestLevel, true, null);
        }

        MeasureSpectralBands(rec, reference, rate, bestLag, out var lowDb, out var midDb, out var highDb);

        var panX = 0.0;
        var hasStereoAngle = false;
        if (leftRecording is not null && rightRecording is not null && leftRecording.Length >= recording.Length && rightRecording.Length >= recording.Length)
        {
            var rawStart = bestLag * decimation;
            var rawLen = reference.Length * decimation;
            if (rawStart >= 0 && rawStart + rawLen <= Math.Min(leftRecording.Length, rightRecording.Length))
            {
                hasStereoAngle = TryEstimateStereoPan(leftRecording, rightRecording, rawStart, rawLen, out panX);
            }
        }

        return new LatencyMeasurement(
            deviceId,
            deviceName,
            latencyMs,
            bestScore,
            bestLevel,
            true,
            null,
            LowDb: lowDb,
            MidDb: midDb,
            HighDb: highDb,
            EstimatedPanX: panX,
            HasStereoAngle: hasStereoAngle);
    }

    /// <summary>
    /// Computes relative Low (300-800 Hz), Mid (800-1800 Hz), and High (1800-3500 Hz)
    /// response in dB by comparing the received chirp window against the reference chirp.
    /// Normalized so Mid = 0 dB (distance cancels out).
    /// </summary>
    internal static void MeasureSpectralBands(
        float[] rec,
        float[] reference,
        double rate,
        int startLag,
        out double lowDb,
        out double midDb,
        out double highDb)
    {
        lowDb = 0;
        midDb = 0;
        highDb = 0;
        if (rate <= 0 || startLag < 0 || startLag + reference.Length > rec.Length || reference.Length < 16)
        {
            return;
        }

        var fftSize = NextPowerOfTwo(reference.Length);
        var recRe = new double[fftSize];
        var recIm = new double[fftSize];
        var refRe = new double[fftSize];
        var refIm = new double[fftSize];

        for (var i = 0; i < reference.Length; i++)
        {
            var s = rec[startLag + i];
            recRe[i] = float.IsFinite(s) ? s : 0.0;
            refRe[i] = reference[i];
        }

        Fft(recRe, recIm, inverse: false);
        Fft(refRe, refIm, inverse: false);

        double recLow = 0, recMid = 0, recHigh = 0;
        double refLow = 0, refMid = 0, refHigh = 0;
        var half = fftSize / 2;
        var binHz = rate / fftSize;

        for (var k = 1; k < half; k++)
        {
            var hz = k * binHz;
            if (hz < ChirpStartHz || hz > ChirpEndHz)
            {
                continue;
            }

            var recPow = recRe[k] * recRe[k] + recIm[k] * recIm[k];
            var refPow = refRe[k] * refRe[k] + refIm[k] * refIm[k];
            if (hz < 800)
            {
                recLow += recPow;
                refLow += refPow;
            }
            else if (hz < 1800)
            {
                recMid += recPow;
                refMid += refPow;
            }
            else
            {
                recHigh += recPow;
                refHigh += refPow;
            }
        }

        const double eps = 1e-12;
        var midRatio = (recMid + eps) / (refMid + eps);
        var lowRatio = (recLow + eps) / (refLow + eps);
        var highRatio = (recHigh + eps) / (refHigh + eps);

        lowDb = Math.Clamp(10.0 * Math.Log10(Math.Max(eps, lowRatio / midRatio)), -12.0, 12.0);
        midDb = 0.0;
        highDb = Math.Clamp(10.0 * Math.Log10(Math.Max(eps, highRatio / midRatio)), -12.0, 12.0);
    }

    internal static bool TryEstimateStereoPan(
        float[] left,
        float[] right,
        int start,
        int length,
        out double panX)
    {
        panX = 0;
        if (length < 16 || start < 0 || start + length > left.Length || start + length > right.Length)
        {
            return false;
        }

        double energyL = 0;
        double energyR = 0;
        for (var i = 0; i < length; i++)
        {
            var l = left[start + i];
            var r = right[start + i];
            if (float.IsFinite(l)) energyL += l * (double)l;
            if (float.IsFinite(r)) energyR += r * (double)r;
        }

        const double minEnergy = 1e-7;
        if (energyL < minEnergy && energyR < minEnergy)
        {
            return false;
        }

        var ildDb = 10.0 * Math.Log10((energyR + 1e-12) / (energyL + 1e-12));
        if (Math.Abs(ildDb) < 1.8)
        {
            panX = 0;
            return false;
        }

        // Map ~9 dB L/R inter-channel level difference cleanly to full room width (-1..+1).
        panX = Math.Clamp(ildDb / 9.0, -1.0, 1.0);
        return true;
    }

    internal static float[] BuildChirp(double sampleRate, double durationMs, double startHz, double endHz)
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

    internal static float[] Decimate(float[] source, int factor)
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

    internal static int NextPowerOfTwo(int value)
    {
        var result = 1;
        while (result < value)
        {
            result <<= 1;
        }
        return result;
    }

    internal static void Fft(double[] re, double[] im, bool inverse)
    {
        var n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }
            j ^= bit;

            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        var sign = inverse ? 2.0 * Math.PI : -2.0 * Math.PI;
        for (var len = 2; len <= n; len <<= 1)
        {
            var angle = sign / len;
            var wLenRe = Math.Cos(angle);
            var wLenIm = Math.Sin(angle);
            var half = len >> 1;

            for (var i = 0; i < n; i += len)
            {
                var wRe = 1.0;
                var wIm = 0.0;
                for (var j = 0; j < half; j++)
                {
                    var uRe = re[i + j];
                    var uIm = im[i + j];
                    var vRe = re[i + j + half] * wRe - im[i + j + half] * wIm;
                    var vIm = re[i + j + half] * wIm + im[i + j + half] * wRe;

                    re[i + j] = uRe + vRe;
                    im[i + j] = uIm + vIm;
                    re[i + j + half] = uRe - vRe;
                    im[i + j + half] = uIm - vIm;

                    var nextRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextRe;
                }
            }
        }

        if (inverse)
        {
            var invN = 1.0 / n;
            for (var i = 0; i < n; i++)
            {
                re[i] *= invN;
                im[i] *= invN;
            }
        }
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
