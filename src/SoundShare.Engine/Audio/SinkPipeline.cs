using NAudio.CoreAudioApi;
using NAudio.Wave;
using SoundShare.Engine.Dsp;
using SoundShare.Engine.Models;
using SoundShare.Engine.Spatial;

namespace SoundShare.Engine.Audio;

internal sealed class SinkPipeline : IDisposable
{
    private const int BaseDelayMs = 80;
    private const int OutputLatencyMs = 20;
    private const int MaxUserDelayMs = 500;
    private const int OverflowGuardFrames = 16;
    private const int FadeFrames = 64;
    private const double MaxTrim = 0.01;

    private readonly object _sync = new();
    private readonly MMDevice _device;
    private float _originalEndpointVolume = -1f;
    private readonly WaveFormat _sourceFormat;
    private readonly WaveFormat _outputFormat;
    private readonly WasapiOut _output;
    private readonly SinkProvider _provider;
    private readonly float[] _ring;
    private readonly float[] _aaState;
    private readonly float[] _dspFrame;
    private readonly DspChain _dsp;
    private readonly RoleMatrixProcessor _roleProcessor;
    private readonly BinauralRenderer _spatial;
    private SpatialSettings? _cachedBaseSpatial;
    private SpatialSettings _cachedForcedSpatial = new(true, SpatialMode.Virtual714, 0.35f);
    private volatile bool _bypassProcessing;
    private readonly int _frameMask;
    private readonly int _ringFrames;
    private readonly int _outChannels;
    private readonly bool _isMultiChannelBed;
    private readonly double _baseRatio;
    private readonly bool _useAntiAlias;
    private readonly float _aaAlpha;

    private long _writeFrame;
    private double _readFrame;
    private double _ratio;
    private double _trim;
    private int _targetFrames;
    private int _userDelayMs;
    private int _fadeRemaining;
    private float _gain = 1.0f;
    private bool _muted;
    private bool _wasSilent;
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
        CaptureEndpointVolume();
        _sourceFormat = sourceFormat;
        _outputFormat = device.AudioClient.MixFormat;
        _outChannels = _outputFormat.Channels;
        _isMultiChannelBed = BedRouter.IsMultiChannelBed(sourceFormat.Channels);
        _baseRatio = sourceFormat.SampleRate / (double)_outputFormat.SampleRate;
        _ratio = _baseRatio;
        _useAntiAlias = _baseRatio > 1.01;
        _aaAlpha = _useAntiAlias ? (float)Math.Clamp(1.0 / _baseRatio, 0.1, 1.0) : 1f;
        _aaState = new float[_outChannels];
        _dspFrame = new float[_outChannels];
        _dsp = new DspChain(_outputFormat.SampleRate, _outChannels);
        _roleProcessor = new RoleMatrixProcessor(_outputFormat.SampleRate, _outChannels);
        _spatial = new BinauralRenderer(_outputFormat.SampleRate);

        var maxMs = BaseDelayMs + MaxUserDelayMs + 600;
        var needed = (int)(sourceFormat.SampleRate * (maxMs / 1000.0)) + 1024;
        _ringFrames = NextPowerOfTwo(needed);
        _frameMask = _ringFrames - 1;
        _ring = new float[_ringFrames * _outChannels];

        _provider = new SinkProvider(this, _outputFormat);
        _output = new WasapiOut(device, AudioClientShareMode.Shared, false, OutputLatencyMs);
        _output.PlaybackStopped += OnPlaybackStopped;

        _targetFrames = FramesForMs(BaseDelayMs);
        try
        {
            _output.Init(_provider);
        }
        catch
        {
            _output.PlaybackStopped -= OnPlaybackStopped;
            _output.Dispose();
            throw;
        }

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
            _fadeRemaining = FadeFrames;
            Array.Clear(_aaState, 0, _aaState.Length);
            _dsp.Reset();
            _roleProcessor.Reset();
            _spatial.Reset();
            AppendSilence(_targetFrames);
        }

        _output.Play();
    }

    public void Stop()
    {
        try
        {
            _output.Stop();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SinkPipeline] stop failed: {ex.Message}");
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
        if (frames <= 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            // If incoming data would overrun unread samples (e.g., stalled render device),
            // advance the read pointer to keep occupancy strictly bounded within the ring.
            var maxOccupancy = _ringFrames - OverflowGuardFrames;
            var projected = (_writeFrame - _readFrame) + frames;
            if (projected > maxOccupancy)
            {
                _readFrame = _writeFrame + frames - maxOccupancy;
            }

            var write = _writeFrame;
            var currentRole = _roleProcessor.CurrentRole;
            for (var frame = 0; frame < frames; frame++)
            {
                var ringOffset = (int)(write & _frameMask) * _outChannels;
                var sourceOffset = frame * sourceChannels;

                if (!_bypassProcessing && _isMultiChannelBed && BedRouter.RouteFrame(
                        samples.AsSpan(sourceOffset, sourceChannels),
                        sourceChannels,
                        currentRole,
                        _ring.AsSpan(ringOffset, _outChannels)))
                {
                    write++;
                    continue;
                }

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

        var blockPeak = 0f;
        var produced = 0;
        var underrunLogged = false;
        double occMs = 0;
        double targetMs = 0;
        double trimPpm = 0;
        long totalFrames = 0;

        lock (_sync)
        {
            var gain = _gain;
            var muted = _muted;
            var occupancy = _writeFrame - _readFrame;
            var target = _targetFrames;

            if (occupancy > target * 2 + 2048)
            {
                _readFrame = _writeFrame - target;
                occupancy = target;
            }

            var error = (occupancy - target) / Math.Max(1.0, target);
            _trim += (Math.Clamp(error, -1.0, 1.0) * 0.02 - _trim) * 0.05;
            _trim = Math.Clamp(_trim, -MaxTrim, MaxTrim);
            _ratio = _baseRatio * (1.0 + _trim);

            var step = _ratio;
            var bytesPerSample = _outputFormat.BitsPerSample / 8;
            var bypassFx = _bypassProcessing;
            var dspSettings = bypassFx ? DspSettings.Default : _dsp.SyncBlock();
            var role = bypassFx ? OutputRole.Mirror : _roleProcessor.SyncBlock();
            var baseSpatial = bypassFx ? SpatialSettings.Default : _spatial.SyncBlock();
            var spatialSettings = ResolveEffectiveSpatial(role, baseSpatial);

            while (produced < frames)
            {
                if (_writeFrame - _readFrame < 4)
                {
                    _underruns++;
                    underrunLogged = true;
                    break;
                }

                var baseFrame = (long)_readFrame;
                var frac = (float)(_readFrame - baseFrame);
                var frameOffset = offset + produced * frameBytes;
                var fadeGain = 1f;
                if (_fadeRemaining > 0)
                {
                    fadeGain = (FadeFrames - _fadeRemaining) / (float)FadeFrames;
                    _fadeRemaining--;
                }

                if (!muted && gain > 0f)
                {
                    _wasSilent = false;
                    for (var channel = 0; channel < _outChannels; channel++)
                    {
                        var p0 = RingSample(baseFrame - 1, channel);
                        var p1 = RingSample(baseFrame, channel);
                        var p2 = RingSample(baseFrame + 1, channel);
                        var p3 = RingSample(baseFrame + 2, channel);

                        var value = CatmullRom(p0, p1, p2, p3, frac);
                        if (_useAntiAlias)
                        {
                            var state = _aaState[channel] + _aaAlpha * (value - _aaState[channel]);
                            _aaState[channel] = state;
                            value = state;
                        }

                        if (!float.IsFinite(value))
                        {
                            value = 0f;
                            _aaState[channel] = 0f;
                        }

                        _dspFrame[channel] = value;
                    }

                    if (!bypassFx)
                    {
                        _dsp.ProcessFrame(_dspFrame, dspSettings);
                        if (!_isMultiChannelBed)
                        {
                            var hasPos = Volatile.Read(ref _hasRoomPosition) != 0;
                            var rx = Volatile.Read(ref _roomX);
                            var ry = Volatile.Read(ref _roomY);
                            var rz = Volatile.Read(ref _roomZ);
                            var isSideIsolated = hasPos &&
                                                 MathF.Abs(rx) >= 0.35f &&
                                                 role is OutputRole.Front or OutputRole.Surround or OutputRole.Height;
                            if (isSideIsolated && _outChannels >= 2)
                            {
                                RoomPlacementHelper.RoutePlacedStereoFrame(
                                    _dspFrame[0],
                                    _dspFrame[1],
                                    role,
                                    new RoomCoordinate(rx, ry, rz),
                                    out var outL,
                                    out var outR);
                                _dspFrame[0] = outL;
                                _dspFrame[1] = outR;
                                for (var ch = 2; ch < _outChannels; ch++)
                                {
                                    _dspFrame[ch] = outL;
                                }
                            }
                            else
                            {
                                _roleProcessor.ProcessFrame(_dspFrame, role);
                                if (hasPos && _outChannels >= 2 && role == OutputRole.Front)
                                {
                                    RoomPlacementHelper.RoutePlacedStereoFrame(
                                        _dspFrame[0],
                                        _dspFrame[1],
                                        role,
                                        new RoomCoordinate(rx, ry, rz),
                                        out var outL,
                                        out var outR);
                                    _dspFrame[0] = outL;
                                    _dspFrame[1] = outR;
                                }
                            }
                        }
                        if (_outChannels >= 2 && !spatialSettings.IsTransparent)
                        {
                            var sl = _dspFrame[0];
                            var sr = _dspFrame[1];
                            _spatial.ProcessStereoFrame(ref sl, ref sr, spatialSettings);
                            _dspFrame[0] = sl;
                            _dspFrame[1] = sr;
                        }
                    }

                    for (var channel = 0; channel < _outChannels; channel++)
                    {
                        var value = _dspFrame[channel] * gain * fadeGain;
                        if (gain > 1f)
                        {
                            value = MathF.Tanh(value);
                        }

                        if (!float.IsFinite(value))
                        {
                            value = 0f;
                        }

                        var magnitude = MathF.Abs(value);
                        if (magnitude > blockPeak)
                        {
                            blockPeak = magnitude;
                        }

                        PcmConvert.WriteSample(buffer, frameOffset + channel * bytesPerSample, _outputFormat, value);
                    }
                }
                else
                {
                    if (!_wasSilent)
                    {
                        Array.Clear(_aaState, 0, _aaState.Length);
                        _dsp.Reset();
                        _roleProcessor.Reset();
                        _spatial.Reset();
                        _wasSilent = true;
                    }
                    for (var channel = 0; channel < _outChannels; channel++)
                    {
                        PcmConvert.WriteSample(buffer, frameOffset + channel * bytesPerSample, _outputFormat, 0f);
                    }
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

            if (Debug)
            {
                occMs = (_writeFrame - _readFrame) * 1000.0 / _sourceFormat.SampleRate;
                targetMs = _targetFrames * 1000.0 / _sourceFormat.SampleRate;
                trimPpm = _trim * 1_000_000.0;
                totalFrames = _writeFrame;
            }
        }

        if (Debug)
        {
            if (underrunLogged)
            {
                Console.WriteLine($"[sink] UNDERRUN occ={occMs:0.00}ms produced={produced}/{frames}");
            }
            Console.WriteLine($"[sink] occ={occMs:0.0}ms target={targetMs:0.0}ms trim={trimPpm:0}ppm req={frames}f produced={produced} total={totalFrames}");
        }

        return count;
    }

    public void SetVolume(float volume)
    {
        // 0-100% drives the device volume; above 100% adds digital boost with soft limiting.
        lock (_sync)
        {
            var appVolume = Math.Clamp(volume, 0f, 1.5f);
            _gain = appVolume <= 1f ? 1f : appVolume;
            ApplyEndpointVolume(appVolume);
        }
    }

    public float OriginalEndpointVolume => _originalEndpointVolume;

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

    public void SetDsp(DspSettings settings) => _dsp.SetSettings(settings);

    public void SetSpatial(SpatialSettings settings) => _spatial.SetSettings(settings);

    private float _roomX;
    private float _roomY;
    private float _roomZ;
    private int _hasRoomPosition;

    public void SetRole(OutputRole role) => _roleProcessor.SetRole(role);

    public void SetRoomPosition(float x, float y, float z)
    {
        var c = new RoomCoordinate(x, y, z).Clamped();
        Volatile.Write(ref _roomX, c.X);
        Volatile.Write(ref _roomY, c.Y);
        Volatile.Write(ref _roomZ, c.Z);
        Volatile.Write(ref _hasRoomPosition, 1);
    }

    public void ClearRoomPosition() => Volatile.Write(ref _hasRoomPosition, 0);

    public void SetBypassProcessing(bool bypass) => _bypassProcessing = bypass;

    private SpatialSettings ResolveEffectiveSpatial(OutputRole role, SpatialSettings baseSpatial)
    {
        if (role == OutputRole.Mirror)
        {
            return baseSpatial;
        }

        if (role == OutputRole.BinauralHeadphones)
        {
            if (!ReferenceEquals(baseSpatial, _cachedBaseSpatial))
            {
                _cachedBaseSpatial = baseSpatial;
                var mode = baseSpatial.Mode == SpatialMode.Off ? SpatialMode.Virtual714 : baseSpatial.Mode;
                _cachedForcedSpatial = new SpatialSettings(true, mode, baseSpatial.RoomSize);
            }
            return _cachedForcedSpatial;
        }

        // Physical room roles (Front, Center, Surround, Height, Sub) never get HRTF binaural filtering.
        return SpatialSettings.Default;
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
            var newTarget = Math.Min(FramesForMs(BaseDelayMs + _userDelayMs), _ringFrames - OverflowGuardFrames);
            var delta = newTarget - _targetFrames;
            _targetFrames = newTarget;

            if (delta > 0)
            {
                // Small steps slew smoothly via the drift controller; larger jumps pad safely and fade in.
                var slewThreshold = FramesForMs(8);
                if (delta > slewThreshold)
                {
                    var occupancy = _writeFrame - _readFrame;
                    var headroom = Math.Max(0, _ringFrames - OverflowGuardFrames - (int)occupancy);
                    var silenceFrames = Math.Min(delta, headroom);
                    if (silenceFrames > 0)
                    {
                        AppendSilence(silenceFrames);
                        _fadeRemaining = FadeFrames;
                    }
                }
            }
            else if (delta < 0)
            {
                var slewThreshold = FramesForMs(8);
                if (-delta > slewThreshold)
                {
                    _readFrame = Math.Min(_readFrame - delta, _writeFrame);
                    _fadeRemaining = FadeFrames;
                }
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
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SinkPipeline] dispose stop failed: {ex.Message}");
        }

        _output.Dispose();
        RestoreEndpointVolume();
        _device.Dispose();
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

    internal static float CatmullRom(float p0, float p1, float p2, float p3, float t)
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

    internal static int NextPowerOfTwo(int value)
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
