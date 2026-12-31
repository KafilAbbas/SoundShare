using SoundShare.Engine.Dsp;

namespace SoundShare.Engine.Spatial;

/// <summary>
/// Per-output zero-allocation spatial role matrix processor:
/// - Mirror / BinauralHeadphones / Front: pass through finite samples (binaural stage handled downstream)
/// - Center: mono correlated dialogue extraction with subtle 2.2 kHz clarity lift
/// - Surround: decorrelated Mid/Side ambient difference with 7 kHz low-pass + 9 ms delay
/// - Height: high-passed (&gt;2.2 kHz) decorrelated ambient air for overhead speakers
/// - Sub: mono 24 dB/oct Linkwitz-style low-pass (&lt;95 Hz) for bass management
/// </summary>
public sealed class RoleMatrixProcessor
{
    private const double SubCrossoverHz = 95.0;
    private const double HeightHighPassHz = 2200.0;
    private const double SurroundLowPassHz = 7000.0;
    private const double CenterPresenceHz = 2200.0;
    private const double ButterworthQ = 0.70710678;
    private const int TransitionFadeFrames = 64;

    private readonly int _channels;
    private readonly BiquadFilter _subLp1;
    private readonly BiquadFilter _subLp2;
    private readonly BiquadFilter _centerPresence;
    private readonly BiquadFilter _surroundLp;
    private readonly BiquadFilter _heightHp;
    private readonly float[] _ambientDelayL;
    private readonly float[] _ambientDelayR;
    private readonly int _delayMask;
    private readonly int _surroundDelaySamples;
    private readonly int _heightDelaySamples;

    private int _writeIndex;
    private int _pendingRole = (int)OutputRole.Mirror;
    private OutputRole _appliedRole = OutputRole.Mirror;
    private int _fadeRemaining;

    public RoleMatrixProcessor(int sampleRate, int channels)
    {
        var rate = Math.Max(8000, sampleRate);
        _channels = Math.Max(1, channels);

        _subLp1 = new BiquadFilter(1);
        _subLp1.Configure(BiquadKind.LowPass, rate, SubCrossoverHz, ButterworthQ);
        _subLp2 = new BiquadFilter(1);
        _subLp2.Configure(BiquadKind.LowPass, rate, SubCrossoverHz, ButterworthQ);

        _centerPresence = new BiquadFilter(1);
        _centerPresence.Configure(BiquadKind.Peaking, rate, CenterPresenceHz, 1.1, 1.5);

        _surroundLp = new BiquadFilter(2);
        _surroundLp.Configure(BiquadKind.LowPass, rate, SurroundLowPassHz, ButterworthQ);

        _heightHp = new BiquadFilter(2);
        _heightHp.Configure(BiquadKind.HighPass, rate, HeightHighPassHz, ButterworthQ);

        var bufferLen = NextPowerOfTwo((int)Math.Ceiling(rate * 0.025) + 8);
        _delayMask = bufferLen - 1;
        _ambientDelayL = new float[bufferLen];
        _ambientDelayR = new float[bufferLen];
        _surroundDelaySamples = Math.Clamp((int)(rate * 0.009), 1, bufferLen - 2);
        _heightDelaySamples = Math.Clamp((int)(rate * 0.012), 1, bufferLen - 2);
    }

    public OutputRole CurrentRole => (OutputRole)Volatile.Read(ref _pendingRole);

    public void SetRole(OutputRole role)
    {
        var safe = Enum.IsDefined(role) ? role : OutputRole.Mirror;
        Volatile.Write(ref _pendingRole, (int)safe);
    }

    public void Reset()
    {
        _subLp1.Reset();
        _subLp2.Reset();
        _centerPresence.Reset();
        _surroundLp.Reset();
        _heightHp.Reset();
        Array.Clear(_ambientDelayL, 0, _ambientDelayL.Length);
        Array.Clear(_ambientDelayR, 0, _ambientDelayR.Length);
        _writeIndex = 0;
        _fadeRemaining = 0;
    }

    public OutputRole SyncBlock()
    {
        var pending = (OutputRole)Volatile.Read(ref _pendingRole);
        if (pending != _appliedRole)
        {
            _appliedRole = pending;
            Reset();
            _fadeRemaining = TransitionFadeFrames;
        }

        return _appliedRole;
    }

    public void ProcessFrame(Span<float> frame, OutputRole role)
    {
        if (frame.IsEmpty)
        {
            return;
        }

        var count = Math.Min(frame.Length, _channels);
        if (role is OutputRole.Mirror or OutputRole.BinauralHeadphones or OutputRole.Front)
        {
            for (var ch = 0; ch < count; ch++)
            {
                if (!float.IsFinite(frame[ch]))
                {
                    frame[ch] = 0f;
                }
            }

            return;
        }

        var left = float.IsFinite(frame[0]) ? frame[0] : 0f;
        var right = count >= 2 ? (float.IsFinite(frame[1]) ? frame[1] : 0f) : left;

        var fade = 1f;
        if (_fadeRemaining > 0)
        {
            fade = (TransitionFadeFrames - _fadeRemaining) / (float)TransitionFadeFrames;
            _fadeRemaining--;
        }

        switch (role)
        {
            case OutputRole.Center:
            {
                var mono = 0.5f * (left + right);
                var voice = _centerPresence.Process(mono, 0) * fade;
                for (var ch = 0; ch < count; ch++)
                {
                    frame[ch] = voice;
                }
                break;
            }
            case OutputRole.Sub:
            {
                var mono = 0.5f * (left + right);
                var sub = _subLp2.Process(_subLp1.Process(mono, 0), 0) * fade;
                for (var ch = 0; ch < count; ch++)
                {
                    frame[ch] = sub;
                }
                break;
            }
            case OutputRole.Surround:
            {
                var side = 0.5f * (left - right);
                _ambientDelayL[_writeIndex] = side;
                _ambientDelayR[_writeIndex] = -side;
                var idx = (_writeIndex - _surroundDelaySamples) & _delayMask;
                _writeIndex = (_writeIndex + 1) & _delayMask;

                var sL = _surroundLp.Process(_ambientDelayL[idx], 0) * fade;
                var sR = _surroundLp.Process(_ambientDelayR[idx], 1) * fade;

                frame[0] = sL;
                if (count >= 2)
                {
                    frame[1] = sR;
                }
                for (var ch = 2; ch < count; ch++)
                {
                    frame[ch] = 0.5f * (sL + sR);
                }
                break;
            }
            case OutputRole.Height:
            {
                var side = 0.5f * (left - right);
                _ambientDelayL[_writeIndex] = side;
                _ambientDelayR[_writeIndex] = -side;
                var idx = (_writeIndex - _heightDelaySamples) & _delayMask;
                _writeIndex = (_writeIndex + 1) & _delayMask;

                var hL = _heightHp.Process(_ambientDelayL[idx], 0) * fade;
                var hR = _heightHp.Process(_ambientDelayR[idx], 1) * fade;

                frame[0] = hL;
                if (count >= 2)
                {
                    frame[1] = hR;
                }
                for (var ch = 2; ch < count; ch++)
                {
                    frame[ch] = 0.5f * (hL + hR);
                }
                break;
            }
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
