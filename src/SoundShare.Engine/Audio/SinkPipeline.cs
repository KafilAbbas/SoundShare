using NAudio.CoreAudioApi;
using NAudio.Wave;
using SoundShare.Engine.Models;

namespace SoundShare.Engine.Audio;

internal sealed class SinkPipeline : IDisposable
{
    private const int BaseDelayMs = 80;
    private const int OutputLatencyMs = 20;
    private const int MaxUserDelayMs = 500;
    private const double MaxTrim = 0.01;

    private readonly object _sync = new();
    private readonly MMDevice _device;
    private float _originalEndpointVolume = -1f;
    private readonly WaveFormat _sourceFormat;
    private readonly WaveFormat _outputFormat;
    private readonly WasapiOut _output;
    private readonly SinkProvider _provider;
    private readonly float[] _ring;
    private readonly int _frameMask;
    private readonly int _ringFrames;
    private readonly int _outChannels;
    private readonly double _baseRatio;

    private long _writeFrame;
    private double _readFrame;
    private double _ratio;
    private double _trim;
    private int _targetFrames;
    private int _userDelayMs;
    private float _gain = 0.85f;
    private bool _muted;
    private float _peak;
    private long _underruns;
    private long _pushedFrames;
    private long _playedFrames;
    private SinkState _state = SinkState.Stopped;
    private string? _error;
    private bool _disposed;
    private static readonly bool Debug = Environment.GetEnvironmentVariable("SOUNDSHARE_DEBUG") == "1";

    public SinkPipeline(MMDevice device, WaveFormat sourceFormat)
    {
        _device = device;
        _sourceFormat = sourceFormat;
        _outputFormat = device.AudioClient.MixFormat;
        _outChannels = _outputFormat.Channels;
        _baseRatio = sourceFormat.SampleRate / (double)_outputFormat.SampleRate;
        _ratio = _baseRatio;

        var maxMs = BaseDelayMs + MaxUserDelayMs + 600;
        var needed = (int)(sourceFormat.SampleRate * (maxMs / 1000.0)) + 1024;
        _ringFrames = NextPowerOfTwo(needed);
        _frameMask = _ringFrames - 1;
        _ring = new float[_ringFrames * _outChannels];

        _provider = new SinkProvider(this, _outputFormat);
        _output = new WasapiOut(device, AudioClientShareMode.Shared, false, OutputLatencyMs);
        _output.PlaybackStopped += OnPlaybackStopped;

        CaptureEndpointVolume();
        _targetFrames = FramesForMs(BaseDelayMs);
        _output.Init(_provider);
        _state = SinkState.Streaming;
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _writeFrame = 0;
            _readFrame = 0;
            _trim = 0;
            _ratio = _baseRatio;
            _peak = 0;
            AppendSilence(_targetFrames);
            _output.Play();
        }
    }

    public void Stop()
    {
        try
        {
            _output.Stop();
        }
        catch
        {
        }

        lock (_sync)
        {
            _state = SinkState.Stopped;
            _peak = 0;
        }
    }

    public void Push(float[] samples, int sampleCount)
    {
        if (sampleCount <= 0)
        {
            return;
        }

        var sourceChannels = _sourceFormat.Channels;
        var frames = sampleCount / sourceChannels;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var write = _writeFrame;
            for (var frame = 0; frame < frames; frame++)
            {
                var ringOffset = (int)(write & _frameMask) * _outChannels;
                var sourceOffset = frame * sourceChannels;

                if (sourceChannels == _outChannels)
                {
                    Array.Copy(samples, sourceOffset, _ring, ringOffset, _outChannels);
                }
                else if (sourceChannels == 1)
                {
                    var value = samples[sourceOffset];
                    for (var channel = 0; channel < _outChannels; channel++)
                    {
                        _ring[ringOffset + channel] = value;
                    }
                }
                else if (_outChannels == 1)
                {
                    var sum = 0f;
                    for (var channel = 0; channel < sourceChannels; channel++)
                    {
                        sum += samples[sourceOffset + channel];
                    }
                    _ring[ringOffset] = sum / sourceChannels;
                }
                else
                {
                    for (var channel = 0; channel < _outChannels; channel++)
                    {
                        _ring[ringOffset + channel] = channel < sourceChannels
                            ? samples[sourceOffset + channel]
                            : 0f;
                    }
                }

                write++;
            }

            _writeFrame = write;
            _pushedFrames += frames;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        var frameBytes = _outputFormat.BlockAlign;
        var frames = count / frameBytes;
        if (frames <= 0)
        {
            return 0;
        }

        var gain = _gain;
        var muted = _muted;
        var blockPeak = 0f;
        var produced = 0;

        lock (_sync)
        {
            var occupancy = _writeFrame - _readFrame;
            var target = _targetFrames;

            if (occupancy > target * 2 + 2048)
            {
                _readFrame = _writeFrame - target;
                occupancy = target;
            }

            if (Debug)
            {
                Console.WriteLine($"[sink] occ={(_writeFrame - _readFrame) * 1000.0 / _sourceFormat.SampleRate:0.0}ms target={_targetFrames * 1000.0 / _sourceFormat.SampleRate:0.0}ms trim={_trim * 1_000_000:0}ppm req={frames}f produced={produced} total={_writeFrame}");
            }

            var error = (occupancy - target) / Math.Max(1.0, target);
            _trim += (Math.Clamp(error, -1.0, 1.0) * 0.02 - _trim) * 0.05;
            _trim = Math.Clamp(_trim, -MaxTrim, MaxTrim);
            _ratio = _baseRatio * (1.0 + _trim);

            var step = _ratio;

            while (produced < frames)
            {
                if (_writeFrame - _readFrame < 4)
                {
                    _underruns++;
                    if (Debug)
                    {
                        Console.WriteLine($"[sink] UNDERRUN occ={(_writeFrame - _readFrame) * 1000.0 / _sourceFormat.SampleRate:0.00}ms produced={produced}/{frames}");
                    }
                    break;
                }

                var baseFrame = (long)_readFrame;
                var frac = _readFrame - baseFrame;

                for (var channel = 0; channel < _outChannels; channel++)
                {
                    var p0 = RingSample(baseFrame - 1, channel);
                    var p1 = RingSample(baseFrame, channel);
                    var p2 = RingSample(baseFrame + 1, channel);
                    var p3 = RingSample(baseFrame + 2, channel);

                    var value = CatmullRom(p0, p1, p2, p3, (float)frac);
                    if (!muted)
                    {
                        value *= gain;
                        if (gain > 1f)
                        {
                            value = (float)Math.Tanh(value);
                        }
                    }
                    else
                    {
                        value = 0f;
                    }

                    var magnitude = Math.Abs(value);
                    if (magnitude > blockPeak)
                    {
                        blockPeak = magnitude;
                    }

                    PcmConvert.WriteSample(buffer, offset + produced * frameBytes + channel * (_outputFormat.BitsPerSample / 8), _outputFormat, value);
                }

                _readFrame += step;
                produced++;
            }

            if (produced < frames)
            {
                PcmConvert.WriteSilence(buffer, offset + produced * frameBytes, (frames - produced) * frameBytes);
            }

            _peak = Math.Max(blockPeak, _peak * 0.82f);
            _playedFrames += produced;
        }

        return count;
    }

    public void SetVolume(float volume)
    {
        lock (_sync)
        {
            var appVolume = Math.Clamp(volume, 0f, 1.5f);
            _gain = appVolume <= 1f ? 1f : appVolume;
            ApplyEndpointVolume(appVolume);
        }
    }

    private void CaptureEndpointVolume()
    {
        try
        {
            _originalEndpointVolume = _device.AudioEndpointVolume.MasterVolumeLevelScalar;
        }
        catch
        {
            _originalEndpointVolume = -1f;
        }
    }

    private void ApplyEndpointVolume(float appVolume)
    {
        try
        {
            _device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(appVolume, 0f, 1f);
        }
        catch
        {
        }
    }

    private void RestoreEndpointVolume()
    {
        if (_originalEndpointVolume < 0f)
        {
            return;
        }

        try
        {
            _device.AudioEndpointVolume.MasterVolumeLevelScalar = _originalEndpointVolume;
        }
        catch
        {
        }
    }

    public void SetMuted(bool muted)
    {
        lock (_sync)
        {
            _muted = muted;
        }
    }

    public void SetDelayMs(int milliseconds)
    {
        lock (_sync)
        {
            _userDelayMs = Math.Clamp(milliseconds, 0, MaxUserDelayMs);
            var newTarget = FramesForMs(BaseDelayMs + _userDelayMs);
            var delta = newTarget - _targetFrames;
            _targetFrames = newTarget;

            if (delta > 0)
            {
                AppendSilence(delta);
            }
            else if (delta < 0)
            {
                _readFrame = Math.Min(_readFrame - delta, _writeFrame);
            }
        }
    }

    public SinkStats GetStats(bool enabled)
    {
        lock (_sync)
        {
            var bufferMs = (_writeFrame - _readFrame) / (double)_sourceFormat.SampleRate * 1000.0;
            return new SinkStats(
                enabled,
                _state,
                Math.Clamp(_peak, 0f, 1f),
                bufferMs,
                _underruns,
                _trim * 1_000_000.0,
                _error,
                _pushedFrames,
                _playedFrames);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        _output.PlaybackStopped -= OnPlaybackStopped;

        try
        {
            _output.Stop();
        }
        catch
        {
        }

        _output.Dispose();
        RestoreEndpointVolume();
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        lock (_sync)
        {
            if (e.Exception is not null)
            {
                _state = SinkState.Error;
                _error = e.Exception.Message;
            }
        }
    }

    private void AppendSilence(int frames)
    {
        for (var frame = 0; frame < frames; frame++)
        {
            var ringOffset = (int)(_writeFrame & _frameMask) * _outChannels;
            Array.Clear(_ring, ringOffset, _outChannels);
            _writeFrame++;
        }
    }

    private float RingSample(long frame, int channel)
    {
        var min = _writeFrame - _ringFrames + 1;
        if (frame < min)
        {
            frame = min;
        }
        if (frame >= _writeFrame)
        {
            frame = _writeFrame - 1;
        }
        if (frame < 0)
        {
            return 0f;
        }

        return _ring[(int)(frame & _frameMask) * _outChannels + channel];
    }

    private static float CatmullRom(float p0, float p1, float p2, float p3, float t)
    {
        var t2 = t * t;
        var t3 = t2 * t;
        return 0.5f * (2f * p1 +
                       (-p0 + p2) * t +
                       (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 +
                       (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
    }

    private int FramesForMs(int milliseconds) =>
        (int)(_sourceFormat.SampleRate * (milliseconds / 1000.0));

    private static int NextPowerOfTwo(int value)
    {
        var result = 1;
        while (result < value)
        {
            result <<= 1;
        }
        return result;
    }

    private sealed class SinkProvider : IWaveProvider
    {
        private readonly SinkPipeline _owner;

        public SinkProvider(SinkPipeline owner, WaveFormat format)
        {
            _owner = owner;
            WaveFormat = format;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count) => _owner.Read(buffer, offset, count);
    }
}
