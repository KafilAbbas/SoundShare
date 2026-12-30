namespace SoundShare.Engine.Dsp;

/// <summary>
/// Stereo-linked envelope-following compressor with makeup gain for movie/late-night
/// loudness leveling (reduces sudden explosions while lifting quiet dialogue).
/// </summary>
public sealed class DynamicsProcessor
{
    private const float DenormalThreshold = 1e-20f;
    private const float ThresholdLinear = 0.12589254f; // -18 dBFS
    private const float Ratio = 4.0f;
    private const float Slope = 1.0f - 1.0f / Ratio;   // 0.75
    private const float MakeupGain = 1.678804f;        // +4.5 dB

    private readonly float _attackCoeff;
    private readonly float _releaseCoeff;
    private float _envelope;

    public DynamicsProcessor(int sampleRate)
    {
        var rate = Math.Max(8000, sampleRate);
        _attackCoeff = MathF.Exp(-1f / (0.005f * rate));   // 5 ms attack
        _releaseCoeff = MathF.Exp(-1f / (0.160f * rate));  // 160 ms release
    }

    public void Reset() => _envelope = 0f;

    public void ProcessFrame(Span<float> frame)
    {
        var peak = 0f;
        for (var i = 0; i < frame.Length; i++)
        {
            var sample = frame[i];
            if (!float.IsFinite(sample))
            {
                frame[i] = 0f;
                continue;
            }

            var abs = MathF.Abs(sample);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        var coeff = peak > _envelope ? _attackCoeff : _releaseCoeff;
        var env = coeff * _envelope + (1f - coeff) * peak;
        _envelope = env < DenormalThreshold ? 0f : env;

        var gain = MakeupGain;
        if (_envelope > ThresholdLinear)
        {
            var ratioOver = _envelope / ThresholdLinear;
            var reduction = MathF.Pow(ratioOver, -Slope);
            gain *= reduction;
        }

        for (var i = 0; i < frame.Length; i++)
        {
            frame[i] *= gain;
        }
    }
}
