namespace SoundShare.Engine.Dsp;

public enum AudioProfile
{
    Flat,
    Music,
    Movie,
    Game,
    VoiceNight,
    Custom
}

public sealed record DspSettings(
    bool Enabled,
    AudioProfile Profile,
    float BassDb,
    float DialogueDb,
    float TrebleDb,
    float StereoWidth,
    bool NightMode)
{
    public const float MinToneDb = -12f;
    public const float MaxToneDb = 12f;
    public const float MinDialogueDb = -6f;
    public const float MaxDialogueDb = 12f;
    public const float MinStereoWidth = 0f;
    public const float MaxStereoWidth = 2f;

    public static DspSettings Default { get; } = ForProfile(AudioProfile.Flat);

    public bool IsTransparent =>
        !Enabled ||
        (MathF.Abs(BassDb) < 0.01f &&
         MathF.Abs(DialogueDb) < 0.01f &&
         MathF.Abs(TrebleDb) < 0.01f &&
         MathF.Abs(StereoWidth - 1f) < 0.005f &&
         !NightMode);

    public DspSettings Clamped() => this with
    {
        BassDb = ClampFinite(BassDb, MinToneDb, MaxToneDb, 0f),
        DialogueDb = ClampFinite(DialogueDb, MinDialogueDb, MaxDialogueDb, 0f),
        TrebleDb = ClampFinite(TrebleDb, MinToneDb, MaxToneDb, 0f),
        StereoWidth = ClampFinite(StereoWidth, MinStereoWidth, MaxStereoWidth, 1f)
    };

    public static DspSettings ForProfile(AudioProfile profile, bool enabled = true) => profile switch
    {
        AudioProfile.Music => new DspSettings(enabled, AudioProfile.Music, 3.5f, 1.0f, 2.5f, 1.20f, false),
        AudioProfile.Movie => new DspSettings(enabled, AudioProfile.Movie, 4.0f, 3.5f, 1.5f, 1.35f, true),
        AudioProfile.Game => new DspSettings(enabled, AudioProfile.Game, 2.0f, 3.0f, 4.0f, 1.45f, false),
        AudioProfile.VoiceNight => new DspSettings(enabled, AudioProfile.VoiceNight, -3.0f, 5.0f, -1.0f, 0.90f, true),
        AudioProfile.Custom => new DspSettings(enabled, AudioProfile.Custom, 0f, 0f, 0f, 1.0f, false),
        _ => new DspSettings(enabled, AudioProfile.Flat, 0f, 0f, 0f, 1.0f, false)
    };

    private static float ClampFinite(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
