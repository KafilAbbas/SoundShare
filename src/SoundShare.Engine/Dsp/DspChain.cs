namespace SoundShare.Engine.Dsp;

/// <summary>
/// Allocation-free per-output DSP chain supporting live profile/EQ switching,
/// Mid/Side stereo widening, Night Mode dynamics leveling, click-free transition ramping,
/// and a C1-smooth safety limiter.
/// </summary>
public sealed class DspChain
{
    private const double BassHz = 100.0;
    private const double DialogueHz = 2200.0;
    private const double TrebleHz = 8000.0;
    private const double ShelfSlope = 0.75;
    private const double DialogueQ = 1.1;
    private const float LimiterKnee = 0.95f;
    private const float LimiterHeadroom = 0.05f;
    private const int TransitionFadeFrames = 64;

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly BiquadFilter _bass;
    private readonly BiquadFilter _dialogue;
    private readonly BiquadFilter _treble;
    private readonly DynamicsProcessor _dynamics;

    private DspSettings _pendingSettings = DspSettings.Default;
    private DspSettings? _appliedSettings;
    private int _fadeRemaining;

    public DspChain(int sampleRate, int channels)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        _channels = Math.Max(1, channels);
        _bass = new BiquadFilter(_channels);
        _dialogue = new BiquadFilter(_channels);
        _treble = new BiquadFilter(_channels);
        _dynamics = new DynamicsProcessor(_sampleRate);
    }

    public DspSettings CurrentSettings => Volatile.Read(ref _pendingSettings);

    public void SetSettings(DspSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Volatile.Write(ref _pendingSettings, settings.Clamped());
    }

    public void Reset()
    {
        _bass.Reset();
        _dialogue.Reset();
        _treble.Reset();
        _dynamics.Reset();
        _fadeRemaining = 0;
    }

    /// <summary>
    /// Syncs pending settings once per audio block instead of per frame.
    /// </summary>
    public DspSettings SyncBlock()
    {
        var pending = Volatile.Read(ref _pendingSettings);
        if (ReferenceEquals(pending, _appliedSettings))
        {
            return pending;
        }

        var previous = _appliedSettings;
        _appliedSettings = pending;

        if (pending.IsTransparent)
        {
            _bass.Configure(BiquadKind.Bypass, _sampleRate, BassHz, ShelfSlope);
            _dialogue.Configure(BiquadKind.Bypass, _sampleRate, DialogueHz, DialogueQ);
            _treble.Configure(BiquadKind.Bypass, _sampleRate, TrebleHz, ShelfSlope);
            _dynamics.Reset();
            if (previous is not null && !previous.IsTransparent)
            {
                _fadeRemaining = TransitionFadeFrames;
            }
            return pending;
        }

        _bass.Configure(BiquadKind.LowShelf, _sampleRate, BassHz, ShelfSlope, pending.BassDb);
        _dialogue.Configure(BiquadKind.Peaking, _sampleRate, DialogueHz, DialogueQ, pending.DialogueDb);
        _treble.Configure(BiquadKind.HighShelf, _sampleRate, TrebleHz, ShelfSlope, pending.TrebleDb);

        if (previous is not null && previous.NightMode && !pending.NightMode)
        {
            _dynamics.Reset();
        }

        if (previous is not null)
        {
            _fadeRemaining = TransitionFadeFrames;
        }

        return pending;
    }

    public void ProcessFrame(Span<float> frame) =>
        ProcessFrame(frame, SyncBlock());

    public void ProcessFrame(Span<float> frame, DspSettings settings)
    {
        if (settings.IsTransparent)
        {
            return;
        }

        ProcessFrameCore(frame, settings);
    }

    public void ProcessInterleaved(float[] buffer, int frames)
    {
        if (frames <= 0 || buffer.Length == 0)
        {
            return;
        }

        var maxFrames = buffer.Length / _channels;
        if (frames > maxFrames)
        {
            frames = maxFrames;
        }

        if (frames <= 0)
        {
            return;
        }

        var settings = SyncBlock();
        if (settings.IsTransparent)
        {
            return;
        }

        for (var frame = 0; frame < frames; frame++)
        {
            ProcessFrameCore(buffer.AsSpan(frame * _channels, _channels), settings);
        }
    }

    internal static float SoftLimit(float sample)
    {
        if (!float.IsFinite(sample))
        {
            return 0f;
        }

        var abs = MathF.Abs(sample);
        if (abs <= LimiterKnee)
        {
            return sample;
        }

        var excess = (abs - LimiterKnee) / LimiterHeadroom;
        var limited = LimiterKnee + LimiterHeadroom * MathF.Tanh(excess);
        return sample < 0f ? -limited : limited;
    }

    private void ProcessFrameCore(Span<float> frame, DspSettings settings)
    {
        var count = Math.Min(frame.Length, _channels);
        for (var ch = 0; ch < count; ch++)
        {
            var s = frame[ch];
            s = _bass.Process(s, ch);
            s = _dialogue.Process(s, ch);
            s = _treble.Process(s, ch);
            frame[ch] = s;
        }

        if (count >= 2)
        {
            StereoProcessor.ProcessFrame(frame[..count], settings.StereoWidth);
        }

        if (settings.NightMode)
        {
            _dynamics.ProcessFrame(frame[..count]);
        }

        var fade = 1f;
        if (_fadeRemaining > 0)
        {
            fade = (TransitionFadeFrames - _fadeRemaining) / (float)TransitionFadeFrames;
            _fadeRemaining--;
        }

        for (var ch = 0; ch < count; ch++)
        {
            frame[ch] = SoftLimit(frame[ch] * fade);
        }
    }
}
