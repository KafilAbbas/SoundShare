using SoundShare.Engine.Dsp;

namespace SoundShare.Engine.Spatial;

/// <summary>
/// Structural binaural HRTF filter for one virtual speaker position based on the
/// Woodworth/Brown-Duda spherical head model:
/// - Interaural Time Difference (ITD) via fractional delay lines per ear
/// - Frequency-dependent head-shadowing ILD filter per ear
/// - Elevation-dependent pinna notch &amp; presence cue for overhead/height perception
/// - Subtle front/back HF cue to separate front stage from rear surrounds
/// </summary>
public sealed class HrtfEarFilter
{
    private const double HeadRadiusMeters = 0.0875;
    private const double SpeedOfSoundMps = 343.0;
    private const float DenormalThreshold = 1e-20f;

    private readonly float[] _delayLeft;
    private readonly float[] _delayRight;
    private readonly int _delayMask;
    private readonly float _itdSamplesLeft;
    private readonly float _itdSamplesRight;
    private readonly float _shadowAlphaLeft;
    private readonly float _shadowAlphaRight;
    private readonly float _earGainLeft;
    private readonly float _earGainRight;
    private readonly BiquadFilter _pinnaNotch;
    private readonly BiquadFilter _pinnaRidge;
    private readonly BiquadFilter _backCue;
    private readonly bool _hasBackCue;

    private int _writeIndex;
    private float _shadowStateLeft;
    private float _shadowStateRight;

    public HrtfEarFilter(SpeakerPosition position, int sampleRate)
    {
        var rate = Math.Max(8000, sampleRate);
        Position = position;

        var bufferLen = NextPowerOfTwo((int)Math.Ceiling(rate * 0.002) + 8);
        _delayMask = bufferLen - 1;
        _delayLeft = new float[bufferLen];
        _delayRight = new float[bufferLen];

        // Compute Woodworth ITD (seconds) for the given azimuth/elevation.
        var azRad = position.AzimuthDeg * (Math.PI / 180.0);
        var elRad = position.ElevationDeg * (Math.PI / 180.0);
        var lateral = Math.Sin(azRad) * Math.Cos(elRad); // -1 (left) .. +1 (right)
        var absTheta = Math.Asin(Math.Clamp(Math.Abs(lateral), 0.0, 1.0));
        var itdSeconds = (HeadRadiusMeters / SpeedOfSoundMps) * (absTheta + Math.Sin(absTheta));
        var itdSamples = (float)(itdSeconds * rate);

        if (lateral >= 0.0)
        {
            // Source on listener's right: right ear receives first, left ear delayed.
            _itdSamplesLeft = itdSamples;
            _itdSamplesRight = 0f;
        }
        else
        {
            _itdSamplesLeft = 0f;
            _itdSamplesRight = itdSamples;
        }

        // Brown-Duda head-shadowing: far ear receives a stronger low-pass roll-off.
        var shadowLeft = Math.Clamp(0.5 - 0.5 * lateral, 0.0, 1.0);
        var shadowRight = Math.Clamp(0.5 + 0.5 * lateral, 0.0, 1.0);

        // Cutoff drops smoothly from ~18 kHz (near ear) down to ~1.8 kHz (far ear).
        var fcLeft = 1800.0 + 16200.0 * shadowLeft * shadowLeft;
        var fcRight = 1800.0 + 16200.0 * shadowRight * shadowRight;
        _shadowAlphaLeft = (float)Math.Clamp(1.0 - Math.Exp(-2.0 * Math.PI * fcLeft / rate), 0.05, 1.0);
        _shadowAlphaRight = (float)Math.Clamp(1.0 - Math.Exp(-2.0 * Math.PI * fcRight / rate), 0.05, 1.0);

        // Gentle broadband ILD gain weighting (~6 dB max interaural difference).
        _earGainLeft = (float)(0.58 + 0.42 * shadowLeft);
        _earGainRight = (float)(0.58 + 0.42 * shadowRight);

        // Elevation pinna cues: notch moves higher with elevation, overhead adds subtle 4.5 kHz air.
        _pinnaNotch = new BiquadFilter(1);
        _pinnaRidge = new BiquadFilter(1);
        var normEl = Math.Clamp(position.ElevationDeg / 90.0, -0.5, 1.0);
        var notchHz = 6800.0 + 3400.0 * normEl;
        var notchGainDb = position.ElevationDeg > 10f ? -7.5 : -2.5;
        _pinnaNotch.Configure(BiquadKind.Peaking, rate, notchHz, 3.0, notchGainDb);

        if (position.ElevationDeg > 10f)
        {
            _pinnaRidge.Configure(BiquadKind.Peaking, rate, 4600.0, 1.6, 3.0 * normEl);
        }
        else
        {
            _pinnaRidge.Configure(BiquadKind.Bypass, rate, 4600.0, 1.6);
        }

        // Front/back cue: speakers behind the listener are slightly darker above 6.5 kHz.
        _backCue = new BiquadFilter(1);
        var absAz = Math.Abs(position.AzimuthDeg);
        if (absAz > 90f)
        {
            var rearAmount = (absAz - 90f) / 90f; // 0..1
            _backCue.Configure(BiquadKind.HighShelf, rate, 6200.0, 0.75, -3.5 * rearAmount);
            _hasBackCue = true;
        }
        else
        {
            _backCue.Configure(BiquadKind.Bypass, rate, 6200.0, 0.75);
            _hasBackCue = false;
        }
    }

    public SpeakerPosition Position { get; }

    public void Reset()
    {
        Array.Clear(_delayLeft, 0, _delayLeft.Length);
        Array.Clear(_delayRight, 0, _delayRight.Length);
        _writeIndex = 0;
        _shadowStateLeft = 0f;
        _shadowStateRight = 0f;
        _pinnaNotch.Reset();
        _pinnaRidge.Reset();
        _backCue.Reset();
    }

    public void Process(float input, out float outLeft, out float outRight)
    {
        if (!float.IsFinite(input))
        {
            input = 0f;
        }

        // Apply elevation & front/back spectral shaping before splitting to ears.
        var shaped = _pinnaNotch.Process(input, 0);
        shaped = _pinnaRidge.Process(shaped, 0);
        if (_hasBackCue)
        {
            shaped = _backCue.Process(shaped, 0);
        }

        _delayLeft[_writeIndex] = shaped;
        _delayRight[_writeIndex] = shaped;

        var rawLeft = ReadFractional(_delayLeft, _itdSamplesLeft);
        var rawRight = ReadFractional(_delayRight, _itdSamplesRight);

        _writeIndex = (_writeIndex + 1) & _delayMask;

        _shadowStateLeft += _shadowAlphaLeft * (rawLeft - _shadowStateLeft);
        _shadowStateRight += _shadowAlphaRight * (rawRight - _shadowStateRight);

        if (MathF.Abs(_shadowStateLeft) < DenormalThreshold) _shadowStateLeft = 0f;
        if (MathF.Abs(_shadowStateRight) < DenormalThreshold) _shadowStateRight = 0f;

        outLeft = _shadowStateLeft * _earGainLeft;
        outRight = _shadowStateRight * _earGainRight;
    }

    internal static double ComputeWoodworthItdSeconds(double azimuthDeg, double elevationDeg = 0.0)
    {
        var azRad = azimuthDeg * (Math.PI / 180.0);
        var elRad = elevationDeg * (Math.PI / 180.0);
        var lateral = Math.Sin(azRad) * Math.Cos(elRad);
        var absTheta = Math.Asin(Math.Clamp(Math.Abs(lateral), 0.0, 1.0));
        return (HeadRadiusMeters / SpeedOfSoundMps) * (absTheta + Math.Sin(absTheta));
    }

    private float ReadFractional(float[] buffer, float delaySamples)
    {
        var intDelay = (int)delaySamples;
        var frac = delaySamples - intDelay;
        var idx0 = (_writeIndex - intDelay) & _delayMask;
        var idx1 = (idx0 - 1) & _delayMask;
        var s0 = buffer[idx0];
        var s1 = buffer[idx1];
        return s0 + frac * (s1 - s0);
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
