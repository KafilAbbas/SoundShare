using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SoundShare.Engine.Audio;

public readonly record struct RoomClickTarget(string Id, string Name, bool IsRelayClient);

internal sealed class RoomClickProbe
{
    internal const int LeadInMs = 800;
    internal const int SlotMs = 1600;
    internal const int ClickDurationMs = 32;

    private readonly float[] _click;
    private readonly int _leadFrames;
    private readonly int _slotFrames;
    private readonly int _endFrame;
    private int _frame;

    public RoomClickProbe(WaveFormat format, RoomClickTarget[] targets, SinkPipeline?[] localSinks, bool together)
    {
        Targets = targets;
        LocalSinks = localSinks;
        Together = together;
        RelayTargets = targets.Where(t => t.IsRelayClient).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        Silence = new float[Math.Max(1, format.SampleRate / 10) * format.Channels];
        _click = LatencyMeasurer.BuildChirp(format.SampleRate, ClickDurationMs, 300, 3500);
        _leadFrames = format.SampleRate * LeadInMs / 1000;
        _slotFrames = format.SampleRate * SlotMs / 1000;
        _endFrame = _leadFrames + _slotFrames * (together ? 1 : targets.Length);
    }

    public RoomClickTarget[] Targets { get; }
    public SinkPipeline?[] LocalSinks { get; }
    public bool Together { get; }
    public IReadOnlySet<string> RelayTargets { get; }
    public float[] Silence { get; }
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Finished => _frame == _endFrame;

    public int Fill(float[] buffer, int frames, int channels, out int targetIndex)
    {
        targetIndex = -1;
        if (Finished)
        {
            Array.Clear(buffer, 0, frames * channels);
            return frames;
        }

        if (_frame < _leadFrames)
        {
            frames = Math.Min(frames, _leadFrames - _frame);
            Array.Clear(buffer, 0, frames * channels);
        }
        else
        {
            var elapsed = _frame - _leadFrames;
            var slotOffset = elapsed % _slotFrames;
            targetIndex = elapsed / _slotFrames;
            frames = Math.Min(frames, _slotFrames - slotOffset);
            for (var frame = 0; frame < frames; frame++)
            {
                var index = slotOffset + frame;
                var value = index < _click.Length ? _click[index] * 0.65f : 0f;
                buffer.AsSpan(frame * channels, channels).Fill(value);
            }
        }

        _frame += frames;
        return frames;
    }

    internal static LatencyMeasurement Analyze(RoomClickTarget target, float[] recording, int rate, int startFrame)
    {
        var from = Math.Max(0, startFrame - rate / 20);
        var to = Math.Min(recording.Length, startFrame + rate * SlotMs / 1000);
        var clip = from < to ? recording[from..to] : Array.Empty<float>();
        return LatencyMeasurer.Analyze(target.Id, target.Name, clip, rate, startFrame - from,
            chirpDurationMs: ClickDurationMs, measureAcoustics: false);
    }

    internal static async Task<LatencyMeasurement[]> RecordAsync(
        RoomClickTarget[] targets, string micId, Func<Task> play, CancellationToken token)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var mic = enumerator.GetDevice(micId);
        using var capture = new WasapiCapture(mic);
        var format = capture.WaveFormat;
        var rate = format.SampleRate;
        var frameLimit = (int)(rate * ((LeadInMs + SlotMs * targets.Length) / 1000.0 + 3));
        var recording = new List<float>(Math.Min(rate * 3, frameLimit));
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.DataAvailable += (_, e) =>
        {
            var scratch = System.Buffers.ArrayPool<float>.Shared.Rent(e.BytesRecorded / Math.Max(1, format.BitsPerSample / 8) + 16);
            try
            {
                var frames = PcmConvert.ToFloat(e.Buffer, e.BytesRecorded, format, scratch) / format.Channels;
                lock (recording)
                {
                    frames = Math.Min(frames, frameLimit - recording.Count);
                    for (var frame = 0; frame < frames; frame++)
                    {
                        var sum = 0f;
                        for (var channel = 0; channel < format.Channels; channel++)
                        {
                            sum += scratch[frame * format.Channels + channel];
                        }
                        recording.Add(sum / format.Channels);
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<float>.Shared.Return(scratch);
            }
        };
        capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception is { } error) stopped.TrySetException(error);
            else stopped.TrySetResult();
        };

        capture.StartRecording();
        int origin;
        try
        {
            await Task.Delay(250, token).ConfigureAwait(false);
            lock (recording)
            {
                origin = recording.Count;
            }
            await play().ConfigureAwait(false);
        }
        finally
        {
            capture.StopRecording();
        }

        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        var samples = recording.ToArray();
        return targets.Select((target, index) =>
            Analyze(target, samples, rate, origin + (int)(rate * (LeadInMs + (long)SlotMs * index) / 1000))).ToArray();
    }
}
