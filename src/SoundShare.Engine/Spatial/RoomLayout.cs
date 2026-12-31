namespace SoundShare.Engine.Spatial;

/// <summary>
/// Named 3D room placement zones around the listener (top-down X/Y + elevation Z).
/// X: -1 (left) .. +1 (right)
/// Y: -1 (rear) .. +1 (front)
/// Z: -1 (floor/sub) .. 0 (ear level) .. +1 (overhead/height)
/// </summary>
public enum RoomZone
{
    FullMirror,
    FrontLeft,
    FrontRight,
    Center,
    SideLeft,
    SideRight,
    RearLeft,
    RearRight,
    HeightLeft,
    HeightRight,
    Sub
}

public readonly record struct RoomCoordinate(float X, float Y, float Z)
{
    public RoomCoordinate Clamped() => new(
        float.IsFinite(X) ? Math.Clamp(X, -1f, 1f) : 0f,
        float.IsFinite(Y) ? Math.Clamp(Y, -1f, 1f) : 0f,
        float.IsFinite(Z) ? Math.Clamp(Z, -1f, 1f) : 0f);

    public float AzimuthDeg => MathF.Atan2(X, Y) * (180f / MathF.PI);

    public float ElevationDeg => MathF.Asin(Math.Clamp(Z, -1f, 1f)) * (180f / MathF.PI);
}

public readonly record struct RoomNodeMeasurement(string Key, double LatencyMs);

public static class RoomPlacementHelper
{
    public const int MaxSyncDelayMs = 500;

    public static (RoomCoordinate Position, OutputRole Role) Preset(RoomZone zone) => zone switch
    {
        RoomZone.FrontLeft => (new RoomCoordinate(-0.78f, 0.78f, 0f), OutputRole.Front),
        RoomZone.FrontRight => (new RoomCoordinate(0.78f, 0.78f, 0f), OutputRole.Front),
        RoomZone.Center => (new RoomCoordinate(0f, 0.90f, 0f), OutputRole.Center),
        RoomZone.SideLeft => (new RoomCoordinate(-0.92f, 0f, 0f), OutputRole.Surround),
        RoomZone.SideRight => (new RoomCoordinate(0.92f, 0f, 0f), OutputRole.Surround),
        RoomZone.RearLeft => (new RoomCoordinate(-0.78f, -0.78f, 0f), OutputRole.Surround),
        RoomZone.RearRight => (new RoomCoordinate(0.78f, -0.78f, 0f), OutputRole.Surround),
        RoomZone.HeightLeft => (new RoomCoordinate(-0.55f, 0.30f, 0.85f), OutputRole.Height),
        RoomZone.HeightRight => (new RoomCoordinate(0.55f, 0.30f, 0.85f), OutputRole.Height),
        RoomZone.Sub => (new RoomCoordinate(0f, 0.45f, -0.85f), OutputRole.Sub),
        _ => (new RoomCoordinate(0f, 0f, 0f), OutputRole.Mirror)
    };

    public static string ZoneLabel(RoomZone zone) => zone switch
    {
        RoomZone.FrontLeft => "Front L",
        RoomZone.FrontRight => "Front R",
        RoomZone.Center => "Center",
        RoomZone.SideLeft => "Side L",
        RoomZone.SideRight => "Side R",
        RoomZone.RearLeft => "Rear L",
        RoomZone.RearRight => "Rear R",
        RoomZone.HeightLeft => "Top L",
        RoomZone.HeightRight => "Top R",
        RoomZone.Sub => "Bottom/Sub",
        _ => "Mirror"
    };

    /// <summary>
    /// Infers the best spatial <see cref="OutputRole"/> for any dragged 3D coordinate.
    /// </summary>
    public static OutputRole InferRole(RoomCoordinate coordinate)
    {
        var c = coordinate.Clamped();
        if (c.Z >= 0.45f)
        {
            return OutputRole.Height;
        }
        if (c.Z <= -0.45f)
        {
            return OutputRole.Sub;
        }

        var dist = MathF.Sqrt(c.X * c.X + c.Y * c.Y);
        if (dist < 0.22f)
        {
            return OutputRole.Mirror;
        }

        if (c.Y >= 0.35f && MathF.Abs(c.X) <= 0.28f)
        {
            return OutputRole.Center;
        }

        if (c.Y >= 0.20f)
        {
            return OutputRole.Front;
        }

        return OutputRole.Surround;
    }

    /// <summary>
    /// Computes angle-aware stereo channel gains so devices placed on the left/right/rear/top
    /// of a room reproduce their corresponding perspective of a stereo or 3D mix.
    /// </summary>
    public static void ComputeSpatialGains(
        OutputRole role,
        RoomCoordinate coordinate,
        out float leftGain,
        out float rightGain)
    {
        if (role is OutputRole.Mirror or OutputRole.BinauralHeadphones)
        {
            leftGain = 1f;
            rightGain = 1f;
            return;
        }

        if (role is OutputRole.Center or OutputRole.Sub)
        {
            leftGain = 0.70710678f;
            rightGain = 0.70710678f;
            return;
        }

        var c = coordinate.Clamped();
        var absX = MathF.Abs(c.X);
        if (absX < 0.12f)
        {
            leftGain = 1f;
            rightGain = 1f;
            return;
        }

        // Smooth equal-power-ish tilt toward the physical side while retaining slight bleed
        // so single corner speakers still sound full and natural rather than hollow.
        var pan = c.X; // -1 (left) .. +1 (right)
        var bleed = Math.Clamp(0.28f + (1f - absX) * 0.6f, 0.22f, 0.90f);
        if (pan < 0f)
        {
            leftGain = 1f;
            rightGain = bleed;
        }
        else
        {
            leftGain = bleed;
            rightGain = 1f;
        }
    }

    /// <summary>
    /// Computes compensating delays so every faster device waits for the slowest measured device.
    /// </summary>
    public static Dictionary<string, int> ComputeSyncDelays(IReadOnlyList<RoomNodeMeasurement> measurements)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (measurements.Count == 0)
        {
            return result;
        }

        var slowest = measurements.Max(m => m.LatencyMs);
        foreach (var item in measurements)
        {
            var raw = Math.Round(slowest - item.LatencyMs);
            result[item.Key] = Math.Clamp((int)raw, 0, MaxSyncDelayMs);
        }

        return result;
    }

    /// <summary>
    /// Applies angle-aware gain routing (for stereo) or discrete bed extraction (for 5.1/7.1+)
    /// into a 2-channel destination buffer.
    /// </summary>
    public static void RouteClientChunk(
        ReadOnlySpan<float> source,
        int sourceChannels,
        OutputRole role,
        RoomCoordinate coordinate,
        Span<float> destStereo,
        RoleMatrixProcessor? roleProcessor)
    {
        var totalFrames = Math.Min(source.Length / Math.Max(1, sourceChannels), destStereo.Length / 2);
        if (totalFrames <= 0)
        {
            return;
        }

        var isBed = BedRouter.IsMultiChannelBed(sourceChannels);
        ComputeSpatialGains(role, coordinate, out var gainL, out var gainR);
        var applyRoleDsp = !isBed && role is OutputRole.Center or OutputRole.Sub or OutputRole.Surround or OutputRole.Height;
        var activeRole = roleProcessor is not null ? roleProcessor.SyncBlock() : role;

        for (var f = 0; f < totalFrames; f++)
        {
            var srcOff = f * sourceChannels;
            var dstOff = f * 2;
            var dstFrame = destStereo.Slice(dstOff, 2);

            if (isBed)
            {
                BedRouter.RouteFrame(source.Slice(srcOff, sourceChannels), sourceChannels, role, dstFrame);
                dstFrame[0] = Math.Clamp(dstFrame[0] * gainL, -1f, 1f);
                dstFrame[1] = Math.Clamp(dstFrame[1] * gainR, -1f, 1f);
            }
            else
            {
                var l = source[srcOff];
                var r = sourceChannels >= 2 ? source[srcOff + 1] : l;
                if (!float.IsFinite(l)) l = 0f;
                if (!float.IsFinite(r)) r = 0f;
                dstFrame[0] = l;
                dstFrame[1] = r;

                if (applyRoleDsp && roleProcessor is not null)
                {
                    roleProcessor.ProcessFrame(dstFrame, activeRole);
                }

                if (role == OutputRole.Front)
                {
                    var monoAngle = (dstFrame[0] * gainL + dstFrame[1] * gainR) / Math.Max(1f, gainL + gainR);
                    var blend = MathF.Abs(coordinate.Clamped().X);
                    dstFrame[0] = Math.Clamp(dstFrame[0] * (1f - blend) + monoAngle * blend * 1.15f, -1f, 1f);
                    dstFrame[1] = Math.Clamp(dstFrame[1] * (1f - blend) + monoAngle * blend * 1.15f, -1f, 1f);
                }
                else if (role is OutputRole.Surround or OutputRole.Height)
                {
                    // Avoid L/R phase cancellation from decorrelated (+side / -side) ambient output.
                    var x = coordinate.Clamped().X;
                    if (x < -0.35f)
                    {
                        var mono = Math.Clamp(dstFrame[0], -1f, 1f);
                        dstFrame[0] = mono;
                        dstFrame[1] = mono;
                    }
                    else if (x > 0.35f)
                    {
                        var mono = Math.Clamp(dstFrame[1], -1f, 1f);
                        dstFrame[0] = mono;
                        dstFrame[1] = mono;
                    }
                }
            }
        }
    }
}
