namespace SoundShare.Engine.Spatial;

/// <summary>
/// Spherical coordinates derived from normalized ADM X/Y/Z object position.
/// Azimuth: 0° = front, +90° = right, -90° = left, ±180° = back.
/// Elevation: 0° = ear level, +90° = directly overhead, -90° = directly below.
/// </summary>
public readonly record struct SphericalCoords(
    float AzimuthDeg,
    float ElevationDeg,
    float Distance);

/// <summary>
/// Immutable 3D audio object state using normalized ITU-R BS.2076 ADM coordinates:
/// X: -1 (left) .. +1 (right)
/// Y: -1 (back) .. +1 (front)
/// Z: -1 (floor) .. +1 (overhead/ceiling)
/// </summary>
public sealed record SpatialObjectState(
    string Id,
    string Name,
    float X,
    float Y,
    float Z,
    float Gain = 1.0f,
    float Size = 0.0f,
    bool Muted = false)
{
    public const int MaxObjects = 128;

    public SpatialObjectState Clamped() => this with
    {
        Id = string.IsNullOrWhiteSpace(Id) ? "obj-1" : Id.Trim(),
        Name = string.IsNullOrWhiteSpace(Name) ? "Object" : Name.Trim(),
        X = ClampFinite(X, -1f, 1f, 0f),
        Y = ClampFinite(Y, -1f, 1f, 1f),
        Z = ClampFinite(Z, -1f, 1f, 0f),
        Gain = ClampFinite(Gain, 0f, 1.5f, 1f),
        Size = ClampFinite(Size, 0f, 1f, 0f)
    };

    public SphericalCoords ToSpherical()
    {
        var x = ClampFinite(X, -1f, 1f, 0f);
        var y = ClampFinite(Y, -1f, 1f, 0f);
        var z = ClampFinite(Z, -1f, 1f, 0f);

        var horiz = MathF.Sqrt(x * x + y * y);
        var dist = MathF.Sqrt(x * x + y * y + z * z);

        var azimuthDeg = horiz > 1e-5f
            ? MathF.Atan2(x, y) * (180f / MathF.PI)
            : 0f;
        var elevationDeg = MathF.Atan2(z, horiz) * (180f / MathF.PI);

        return new SphericalCoords(azimuthDeg, elevationDeg, dist);
    }

    private static float ClampFinite(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
