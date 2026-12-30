namespace SoundShare.Engine.Models;

public enum SinkState
{
    Stopped,
    Streaming,
    Error
}

public readonly record struct SinkStats(
    bool Enabled,
    SinkState State,
    float Peak,
    double BufferMs,
    long Underruns,
    double RatePpm,
    string? Error,
    long PushedFrames = 0,
    long PlayedFrames = 0);

public readonly record struct EngineStats(
    bool IsRunning,
    float CapturePeak,
    int ActiveSinks,
    int SampleRate,
    int Channels,
    double CaptureBufferMs);
