using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SoundShare.Engine.Dsp;
using SoundShare.Engine.Models;
using SoundShare.Engine.Network;
using SoundShare.Engine.Spatial;

namespace SoundShare.Engine.Audio;

public sealed class FanOutEngine : IDisposable
{
    private sealed class SinkConfig
    {
        public bool Enabled;
        public float Volume = 1.0f;
        public int DelayMs;
        public bool Muted;
        public OutputRole Role = OutputRole.Mirror;
        public bool HasRoomPosition;
        public float RoomX;
        public float RoomY;
        public float RoomZ;
    }

    private readonly record struct SinkConfigSnapshot(
        float Volume,
        int DelayMs,
        bool Muted,
        OutputRole Role,
        bool HasRoomPosition,
        float RoomX,
        float RoomY,
        float RoomZ);

    private sealed record DeviceSnapshot(IReadOnlyList<AudioEndpointInfo> Devices, string? DefaultDeviceId);

    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly DeviceWatcher _watcher;
    private readonly object _lifecycleGate = new();
    private readonly object _stateGate = new();
    private readonly object _captureGate = new();
    private readonly object _muteGate = new();
    private readonly Dictionary<string, SinkPipeline> _sinks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SinkConfig> _configs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _pendingDisposals = new(StringComparer.OrdinalIgnoreCase);

    private volatile SinkPipeline[] _activeSinks = Array.Empty<SinkPipeline>();
    private volatile DeviceSnapshot _deviceSnapshot;
    private volatile DspSettings _dspSettings = DspSettings.Default;
    private volatile SpatialSettings _spatialSettings = SpatialSettings.Default;
    private readonly AudioStreamServer _networkStream = new();
    private readonly RelayServer _relayServer = new();
    private volatile OutputRole _networkRole = OutputRole.Mirror;

    public const int MaxDirectBluetoothOutputs = 4;

    private WasapiLoopbackCapture? _capture;
    private WaveFormat? _captureFormat;
    private float[] _scratch = new float[16_384];
    private float _capturePeak;
    private bool _running;
    private int _disposed;
    private long _sessionId;
    private string? _sourceId;
    private Thread? _keepAliveThread;
    private CancellationTokenSource? _keepAliveCts;
    private readonly Stopwatch _feedClock = new();
    private long _fedFrames;
    private bool _idleFeeding;
    private volatile bool _clickSync;
    private RoomClickProbe? _roomClickProbe;
    private MMDevice? _sourceDevice;
    private bool _sourceWasMuted;
    private bool _appliedSourceMute;
    private bool _muteSource;

    private const int KeepAliveIntervalMs = 10;
    private const int IdleThresholdMs = 35;

    public FanOutEngine()
    {
        _watcher = new DeviceWatcher(_enumerator);
        _watcher.Changed += (_, _) => DevicesChanged?.Invoke(this, EventArgs.Empty);
        var devices = AudioDeviceCatalog.EnumerateRenderDevices(out var defaultId);
        _deviceSnapshot = new DeviceSnapshot(devices, defaultId);
    }

    public event EventHandler? DevicesChanged;

    public event EventHandler? Stopped;

    public IReadOnlyList<AudioEndpointInfo> Devices => _deviceSnapshot.Devices;

    public string? DefaultDeviceId => _deviceSnapshot.DefaultDeviceId;

    public bool IsRunning
    {
        get
        {
            lock (_stateGate)
            {
                return _running;
            }
        }
    }

    public string? SourceDeviceId
    {
        get
        {
            lock (_stateGate)
            {
                return _sourceId;
            }
        }
    }

    public void RefreshDevices()
    {
        var devices = AudioDeviceCatalog.EnumerateRenderDevices(out var defaultId);
        _deviceSnapshot = new DeviceSnapshot(devices, defaultId);
    }

    public bool SinkEnabled(string deviceId)
    {
        lock (_stateGate)
        {
            return Config(deviceId).Enabled;
        }
    }

    public float SinkVolume(string deviceId)
    {
        lock (_stateGate)
        {
            return Config(deviceId).Volume;
        }
    }

    public int SinkDelayMs(string deviceId)
    {
        lock (_stateGate)
        {
            return Config(deviceId).DelayMs;
        }
    }

    public bool SinkMuted(string deviceId)
    {
        lock (_stateGate)
        {
            return Config(deviceId).Muted;
        }
    }

    public OutputRole SinkRole(string deviceId)
    {
        lock (_stateGate)
        {
            return Config(deviceId).Role;
        }
    }

    public int EnabledBluetoothCount
    {
        get
        {
            var devices = _deviceSnapshot.Devices;
            lock (_stateGate)
            {
                var count = 0;
                foreach (var device in devices)
                {
                    if (device.IsBluetooth && _configs.TryGetValue(device.Id, out var cfg) && cfg.Enabled)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    public void SetSinkEnabled(string deviceId, bool enabled) =>
        TrySetSinkEnabled(deviceId, enabled, out _);

    public bool TrySetSinkEnabled(string deviceId, bool enabled, out string? error)
    {
        error = null;
        SinkConfigSnapshot? startConfig = null;
        WaveFormat? format = null;
        long sessionId;

        var devices = _deviceSnapshot.Devices;
        var isBluetooth = devices.Any(d => d.IsBluetooth && string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));

        lock (_stateGate)
        {
            var config = Config(deviceId);
            if (config.Enabled == enabled)
            {
                return true;
            }

            if (enabled && isBluetooth)
            {
                var activeBt = 0;
                foreach (var device in devices)
                {
                    if (device.IsBluetooth && _configs.TryGetValue(device.Id, out var cfg) && cfg.Enabled)
                    {
                        activeBt++;
                    }
                }

                if (activeBt >= MaxDirectBluetoothOutputs)
                {
                    error = $"Direct Bluetooth limit reached ({MaxDirectBluetoothOutputs} max per PC). Start the Relay Server and connect extra Bluetooth devices to a client PC or phone.";
                    return false;
                }
            }

            config.Enabled = enabled;
            _errors.Remove(deviceId);

            if (!_running || _captureFormat is null)
            {
                return true;
            }

            if (enabled)
            {
                if (_sinks.ContainsKey(deviceId))
                {
                    return true;
                }

                startConfig = new SinkConfigSnapshot(
                    config.Volume,
                    config.DelayMs,
                    config.Muted,
                    config.Role,
                    config.HasRoomPosition,
                    config.RoomX,
                    config.RoomY,
                    config.RoomZ);
                format = _captureFormat;
                sessionId = _sessionId;
            }
            else
            {
                var removed = RemoveSinkLocked(deviceId);
                if (removed is not null)
                {
                    ScheduleSinkDisposalLocked(deviceId, removed);
                }
                return true;
            }
        }

        if (startConfig is not null && format is not null)
        {
            StartSinkOutsideLock(deviceId, format, startConfig.Value, sessionId);
        }

        return true;
    }

    public void SetSinkVolume(string deviceId, float volume)
    {
        SinkPipeline? sink;
        var clamped = Math.Clamp(volume, 0f, 1.5f);
        lock (_stateGate)
        {
            Config(deviceId).Volume = clamped;
            _sinks.TryGetValue(deviceId, out sink);
        }

        sink?.SetVolume(clamped);
    }

    public void SetSinkDelay(string deviceId, int milliseconds)
    {
        SinkPipeline? sink;
        var delay = Math.Clamp(milliseconds, 0, 500);
        lock (_stateGate)
        {
            Config(deviceId).DelayMs = delay;
            _sinks.TryGetValue(deviceId, out sink);
        }

        sink?.SetDelayMs(delay);
    }

    public void SetSinkMuted(string deviceId, bool muted)
    {
        SinkPipeline? sink;
        lock (_stateGate)
        {
            Config(deviceId).Muted = muted;
            _sinks.TryGetValue(deviceId, out sink);
        }

        sink?.SetMuted(muted);
    }

    public void SetSinkRole(string deviceId, OutputRole role)
    {
        var safe = Enum.IsDefined(role) ? role : OutputRole.Mirror;
        SinkPipeline? sink;
        lock (_stateGate)
        {
            Config(deviceId).Role = safe;
            _sinks.TryGetValue(deviceId, out sink);
        }

        sink?.SetRole(safe);
    }

    public void SetSinkRoomPosition(string deviceId, float x, float y, float z)
    {
        var c = new RoomCoordinate(x, y, z).Clamped();
        SinkPipeline? sink;
        lock (_stateGate)
        {
            var cfg = Config(deviceId);
            cfg.HasRoomPosition = true;
            cfg.RoomX = c.X;
            cfg.RoomY = c.Y;
            cfg.RoomZ = c.Z;
            _sinks.TryGetValue(deviceId, out sink);
        }

        sink?.SetRoomPosition(c.X, c.Y, c.Z);
    }

    public SinkStats GetSinkStats(string deviceId)
    {
        SinkPipeline? sink;
        bool enabled;
        string? error;

        lock (_stateGate)
        {
            enabled = Config(deviceId).Enabled;
            _sinks.TryGetValue(deviceId, out sink);
            _errors.TryGetValue(deviceId, out error);
        }

        if (sink is not null)
        {
            return sink.GetStats(enabled);
        }

        return new SinkStats(
            enabled,
            error is null ? SinkState.Stopped : SinkState.Error,
            0f,
            0,
            0,
            0,
            error);
    }

    public EngineStats GetEngineStats()
    {
        lock (_stateGate)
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
                Math.Clamp(Volatile.Read(ref _capturePeak), 0f, 1f),
                active,
                _captureFormat?.SampleRate ?? 0,
                _captureFormat?.Channels ?? 0,
                0);
        }
    }

    public void Start(string sourceDeviceId)
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            StopCore();

            MMDevice source;
            try
            {
                source = _enumerator.GetDevice(sourceDeviceId);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("The capture source is no longer available.", ex);
            }

            WasapiLoopbackCapture capture;
            try
            {
                capture = new WasapiLoopbackCapture(source);
            }
            catch
            {
                source.Dispose();
                throw;
            }

            long sessionId;
            WaveFormat format;
            List<(string Id, SinkConfigSnapshot Config)> toStart = new();

            lock (_stateGate)
            {
                sessionId = Interlocked.Increment(ref _sessionId);
                format = capture.WaveFormat;
                _capture = capture;
                _captureFormat = format;
                _sourceId = sourceDeviceId;
                _sourceDevice = source;
                _running = true;

                foreach (var pair in _configs)
                {
                    if (pair.Value.Enabled)
                    {
                        toStart.Add((pair.Key, new SinkConfigSnapshot(
                    pair.Value.Volume,
                    pair.Value.DelayMs,
                    pair.Value.Muted,
                    pair.Value.Role,
                    pair.Value.HasRoomPosition,
                    pair.Value.RoomX,
                    pair.Value.RoomY,
                    pair.Value.RoomZ)));
                    }
                }
            }

            capture.DataAvailable += (_, e) => OnDataAvailable(e, sessionId);
            capture.RecordingStopped += (_, e) => OnRecordingStopped(e, sessionId);

            lock (_captureGate)
            {
                _scratch = new float[Math.Max(16_384, format.SampleRate * format.Channels / 4)];
                _fedFrames = 0;
                _idleFeeding = false;
                Volatile.Write(ref _capturePeak, 0f);
                _feedClock.Restart();
            }

            if (Volatile.Read(ref _muteSource))
            {
                ApplySourceMute(source, true);
            }

            try
            {
                capture.StartRecording();
            }
            catch
            {
                StopCore();
                throw;
            }

            foreach (var item in toStart)
            {
                StartSinkOutsideLock(item.Id, format, item.Config, sessionId);
            }

            var cts = new CancellationTokenSource();
            var token = cts.Token;
            var thread = new Thread(() => KeepAliveLoop(token, sessionId))
            {
                IsBackground = true,
                Name = "SoundShare.KeepAlive"
            };

            lock (_stateGate)
            {
                if (_sessionId == sessionId && _running)
                {
                    _keepAliveCts = cts;
                    _keepAliveThread = thread;
                    thread.Start();
                    return;
                }
            }

            cts.Dispose();
        }
    }

    public bool MuteSource
    {
        get => Volatile.Read(ref _muteSource);
        set
        {
            Volatile.Write(ref _muteSource, value);
            lock (_muteGate)
            {
                MMDevice? sourceDevice;
                lock (_stateGate)
                {
                    sourceDevice = _running ? _sourceDevice : null;
                }

                if (sourceDevice is not null)
                {
                    ApplySourceMuteLocked(sourceDevice, value);
                }
            }
        }
    }

    private void ApplySourceMute(MMDevice device, bool mute)
    {
        // Guarded outside _stateGate/_captureGate so COM calls never stall audio callbacks.
        lock (_muteGate)
        {
            lock (_stateGate)
            {
                if (!ReferenceEquals(_sourceDevice, device))
                {
                    return;
                }
            }

            ApplySourceMuteLocked(device, mute);
        }
    }

    public IReadOnlyDictionary<string, float> CapturedVolumes
    {
        get
        {
            lock (_stateGate)
            {
                var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in _sinks)
                {
                    var volume = pair.Value.OriginalEndpointVolume;
                    if (volume >= 0f)
                    {
                        result[pair.Key] = volume;
                    }
                }

                return result;
            }
        }
    }

    public void RestoreEndpointVolume(string deviceId, float volume)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(deviceId);
            device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(volume, 0f, 1f);
        }
        catch
        {
        }
    }

    private void ApplySourceMuteLocked(MMDevice device, bool mute)
    {
        try
        {
            var volume = device.AudioEndpointVolume;
            if (mute)
            {
                if (!_appliedSourceMute)
                {
                    _sourceWasMuted = volume.Mute;
                    volume.Mute = true;
                    _appliedSourceMute = true;
                }
            }
            else if (_appliedSourceMute)
            {
                volume.Mute = _sourceWasMuted;
                _appliedSourceMute = false;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FanOutEngine] ApplySourceMute({mute}) failed: {ex.Message}");
        }
    }

    public void SetClickSync(bool enabled)
    {
        lock (_captureGate)
        {
            _clickSync = enabled;
            foreach (var sink in _activeSinks)
            {
                sink.SetBypassProcessing(enabled || _roomClickProbe is not null);
            }
        }
    }

    public bool ClickSync => _clickSync;

    public DspSettings DspSettings => _dspSettings;

    public void SetDsp(DspSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var clamped = settings.Clamped();
        _dspSettings = clamped;

        var sinks = _activeSinks;
        foreach (var sink in sinks)
        {
            sink.SetDsp(clamped);
        }
    }

    public SpatialSettings SpatialSettings => _spatialSettings;

    public void SetSpatial(SpatialSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var clamped = settings.Clamped();
        _spatialSettings = clamped;

        var sinks = _activeSinks;
        foreach (var sink in sinks)
        {
            sink.SetSpatial(clamped);
        }
    }

    public void StartNetworkStream(string host, int port, OutputRole role = OutputRole.Mirror)
    {
        _networkRole = Enum.IsDefined(role) ? role : OutputRole.Mirror;
        _networkStream.Start(host, port);
    }

    public void StopNetworkStream() => _networkStream.Stop();

    public NetworkStreamStats GetNetworkStreamStats() => _networkStream.GetStats();

    public void StartRelayServer(int port = RelayServer.DefaultPort, string? password = null) =>
        _relayServer.Start(port, password);

    public void StopRelayServer() => _relayServer.Stop();

    public RelayServerStats GetRelayServerStats() => _relayServer.GetStats();

    public RelayServer RelayServer => _relayServer;

    public bool SetRelayClientSpatial(string clientId, OutputRole role, float x, float y, float z) =>
        _relayServer.SetClientSpatial(clientId, role, x, y, z);

    public bool SetRelayClientSyncDelay(string clientId, int delayMs) =>
        _relayServer.SetClientSyncDelay(clientId, delayMs);

    public bool SetRelayClientLabel(string clientId, string label) =>
        _relayServer.SetClientLabel(clientId, label);

    public bool SetRelayClientGain(string clientId, float gain) =>
        _relayServer.SetClientGain(clientId, gain);

    public bool DisconnectRelayClient(string clientId) =>
        _relayServer.DisconnectClient(clientId);

    public Task<bool> PlayChirpOnRelayClientAsync(string clientId, CancellationToken token)
    {
        var chirp = LatencyMeasurer.BuildChirp(48000, 350, 300, 3500);
        return _relayServer.PlayChirpOnClientAsync(clientId, chirp, 48000, token, trailingSilenceMs: 120);
    }

    public Task<LatencyMeasurement[]> MeasureRoomClicksAsync(RoomClickTarget[] targets, string micId, CancellationToken token) =>
        RoomClickProbe.RecordAsync(targets, micId, () => PlayRoomClickProbeAsync(targets, together: false, token), token);

    public Task PlayAlignedRoomClickAsync(RoomClickTarget[] targets, CancellationToken token) =>
        PlayRoomClickProbeAsync(targets, together: true, token);

    private async Task PlayRoomClickProbeAsync(RoomClickTarget[] targets, bool together, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Length < 2)
        {
            throw new ArgumentException("Select at least two outputs for click alignment.", nameof(targets));
        }

        long sessionId;
        WaveFormat format;
        var localSinks = new SinkPipeline?[targets.Length];
        lock (_stateGate)
        {
            format = _captureFormat ?? throw new InvalidOperationException("Start sharing before testing room clicks.");
            sessionId = _sessionId;
            for (var i = 0; i < targets.Length; i++)
            {
                var target = targets[i];
                if (!target.IsRelayClient && !_sinks.TryGetValue(target.Id, out localSinks[i]))
                {
                    throw new InvalidOperationException($"{target.Name} is no longer playing.");
                }
            }
        }

        var probe = new RoomClickProbe(format, targets, localSinks, together);
        lock (_captureGate)
        {
            token.ThrowIfCancellationRequested();
            if (Interlocked.Read(ref _sessionId) != sessionId || _roomClickProbe is not null)
            {
                throw new InvalidOperationException("The sharing session changed or a click test is already running.");
            }

            _roomClickProbe = probe;
            foreach (var sink in _activeSinks)
            {
                sink.SetBypassProcessing(true);
            }
        }

        try
        {
            var slots = together ? 1 : targets.Length;
            var deadline = TimeSpan.FromMilliseconds(5000 + RoomClickProbe.LeadInMs + slots * RoomClickProbe.SlotMs);
            await probe.Completion.Task.WaitAsync(deadline, token).ConfigureAwait(false);
        }
        finally
        {
            lock (_captureGate)
            {
                if (ReferenceEquals(_roomClickProbe, probe))
                {
                    _roomClickProbe = null;
                    foreach (var sink in _activeSinks)
                    {
                        sink.SetBypassProcessing(_clickSync);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Plays a pure Left-only or Right-only test chirp through matching devices.
    /// </summary>
    public Task PlayStereoTestToneAsync(bool isLeft, CancellationToken token) =>
        PlayDirectionalTestToneAsync(isLeft ? RoomTestZone.Left : RoomTestZone.Right, token);

    /// <summary>
    /// Plays a signature test chirp strictly on local AND Wi-Fi devices matching the given
    /// 3D directional zone (Left, Right, Front, Back, Top, Bottom, Center).
    /// Returns the number of devices that matched and played.
    /// </summary>
    public async Task<int> PlayDirectionalTestToneAsync(RoomTestZone zone, CancellationToken token)
    {
        const int sampleRate = 48000;
        var (startHz, endHz) = RoomPlacementHelper.TestZoneFrequency(zone);
        var chirp = LatencyMeasurer.BuildChirp(sampleRate, 460, startHz, endHz);
        var wifiTask = _relayServer.PlayDirectionalTestToneAsync(zone, chirp, sampleRate, token, trailingSilenceMs: 120);

        List<(string Id, float Gain)> localTargets;
        lock (_stateGate)
        {
            localTargets = _configs
                .Where(p =>
                    p.Value.Enabled &&
                    p.Value.HasRoomPosition &&
                    RoomPlacementHelper.MatchesTestZone(
                        zone,
                        p.Value.Role,
                        new RoomCoordinate(p.Value.RoomX, p.Value.RoomY, p.Value.RoomZ)))
                .Select(p => (p.Key, p.Value.Volume))
                .ToList();
        }

        var localTasks = localTargets.Select(t => Task.Run(() =>
        {
            try
            {
                using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
                using var device = enumerator.GetDevice(t.Id);
                using var player = new NAudio.Wave.WasapiOut(device, NAudio.CoreAudioApi.AudioClientShareMode.Shared, false, 30);
                var fmt = device.AudioClient.MixFormat;
                var rate = fmt.SampleRate;
                var devChirp = rate == sampleRate
                    ? chirp
                    : LatencyMeasurer.BuildChirp(rate, 460, startHz, endHz);
                var stereo = new float[devChirp.Length * 2];
                for (var i = 0; i < devChirp.Length; i++)
                {
                    var sample = Math.Clamp(devChirp[i] * t.Gain, -1f, 1f);
                    stereo[i * 2] = sample;
                    stereo[i * 2 + 1] = sample;
                }

                var provider = new StereoFloatTestProvider(stereo, fmt);
                player.Init(provider);
                player.Play();
                _ = token.WaitHandle.WaitOne(600);
                player.Stop();
            }
            catch
            {
            }
        }, token)).ToList();

        await Task.WhenAll(localTasks).ConfigureAwait(false);
        var wifiCount = await wifiTask.ConfigureAwait(false);
        return localTargets.Count + wifiCount;
    }

    private sealed class StereoFloatTestProvider(float[] stereo, WaveFormat format) : IWaveProvider
    {
        private int _frame;
        private readonly int _totalFrames = stereo.Length / 2;

        public WaveFormat WaveFormat => format;

        public int Read(byte[] buffer, int offset, int count)
        {
            var frameBytes = format.BlockAlign;
            var frames = count / frameBytes;
            var bps = format.BitsPerSample / 8;
            for (var f = 0; f < frames; f++)
            {
                var l = _frame < _totalFrames ? stereo[_frame * 2] : 0f;
                var r = _frame < _totalFrames ? stereo[_frame * 2 + 1] : 0f;
                for (var ch = 0; ch < format.Channels; ch++)
                {
                    var sample = ch == 0 ? l : ch == 1 ? r : 0.5f * (l + r);
                    PcmConvert.WriteSample(buffer, offset + f * frameBytes + ch * bps, format, sample);
                }
                _frame++;
            }
            return count;
        }
    }

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            StopCore();
        }
    }

    private void StopCore()
    {
        WasapiLoopbackCapture? capture;
        SinkPipeline[] sinks;
        Task[] pendingDisposals;
        CancellationTokenSource? keepAliveCts;
        Thread? keepAliveThread;
        MMDevice? sourceDevice;

        lock (_stateGate)
        {
            Interlocked.Increment(ref _sessionId);
            capture = _capture;
            _capture = null;
            _captureFormat = null;
            sinks = _sinks.Values.ToArray();
            _sinks.Clear();
            pendingDisposals = _pendingDisposals.Values.ToArray();
            _pendingDisposals.Clear();
            _activeSinks = Array.Empty<SinkPipeline>();
            _running = false;
            _sourceId = null;
            _clickSync = false;
            keepAliveCts = _keepAliveCts;
            _keepAliveCts = null;
            keepAliveThread = _keepAliveThread;
            _keepAliveThread = null;
            sourceDevice = _sourceDevice;
            _sourceDevice = null;
        }

        Volatile.Write(ref _capturePeak, 0f);

        lock (_captureGate)
        {
            _roomClickProbe?.Completion.TrySetException(new InvalidOperationException("Sharing stopped during the click test."));
            _roomClickProbe = null;
        }

        if (keepAliveCts is not null)
        {
            keepAliveCts.Cancel();
            if (keepAliveThread is not null && keepAliveThread != Thread.CurrentThread)
            {
                keepAliveThread.Join(500);
            }
            keepAliveCts.Dispose();
        }

        if (capture is not null)
        {
            try
            {
                capture.StopRecording();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[FanOutEngine] capture stop failed: {ex.Message}");
            }
            capture.Dispose();
        }

        foreach (var sink in sinks)
        {
            sink.Dispose();
        }

        if (pendingDisposals.Length > 0)
        {
            try
            {
                Task.WaitAll(pendingDisposals, 1000);
            }
            catch (AggregateException)
            {
            }
        }

        lock (_muteGate)
        {
            if (sourceDevice is not null)
            {
                ApplySourceMuteLocked(sourceDevice, false);
                sourceDevice.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        _relayServer.Dispose();
        _networkStream.Dispose();
        _watcher.Dispose();
        _enumerator.Dispose();
    }

    private void OnDataAvailable(WaveInEventArgs e, long sessionId)
    {
        WaveFormat? format;
        SinkPipeline[] sinks;

        lock (_stateGate)
        {
            if (!_running || _sessionId != sessionId || _captureFormat is null)
            {
                return;
            }

            format = _captureFormat;
            sinks = _activeSinks;
        }

        if (_clickSync || e.BytesRecorded <= 0)
        {
            return;
        }

        lock (_captureGate)
        {
            if (Interlocked.Read(ref _sessionId) != sessionId || _clickSync || _roomClickProbe is not null)
            {
                return;
            }

            var bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
            var needed = format.Channels * (e.BytesRecorded / (format.Channels * bytesPerSample) + 64);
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
                var sample = _scratch[i];
                if (!float.IsFinite(sample))
                {
                    _scratch[i] = 0f;
                    continue;
                }

                var magnitude = MathF.Abs(sample);
                if (magnitude > peak)
                {
                    peak = magnitude;
                }
            }

            var previousPeak = Volatile.Read(ref _capturePeak);
            Volatile.Write(ref _capturePeak, Math.Max(peak, previousPeak * 0.8f));
            _idleFeeding = false;
            _fedFrames += samples / format.Channels;

            foreach (var sink in sinks)
            {
                sink.Push(_scratch, samples);
            }

            if (_networkStream.IsActive)
            {
                _networkStream.SendFloatSamples(_scratch, samples, format.SampleRate, format.Channels, _networkRole);
            }

            if (_relayServer.ClientCount > 0)
            {
                _relayServer.BroadcastFloatSamples(_scratch, samples, format.SampleRate, format.Channels, OutputRole.Mirror);
            }
        }
    }

    private void OnRecordingStopped(StoppedEventArgs e, long sessionId)
    {
        if (e.Exception is null)
        {
            return;
        }

        // Never dispose capture synchronously from its own RecordingStopped callback thread.
        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var stoppedCurrent = false;
            lock (_lifecycleGate)
            {
                lock (_stateGate)
                {
                    if (!_running || _sessionId != sessionId)
                    {
                        return;
                    }
                }

                StopCore();
                stoppedCurrent = true;
            }

            if (stoppedCurrent)
            {
                Stopped?.Invoke(this, EventArgs.Empty);
            }
        });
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

        var prev = Volatile.Read(ref _capturePeak);
        Volatile.Write(ref _capturePeak, prev * 0.8f);
    }

    private void KeepAliveLoop(CancellationToken token, long sessionId)
    {
        while (!token.IsCancellationRequested)
        {
            if (token.WaitHandle.WaitOne(KeepAliveIntervalMs))
            {
                break;
            }

            WaveFormat? format;
            SinkPipeline[] sinks;
            lock (_stateGate)
            {
                if (!_running || _sessionId != sessionId || _captureFormat is null)
                {
                    continue;
                }

                format = _captureFormat;
                sinks = _activeSinks;
            }

            lock (_captureGate)
            {
                if (Interlocked.Read(ref _sessionId) != sessionId)
                {
                    continue;
                }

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

                if (_roomClickProbe is { } probe)
                {
                    var probeFrames = probe.Fill(_scratch, frames, channels, out var targetIndex);
                    var probeSamples = probeFrames * channels;
                    var together = targetIndex >= 0 && probe.Together;
                    var localTarget = targetIndex >= 0 ? probe.LocalSinks[targetIndex] : null;
                    var relayTarget = targetIndex >= 0 && probe.Targets[targetIndex].IsRelayClient
                        ? probe.Targets[targetIndex].Id : null;

                    _fedFrames += probeFrames;
                    foreach (var sink in sinks)
                    {
                        var audible = together ? Array.IndexOf(probe.LocalSinks, sink) >= 0 : ReferenceEquals(sink, localTarget);
                        sink.Push(audible ? _scratch : probe.Silence, probeSamples);
                    }
                    _relayServer.BroadcastRoomClickSamples(_scratch, probeSamples, rate, channels, relayTarget,
                        together ? probe.RelayTargets : null);
                    if (probe.Finished)
                    {
                        probe.Completion.TrySetResult();
                    }
                    continue;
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
                    var prev = Volatile.Read(ref _capturePeak);
                    Volatile.Write(ref _capturePeak, prev * 0.6f);
                }

                _fedFrames += frames;

                foreach (var sink in sinks)
                {
                    sink.Push(_scratch, samples);
                }

                // Keep Click sync identical across Wi-Fi relay & UDP clients too.
                if (_clickSync)
                {
                    if (_networkStream.IsActive)
                    {
                        _networkStream.SendFloatSamples(_scratch, samples, rate, channels, _networkRole);
                    }
                    if (_relayServer.ClientCount > 0)
                    {
                        _relayServer.BroadcastFloatSamples(_scratch, samples, rate, channels, OutputRole.Mirror);
                    }
                }
            }
        }
    }

    private void StartSinkOutsideLock(string deviceId, WaveFormat format, SinkConfigSnapshot config, long sessionId)
    {
        Task? previousDisposal;
        lock (_stateGate)
        {
            _pendingDisposals.TryGetValue(deviceId, out previousDisposal);
        }

        if (previousDisposal is not null && !previousDisposal.IsCompleted)
        {
            try
            {
                previousDisposal.Wait(1000);
            }
            catch (AggregateException)
            {
            }
        }

        MMDevice? device = null;
        SinkPipeline? sink = null;
        try
        {
            device = _enumerator.GetDevice(deviceId);
            sink = new SinkPipeline(device, format);
            device = null; // Ownership transferred to SinkPipeline.
            sink.SetDsp(_dspSettings);
            sink.SetSpatial(_spatialSettings);
            sink.SetRole(config.Role);
            if (config.HasRoomPosition)
            {
                sink.SetRoomPosition(config.RoomX, config.RoomY, config.RoomZ);
            }
            sink.SetBypassProcessing(_clickSync);
            sink.SetVolume(config.Volume);
            sink.SetMuted(config.Muted);
            sink.SetDelayMs(config.DelayMs);
            sink.Start();

            bool attached;
            SinkConfigSnapshot? latest = null;
            lock (_stateGate)
            {
                var currentConfig = Config(deviceId);
                if (_running && _sessionId == sessionId && currentConfig.Enabled && !_sinks.ContainsKey(deviceId))
                {
                    latest = new SinkConfigSnapshot(
                        currentConfig.Volume,
                        currentConfig.DelayMs,
                        currentConfig.Muted,
                        currentConfig.Role,
                        currentConfig.HasRoomPosition,
                        currentConfig.RoomX,
                        currentConfig.RoomY,
                        currentConfig.RoomZ);
                    _sinks[deviceId] = sink;
                    _activeSinks = _sinks.Values.ToArray();
                    _errors.Remove(deviceId);
                    attached = true;
                }
                else
                {
                    attached = false;
                }
            }

            if (attached && latest is not null)
            {
                sink.SetDsp(_dspSettings);
                sink.SetSpatial(_spatialSettings);
                sink.SetRole(latest.Value.Role);
                if (latest.Value.HasRoomPosition)
                {
                    sink.SetRoomPosition(latest.Value.RoomX, latest.Value.RoomY, latest.Value.RoomZ);
                }
                sink.SetBypassProcessing(_clickSync);
                sink.SetVolume(latest.Value.Volume);
                sink.SetMuted(latest.Value.Muted);
                sink.SetDelayMs(latest.Value.DelayMs);
            }
            else
            {
                sink.Dispose();
            }
        }
        catch (Exception ex)
        {
            sink?.Dispose();
            device?.Dispose();
            lock (_stateGate)
            {
                if (_sessionId == sessionId)
                {
                    _errors[deviceId] = ex.Message;
                }
            }
        }
    }

    private void ScheduleSinkDisposalLocked(string deviceId, SinkPipeline sink)
    {
        _pendingDisposals.TryGetValue(deviceId, out var prior);
        Task? disposalTask = null;
        disposalTask = Task.Run(() =>
        {
            if (prior is not null)
            {
                try
                {
                    prior.Wait(1000);
                }
                catch (AggregateException)
                {
                }
            }

            try
            {
                sink.Dispose();
            }
            finally
            {
                lock (_stateGate)
                {
                    if (_pendingDisposals.TryGetValue(deviceId, out var current) && ReferenceEquals(current, disposalTask))
                    {
                        _pendingDisposals.Remove(deviceId);
                    }
                }
            }
        });
        _pendingDisposals[deviceId] = disposalTask;
    }

    private SinkPipeline? RemoveSinkLocked(string deviceId)
    {
        if (_sinks.Remove(deviceId, out var sink))
        {
            _activeSinks = _sinks.Values.ToArray();
            return sink;
        }

        return null;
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
