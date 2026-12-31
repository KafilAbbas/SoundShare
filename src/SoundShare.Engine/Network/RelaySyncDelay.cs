using SoundShare.Engine.Spatial;

namespace SoundShare.Engine.Network;

internal sealed class RelaySyncDelay(int sampleRate)
{
    private readonly float[] _history = new float[2 * (sampleRate * RoomPlacementHelper.MaxSyncDelayMs / 1000 + 1)];
    private int _write;

    public int SampleRate { get; } = sampleRate;

    public void Process(Span<float> stereo, int delayMs)
    {
        var delaySamples = 2 * (SampleRate * Math.Clamp(delayMs, 0, RoomPlacementHelper.MaxSyncDelayMs) / 1000);
        var read = (_write - delaySamples + _history.Length) % _history.Length;
        for (var i = 0; i < stereo.Length; i++)
        {
            _history[_write] = stereo[i];
            stereo[i] = _history[read];
            _write = _write + 1 == _history.Length ? 0 : _write + 1;
            read = read + 1 == _history.Length ? 0 : read + 1;
        }
    }
}
