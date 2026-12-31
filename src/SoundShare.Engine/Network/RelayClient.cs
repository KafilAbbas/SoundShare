using System.Net.WebSockets;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SoundShare.Engine.Audio;

namespace SoundShare.Engine.Network;

public readonly record struct RelayClientStats(
    bool Connected,
    string StatusText,
    string? TargetUrl,
    long PacketsReceived,
    int ActiveOutputs,
    int SampleRate,
    int Channels,
    string? Error)
{
    public double? PlaybackBufferMs { get; init; }
    public double? EstimatedDelayMs { get; init; }
}

/// <summary>
/// Reusable WebSocket client that authenticates with a password-protected SoundShare
/// Relay Server using the X-SoundShare-Password header and plays incoming SSAR v1
/// PCM16 audio to this machine's default output (or up to 4 local Bluetooth outputs).
/// </summary>
public sealed class RelayClient : IDisposable
{
    public const int DefaultTargetBufferMs = 80;
    public const int MinTargetBufferMs = 30;
    public const int MaxTargetBufferMs = 300;

    private const int MaxInboundMessageBytes = AudioStreamServer.MaxPacketBytes * 2;
    private const int SharedOutputLatencyMs = 30;
    private const int BluetoothOutputLatencyMs = 45;

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private string? _targetUrl;
    private string _statusText = "Disconnected";
    private string? _error;
    private bool _connected;
    private long _packetsReceived;
    private int _activeOutputs;
    private int _sampleRate;
    private int _channels;
    private double _lastPlaybackAtMs = double.NegativeInfinity;
    private double _playbackBufferMs;
    private double? _estimatedDelayMs;
    private int _disposed;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _cts is not null;
            }
        }
    }

    public static string NormalizeWebSocketUrl(string hostOrUrl, int defaultPort = RelayServer.DefaultPort)
    {
        var input = hostOrUrl.Trim();
        if (string.IsNullOrEmpty(input))
        {
            throw new ArgumentException("Host or URL is required.", nameof(hostOrUrl));
        }

        var port = defaultPort is >= 1 and <= 65535 ? defaultPort : RelayServer.DefaultPort;

        if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            var u = new Uri(input);
            var path = string.IsNullOrEmpty(u.AbsolutePath) || u.AbsolutePath == "/" ? "/ws" : u.AbsolutePath;
            return $"ws://{u.Host}:{u.Port}{path}";
        }

        if (input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var u = new Uri(input);
            var path = string.IsNullOrEmpty(u.AbsolutePath) || u.AbsolutePath == "/" ? "/ws" : u.AbsolutePath;
            return $"wss://{u.Host}:{u.Port}{path}";
        }

        if (input.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            var u = new Uri(input);
            var path = string.IsNullOrEmpty(u.AbsolutePath) || u.AbsolutePath == "/" ? "/ws" : u.AbsolutePath;
            var scheme = u.Scheme.ToLowerInvariant();
            return $"{scheme}://{u.Host}:{u.Port}{path}";
        }

        // Bare host or host:port
        if (Uri.TryCreate($"ws://{input}", UriKind.Absolute, out var bare) && !string.IsNullOrWhiteSpace(bare.Host))
        {
            var usePort = input.Contains(':') && bare.Port > 0 ? bare.Port : port;
            return $"ws://{bare.Host}:{usePort}/ws";
        }

        throw new ArgumentException($"Invalid server address: '{hostOrUrl}'.", nameof(hostOrUrl));
    }

    public void Start(string hostOrUrl, int port, string password, bool fanOutAllBluetooth = false, int targetLatencyMs = DefaultTargetBufferMs)
    {
        var trimmedPwd = password?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedPwd))
        {
            throw new ArgumentException("Server password is required.", nameof(password));
        }

        var clampedTargetMs = Math.Clamp(targetLatencyMs, MinTargetBufferMs, MaxTargetBufferMs);
        var wsUrl = NormalizeWebSocketUrl(hostOrUrl, port);
        Stop();

        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _cts = cts;
            _targetUrl = wsUrl;
            _connected = false;
            _error = null;
            _packetsReceived = 0;
            _activeOutputs = 0;
            _sampleRate = 0;
            _channels = 0;
            _statusText = "Connecting…";
            _runTask = Task.Run(() => RunLoopAsync(wsUrl, trimmedPwd, fanOutAllBluetooth, clampedTargetMs, cts.Token));
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? runTask;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            runTask = _runTask;
            _runTask = null;
            _connected = false;
            _activeOutputs = 0;
            _statusText = "Disconnected";
        }

        cts?.Cancel();
        if (runTask is not null)
        {
            try { runTask.Wait(800); } catch { }
        }
        cts?.Dispose();
    }

    public RelayClientStats GetStats()
    {
        lock (_gate)
        {
            var hasPlaybackStats = _connected && _activeOutputs > 0 && RelayClock.NowMs - _lastPlaybackAtMs < 2000;
            return new RelayClientStats(
                _connected,
                _statusText,
                _targetUrl,
                Interlocked.Read(ref _packetsReceived),
                _activeOutputs,
                _sampleRate,
                _channels,
                _error)
            {
                PlaybackBufferMs = hasPlaybackStats ? _playbackBufferMs : null,
                EstimatedDelayMs = hasPlaybackStats ? _estimatedDelayMs : null
            };
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
    }

    private async Task RunLoopAsync(string wsUrl, string password, bool fanOutAllBluetooth, int targetLatencyMs, CancellationToken token)
    {
        var retryMs = 1000;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                ws.Options.SetRequestHeader("X-SoundShare-Password", password);
                var endpoint = new Uri(wsUrl);
                await ws.ConnectAsync(endpoint, token).ConfigureAwait(false);

                SetState(connected: true, status: "Connected · live audio", error: null);
                retryMs = 1000;

                var healthUri = new UriBuilder(endpoint.Scheme == "wss" ? "https" : "http", endpoint.Host, endpoint.Port, "/health").Uri;
                await ReceiveAndPlayAsync(ws, healthUri, fanOutAllBluetooth, targetLatencyMs, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    SetState(connected: false, status: "Reconnecting…", error: null);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (WebSocketException ex) when (ex.Message.Contains("401", StringComparison.Ordinal) ||
                                                ex.Message.Contains("403", StringComparison.Ordinal))
            {
                SetState(connected: false, status: "Wrong password — access denied", error: "Wrong password.");
                break;
            }
            catch (WebSocketException ex) when (ex.Message.Contains("429", StringComparison.Ordinal))
            {
                SetState(connected: false, status: "Too many failed attempts — wait 30s", error: "Locked out (429).");
                break;
            }
            catch (Exception ex)
            {
                SetState(connected: false, status: $"Reconnecting ({retryMs / 1000.0:0.0}s)…", error: ex.Message);
                try { await Task.Delay(retryMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                retryMs = Math.Min(5000, retryMs * 2);
            }
        }

        lock (_gate)
        {
            _cts = null;
            _connected = false;
            _activeOutputs = 0;
        }
    }

    private async Task ReceiveAndPlayAsync(ClientWebSocket ws, Uri healthUri, bool fanOutAllBluetooth, int targetLatencyMs, CancellationToken token)
    {
        var recvBuffer = new byte[MaxInboundMessageBytes];
        var discardBuffer = new byte[8192];
        using var ms = new MemoryStream();
        var outputs = new List<(BufferedWaveProvider Buffer, WasapiOut Player, MMDevice? Device)>();
        var activeRate = 0;
        var activeChannels = 0;
        var blockAlign = 4;
        var targetBytes = 0;
        var maxBytes = 0;
        var lastStatsAtMs = double.NegativeInfinity;
        var clock = new RelayClock();
        using var clockCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var clockTask = clock.SynchronizeAsync(healthUri, clockCancellation.Token);

        try
        {
            while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(recvBuffer, token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    if (ms.Length + result.Count > MaxInboundMessageBytes)
                    {
                        throw new InvalidOperationException("Received oversized audio frame.");
                    }
                    ms.Write(recvBuffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    continue;
                }

                if (!AudioStreamServer.TryParseHeader(ms.GetBuffer(), (int)ms.Length, out var header))
                {
                    continue;
                }

                var payloadBytes = header.FrameCount * header.Channels * 2;
                if (header.SampleRate < 8000 || header.Channels < 1 ||
                    payloadBytes <= 0 || ms.Length < AudioStreamServer.HeaderSize + payloadBytes)
                {
                    continue;
                }

                if (header.SampleRate != activeRate || header.Channels != activeChannels)
                {
                    DisposeOutputs(outputs);
                    activeRate = (int)header.SampleRate;
                    activeChannels = header.Channels;
                    blockAlign = activeChannels * 2;
                    targetBytes = (activeRate * blockAlign * targetLatencyMs) / 1000;
                    // Allow +180 ms headroom before trimming so Wi-Fi bursts never chop waveforms.
                    maxBytes = (activeRate * blockAlign * (targetLatencyMs + 180)) / 1000;
                    outputs = CreateOutputs(new WaveFormat(activeRate, 16, activeChannels), fanOutAllBluetooth, targetLatencyMs);
                    lock (_gate)
                    {
                        _sampleRate = activeRate;
                        _channels = activeChannels;
                        _activeOutputs = outputs.Count;
                    }
                }

                var payload = ms.GetBuffer();
                var queuedAtMs = RelayClock.NowMs;
                var samplePlayback = outputs.Count > 0 && queuedAtMs - lastStatsAtMs >= 250;
                var playbackBufferMs = 0.0;
                var faded = false;
                foreach (var (buffer, _, _) in outputs)
                {
                    var trimmed = false;
                    // Smoothly trim only excess bytes (frame-aligned) on genuine runaway drift.
                    var excess = ComputeExcessTrimBytes(buffer.BufferedBytes, targetBytes, maxBytes, blockAlign);
                    while (excess > 0)
                    {
                        var step = Math.Min(excess, discardBuffer.Length);
                        step -= step % blockAlign;
                        if (step <= 0)
                        {
                            break;
                        }
                        var read = buffer.Read(discardBuffer, 0, step);
                        if (read <= 0)
                        {
                            break;
                        }
                        excess -= read;
                        trimmed = true;
                    }

                    if (trimmed && !faded)
                    {
                        faded = true;
                        ApplySoftFadeIn(payload, AudioStreamServer.HeaderSize, payloadBytes, activeChannels, fadeFrames: 64);
                    }

                    if (samplePlayback)
                    {
                        playbackBufferMs = Math.Max(playbackBufferMs, buffer.BufferedDuration.TotalMilliseconds);
                    }
                    buffer.AddSamples(payload, AudioStreamServer.HeaderSize, payloadBytes);
                }

                if (samplePlayback)
                {
                    lastStatsAtMs = queuedAtMs;
                    lock (_gate)
                    {
                        _lastPlaybackAtMs = queuedAtMs;
                        _playbackBufferMs = playbackBufferMs;
                        _estimatedDelayMs = clock.EstimateDelayMs(header.TimestampUs, queuedAtMs, playbackBufferMs);
                    }
                }

                Interlocked.Increment(ref _packetsReceived);
            }
        }
        finally
        {
            clockCancellation.Cancel();
            DisposeOutputs(outputs);
            lock (_gate)
            {
                _lastPlaybackAtMs = double.NegativeInfinity;
            }
            await clockTask.ConfigureAwait(false);
        }
    }

    private void SetState(bool connected, string status, string? error)
    {
        lock (_gate)
        {
            _connected = connected;
            _statusText = status;
            _error = error;
            if (!connected)
            {
                _activeOutputs = 0;
            }
        }
    }

    internal static int ComputeExcessTrimBytes(int bufferedBytes, int targetBytes, int maxBytes, int blockAlign)
    {
        if (blockAlign <= 0 || bufferedBytes <= maxBytes || bufferedBytes <= targetBytes)
        {
            return 0;
        }

        var excess = bufferedBytes - targetBytes;
        return excess - (excess % blockAlign);
    }

    private static void ApplySoftFadeIn(byte[] buffer, int offset, int lengthBytes, int channels, int fadeFrames)
    {
        var blockAlign = channels * 2;
        if (blockAlign <= 0 || fadeFrames <= 0)
        {
            return;
        }

        var totalFrames = lengthBytes / blockAlign;
        var ramp = Math.Min(fadeFrames, totalFrames);
        for (var f = 0; f < ramp; f++)
        {
            var gain = f / (float)ramp;
            for (var c = 0; c < channels; c++)
            {
                var idx = offset + f * blockAlign + c * 2;
                var sample = (short)(buffer[idx] | (buffer[idx + 1] << 8));
                var scaled = (short)Math.Clamp((int)(sample * gain), short.MinValue, short.MaxValue);
                buffer[idx] = (byte)(scaled & 0xFF);
                buffer[idx + 1] = (byte)((scaled >> 8) & 0xFF);
            }
        }
    }

    private static List<(BufferedWaveProvider Buffer, WasapiOut Player, MMDevice? Device)> CreateOutputs(WaveFormat format, bool fanOutAllBluetooth, int targetLatencyMs)
    {
        var list = new List<(BufferedWaveProvider, WasapiOut, MMDevice?)>();
        var maxBufferMs = Math.Clamp(targetLatencyMs * 3, 250, 750);

        if (!fanOutAllBluetooth)
        {
            var buffer = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromMilliseconds(maxBufferMs),
                DiscardOnBufferOverflow = true
            };
            // Timer-mode shared WASAPI avoids crackling on laptops/USB/Bluetooth drivers that struggle with tight event-sync.
            var player = new WasapiOut(AudioClientShareMode.Shared, useEventSync: false, latency: SharedOutputLatencyMs);
            try
            {
                player.Init(buffer);
                player.Play();
                list.Add((buffer, player, null));
            }
            catch
            {
                player.Dispose();
                throw;
            }
            return list;
        }

        using var enumerator = new MMDeviceEnumerator();
        var btIds = AudioDeviceCatalog.EnumerateRenderDevices(out _)
            .Where(d => d.IsBluetooth)
            .Select(d => d.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var count = 0;
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            if (count >= FanOutEngine.MaxDirectBluetoothOutputs || !btIds.Contains(device.ID))
            {
                device.Dispose();
                continue;
            }

            WasapiOut? player = null;
            try
            {
                var buffer = new BufferedWaveProvider(format)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(maxBufferMs),
                    DiscardOnBufferOverflow = true
                };
                player = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: false, latency: BluetoothOutputLatencyMs);
                player.Init(buffer);
                player.Play();
                list.Add((buffer, player, device));
                count++;
            }
            catch
            {
                player?.Dispose();
                device.Dispose();
            }
        }

        return list;
    }

    private static void DisposeOutputs(List<(BufferedWaveProvider Buffer, WasapiOut Player, MMDevice? Device)> outputs)
    {
        foreach (var (_, player, device) in outputs)
        {
            try { player.Stop(); } catch { }
            try { player.Dispose(); } catch { }
            device?.Dispose();
        }
        outputs.Clear();
    }
}
