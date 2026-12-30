namespace SoundShare.Engine.Spatial;

public enum SpatialMode
{
    Off,
    StereoRoom,
    Virtual51,
    Virtual71,
    Virtual714
}

public enum SpeakerRole
{
    FrontLeft,
    FrontRight,
    Center,
    SideLeft,
    SideRight,
    RearLeft,
    RearRight,
    FrontHeightLeft,
    FrontHeightRight,
    RearHeightLeft,
    RearHeightRight
}

/// <summary>
/// Spherical speaker placement relative to the listener.
/// Azimuth: 0° = front, negative = left, positive = right (-180..+180).
/// Elevation: 0° = ear level, positive = above listener (-45..+90).
/// </summary>
public readonly record struct SpeakerPosition(
    SpeakerRole Role,
    string Label,
    float AzimuthDeg,
    float ElevationDeg);

public sealed record SpatialSettings(
    bool Enabled,
    SpatialMode Mode,
    float RoomSize)
{
    public const float MinRoomSize = 0f;
    public const float MaxRoomSize = 1f;

    public static SpatialSettings Default { get; } = new(false, SpatialMode.Virtual714, 0.35f);

    public bool IsTransparent => !Enabled || Mode == SpatialMode.Off;

    public SpatialSettings Clamped() => this with
    {
        Mode = Enum.IsDefined(Mode) ? Mode : SpatialMode.Off,
        RoomSize = float.IsFinite(RoomSize) ? Math.Clamp(RoomSize, MinRoomSize, MaxRoomSize) : 0.35f
    };
}

public static class VirtualSpeakerLayouts
{
    public static readonly SpeakerPosition FrontLeft = new(SpeakerRole.FrontLeft, "FL", -30f, 0f);
    public static readonly SpeakerPosition FrontRight = new(SpeakerRole.FrontRight, "FR", 30f, 0f);
    public static readonly SpeakerPosition Center = new(SpeakerRole.Center, "C", 0f, 0f);
    public static readonly SpeakerPosition SideLeft = new(SpeakerRole.SideLeft, "SL", -95f, 0f);
    public static readonly SpeakerPosition SideRight = new(SpeakerRole.SideRight, "SR", 95f, 0f);
    public static readonly SpeakerPosition RearLeft = new(SpeakerRole.RearLeft, "RL", -140f, 0f);
    public static readonly SpeakerPosition RearRight = new(SpeakerRole.RearRight, "RR", 140f, 0f);
    public static readonly SpeakerPosition FrontHeightLeft = new(SpeakerRole.FrontHeightLeft, "FHL", -35f, 42f);
    public static readonly SpeakerPosition FrontHeightRight = new(SpeakerRole.FrontHeightRight, "FHR", 35f, 42f);
    public static readonly SpeakerPosition RearHeightLeft = new(SpeakerRole.RearHeightLeft, "RHL", -135f, 42f);
    public static readonly SpeakerPosition RearHeightRight = new(SpeakerRole.RearHeightRight, "RHR", 135f, 42f);

    public static IReadOnlyList<SpeakerPosition> ForMode(SpatialMode mode) => mode switch
    {
        SpatialMode.StereoRoom => new[] { FrontLeft, FrontRight },
        SpatialMode.Virtual51 => new[]
        {
            FrontLeft, FrontRight, Center,
            new SpeakerPosition(SpeakerRole.SideLeft, "SL", -110f, 0f),
            new SpeakerPosition(SpeakerRole.SideRight, "SR", 110f, 0f)
        },
        SpatialMode.Virtual71 => new[]
        {
            FrontLeft, FrontRight, Center, SideLeft, SideRight, RearLeft, RearRight
        },
        SpatialMode.Virtual714 => new[]
        {
            FrontLeft, FrontRight, Center, SideLeft, SideRight, RearLeft, RearRight,
            FrontHeightLeft, FrontHeightRight, RearHeightLeft, RearHeightRight
        },
        _ => Array.Empty<SpeakerPosition>()
    };
}
