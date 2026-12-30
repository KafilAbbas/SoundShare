namespace SoundShare.Engine.Spatial;

/// <summary>
/// Routes true multi-channel WAVEFORMATEXTENSIBLE bed audio (5.1, 7.1, 7.1.2)
/// into discrete stereo/mono feeds per OutputRole so physical speakers receive
/// real discrete Center, LFE, Surround, and Height channels instead of stereo upmix.
/// Standard channel order: 0=FL, 1=FR, 2=FC, 3=LFE, 4=BL, 5=BR, 6=SL, 7=SR, 8=TFL, 9=TFR.
/// </summary>
public static class BedRouter
{
    private const float CenterDownmix = 0.70710678f;
    private const float SurroundDownmix = 0.70710678f;
    private const float BackDownmix = 0.5f;
    private const float HeightDownmix = 0.5f;
    private const float DownmixNorm51 = 0.58f;
    private const float DownmixNorm71 = 0.50f;

    public static bool IsMultiChannelBed(int sourceChannels) => sourceChannels >= 6;

    /// <summary>
    /// Extracts a 1- or 2-channel feed for <paramref name="role"/> from an interleaved multi-channel bed frame.
    /// Returns true if a discrete multi-channel mapping was applied (so downstream stereo upmix should be skipped).
    /// </summary>
    public static bool RouteFrame(
        ReadOnlySpan<float> sourceFrame,
        int sourceChannels,
        OutputRole role,
        Span<float> destFrame)
    {
        if (sourceChannels < 6 || sourceFrame.Length < sourceChannels || destFrame.IsEmpty)
        {
            return false;
        }

        var fl = Safe(sourceFrame[0]);
        var fr = Safe(sourceFrame[1]);
        var fc = Safe(sourceFrame[2]);
        var lfe = Safe(sourceFrame[3]);
        var bl = Safe(sourceFrame[4]);
        var br = Safe(sourceFrame[5]);
        var sl = sourceChannels >= 8 ? Safe(sourceFrame[6]) : bl;
        var sr = sourceChannels >= 8 ? Safe(sourceFrame[7]) : br;
        var hasBackPair = sourceChannels >= 8;
        var hasHeights = sourceChannels >= 10;
        var tfl = hasHeights ? Safe(sourceFrame[8]) : 0f;
        var tfr = hasHeights ? Safe(sourceFrame[9]) : 0f;

        float outL;
        float outR;

        switch (role)
        {
            case OutputRole.Front:
                outL = fl;
                outR = fr;
                break;

            case OutputRole.Center:
                outL = fc;
                outR = fc;
                break;

            case OutputRole.Sub:
                // Discrete LFE channel (low-pass managed downstream if desired).
                outL = lfe;
                outR = lfe;
                break;

            case OutputRole.Surround:
                if (hasBackPair)
                {
                    outL = (sl + bl) * 0.65f;
                    outR = (sr + br) * 0.65f;
                }
                else
                {
                    outL = sl;
                    outR = sr;
                }
                break;

            case OutputRole.Height:
                if (hasHeights)
                {
                    outL = tfl;
                    outR = tfr;
                }
                else
                {
                    // Fallback: subtle surround ambience when source bed lacks dedicated height channels.
                    outL = sl * 0.5f;
                    outR = sr * 0.5f;
                }
                break;

            default:
            {
                // ITU-R BS.775 stereo downmix for Mirror and BinauralHeadphones.
                var norm = hasBackPair ? DownmixNorm71 : DownmixNorm51;
                outL = (fl + fc * CenterDownmix + sl * SurroundDownmix + (hasBackPair ? bl * BackDownmix : 0f) + tfl * HeightDownmix) * norm;
                outR = (fr + fc * CenterDownmix + sr * SurroundDownmix + (hasBackPair ? br * BackDownmix : 0f) + tfr * HeightDownmix) * norm;
                break;
            }
        }

        if (destFrame.Length == 1)
        {
            destFrame[0] = 0.5f * (outL + outR);
        }
        else
        {
            destFrame[0] = outL;
            destFrame[1] = outR;
            for (var ch = 2; ch < destFrame.Length; ch++)
            {
                destFrame[ch] = 0f;
            }
        }

        return true;
    }

    private static float Safe(float value) => float.IsFinite(value) ? value : 0f;
}
