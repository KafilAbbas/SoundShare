using NAudio.CoreAudioApi;
using NAudio.Wave;
using SoundShare.Engine.Models;

namespace SoundShare.Engine.Audio;

public sealed class FanOutEngine : IDisposable
{
    private sealed class SinkConfig
    {
        public bool Enabled;
        public float Volume = 1.0f;
        public int DelayMs;
        public bool Muted;
    }

    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly DeviceWatcher _watcher;
    private readonly object _gate = new();
    private readonly Dictionary<string, SinkPipeline> _sinks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SinkConfig> _configs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    private WasapiLoopbackCapture? _capture;
    private float[] _scratch = new float[16_384];
    private float _capturePeak;
    private bool _running;
    private bool _disposed;
    private string? _sourceId;
    private Thread? _keepAliveThread;
    private CancellationTokenSource? _keepAliveCts;
    private readonly System.Diagnostics.Stopwatch _feedClock = new();
    private long _fedFrames;
    private bool _idleFeeding;
    private bool _clickSync;
    private MMDevice? _sourceDevice;
    private bool _sourceWasMuted;
    private bool _muteSource;

    private const int KeepAliveIntervalMs = 10;
    private const int IdleThresholdMs = 35;

    public FanOutEngine()
    {
        _watcher = new DeviceWatcher(_enumerator);
        _watcher.Changed += (_, _) => DevicesChanged?.Invoke(this, EventArgs.Empty);
        Devices = AudioDeviceCatalog.EnumerateRenderDevices(out var defaultId);
        DefaultDeviceId = defaultId;
    }

    public event EventHandler? DevicesChanged;

    public event EventHandler? Stopped;

    public IReadOnlyList<AudioEndpointInfo> Devices { get; private set; }

    public string? DefaultDeviceId { get; private set; }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    public string? SourceDeviceId
    {
        get
        {
            lock (_gate)
            {
                return _sourceId;
            }
        }
    }

    public void RefreshDevices()
    {
        Devices = AudioDeviceCatalog.EnumerateRenderDevices(out var defaultId);
        DefaultDeviceId = defaultId;
    }

    public bool SinkEnabled(string deviceId)
    {
        lock (_gate)
        {
            return Config(deviceId).Enabled;
        }
    }

    public float SinkVolume(string deviceId)
    {
        lock (_gate)
        {
            return Config(deviceId).Volume;
        }
    }

    public int SinkDelayMs(string deviceId)
    {
        lock (_gate)
        {
            return Config(deviceId).DelayMs;
        }
    }

    public bool SinkMuted(string deviceId)
    {
        lock (_gate)
        {
            return Config(deviceId).Muted;
        }
    }

    public void SetSinkEnabled(string deviceId, bool enabled)
    {
        lock (_gate)
        {
            var config = Config(deviceId);
            if (config.Enabled == enabled)
            {
                return;
            }

            config.Enabled = enabled;
            _errors.Remove(deviceId);

            if (!_running)
            {
                return;
            }

            if (enabled)
            {
                StartSinkLocked(deviceId);
            }
            else
            {
                StopSinkLocked(deviceId);
            }
        }
    }

    public void SetSinkVolume(string deviceId, float volume)
    {
        lock (_gate)
        {
            Config(deviceId).Volume = Math.Clamp(volume, 0f, 1.5f);
            if (_sinks.TryGetValue(deviceId, out var sink))
            {
                sink.SetVolume(volume);
            }
        }
    }

    public void SetSinkDelay(string deviceId, int milliseconds)
    {
        lock (_gate)
        {
            var delay = Math.Clamp(milliseconds, 0, 500);
            Config(deviceId).DelayMs = delay;
            if (_sinks.TryGetValue(deviceId, out var sink))
            {
                sink.SetDelayMs(delay);
            }
        }
    }

    public void SetSinkMuted(string deviceId, bool muted)
    {
        lock (_gate)
        {
            Config(deviceId).Muted = muted;
            if (_sinks.TryGetValue(deviceId, out var sink))
            {
                sink.SetMuted(muted);
            }
        }
    }

    public SinkStats GetSinkStats(string deviceId)
    {
        lock (_gate)
        {
            var config = Config(deviceId);
            if (_sinks.TryGetValue(deviceId, out var sink))
            {
                return sink.GetStats(config.Enabled);
            }

            _errors.TryGetValue(deviceId, out var error);
            return new SinkStats(
                config.Enabled,
                error is null ? SinkState.Stopped : SinkState.Error,
                0f,
                0,
                0,
                0,
                error);
        }
    }

    public EngineStats GetEngineStats()
    {
        lock (_gate)
        {
            var active = 0;
            foreach (var config in _configs.Values)
            {
                if (config.Enabled)
                {
                    active++;
                }
            }

            return new EngineStats(
                _running,
                Math.Clamp(_capturePeak, 0f, 1f),
                active,
                _capture?.WaveFormat.SampleRate ?? 0,
                _capture?.WaveFormat.Channels ?? 0,
                0);
        }
    }

    public void Start(string sourceDeviceId)
    {
        Stop();

        MMDevice source;
        try
        {
            source = _enumerator.GetDevice(sourceDeviceId);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("The capture source is no longer available.", ex);
        }

        var capture = new WasapiLoopbackCapture(source);
        capture.DataAvailable += OnDataAvailable;
        capture.RecordingStopped += OnRecordingStopped;

        lock (_gate)
        {
            _capture = capture;
            _scratch = new float[Math.Max(16_384, capture.WaveFormat.SampleRate * capture.WaveFormat.Channels / 4)];
            _sourceId = sourceDeviceId;
            _sourceDevice = source;
            if (_muteSource)
            {
                ApplySourceMuteLocked(source, true);
            }
            _running = true;
            _capturePeak = 0f;

            foreach (var pair in _configs.ToArray())
            {
                if (pair.Value.Enabled)
                {
                    StartSinkLocked(pair.Key);
                }
            }
            _feedClock.Restart();
            _fedFrames = 0;
            _idleFeeding = false;
            _keepAliveCts = new CancellationTokenSource();
            var token = _keepAliveCts.Token;
            _keepAliveThread = new Thread(() => KeepAliveLoop(token))
            {
                IsBackground = true,
                Name = "SoundShare.KeepAlive"
            };
            _keepAliveThread.Start();
        }

        try
        {
            capture.StartRecording();
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public bool MuteSource
    {
        get
        {
            lock (_gate)
            {
                return _muteSource;
            }
        }
        set
        {
            lock (_gate)
            {
                _muteSource = value;
                if (_running && _sourceDevice is not null)
                {
                    ApplySourceMuteLocked(_sourceDevice, value);
                }
            }
        }
    }

    private void ApplySourceMuteLocked(MMDevice device, bool mute)
    {
        try
        {
            var volume = device.AudioEndpointVolume;
            if (mute)
            {
                _sourceWasMuted = volume.Mute;
                volume.Mute = true;
            }
            else
            {
                volume.Mute = _sourceWasMuted;
            }
        }
        catch
        {
        }
    }

    public void SetClickSync(bool enabled)
    {
        lock (_gate)
        {
            _clickSync = enabled;
        }
    }

    public bool ClickSync
    {
        get
        {
            lock (_gate)
            {
                return _clickSync;
            }
        }
    }

    public void Stop()
    {
        WasapiLoopbackCapture? capture;
        SinkPipeline[] sinks;
        CancellationTokenSource? keepAliveCts;
        Thread? keepAliveThread;
        MMDevice? sourceDevice;

        lock (_gate)
        {
            capture = _capture;
            _capture = null;
            sinks = _sinks.Values.ToArray();
            _sinks.Clear();
            _running = false;
            _sourceId = null;
            _capturePeak = 0f;
            _clickSync = false;
            keepAliveCts = _keepAliveCts;
            _keepAliveCts = null;
            keepAliveThread = _keepAliveThread;
            _keepAliveThread = null;
            sourceDevice = _sourceDevice;
            _sourceDevice = null;
            if (sourceDevice is not null)
            {
                ApplySourceMuteLocked(sourceDevice, false);
            }
        }

        if (keepAliveCts is not null)
        {
            keepAliveCts.Cancel();
            keepAliveThread?.Join(500);
            keepAliveCts.Dispose();
        }

        if (capture is not null)
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;
            try
            {
                capture.StopRecording();
            }
            catch
            {
            }
            capture.Dispose();
        }

        foreach (var sink in sinks)
        {
            sink.Dispose();
        }

        sourceDevice?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _watcher.Dispose();
        _enumerator.Dispose();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        lock (_gate)
        {
            if (!_running || _capture is null)
            {
                return;
            }

            if (_clickSync)
            {
                return;
            }

            var format = _capture.WaveFormat;
            var needed = format.Channels * (e.BytesRecorded / (format.Channels * Math.Max(1, format.BitsPerSample / 8)) + 64);
            if (_scratch.Length < needed)
            {
                _scratch = new float[Math.Max(needed, _scratch.Length * 2)];
            }

            var samples = PcmConvert.ToFloat(e.Buffer, e.BytesRecorded, format, _scratch);
            if (samples <= 0)
            {
                return;
            }

            var peak = 0f;
            for (var i = 0; i < samples; i++)
            {
                var magnitude = Math.Abs(_scratch[i]);
                if (magnitude > peak)
                {
                    peak = magnitude;
                }
            }

            _capturePeak = Math.Max(peak, _capturePeak * 0.8f);
            _idleFeeding = false;
            _fedFrames += samples / format.Channels;

            foreach (var sink in _sinks.Values)
            {
                sink.Push(_scratch, samples);
            }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is null)
        {
            return;
        }

        Stop();
        Stopped?.Invoke(this, EventArgs.Empty);
    }

    private void FillClick(float[] buffer, int frames, int channels, int rate)
    {
        var period = Math.Max(1, rate / 2);
        var clickLength = Math.Max(1, rate / 100);

        for (var i = 0; i < frames; i++)
        {
            var index = _fedFrames + i;
            var phase = index % period;
            var value = 0f;

            if (phase < clickLength)
            {
                var t = phase / (double)rate;
                var envelope = 1.0 - phase / (double)clickLength;
                value = (float)(Math.Sin(2 * Math.PI * 1000 * t) * envelope * envelope * 0.55);
            }

            var offset = i * channels;
            for (var channel = 0; channel < channels; channel++)
            {
                buffer[offset + channel] = value;
            }
        }

        _capturePeak *= 0.8f;
    }

    private void KeepAliveLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Thread.Sleep(KeepAliveIntervalMs);

            lock (_gate)
            {
                if (!_running || _capture is null)
                {
                    continue;
                }

                var format = _capture.WaveFormat;
                var rate = format.SampleRate;
                var channels = format.Channels;
                var expected = (long)(_feedClock.Elapsed.TotalSeconds * rate);
                var deficit = expected - _fedFrames;
                if (deficit <= 0)
                {
                    continue;
                }

                var frames = (int)Math.Min(deficit, rate / 10);
                if (frames <= 0)
                {
                    continue;
                }

                var samples = frames * channels;
                if (_scratch.Length < samples)
                {
                    _scratch = new float[Math.Max(samples, _scratch.Length * 2)];
                }

                if (_clickSync)
                {
                    FillClick(_scratch, frames, channels, rate);
                }
                else
                {
                    var deficitMs = deficit * 1000.0 / rate;
                    if (deficitMs >= IdleThresholdMs)
                    {
                        _idleFeeding = true;
                    }

                    if (!_idleFeeding)
                    {
                        continue;
                    }

                    Array.Clear(_scratch, 0, samples);
                    _capturePeak *= 0.6f;
                }

                _fedFrames += frames;

                foreach (var sink in _sinks.Values)
                {
                    sink.Push(_scratch, samples);
                }
            }
        }
    }

    private void StartSinkLocked(string deviceId)
    {
        if (_sinks.ContainsKey(deviceId) || _capture is null)
        {
            return;
        }

        try
        {
            var device = _enumerator.GetDevice(deviceId);
            var sink = new SinkPipeline(device, _capture.WaveFormat);
            var config = Config(deviceId);
            sink.SetVolume(config.Volume);
            sink.SetMuted(config.Muted);
            sink.SetDelayMs(config.DelayMs);
            sink.Start();
            _sinks[deviceId] = sink;
            _errors.Remove(deviceId);
        }
        catch (Exception ex)
        {
            _errors[deviceId] = ex.Message;
        }
    }

    private void StopSinkLocked(string deviceId)
    {
        if (_sinks.Remove(deviceId, out var sink))
        {
            sink.Dispose();
        }
    }

    private SinkConfig Config(string deviceId)
    {
        if (!_configs.TryGetValue(deviceId, out var config))
        {
            config = new SinkConfig();
            _configs[deviceId] = config;
        }
        return config;
    }
}
