using SoundShare.Engine.Dsp;

namespace SoundShare.Engine.Spatial;

public readonly record struct RolePanGains(
    float FrontLeft,
    float FrontRight,
    float Center,
    float SurroundLeft,
    float SurroundRight,
    float HeightLeft,
    float HeightRight);

/// <summary>
/// Live 3D object renderer supporting up to 128 ADM-style audio objects.
/// Renders each object through a Brown-Duda HRTF ear filter for real-time headphone
/// auditioning, and provides VBAP-style role panning weights for multi-speaker rigs.
/// </summary>
public sealed class ObjectRenderer
{
    private sealed class RenderNode
    {
        public SpatialObjectState State;
        public HrtfEarFilter Filter;
        public double Phase;
        public readonly double FrequencyHz;
        public float LastAzimuth;
        public float LastElevation;

        public RenderNode(SpatialObjectState state, int sampleRate, int index)
        {
            State = state;
            var sph = state.ToSpherical();
            LastAzimuth = sph.AzimuthDeg;
            LastElevation = sph.ElevationDeg;
            Filter = new HrtfEarFilter(new SpeakerPosition(SpeakerRole.Center, state.Name, sph.AzimuthDeg, sph.ElevationDeg), sampleRate);
            // Musical harmonic tones per object index so multiple objects are easily distinguishable by ear.
            double[] scaleHz = [220.0, 277.18, 329.63, 440.0, 554.37, 659.25, 880.0];
            FrequencyHz = scaleHz[index % scaleHz.Length];
        }
    }

    private readonly int _sampleRate;
    private readonly RoomReflections _room;
    private readonly object _gate = new();
    private RenderNode[] _nodes = Array.Empty<RenderNode>();
    private float _roomSize = 0.35f;
    private long _sampleIndex;

    public ObjectRenderer(int sampleRate)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        _room = new RoomReflections(_sampleRate);
    }

    public int SampleRate => _sampleRate;

    public float RoomSize
    {
        get => Volatile.Read(ref _roomSize);
        set => Volatile.Write(ref _roomSize, float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0.35f);
    }

    public void SetObjects(IReadOnlyList<SpatialObjectState> objects)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var count = Math.Min(objects.Count, SpatialObjectState.MaxObjects);

        lock (_gate)
        {
            var existingById = _nodes.ToDictionary(n => n.State.Id, StringComparer.OrdinalIgnoreCase);
            var next = new RenderNode[count];

            for (var i = 0; i < count; i++)
            {
                var safe = objects[i].Clamped();
                var sph = safe.ToSpherical();

                if (existingById.TryGetValue(safe.Id, out var existing))
                {
                    existing.State = safe;
                    // Rebuild HRTF only when angle moved meaningfully (>2°).
                    if (MathF.Abs(sph.AzimuthDeg - existing.LastAzimuth) > 2f ||
                        MathF.Abs(sph.ElevationDeg - existing.LastElevation) > 2f)
                    {
                        existing.LastAzimuth = sph.AzimuthDeg;
                        existing.LastElevation = sph.ElevationDeg;
                        existing.Filter = new HrtfEarFilter(
                            new SpeakerPosition(SpeakerRole.Center, safe.Name, sph.AzimuthDeg, sph.ElevationDeg),
                            _sampleRate);
                    }
                    next[i] = existing;
                }
                else
                {
                    next[i] = new RenderNode(safe, _sampleRate, i);
                }
            }

            _nodes = next;
        }
    }

    public void RenderAuditionBuffer(float[] interleavedStereo, int frames, string? soloObjectId = null)
    {
        if (frames <= 0 || interleavedStereo.Length < 2)
        {
            return;
        }

        var maxFrames = interleavedStereo.Length / 2;
        if (frames > maxFrames)
        {
            frames = maxFrames;
        }

        RenderNode[] snapshot;
        lock (_gate)
        {
            snapshot = _nodes;
        }

        var roomSize = Volatile.Read(ref _roomSize);
        var norm = snapshot.Length > 0 ? 1f / MathF.Sqrt(snapshot.Length) : 1f;
        var pulsePeriod = Math.Max(1, _sampleRate / 2);
        var pulseLen = Math.Max(1, _sampleRate / 6);

        for (var f = 0; f < frames; f++)
        {
            var accL = 0f;
            var accR = 0f;
            var idx = _sampleIndex++;
            var phaseInPulse = idx % pulsePeriod;
            var env = phaseInPulse < pulseLen
                ? MathF.Sin(MathF.PI * phaseInPulse / pulseLen)
                : 0f;

            for (var n = 0; n < snapshot.Length; n++)
            {
                var node = snapshot[n];
                var state = node.State;
                if (state.Muted || (soloObjectId is not null && !string.Equals(state.Id, soloObjectId, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var dist = MathF.Max(0.25f, state.ToSpherical().Distance);
                var atten = Math.Clamp(1f / (0.65f + 0.55f * dist), 0.18f, 1.0f);
                node.Phase += 2.0 * Math.PI * node.FrequencyHz / _sampleRate;
                if (node.Phase > 2.0 * Math.PI)
                {
                    node.Phase -= 2.0 * Math.PI;
                }

                var tone = (float)(Math.Sin(node.Phase) * 0.45 * env * state.Gain * atten);
                node.Filter.Process(tone, out var earL, out var earR);
                accL += earL;
                accR += earR;
            }

            _room.Process(accL * norm, accR * norm, roomSize, out var outL, out var outR);
            interleavedStereo[f * 2] = DspChain.SoftLimit(outL);
            interleavedStereo[f * 2 + 1] = DspChain.SoftLimit(outR);
        }
    }

    /// <summary>
    /// Computes normalized 3D vector panning weights to distribute an X/Y/Z audio object
    /// across physical Front, Center, Surround, and Height speaker roles.
    /// </summary>
    public static RolePanGains ProjectToRoleGains(SpatialObjectState obj)
    {
        var safe = obj.Clamped();
        var x = safe.X; // -1 left .. +1 right
        var y = safe.Y; // -1 back .. +1 front
        var z = safe.Z; // -1 down .. +1 overhead

        var leftBias = Math.Clamp(0.5f * (1f - x), 0f, 1f);
        var rightBias = Math.Clamp(0.5f * (1f + x), 0f, 1f);
        var frontBias = Math.Clamp(0.5f * (1f + y), 0f, 1f);
        var rearBias = Math.Clamp(0.5f * (1f - y), 0f, 1f);
        var heightBias = Math.Clamp(z, 0f, 1f);
        var earBias = 1f - heightBias * 0.75f;

        var centerFocus = Math.Clamp(1f - MathF.Abs(x), 0f, 1f) * frontBias;

        return new RolePanGains(
            FrontLeft: leftBias * frontBias * earBias * safe.Gain,
            FrontRight: rightBias * frontBias * earBias * safe.Gain,
            Center: centerFocus * earBias * safe.Gain,
            SurroundLeft: leftBias * rearBias * earBias * safe.Gain,
            SurroundRight: rightBias * rearBias * earBias * safe.Gain,
            HeightLeft: leftBias * heightBias * safe.Gain,
            HeightRight: rightBias * heightBias * safe.Gain);
    }
}
