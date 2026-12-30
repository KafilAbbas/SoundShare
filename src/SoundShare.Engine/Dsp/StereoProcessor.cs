namespace SoundShare.Engine.Dsp;

/// <summary>
/// Mono-compatible Mid/Side stereo width processor.
/// width = 0 collapses to mono, 1 is transparent, &gt;1 widens the ambient side image
/// while preserving the center (mid) channel untouched.
/// </summary>
public static class StereoProcessor
{
    public static void ProcessFrame(Span<float> frame, float width)
    {
        if (frame.Length < 2 || MathF.Abs(width - 1f) < 0.005f)
        {
            return;
        }

        var left = frame[0];
        var right = frame[1];
        if (!float.IsFinite(left) || !float.IsFinite(right))
        {
            frame[0] = 0f;
            frame[1] = 0f;
            return;
        }

        var mid = 0.5f * (left + right);
        var side = 0.5f * (left - right) * width;

        frame[0] = mid + side;
        frame[1] = mid - side;
    }
}
