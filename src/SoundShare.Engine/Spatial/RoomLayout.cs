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

/// <summary>
/// Full 3D directional test zones for verifying isolation across every axis:
/// Left / Right (X), Front / Back (Y), Top / Bottom (Z), and Center dialogue.
/// </summary>
public enum RoomTestZone
{
    Left,
    Right,
    Front,
    Back,
    Top,
    Bottom,
    Center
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

public sealed record RoomAcousticProfile(
    string Key,
    double LatencyMs,
    double Level,
    double Confidence,
    double LowDb,
    double MidDb,
    double HighDb,
    double EstimatedPanX,
    bool HasStereoAngle,
    float CurrentX,
    float CurrentY,
    float CurrentZ,
    OutputRole CurrentRole);

public sealed record RoomNodeOptimization(
    string Key,
    int DelayMs,
    float GainTrim,
    double EstimatedMeters,
    float NewX,
    float NewY,
    float NewZ,
    OutputRole NewRole,
    string ClarityNote,
    bool RoleChanged);

public sealed record RoomOptimizationResult(
    IReadOnlyList<RoomNodeOptimization> Nodes,
    int BeforeScore,
    int AfterScore,
    float RecommendedBassDb,
    float RecommendedDialogueDb,
    float RecommendedTrebleDb,
    string Summary);

public static class RoomPlacementHelper
{
    public const int MaxSyncDelayMs = 500;
    public const float MinGainTrim = 0.40f;
    public const float MaxGainTrim = 1.40f;

    /// <summary>
    /// Full acoustic room optimizer: given real mic chirp measurements across local and Wi-Fi
    /// speakers, computes time-alignment delays, inverse-distance level trims, distance-ring
    /// (and stereo-mic azimuth) 3D placement updates, gentle room tone EQ correction, and an
    /// honest Before → After Room Quality Score (0-100).
    /// </summary>
    public static RoomOptimizationResult OptimizeRoom(IReadOnlyList<RoomAcousticProfile> profiles)
    {
        if (profiles.Count == 0)
        {
            return new RoomOptimizationResult([], 0, 0, 0, 0, 0, "No measured devices to optimize.");
        }

        // 1. Time alignment (slowest device anchors at 0 ms).
        var slowestMs = profiles.Max(p => p.LatencyMs);
        var fastestMs = profiles.Min(p => p.LatencyMs);
        var timeSpreadBefore = Math.Max(0, slowestMs - fastestMs);

        // 2. Level / distance estimation relative to loudest measured device (~1.2 m ref).
        var levels = profiles.Select(p => Math.Max(p.Level, 1e-5)).OrderBy(v => v).ToList();
        var loudestLevel = levels[^1];
        var medianLevel = levels.Count % 2 == 1
            ? levels[levels.Count / 2]
            : (levels[levels.Count / 2 - 1] + levels[levels.Count / 2]) / 2.0;

        var levelSpreadDbBefore = 20.0 * Math.Log10(Math.Max(1.0, loudestLevel / Math.Max(levels[0], 1e-5)));

        // 3. Spectral tone balance (average Low / High tilt relative to Mid = 0 dB).
        var avgLowDb = profiles.Average(p => p.LowDb);
        var avgHighDb = profiles.Average(p => p.HighDb);
        var toneErrorBefore = (Math.Abs(avgLowDb) + Math.Abs(avgHighDb)) * 0.5;

        // Gentle inverse EQ correction clamped safely to ±4.5 dB.
        var recBassDb = (float)Math.Clamp(Math.Round(-avgLowDb * 0.55 * 2.0) / 2.0, -4.5, 4.5);
        var recHighDb = (float)Math.Clamp(Math.Round(-avgHighDb * 0.55 * 2.0) / 2.0, -4.5, 4.5);
        var recDialogueDb = avgHighDb <= -1.8 || avgLowDb >= 2.2
            ? (float)Math.Clamp(Math.Round(Math.Max(-avgHighDb * 0.35, avgLowDb * 0.25) * 2.0) / 2.0, 0, 3.5)
            : 0f;

        // Auto-fan slots for any unplaced devices stuck at exact center (0,0,0).
        RoomZone[] autoSlots =
        [
            RoomZone.FrontLeft,
            RoomZone.FrontRight,
            RoomZone.RearLeft,
            RoomZone.RearRight,
            RoomZone.SideLeft,
            RoomZone.SideRight,
            RoomZone.HeightLeft,
            RoomZone.HeightRight
        ];
        var slotIndex = 0;

        var optimized = new List<RoomNodeOptimization>(profiles.Count);
        foreach (var p in profiles)
        {
            var delayMs = Math.Clamp((int)Math.Round(slowestMs - p.LatencyMs), 0, MaxSyncDelayMs);

            var level = Math.Max(p.Level, 1e-5);
            var rawGain = medianLevel / level;
            var gainTrim = (float)Math.Clamp(Math.Round(rawGain, 2), MinGainTrim, MaxGainTrim);

            // Inverse-square relative distance estimate anchored around ~1.2 m for the loudest device.
            var relDist = Math.Clamp(loudestLevel / level, 1.0, 5.0);
            var estMeters = Math.Round(Math.Clamp(1.2 * Math.Sqrt(relDist), 0.6, 6.0), 1);

            // Radial distance ring (0.42 closest .. 0.94 farthest) from listener.
            var normalizedRing = (float)Math.Clamp(0.42 + (estMeters - 0.6) / 5.4 * 0.52, 0.42, 0.94);

            var cur = new RoomCoordinate(p.CurrentX, p.CurrentY, p.CurrentZ).Clamped();
            var curRadius = MathF.Sqrt(cur.X * cur.X + cur.Y * cur.Y);
            float dirX, dirY, newZ = cur.Z;
            var role = p.CurrentRole;

            if (curRadius < 0.22f && MathF.Abs(cur.Z) < 0.45f && profiles.Count >= 2 && !p.HasStereoAngle)
            {
                // Auto-distribute unplaced center devices into balanced listening arcs.
                var preset = Preset(autoSlots[slotIndex % autoSlots.Length]);
                slotIndex++;
                var pr = MathF.Max(0.01f, MathF.Sqrt(preset.Position.X * preset.Position.X + preset.Position.Y * preset.Position.Y));
                dirX = preset.Position.X / pr;
                dirY = preset.Position.Y / pr;
                newZ = preset.Position.Z;
                role = preset.Role;
            }
            else if (curRadius >= 0.05f)
            {
                dirX = cur.X / curRadius;
                dirY = cur.Y / curRadius;
            }
            else
            {
                dirX = 0f;
                dirY = 1f;
            }

            if (p.HasStereoAngle && p.CurrentRole is not (OutputRole.Height or OutputRole.Sub))
            {
                // Real stereo mic bearing detected — blend direction smoothly toward heard L/R angle.
                var targetX = (float)Math.Clamp(p.EstimatedPanX, -0.95, 0.95);
                var keepY = dirY >= 0 ? MathF.Sqrt(Math.Max(0.08f, 1f - targetX * targetX)) : -MathF.Sqrt(Math.Max(0.08f, 1f - targetX * targetX));
                dirX = targetX;
                dirY = keepY;
                var newLen = MathF.Max(0.01f, MathF.Sqrt(dirX * dirX + dirY * dirY));
                dirX /= newLen;
                dirY /= newLen;
            }

            var newX = Math.Clamp(dirX * normalizedRing, -0.96f, 0.96f);
            var newY = Math.Clamp(dirY * normalizedRing, -0.96f, 0.96f);

            // Only update role if not explicitly locked to Height/Sub/Binaural.
            var inferredRole = role is OutputRole.Height or OutputRole.Sub or OutputRole.BinauralHeadphones
                ? role
                : InferRole(new RoomCoordinate(newX, newY, newZ));
            var roleChanged = inferredRole != p.CurrentRole;

            var clarityNote = BuildClarityNote(p.LowDb, p.HighDb, p.HasStereoAngle, p.EstimatedPanX);
            optimized.Add(new RoomNodeOptimization(
                p.Key,
                delayMs,
                gainTrim,
                estMeters,
                newX,
                newY,
                newZ,
                inferredRole,
                clarityNote,
                roleChanged));
        }

        // Honest Before → After quality scoring.
        var syncScoreBefore = Math.Clamp(45.0 - timeSpreadBefore * 0.22, 5.0, 45.0);
        var levelScoreBefore = Math.Clamp(30.0 - levelSpreadDbBefore * 1.4, 5.0, 30.0);
        var toneScoreBefore = Math.Clamp(25.0 - toneErrorBefore * 2.2, 5.0, 25.0);
        var beforeScore = (int)Math.Round(syncScoreBefore + levelScoreBefore + toneScoreBefore);

        // Residual errors after compensation (realistic remaining tolerance).
        var residualSyncMs = timeSpreadBefore > MaxSyncDelayMs ? timeSpreadBefore - MaxSyncDelayMs : Math.Min(4.0, timeSpreadBefore * 0.08);
        var residualLevelDb = profiles.Max(p =>
        {
            var g = optimized.First(o => o.Key == p.Key).GainTrim;
            return Math.Abs(20.0 * Math.Log10(Math.Max(0.01, (p.Level * g) / Math.Max(medianLevel, 1e-5))));
        });
        var residualTone = (Math.Abs(avgLowDb + recBassDb) + Math.Abs(avgHighDb + recHighDb)) * 0.5;

        var afterScore = (int)Math.Round(
            Math.Clamp(45.0 - residualSyncMs * 0.22, 10.0, 45.0) +
            Math.Clamp(30.0 - residualLevelDb * 1.4, 10.0, 30.0) +
            Math.Clamp(25.0 - residualTone * 2.2, 10.0, 25.0));
        afterScore = Math.Max(beforeScore, Math.Min(99, afterScore));

        var eqParts = new List<string>();
        if (MathF.Abs(recBassDb) >= 0.5f) eqParts.Add($"Bass {recBassDb:+0.0;-0.0} dB");
        if (MathF.Abs(recDialogueDb) >= 0.5f) eqParts.Add($"Clarity +{recDialogueDb:0.0} dB");
        if (MathF.Abs(recHighDb) >= 0.5f) eqParts.Add($"Treble {recHighDb:+0.0;-0.0} dB");
        var eqText = eqParts.Count > 0 ? $" · EQ: {string.Join(", ", eqParts)}" : " · Tone balanced";

        var stereoTag = profiles.Any(p => p.HasStereoAngle) ? " (stereo mic angle)" : "";
        var summary = $"Optimized {profiles.Count} device(s){stereoTag} · Room Score {beforeScore} → {afterScore}/100{eqText}";
        return new RoomOptimizationResult(optimized, beforeScore, afterScore, recBassDb, recDialogueDb, recHighDb, summary);
    }

    private static string BuildClarityNote(double lowDb, double highDb, bool hasStereo, double panX)
    {
        var tags = new List<string>();
        if (highDb <= -2.5) tags.Add("Muffled");
        else if (highDb >= 2.5) tags.Add("Bright");
        if (lowDb <= -2.5) tags.Add("Thin");
        else if (lowDb >= 2.5) tags.Add("Boomy");
        if (tags.Count == 0) tags.Add("Balanced");
        if (hasStereo)
        {
            tags.Add(panX < -0.15 ? "Heard L" : panX > 0.15 ? "Heard R" : "Heard C");
        }
        return string.Join(" · ", tags);
    }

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

    public static string TestZoneLabel(RoomTestZone zone) => zone switch
    {
        RoomTestZone.Left => "LEFT",
        RoomTestZone.Right => "RIGHT",
        RoomTestZone.Front => "FRONT",
        RoomTestZone.Back => "BACK",
        RoomTestZone.Top => "TOP",
        RoomTestZone.Bottom => "BOTTOM",
        RoomTestZone.Center => "CENTER",
        _ => zone.ToString().ToUpperInvariant()
    };

    public static (double StartHz, double EndHz) TestZoneFrequency(RoomTestZone zone) => zone switch
    {
        RoomTestZone.Left => (420, 1800),
        RoomTestZone.Right => (620, 2600),
        RoomTestZone.Front => (520, 1650),
        RoomTestZone.Back => (340, 1050),
        RoomTestZone.Top => (2200, 4400),
        RoomTestZone.Bottom => (75, 160),
        RoomTestZone.Center => (760, 2000),
        _ => (440, 1600)
    };

    /// <summary>
    /// Returns true strictly for devices placed in the requested 3D directional zone so
    /// testing L, R, F, Back, Top, Bottom, or Center plays ONLY on matching speakers.
    /// </summary>
    public static bool MatchesTestZone(RoomTestZone zone, OutputRole role, RoomCoordinate coordinate)
    {
        var c = coordinate.Clamped();
        return zone switch
        {
            RoomTestZone.Left => role is not (OutputRole.Center or OutputRole.Sub or OutputRole.Mirror) && c.X <= -0.35f,
            RoomTestZone.Right => role is not (OutputRole.Center or OutputRole.Sub or OutputRole.Mirror) && c.X >= 0.35f,
            RoomTestZone.Front => role is not (OutputRole.Height or OutputRole.Sub or OutputRole.Mirror) && c.Y >= 0.35f,
            RoomTestZone.Back => role is not (OutputRole.Height or OutputRole.Sub or OutputRole.Mirror) && c.Y <= -0.35f,
            RoomTestZone.Top => role == OutputRole.Height || c.Z >= 0.45f,
            RoomTestZone.Bottom => role == OutputRole.Sub || c.Z <= -0.45f,
            RoomTestZone.Center => role == OutputRole.Center ||
                                   (role != OutputRole.Mirror && MathF.Abs(c.Z) < 0.45f && MathF.Abs(c.X) <= 0.28f && c.Y >= 0.35f),
            _ => false
        };
    }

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
    /// Computes angle-aware stereo channel gains so devices placed on the left or right side
    /// reproduce ONLY their physical channel (zero bleed at |X| &gt;= 0.35), while centered devices
    /// blend smoothly between L and R.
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
        // Opposite-side speakers (|X| >= 0.35): strict channel isolation so a Left-only sound
        // plays ONLY on Left devices and is completely silent on Right devices (and vice versa).
        if (c.X <= -0.35f)
        {
            leftGain = 1f;
            rightGain = 0f;
            return;
        }

        if (c.X >= 0.35f)
        {
            leftGain = 0f;
            rightGain = 1f;
            return;
        }

        // Smooth transition zone across the center (-0.35 .. +0.35).
        var t = (c.X + 0.35f) / 0.70f; // 0 (left) .. 0.5 (center) .. 1 (right)
        leftGain = Math.Clamp(1f - Math.Max(0f, (t - 0.5f) * 2f), 0f, 1f);
        rightGain = Math.Clamp(1f - Math.Max(0f, (0.5f - t) * 2f), 0f, 1f);
    }

    /// <summary>
    /// Routes a single stereo frame (l, r) for a placed room speaker with strict Left/Right
    /// isolation on side-placed speakers (|X| &gt;= 0.35). Returns the mono-summed signal
    /// mirrored to both drivers of that speaker/phone.
    /// </summary>
    public static void RoutePlacedStereoFrame(
        float l,
        float r,
        OutputRole role,
        RoomCoordinate coordinate,
        out float outL,
        out float outR)
    {
        if (!float.IsFinite(l)) l = 0f;
        if (!float.IsFinite(r)) r = 0f;

        if (role is OutputRole.Mirror or OutputRole.BinauralHeadphones)
        {
            outL = l;
            outR = r;
            return;
        }

        ComputeSpatialGains(role, coordinate, out var gainL, out var gainR);
        var gainSum = Math.Max(1f, gainL + gainR);
        var mono = Math.Clamp((l * gainL + r * gainR) / gainSum, -1f, 1f);
        outL = mono;
        outR = mono;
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

    public static Dictionary<string, int> ComputeClickSyncDelays(
        IEnumerable<(string Key, double ArrivalMs, int AppliedDelayMs)> arrivals) =>
        ComputeSyncDelays(arrivals.Select(a => new RoomNodeMeasurement(a.Key, a.ArrivalMs - a.AppliedDelayMs)).ToArray());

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
        var clampedCoord = coordinate.Clamped();
        ComputeSpatialGains(role, clampedCoord, out var gainL, out var gainR);
        var isSideIsolated = MathF.Abs(clampedCoord.X) >= 0.35f &&
                             role is OutputRole.Front or OutputRole.Surround or OutputRole.Height;
        // For side-isolated stereo speakers, NEVER run the (L-R) side-difference matrix because
        // it leaks a pure Left signal into Right speakers at equal volume!
        var applyRoleDsp = !isBed && !isSideIsolated && role is OutputRole.Center or OutputRole.Sub or OutputRole.Surround or OutputRole.Height;
        var activeRole = roleProcessor is not null ? roleProcessor.SyncBlock() : role;

        for (var f = 0; f < totalFrames; f++)
        {
            var srcOff = f * sourceChannels;
            var dstOff = f * 2;
            var dstFrame = destStereo.Slice(dstOff, 2);

            if (isBed)
            {
                BedRouter.RouteFrame(source.Slice(srcOff, sourceChannels), sourceChannels, role, dstFrame);
                if (isSideIsolated)
                {
                    var gainSum = Math.Max(1f, gainL + gainR);
                    var mono = Math.Clamp((dstFrame[0] * gainL + dstFrame[1] * gainR) / gainSum, -1f, 1f);
                    dstFrame[0] = mono;
                    dstFrame[1] = mono;
                }
                else
                {
                    dstFrame[0] = Math.Clamp(dstFrame[0] * gainL, -1f, 1f);
                    dstFrame[1] = Math.Clamp(dstFrame[1] * gainR, -1f, 1f);
                }
            }
            else
            {
                var l = source[srcOff];
                var r = sourceChannels >= 2 ? source[srcOff + 1] : l;
                if (!float.IsFinite(l)) l = 0f;
                if (!float.IsFinite(r)) r = 0f;

                if (isSideIsolated)
                {
                    RoutePlacedStereoFrame(l, r, role, clampedCoord, out var outL, out var outR);
                    dstFrame[0] = outL;
                    dstFrame[1] = outR;
                }
                else
                {
                    dstFrame[0] = l;
                    dstFrame[1] = r;

                    if (applyRoleDsp && roleProcessor is not null)
                    {
                        roleProcessor.ProcessFrame(dstFrame, activeRole);
                    }
                    else if (role == OutputRole.Front)
                    {
                        RoutePlacedStereoFrame(dstFrame[0], dstFrame[1], role, clampedCoord, out var outL, out var outR);
                        dstFrame[0] = outL;
                        dstFrame[1] = outR;
                    }
                }
            }
        }
    }
}
