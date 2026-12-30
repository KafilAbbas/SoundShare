namespace SoundShare.Engine.Spatial;

/// <summary>
/// Per-output physical or virtual spatial role assigned to each SoundShare device.
/// Allows mixing discrete room speakers (Front, Center, Surround, Height, Sub)
/// alongside full-mirror speakers and dedicated Binaural 3D headphones.
/// </summary>
public enum OutputRole
{
    Mirror,
    BinauralHeadphones,
    Front,
    Center,
    Surround,
    Height,
    Sub
}

public static class OutputRoleInfo
{
    public static IReadOnlyList<OutputRole> All { get; } =
    [
        OutputRole.Mirror,
        OutputRole.BinauralHeadphones,
        OutputRole.Front,
        OutputRole.Center,
        OutputRole.Surround,
        OutputRole.Height,
        OutputRole.Sub
    ];

    public static string DisplayName(OutputRole role) => role switch
    {
        OutputRole.Mirror => "Full mirror",
        OutputRole.BinauralHeadphones => "Binaural 3D",
        OutputRole.Front => "Front L/R",
        OutputRole.Center => "Center (dialogue)",
        OutputRole.Surround => "Surround / rear",
        OutputRole.Height => "Height / overhead",
        OutputRole.Sub => "Subwoofer (bass)",
        _ => "Full mirror"
    };

    public static OutputRole ParseOrDefault(string? value) =>
        Enum.TryParse<OutputRole>(value, ignoreCase: true, out var role) && Enum.IsDefined(role)
            ? role
            : OutputRole.Mirror;
}
