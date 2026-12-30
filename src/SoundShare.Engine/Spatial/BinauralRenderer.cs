using SoundShare.Engine.Dsp;

namespace SoundShare.Engine.Spatial;

/// <summary>
/// Allocation-free, lock-free binaural 3D headphone renderer supporting
/// Stereo Room (2.0), Virtual 5.1, Virtual 7.1, and Virtual 7.1.4 (with overhead height cues).
/// Upmixes stereo system audio via Mid/Side + decorrelated ambient high-frequency extraction
/// and renders every active virtual speaker through a Brown-Duda HRTF ear filter.
/// </summary>
public sealed class BinauralRenderer
{
    private const int FadeFrames = 64;

    private readonly int _sampleRate;
    private readonly HrtfEarFilter _fl;
    private readonly HrtfEarFilter _fr;
    private readonly HrtfEarFilter _c;
    private readonly HrtfEarFilter _sl;
    private readonly HrtfEarFilter _sr;
    private readonly HrtfEarFilter _rl;
    private readonly HrtfEarFilter _rr;
    private readonly HrtfEarFilter _fhl;
    private readonly HrtfEarFilter _fhr;
    private readonly HrtfEarFilter _rhl;
    private readonly HrtfEarFilter _rhr;
    private readonly BiquadFilter _heightHp;
    private readonly BiquadFilter _surroundLp;
    private readonly RoomReflections _room;

    private readonly float[] _ambientDelayL;
    private readonly float[] _ambientDelayR;
    private readonly int _ambientMask;
    private readonly int _surroundDelaySamples;
    private readonly int _rearDelaySamples;
    private readonly int _heightDelaySamples;
    private int _ambientWrite;

    private SpatialSettings _pendingSettings = SpatialSettings.Default;
    private SpatialSettings _appliedSettings = SpatialSettings.Default;
    private int _fadeRemaining;

    public BinauralRenderer(int sampleRate)
    {
        _sampleRate = Math.Max(8000, sampleRate);

        _fl = new HrtfEarFilter(VirtualSpeakerLayouts.FrontLeft, _sampleRate);
        _fr = new HrtfEarFilter(VirtualSpeakerLayouts.FrontRight, _sampleRate);
        _c = new HrtfEarFilter(VirtualSpeakerLayouts.Center, _sampleRate);
        _sl = new HrtfEarFilter(VirtualSpeakerLayouts.SideLeft, _sampleRate);
        _sr = new HrtfEarFilter(VirtualSpeakerLayouts.SideRight, _sampleRate);
        _rl = new HrtfEarFilter(VirtualSpeakerLayouts.RearLeft, _sampleRate);
        _rr = new HrtfEarFilter(VirtualSpeakerLayouts.RearRight, _sampleRate);
        _fhl = new HrtfEarFilter(VirtualSpeakerLayouts.FrontHeightLeft, _sampleRate);
        _fhr = new HrtfEarFilter(VirtualSpeakerLayouts.FrontHeightRight, _sampleRate);
        _rhl = new HrtfEarFilter(VirtualSpeakerLayouts.RearHeightLeft, _sampleRate);
        _rhr = new HrtfEarFilter(VirtualSpeakerLayouts.RearHeightRight, _sampleRate);

        _heightHp = new BiquadFilter(2);
        _heightHp.Configure(BiquadKind.HighPass, _sampleRate, 2400.0, 0.707);

        _surroundLp = new BiquadFilter(2);
        _surroundLp.Configure(BiquadKind.LowPass, _sampleRate, 7000.0, 0.707);

        _room = new RoomReflections(_sampleRate);

        var delaySize = NextPowerOfTwo((int)Math.Ceiling(_sampleRate * 0.035) + 8);
        _ambientMask = delaySize - 1;
        _ambientDelayL = new float[delaySize];
        _ambientDelayR = new float[delaySize];
        _surroundDelaySamples = Math.Clamp((int)(_sampleRate * 0.009), 1, delaySize - 2);
        _rearDelaySamples = Math.Clamp((int)(_sampleRate * 0.017), 1, delaySize - 2);
        _heightDelaySamples = Math.Clamp((int)(_sampleRate * 0.012), 1, delaySize - 2);
    }

    public SpatialSettings CurrentSettings => Volatile.Read(ref _pendingSettings);

    public void SetSettings(SpatialSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Volatile.Write(ref _pendingSettings, settings.Clamped());
    }

    public void Reset()
    {
        _fl.Reset();
        _fr.Reset();
        _c.Reset();
        _sl.Reset();
        _sr.Reset();
        _rl.Reset();
        _rr.Reset();
        _fhl.Reset();
        _fhr.Reset();
        _rhl.Reset();
        _rhr.Reset();
        _heightHp.Reset();
        _surroundLp.Reset();
        _room.Reset();
        Array.Clear(_ambientDelayL, 0, _ambientDelayL.Length);
        Array.Clear(_ambientDelayR, 0, _ambientDelayR.Length);
        _ambientWrite = 0;
        _fadeRemaining = 0;
    }

    /// <summary>
    /// Syncs any pending settings snapshot once per audio block to avoid per-frame Volatile reads.
    /// </summary>
    public SpatialSettings SyncBlock()
    {
        var pending = Volatile.Read(ref _pendingSettings);
        if (!ReferenceEquals(pending, _appliedSettings))
        {
            var modeChanged = pending.Mode != _appliedSettings.Mode || pending.Enabled != _appliedSettings.Enabled;
            _appliedSettings = pending;
            if (modeChanged)
            {
                if (pending.IsTransparent)
                {
                    Reset();
                }
                else
                {
                    _fadeRemaining = FadeFrames;
                }
            }
        }

        return _appliedSettings;
    }

    public void ProcessStereoFrame(ref float left, ref float right, SpatialSettings settings)
    {
        if (settings.IsTransparent)
        {
            return;
        }

        if (!float.IsFinite(left)) left = 0f;
        if (!float.IsFinite(right)) right = 0f;

        var fade = 1f;
        if (_fadeRemaining > 0)
        {
            fade = (FadeFrames - _fadeRemaining) / (float)FadeFrames;
            _fadeRemaining--;
        }

        // Write ambient ring buffer for decorrelated surround and height taps.
        var mid = 0.5f * (left + right);
        var side = 0.5f * (left - right);

        _ambientDelayL[_ambientWrite] = side;
        _ambientDelayR[_ambientWrite] = -side;

        float accL = 0f, accR = 0f;
        float tl, tr;

        // Direct front stage (FL / FR).
        _fl.Process(left, out tl, out tr);
        accL += tl * 0.72f;
        accR += tr * 0.72f;

        _fr.Process(right, out tl, out tr);
        accL += tl * 0.72f;
        accR += tr * 0.72f;

        if (settings.Mode != SpatialMode.StereoRoom)
        {
            // Center dialogue anchor from correlated mid energy.
            _c.Process(mid * 0.45f, out tl, out tr);
            accL += tl;
            accR += tr;

            // Decorrelated side surrounds.
            var sIdx = (_ambientWrite - _surroundDelaySamples) & _ambientMask;
            var surL = _surroundLp.Process(_ambientDelayL[sIdx], 0) * 0.42f;
            var surR = _surroundLp.Process(_ambientDelayR[sIdx], 1) * 0.42f;

            _sl.Process(surL, out tl, out tr);
            accL += tl;
            accR += tr;

            _sr.Process(surR, out tl, out tr);
            accL += tl;
            accR += tr;

            if (settings.Mode is SpatialMode.Virtual71 or SpatialMode.Virtual714)
            {
                var rIdx = (_ambientWrite - _rearDelaySamples) & _ambientMask;
                var rearL = _ambientDelayL[rIdx] * 0.28f;
                var rearR = _ambientDelayR[rIdx] * 0.28f;

                _rl.Process(rearL, out tl, out tr);
                accL += tl;
                accR += tr;

                _rr.Process(rearR, out tl, out tr);
                accL += tl;
                accR += tr;
            }

            if (settings.Mode == SpatialMode.Virtual714)
            {
                // Extract airy high-frequency ambience (>2.4 kHz) for the 4 overhead height speakers.
                var hIdx = (_ambientWrite - _heightDelaySamples) & _ambientMask;
                var airL = _heightHp.Process(_ambientDelayL[hIdx] + mid * 0.12f, 0) * 0.30f;
                var airR = _heightHp.Process(_ambientDelayR[hIdx] + mid * 0.12f, 1) * 0.30f;

                _fhl.Process(airL, out tl, out tr);
                accL += tl;
                accR += tr;

                _fhr.Process(airR, out tl, out tr);
                accL += tl;
                accR += tr;

                _rhl.Process(airL * 0.72f, out tl, out tr);
                accL += tl;
                accR += tr;

                _rhr.Process(airR * 0.72f, out tl, out tr);
                accL += tl;
                accR += tr;
            }
        }

        _ambientWrite = (_ambientWrite + 1) & _ambientMask;

        // Normalize gently so toggling between 2.0 / 5.1 / 7.1 / 7.1.4 stays loudness-matched.
        var norm = settings.Mode switch
        {
            SpatialMode.StereoRoom => 1.05f,
            SpatialMode.Virtual51 => 0.88f,
            SpatialMode.Virtual71 => 0.84f,
            SpatialMode.Virtual714 => 0.80f,
            _ => 1f
        };

        accL *= norm;
        accR *= norm;

        _room.Process(accL, accR, settings.RoomSize, out var roomL, out var roomR);

        left = DspChain.SoftLimit(roomL * fade);
        right = DspChain.SoftLimit(roomR * fade);
    }

    public void ProcessInterleaved(float[] buffer, int frames, int channels)
    {
        if (frames <= 0 || channels < 2 || buffer.Length == 0)
        {
            return;
        }

        var settings = SyncBlock();
        if (settings.IsTransparent)
        {
            return;
        }

        var maxFrames = buffer.Length / channels;
        if (frames > maxFrames)
        {
            frames = maxFrames;
        }

        for (var i = 0; i < frames; i++)
        {
            var offset = i * channels;
            var l = buffer[offset];
            var r = buffer[offset + 1];
            ProcessStereoFrame(ref l, ref r, settings);
            buffer[offset] = l;
            buffer[offset + 1] = r;
        }
    }

    private static int NextPowerOfTwo(int value)
    {
        var result = 1;
        while (result < value)
        {
            result <<= 1;
        }
        return result;
    }
}
