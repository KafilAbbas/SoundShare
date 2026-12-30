namespace SoundShare.Engine.Dsp;

public enum BiquadKind
{
    Bypass,
    LowShelf,
    Peaking,
    HighShelf,
    LowPass,
    HighPass
}

/// <summary>
/// Multi-channel RBJ Audio EQ Cookbook biquad using Transposed Direct Form II
/// for improved float32 precision in low-frequency shelving filters.
/// </summary>
public sealed class BiquadFilter
{
    private const float DenormalThreshold = 1e-20f;

    private readonly float[] _z1;
    private readonly float[] _z2;
    private readonly int _channels;

    private float _b0 = 1f;
    private float _b1;
    private float _b2;
    private float _a1;
    private float _a2;
    private bool _bypass = true;

    public BiquadFilter(int channels)
    {
        if (channels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channels));
        }

        _channels = channels;
        _z1 = new float[channels];
        _z2 = new float[channels];
    }

    public bool IsBypassed => _bypass;

    public void Reset()
    {
        Array.Clear(_z1, 0, _z1.Length);
        Array.Clear(_z2, 0, _z2.Length);
    }

    public void Configure(BiquadKind kind, double sampleRate, double frequencyHz, double qOrSlope, double gainDb = 0.0)
    {
        if (kind == BiquadKind.Bypass || sampleRate <= 0.0 || frequencyHz <= 0.0)
        {
            SetBypass();
            return;
        }

        if (kind is BiquadKind.LowShelf or BiquadKind.Peaking or BiquadKind.HighShelf && Math.Abs(gainDb) < 0.01)
        {
            SetBypass();
            return;
        }

        var clampedFreq = Math.Clamp(frequencyHz, 10.0, sampleRate * 0.49);
        var q = Math.Max(0.1, qOrSlope);
        var w0 = 2.0 * Math.PI * clampedFreq / sampleRate;
        var cosW0 = Math.Cos(w0);
        var sinW0 = Math.Sin(w0);

        double b0, b1, b2, a0, a1, a2;

        switch (kind)
        {
            case BiquadKind.LowShelf:
            {
                var a = Math.Pow(10.0, gainDb / 40.0);
                var sqrtA = Math.Sqrt(a);
                var slopeTerm = Math.Max(0.0, (a + 1.0 / a) * (1.0 / q - 1.0) + 2.0);
                var alpha = sinW0 * 0.5 * Math.Sqrt(slopeTerm);
                var twoSqrtAAlpha = 2.0 * sqrtA * alpha;

                b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
                b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
                b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
                a0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
                a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
                a2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;
                break;
            }
            case BiquadKind.HighShelf:
            {
                var a = Math.Pow(10.0, gainDb / 40.0);
                var sqrtA = Math.Sqrt(a);
                var slopeTerm = Math.Max(0.0, (a + 1.0 / a) * (1.0 / q - 1.0) + 2.0);
                var alpha = sinW0 * 0.5 * Math.Sqrt(slopeTerm);
                var twoSqrtAAlpha = 2.0 * sqrtA * alpha;

                b0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha);
                b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0);
                b2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha);
                a0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha;
                a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0);
                a2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha;
                break;
            }
            case BiquadKind.Peaking:
            {
                var a = Math.Pow(10.0, gainDb / 40.0);
                var alpha = sinW0 / (2.0 * q);

                b0 = 1.0 + alpha * a;
                b1 = -2.0 * cosW0;
                b2 = 1.0 - alpha * a;
                a0 = 1.0 + alpha / a;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha / a;
                break;
            }
            case BiquadKind.LowPass:
            {
                var alpha = sinW0 / (2.0 * q);
                b0 = (1.0 - cosW0) * 0.5;
                b1 = 1.0 - cosW0;
                b2 = (1.0 - cosW0) * 0.5;
                a0 = 1.0 + alpha;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha;
                break;
            }
            case BiquadKind.HighPass:
            {
                var alpha = sinW0 / (2.0 * q);
                b0 = (1.0 + cosW0) * 0.5;
                b1 = -(1.0 + cosW0);
                b2 = (1.0 + cosW0) * 0.5;
                a0 = 1.0 + alpha;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha;
                break;
            }
            default:
                SetBypass();
                return;
        }

        if (Math.Abs(a0) < 1e-12)
        {
            SetBypass();
            return;
        }

        var invA0 = 1.0 / a0;
        _b0 = (float)(b0 * invA0);
        _b1 = (float)(b1 * invA0);
        _b2 = (float)(b2 * invA0);
        _a1 = (float)(a1 * invA0);
        _a2 = (float)(a2 * invA0);
        _bypass = false;
    }

    public float Process(float input, int channel)
    {
        if (_bypass || (uint)channel >= (uint)_channels)
        {
            return input;
        }

        if (!float.IsFinite(input))
        {
            _z1[channel] = 0f;
            _z2[channel] = 0f;
            return 0f;
        }

        var output = _b0 * input + _z1[channel];
        var nextZ1 = _b1 * input - _a1 * output + _z2[channel];
        var nextZ2 = _b2 * input - _a2 * output;

        if (!float.IsFinite(output) || !float.IsFinite(nextZ1) || !float.IsFinite(nextZ2))
        {
            _z1[channel] = 0f;
            _z2[channel] = 0f;
            return 0f;
        }

        _z1[channel] = MathF.Abs(nextZ1) < DenormalThreshold ? 0f : nextZ1;
        _z2[channel] = MathF.Abs(nextZ2) < DenormalThreshold ? 0f : nextZ2;
        return output;
    }

    private void SetBypass()
    {
        _b0 = 1f;
        _b1 = 0f;
        _b2 = 0f;
        _a1 = 0f;
        _a2 = 0f;
        _bypass = true;
        Reset();
    }
}
