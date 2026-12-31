namespace SoundShare.Engine.Spatial;

/// <summary>
/// Feed-forward early-reflection network for headphone externalization.
/// Simulates a small listening room using 6 damped, cross-ear taps (5-31 ms)
/// with zero feedback so output is unconditionally stable and free of metallic ringing.
/// </summary>
public sealed class RoomReflections
{
    private const float DenormalThreshold = 1e-20f;
    private const float MaxWetMix = 0.60f;

    private readonly float[] _bufferLeft;
    private readonly float[] _bufferRight;
    private readonly int _mask;
    private readonly int[] _tapDelays;
    private readonly float[] _tapGains;
    private readonly bool[] _tapCross;
    private readonly float _dampAlpha;

    private int _writeIndex;
    private float _dampLeft;
    private float _dampRight;

    public RoomReflections(int sampleRate)
    {
        var rate = Math.Max(8000, sampleRate);
        var size = NextPowerOfTwo((int)Math.Ceiling(rate * 0.045) + 16);
        _mask = size - 1;
        _bufferLeft = new float[size];
        _bufferRight = new float[size];

        // Prime-ish tap times (ms) for smooth diffuse early reflections.
        double[] tapMs = [6.3, 11.1, 15.7, 20.9, 25.3, 31.7];
        _tapGains = [0.28f, 0.22f, 0.18f, 0.14f, 0.11f, 0.08f];
        _tapCross = [true, false, true, false, true, false];
        _tapDelays = new int[tapMs.Length];

        for (var i = 0; i < tapMs.Length; i++)
        {
            _tapDelays[i] = Math.Clamp((int)Math.Round(tapMs[i] * rate / 1000.0), 1, size - 2);
        }

        // Gentle ~3.8 kHz air-absorption low-pass on reflections.
        _dampAlpha = (float)Math.Clamp(1.0 - Math.Exp(-2.0 * Math.PI * 3800.0 / rate), 0.05, 1.0);
    }

    public void Reset()
    {
        Array.Clear(_bufferLeft, 0, _bufferLeft.Length);
        Array.Clear(_bufferRight, 0, _bufferRight.Length);
        _writeIndex = 0;
        _dampLeft = 0f;
        _dampRight = 0f;
    }

    public void Process(float inLeft, float inRight, float roomSize, out float outLeft, out float outRight)
    {
        if (roomSize <= 0.005f)
        {
            outLeft = inLeft;
            outRight = inRight;
            return;
        }

        if (!float.IsFinite(inLeft)) inLeft = 0f;
        if (!float.IsFinite(inRight)) inRight = 0f;

        _bufferLeft[_writeIndex] = inLeft;
        _bufferRight[_writeIndex] = inRight;

        var wetLeft = 0f;
        var wetRight = 0f;
        var scale = Math.Clamp(roomSize, 0f, 1f);

        for (var i = 0; i < _tapDelays.Length; i++)
        {
            // Scale delay subtly by room size so small rooms sound tighter and larger rooms airier.
            var delay = Math.Max(1, (int)(_tapDelays[i] * (0.45f + 0.55f * scale)));
            var readIdx = (_writeIndex - delay) & _mask;
            var gain = _tapGains[i];

            if (_tapCross[i])
            {
                wetLeft += _bufferRight[readIdx] * gain;
                wetRight += _bufferLeft[readIdx] * gain;
            }
            else
            {
                wetLeft += _bufferLeft[readIdx] * gain;
                wetRight += _bufferRight[readIdx] * gain;
            }
        }

        _writeIndex = (_writeIndex + 1) & _mask;

        _dampLeft += _dampAlpha * (wetLeft - _dampLeft);
        _dampRight += _dampAlpha * (wetRight - _dampRight);
        if (MathF.Abs(_dampLeft) < DenormalThreshold) _dampLeft = 0f;
        if (MathF.Abs(_dampRight) < DenormalThreshold) _dampRight = 0f;

        var wetMix = MaxWetMix * scale;
        outLeft = inLeft + _dampLeft * wetMix;
        outRight = inRight + _dampRight * wetMix;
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
