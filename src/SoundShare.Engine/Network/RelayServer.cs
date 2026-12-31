using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SoundShare.Engine.Spatial;

namespace SoundShare.Engine.Network;

public readonly record struct RelayClientInfo(
    string Id,
    string RemoteEndPoint,
    long PacketsSent,
    long DroppedPackets,
    DateTime ConnectedUtc)
{
    public OutputRole Role { get; init; } = OutputRole.Mirror;
    public int SyncDelayMs { get; init; }
    public string? DisplayName { get; init; }
    public float RoomX { get; init; }
    public float RoomY { get; init; }
    public float RoomZ { get; init; }
    public float GainTrim { get; init; } = 1.0f;
    public bool IsChirping { get; init; }
}

public readonly record struct RelayServerStats(
    bool Active,
    int Port,
    string? Url,
    int ClientCount,
    long TotalPacketsSent,
    long TotalDroppedPackets,
    string? Error,
    IReadOnlyList<RelayClientInfo> Clients);

/// <summary>
/// Zero-admin built-in HTTP + RFC 6455 WebSocket audio relay server.
/// Lets phones, tablets, or companion PCs join over local Wi-Fi/LAN with mandatory
/// password authentication (PBKDF2-SHA256 + short-lived single-use session tokens
/// for browser WebSockets) so users can attach extra Bluetooth headphones/speakers to
/// clients once the host PC reaches its 4-Bluetooth-device stability limit.
/// </summary>
public sealed class RelayServer : IDisposable
{
    public const int DefaultPort = 48200;
    public const int MinPasswordLength = 4;
    public const int MaxPasswordLength = 64;
    public const int MaxClients = 32;

    private const int MaxPendingConnections = 32;
    private const int MaxTrackedAuthIps = 512;
    private const int MaxSessionTokens = 128;
    private const int MaxFailedAuthAttempts = 5;
    private const int PasswordHashIterations = 100_000;
    private const int ClientQueueCapacity = 32;
    private const int EncodeQueueCapacity = 24;
    private const int MaxHeaderBytes = 4096;
    private const int MaxClientFramePayload = 1024;
    // WebSocket runs over TCP (not UDP), so allow a full 10 ms 48 kHz stereo block (1944 B)
    // in one frame instead of splitting it into tiny 344 + 136 frame micro-buffers that crackle.
    // Stays safely below RelayClient/Android MaxInboundMessageBytes (2800 B).
    private const int MaxPacketPayload = 2400;
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private static readonly TimeSpan AuthLockoutDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AuthAttemptRetention = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SessionTokenTtl = TimeSpan.FromMinutes(5);

    private sealed class AuthAttemptState
    {
        public int FailedCount;
        public DateTime LockoutUntilUtc;
        public DateTime LastFailedUtc;
    }

    private readonly record struct SessionTokenEntry(string RemoteIp, DateTime ExpiresUtc);

    private readonly record struct BroadcastChunk(
        float[] Buffer,
        int SampleCount,
        int SampleRate,
        int Channels,
        OutputRole Role,
        ulong TimestampUs,
        bool IsRoomClick,
        string? ClickClientId,
        IReadOnlySet<string>? ClickClients);

    private sealed class ClientSession : IDisposable
    {
        public readonly string Id = Guid.NewGuid().ToString("N")[..8];
        public readonly TcpClient Tcp;
        public readonly NetworkStream Stream;
        public readonly string RemoteEndPoint;
        public readonly DateTime ConnectedUtc = DateTime.UtcNow;
        public readonly SemaphoreSlim WriteLock = new(1, 1);
        public readonly Channel<byte[]> SendQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ClientQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
        public long PacketsSent;
        public long DroppedPackets;
        public int Closed;
        public int SyncDelayMs;
        public volatile bool AppliesClientSyncDelay;
        public RelaySyncDelay? HostSyncDelay;
        public int RoleValue = (int)OutputRole.Mirror;
        public float RoomX;
        public float RoomY;
        public float RoomZ;
        public float GainTrim = 1.0f;
        public volatile string? DisplayName;
        public int IsChirping;
        public readonly object RoleLock = new();
        public RoleMatrixProcessor? RoleProcessor;
        public int RoleProcessorRate;

        public OutputRole Role
        {
            get => (OutputRole)Volatile.Read(ref RoleValue);
            set => Volatile.Write(ref RoleValue, (int)value);
        }

        public bool IsFullMirror
        {
            get
            {
                var role = Role;
                return role is OutputRole.Mirror or OutputRole.BinauralHeadphones;
            }
        }

        public ClientSession(TcpClient tcp)
        {
            Tcp = tcp;
            Tcp.NoDelay = true;
            // Keep OS TCP send buffer roomy enough (48 KB) so Wi-Fi bursts never stall or drop frames.
            Tcp.SendBufferSize = 48 * 1024;
            Stream = tcp.GetStream();
            RemoteEndPoint = tcp.Client.RemoteEndPoint?.ToString() ?? "unknown";
        }

        public void EnqueueFrame(byte[] wsFrame)
        {
            if (Volatile.Read(ref Closed) != 0)
            {
                return;
            }

            // Drop oldest deterministically so drop counters are accurate and producers never block.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (SendQueue.Writer.TryWrite(wsFrame))
                {
                    return;
                }

                if (Volatile.Read(ref Closed) != 0)
                {
                    return;
                }

                if (SendQueue.Reader.TryRead(out _))
                {
                    Interlocked.Increment(ref DroppedPackets);
                }
                else
                {
                    break;
                }
            }
        }

        public void CloseTransport()
        {
            if (Interlocked.Exchange(ref Closed, 1) != 0)
            {
                return;
            }

            SendQueue.Writer.TryComplete();
            try { Stream.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
        }

        public void Dispose()
        {
            CloseTransport();
            WriteLock.Dispose();
        }
    }

    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, ClientSession> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AuthAttemptState> _authAttempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SessionTokenEntry> _sessionTokens = new(StringComparer.Ordinal);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private Channel<BroadcastChunk>? _encodeQueue;
    private Task? _encodeTask;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private int _port = DefaultPort;
    private byte[]? _passwordSalt;
    private byte[]? _passwordHash;
    private string? _primaryUrl;
    private string? _lastError;
    private uint _sequence;
    private long _totalSent;
    private long _totalDropped;
    private int _clientCount;
    private int _pendingConnections;
    private int _disposed;

    internal TimeSpan HeaderReadTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _listener is not null;
            }
        }
    }

    public int ClientCount => Volatile.Read(ref _clientCount);

    public int BoundPort
    {
        get
        {
            lock (_gate)
            {
                return _port;
            }
        }
    }

    public string? PrimaryUrl
    {
        get
        {
            lock (_gate)
            {
                return _primaryUrl;
            }
        }
    }

    public void Start(int port = DefaultPort, string? password = null)
    {
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 0 and 65535.");
        }

        var trimmedPassword = password?.Trim() ?? string.Empty;
        if (trimmedPassword.Length < MinPasswordLength)
        {
            throw new ArgumentException($"Server password must be at least {MinPasswordLength} characters.", nameof(password));
        }

        if (trimmedPassword.Length > MaxPasswordLength)
        {
            throw new ArgumentException($"Server password must be at most {MaxPasswordLength} characters.", nameof(password));
        }

        Stop();

        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = HashPassword(trimmedPassword, salt);

        var listener = new TcpListener(IPAddress.Any, port);
        CancellationTokenSource? cts = null;
        try
        {
            listener.Start(backlog: 32);

            var actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var addresses = GetLocalLanAddresses();
            var hostIp = addresses.FirstOrDefault() ?? "127.0.0.1";
            cts = new CancellationTokenSource();

            var encodeQueue = Channel.CreateBounded<BroadcastChunk>(new BoundedChannelOptions(EncodeQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false
            });

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                _listener = listener;
                _cts = cts;
                _encodeQueue = encodeQueue;
                _port = actualPort;
                _passwordSalt = salt;
                _passwordHash = hash;
                _authAttempts.Clear();
                _sessionTokens.Clear();
                _primaryUrl = $"http://{hostIp}:{actualPort}";
                _lastError = null;
                _sequence = 0;
                _totalSent = 0;
                _totalDropped = 0;
                _clock.Restart();
                _encodeTask = Task.Run(() => BroadcastWorkerLoopAsync(encodeQueue, cts.Token));
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
            }
        }
        catch
        {
            try { listener.Stop(); } catch { }
            cts?.Dispose();
            throw;
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptTask;
        Task? encodeTask;
        Channel<BroadcastChunk>? encodeQueue;

        lock (_gate)
        {
            listener = _listener;
            _listener = null;
            cts = _cts;
            _cts = null;
            acceptTask = _acceptTask;
            _acceptTask = null;
            encodeTask = _encodeTask;
            _encodeTask = null;
            encodeQueue = _encodeQueue;
            _encodeQueue = null;
            _primaryUrl = null;
            _sessionTokens.Clear();
        }

        encodeQueue?.Writer.TryComplete();
        cts?.Cancel();
        try { listener?.Stop(); } catch { }

        foreach (var pair in _clients.ToArray())
        {
            if (_clients.TryRemove(pair.Key, out var client))
            {
                Interlocked.Decrement(ref _clientCount);
                client.Dispose();
            }
        }

        if (acceptTask is not null)
        {
            try { acceptTask.Wait(500); } catch { }
        }

        if (encodeTask is not null)
        {
            try { encodeTask.Wait(500); } catch { }
        }

        if (encodeQueue is not null)
        {
            while (encodeQueue.Reader.TryRead(out var leftover))
            {
                ArrayPool<float>.Shared.Return(leftover.Buffer);
            }
        }

        cts?.Dispose();
    }

    /// <summary>
    /// Enqueues float PCM samples onto the background relay encoder without blocking
    /// or performing packet quantization / WebSocket framing on the real-time audio thread.
    /// </summary>
    public void BroadcastFloatSamples(float[] samples, int sampleCount, int sampleRate, int channels, OutputRole role = OutputRole.Mirror) =>
        QueueSamples(samples, sampleCount, sampleRate, channels, role, isRoomClick: false, null, null);

    internal void BroadcastRoomClickSamples(float[] samples, int sampleCount, int sampleRate, int channels,
        string? clickClientId, IReadOnlySet<string>? clickClients) =>
        QueueSamples(samples, sampleCount, sampleRate, channels, OutputRole.Mirror, isRoomClick: true, clickClientId, clickClients);

    private void QueueSamples(float[] samples, int sampleCount, int sampleRate, int channels, OutputRole role,
        bool isRoomClick, string? clickClientId, IReadOnlySet<string>? clickClients)
    {
        if (Volatile.Read(ref _clientCount) <= 0 || sampleCount <= 0 || sampleRate <= 0 || channels <= 0)
        {
            return;
        }

        var clampedSamples = Math.Min(sampleCount, samples.Length);
        var totalFrames = clampedSamples / channels;
        if (totalFrames <= 0)
        {
            return;
        }

        var queue = _encodeQueue;
        if (queue is null)
        {
            return;
        }

        var usableSamples = totalFrames * channels;
        // The capture callback delivers a block at once. Backdate its first sample by the block duration.
        var timestampUs = (ulong)Math.Max(0, _clock.Elapsed.TotalMicroseconds - totalFrames * 1_000_000.0 / sampleRate);
        var rented = ArrayPool<float>.Shared.Rent(usableSamples);
        samples.AsSpan(0, usableSamples).CopyTo(rented);

        var chunk = new BroadcastChunk(rented, usableSamples, sampleRate, channels, role, timestampUs,
            isRoomClick, clickClientId, clickClients);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (queue.Writer.TryWrite(chunk))
            {
                return;
            }

            if (queue.Reader.TryRead(out var dropped))
            {
                ArrayPool<float>.Shared.Return(dropped.Buffer);
                Interlocked.Increment(ref _totalDropped);
            }
            else
            {
                break;
            }
        }

        ArrayPool<float>.Shared.Return(rented);
    }

    private async Task BroadcastWorkerLoopAsync(Channel<BroadcastChunk> queue, CancellationToken token)
    {
        try
        {
            await foreach (var chunk in queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    EncodeAndFanOutChunk(chunk);
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(chunk.Buffer);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            lock (_gate) { _lastError = ex.Message; }
        }
        finally
        {
            while (queue.Reader.TryRead(out var leftover))
            {
                ArrayPool<float>.Shared.Return(leftover.Buffer);
            }
        }
    }

    private void EncodeAndFanOutChunk(in BroadcastChunk chunk)
    {
        if (Volatile.Read(ref _clientCount) <= 0)
        {
            return;
        }

        var channels = chunk.Channels;
        var sampleRate = chunk.SampleRate;
        var wireChannels = Math.Min(channels, 2);
        var totalFrames = chunk.SampleCount / channels;
        if (totalFrames <= 0)
        {
            return;
        }

        var frameBytes = wireChannels * 2;
        var maxFramesPerPacket = Math.Max(1, (MaxPacketPayload - AudioStreamServer.HeaderSize) / frameBytes);

        // Downmix multi-channel beds cleanly to stereo via BedRouter so every client gets balanced sound.
        float[]? stereoScratch = null;
        ReadOnlySpan<float> sourceSpan;
        int effectiveChannels;

        if (channels >= 6)
        {
            stereoScratch = ArrayPool<float>.Shared.Rent(totalFrames * 2);
            var span = stereoScratch.AsSpan(0, totalFrames * 2);
            for (var f = 0; f < totalFrames; f++)
            {
                BedRouter.RouteFrame(
                    chunk.Buffer.AsSpan(f * channels, channels),
                    channels,
                    OutputRole.Mirror,
                    span.Slice(f * 2, 2));
            }
            sourceSpan = span;
            effectiveChannels = 2;
        }
        else
        {
            sourceSpan = chunk.Buffer.AsSpan(0, totalFrames * channels);
            effectiveChannels = channels;
        }

        var ssarBuffer = ArrayPool<byte>.Shared.Rent(MaxPacketPayload);
        float[]? clientStereoScratch = null;
        try
        {
            var frameOffset = 0;

            while (frameOffset < totalFrames)
            {
                var frames = Math.Min(maxFramesPerPacket, totalFrames - frameOffset);
                var seq = unchecked((uint)Interlocked.Increment(ref _sequence));
                var timestampUs = chunk.TimestampUs + (ulong)(frameOffset * 1_000_000L / sampleRate);

                byte[]? sharedMirrorFrame = null;
                var frameSlice = sourceSpan.Slice(frameOffset * effectiveChannels, frames * effectiveChannels);
                var rawChunkSlice = chunk.Buffer.AsSpan(frameOffset * channels, frames * channels);

                foreach (var client in _clients.Values)
                {
                    if (Volatile.Read(ref client.IsChirping) != 0)
                    {
                        continue;
                    }

                    var clientGain = Volatile.Read(ref client.GainTrim);
                    var needsGainTrim = MathF.Abs(clientGain - 1.0f) >= 0.01f;
                    var hostDelay = client.AppliesClientSyncDelay ? 0 : Volatile.Read(ref client.SyncDelayMs);
                    if (!chunk.IsRoomClick && client.IsFullMirror && !needsGainTrim && hostDelay == 0 && client.HostSyncDelay is null)
                    {
                        if (sharedMirrorFrame is null)
                        {
                            var ssarLen = AudioStreamServer.EncodePcm16Packet(
                                ssarBuffer,
                                frameSlice,
                                effectiveChannels,
                                wireChannels,
                                frames,
                                seq,
                                timestampUs,
                                (uint)sampleRate,
                                chunk.Role);
                            var headerLen = ssarLen <= 125 ? 2 : ssarLen <= 65535 ? 4 : 10;
                            sharedMirrorFrame = new byte[headerLen + ssarLen];
                            EncodeWebSocketFrame(sharedMirrorFrame, ssarBuffer.AsSpan(0, ssarLen), opcode: 0x02);
                        }

                        client.EnqueueFrame(sharedMirrorFrame);
                    }
                    else
                    {
                        clientStereoScratch ??= ArrayPool<float>.Shared.Rent(maxFramesPerPacket * 2);
                        var stereoSpan = clientStereoScratch.AsSpan(0, frames * 2);
                        var role = client.Role;
                        if (chunk.IsRoomClick)
                        {
                            var audible = client.Id == chunk.ClickClientId || chunk.ClickClients?.Contains(client.Id) == true;
                            for (var f = 0; f < frames; f++)
                            {
                                var value = audible ? rawChunkSlice[f * channels] * clientGain : 0f;
                                stereoSpan[f * 2] = value;
                                stereoSpan[f * 2 + 1] = value;
                            }
                            role = OutputRole.Mirror;
                        }
                        else if (client.IsFullMirror)
                        {
                            for (var f = 0; f < frames; f++)
                            {
                                var srcOff = f * effectiveChannels;
                                var l = frameSlice[srcOff];
                                var r = effectiveChannels >= 2 ? frameSlice[srcOff + 1] : l;
                                stereoSpan[f * 2] = Math.Clamp(l * clientGain, -1f, 1f);
                                stereoSpan[f * 2 + 1] = Math.Clamp(r * clientGain, -1f, 1f);
                            }
                        }
                        else
                        {
                            RoomCoordinate coord;
                            RoleMatrixProcessor proc;
                            lock (client.RoleLock)
                            {
                                coord = new RoomCoordinate(client.RoomX, client.RoomY, client.RoomZ);
                                if (client.RoleProcessor is null || client.RoleProcessorRate != sampleRate)
                                {
                                    client.RoleProcessor = new RoleMatrixProcessor(sampleRate, 2);
                                    client.RoleProcessorRate = sampleRate;
                                }
                                proc = client.RoleProcessor;
                                proc.SetRole(role);
                                RoomPlacementHelper.RouteClientChunk(rawChunkSlice, channels, role, coord, stereoSpan, proc);
                            }

                            if (needsGainTrim)
                            {
                                for (var i = 0; i < stereoSpan.Length; i++)
                                {
                                    stereoSpan[i] = Math.Clamp(stereoSpan[i] * clientGain, -1f, 1f);
                                }
                            }
                        }

                        if (hostDelay > 0 && client.HostSyncDelay?.SampleRate != sampleRate)
                        {
                            client.HostSyncDelay = new RelaySyncDelay(sampleRate);
                        }
                        if (client.HostSyncDelay?.SampleRate == sampleRate)
                        {
                            client.HostSyncDelay.Process(stereoSpan, hostDelay);
                        }

                        var ssarLen = AudioStreamServer.EncodePcm16Packet(
                            ssarBuffer,
                            stereoSpan,
                            sourceChannels: 2,
                            wireChannels: 2,
                            frames,
                            seq,
                            timestampUs,
                            (uint)sampleRate,
                            role);
                        var headerLen = ssarLen <= 125 ? 2 : ssarLen <= 65535 ? 4 : 10;
                        var clientFrame = new byte[headerLen + ssarLen];
                        EncodeWebSocketFrame(clientFrame, ssarBuffer.AsSpan(0, ssarLen), opcode: 0x02);
                        client.EnqueueFrame(clientFrame);
                    }
                }

                frameOffset += frames;
            }
        }
        finally
        {
            if (clientStereoScratch is not null)
            {
                ArrayPool<float>.Shared.Return(clientStereoScratch);
            }
            ArrayPool<byte>.Shared.Return(ssarBuffer);
            if (stereoScratch is not null)
            {
                ArrayPool<float>.Shared.Return(stereoScratch);
            }
        }
    }

    public bool SetClientSpatial(string clientId, OutputRole role, float x, float y, float z)
    {
        if (!_clients.TryGetValue(clientId, out var session))
        {
            return false;
        }

        var safeRole = Enum.IsDefined(role) ? role : OutputRole.Mirror;
        var coord = new RoomCoordinate(x, y, z).Clamped();
        lock (session.RoleLock)
        {
            session.Role = safeRole;
            session.RoomX = coord.X;
            session.RoomY = coord.Y;
            session.RoomZ = coord.Z;
            session.RoleProcessor?.SetRole(safeRole);
        }

        var json = JsonSerializer.Serialize(new
        {
            type = "role",
            role = safeRole.ToString(),
            label = OutputRoleInfo.DisplayName(safeRole),
            x = Math.Round(coord.X, 2),
            y = Math.Round(coord.Y, 2),
            z = Math.Round(coord.Z, 2)
        });
        _ = SendControlJsonAsync(clientId, json, CancellationToken.None);
        return true;
    }

    public bool SetClientSyncDelay(string clientId, int delayMs)
    {
        if (!_clients.TryGetValue(clientId, out var session))
        {
            return false;
        }

        var clamped = Math.Clamp(delayMs, 0, RoomPlacementHelper.MaxSyncDelayMs);
        Volatile.Write(ref session.SyncDelayMs, clamped);
        var json = JsonSerializer.Serialize(new { type = "sync", delayMs = clamped });
        _ = SendControlJsonAsync(clientId, json, CancellationToken.None);
        return true;
    }

    public bool SetClientLabel(string clientId, string label)
    {
        if (!_clients.TryGetValue(clientId, out var session))
        {
            return false;
        }

        var cleaned = SanitizeLabel(label);
        session.DisplayName = string.IsNullOrEmpty(cleaned) ? null : cleaned;
        return true;
    }

    public bool SetClientGain(string clientId, float gain)
    {
        if (!_clients.TryGetValue(clientId, out var session))
        {
            return false;
        }

        var clamped = float.IsFinite(gain)
            ? Math.Clamp(gain, RoomPlacementHelper.MinGainTrim, RoomPlacementHelper.MaxGainTrim)
            : 1.0f;
        Volatile.Write(ref session.GainTrim, clamped);
        return true;
    }

    public bool DisconnectClient(string clientId)
    {
        if (string.IsNullOrEmpty(clientId) || !_clients.TryRemove(clientId, out var session))
        {
            return false;
        }

        Interlocked.Decrement(ref _clientCount);
        session.CloseTransport();
        return true;
    }

    public async Task<bool> SendControlJsonAsync(string clientId, string json, CancellationToken token)
    {
        if (!_clients.TryGetValue(clientId, out var session) || Volatile.Read(ref session.Closed) != 0)
        {
            return false;
        }

        var payload = Encoding.UTF8.GetBytes(json);
        var headerLen = payload.Length <= 125 ? 2 : payload.Length <= 65535 ? 4 : 10;
        var frame = new byte[headerLen + payload.Length];
        EncodeWebSocketFrame(frame, payload, opcode: 0x01);

        try
        {
            await SendRawFrameAsync(session, frame, token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Temporarily mutes music on ONLY the target client and streams a mono-stereo acoustic chirp
    /// through that exact client's WebSocket -> jitter buffer -> Bluetooth -> speaker chain.
    /// </summary>
    public async Task<bool> PlayChirpOnClientAsync(
        string clientId,
        float[] monoChirp,
        int sampleRate,
        CancellationToken token,
        int trailingSilenceMs = 150)
    {
        if (!_clients.TryGetValue(clientId, out var session) || Volatile.Read(ref session.Closed) != 0 || monoChirp.Length == 0)
        {
            return false;
        }

        if (Interlocked.Exchange(ref session.IsChirping, 1) != 0)
        {
            return false;
        }

        const int chunkFrames = 480; // 10 ms at 48 kHz
        var stereo = ArrayPool<float>.Shared.Rent(chunkFrames * 2);
        var ssarBuffer = ArrayPool<byte>.Shared.Rent(MaxPacketPayload);
        try
        {
            var silenceFrames = Math.Max(0, (int)(sampleRate * (trailingSilenceMs / 1000.0)));
            var totalFrames = monoChirp.Length + silenceFrames;
            var sw = Stopwatch.StartNew();
            var sentFrames = 0;

            while (sentFrames < totalFrames && !token.IsCancellationRequested && Volatile.Read(ref session.Closed) == 0)
            {
                var frames = Math.Min(chunkFrames, totalFrames - sentFrames);
                for (var f = 0; f < frames; f++)
                {
                    var idx = sentFrames + f;
                    var sample = idx < monoChirp.Length ? monoChirp[idx] : 0f;
                    stereo[f * 2] = sample;
                    stereo[f * 2 + 1] = sample;
                }

                var seq = unchecked((uint)Interlocked.Increment(ref _sequence));
                var ts = (ulong)Math.Max(0, _clock.Elapsed.TotalMicroseconds);
                var ssarLen = AudioStreamServer.EncodePcm16Packet(
                    ssarBuffer,
                    stereo.AsSpan(0, frames * 2),
                    sourceChannels: 2,
                    wireChannels: 2,
                    frames,
                    seq,
                    ts,
                    (uint)sampleRate,
                    OutputRole.Mirror);
                var headerLen = ssarLen <= 125 ? 2 : ssarLen <= 65535 ? 4 : 10;
                var wsFrame = new byte[headerLen + ssarLen];
                EncodeWebSocketFrame(wsFrame, ssarBuffer.AsSpan(0, ssarLen), opcode: 0x02);
                session.EnqueueFrame(wsFrame);

                sentFrames += frames;
                var targetMs = sentFrames * 1000.0 / sampleRate;
                var waitMs = (int)Math.Floor(targetMs - sw.Elapsed.TotalMilliseconds);
                if (waitMs >= 2)
                {
                    await Task.Delay(waitMs, token).ConfigureAwait(false);
                }
            }

            return !token.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(stereo);
            ArrayPool<byte>.Shared.Return(ssarBuffer);
            Interlocked.Exchange(ref session.IsChirping, 0);
        }
    }

    /// <summary>
    /// Streams a pure Left-only or Right-only test chirp through ALL connected Wi-Fi clients
    /// using each client's active room position &amp; role routing.
    /// </summary>
    public Task<int> PlayStereoTestToneAsync(
        bool isLeft,
        float[] monoChirp,
        int sampleRate,
        CancellationToken token,
        int trailingSilenceMs = 150) =>
        PlayDirectionalTestToneAsync(isLeft ? RoomTestZone.Left : RoomTestZone.Right, monoChirp, sampleRate, token, trailingSilenceMs);

    /// <summary>
    /// Streams a directional test chirp strictly to Wi-Fi clients placed in the requested
    /// 3D zone (Left, Right, Front, Back, Top, Bottom, Center). Non-matching devices stay silent.
    /// </summary>
    public async Task<int> PlayDirectionalTestToneAsync(
        RoomTestZone zone,
        float[] monoChirp,
        int sampleRate,
        CancellationToken token,
        int trailingSilenceMs = 150)
    {
        var matching = _clients.Values
            .Where(c =>
            {
                if (Volatile.Read(ref c.Closed) != 0)
                {
                    return false;
                }
                RoomCoordinate coord;
                lock (c.RoleLock)
                {
                    coord = new RoomCoordinate(c.RoomX, c.RoomY, c.RoomZ);
                }
                return RoomPlacementHelper.MatchesTestZone(zone, c.Role, coord);
            })
            .ToList();

        var targets = matching
            .Where(c => Interlocked.CompareExchange(ref c.IsChirping, 1, 0) == 0)
            .ToList();
        if (targets.Count == 0 || monoChirp.Length == 0)
        {
            return 0;
        }

        const int chunkFrames = 480;
        var stereo = ArrayPool<float>.Shared.Rent(chunkFrames * 2);
        var ssarBuffer = ArrayPool<byte>.Shared.Rent(MaxPacketPayload);
        try
        {
            var silenceFrames = Math.Max(0, (int)(sampleRate * (trailingSilenceMs / 1000.0)));
            var totalFrames = monoChirp.Length + silenceFrames;
            var sw = Stopwatch.StartNew();
            var sentFrames = 0;

            while (sentFrames < totalFrames && !token.IsCancellationRequested)
            {
                var frames = Math.Min(chunkFrames, totalFrames - sentFrames);
                for (var f = 0; f < frames; f++)
                {
                    var idx = sentFrames + f;
                    var sample = idx < monoChirp.Length ? monoChirp[idx] : 0f;
                    stereo[f * 2] = sample;
                    stereo[f * 2 + 1] = sample;
                }

                var seq = unchecked((uint)Interlocked.Increment(ref _sequence));
                var ts = (ulong)Math.Max(0, _clock.Elapsed.TotalMicroseconds);

                foreach (var session in targets)
                {
                    if (Volatile.Read(ref session.Closed) != 0)
                    {
                        continue;
                    }

                    var gain = Volatile.Read(ref session.GainTrim);
                    float[]? scaled = null;
                    if (MathF.Abs(gain - 1.0f) >= 0.01f)
                    {
                        scaled = ArrayPool<float>.Shared.Rent(frames * 2);
                        for (var i = 0; i < frames * 2; i++)
                        {
                            scaled[i] = Math.Clamp(stereo[i] * gain, -1f, 1f);
                        }
                    }

                    try
                    {
                        var sourceBuf = scaled ?? stereo;
                        var ssarLen = AudioStreamServer.EncodePcm16Packet(
                            ssarBuffer,
                            sourceBuf.AsSpan(0, frames * 2),
                            sourceChannels: 2,
                            wireChannels: 2,
                            frames,
                            seq,
                            ts,
                            (uint)sampleRate,
                            session.Role);
                        var headerLen = ssarLen <= 125 ? 2 : ssarLen <= 65535 ? 4 : 10;
                        var wsFrame = new byte[headerLen + ssarLen];
                        EncodeWebSocketFrame(wsFrame, ssarBuffer.AsSpan(0, ssarLen), opcode: 0x02);
                        session.EnqueueFrame(wsFrame);
                    }
                    finally
                    {
                        if (scaled is not null)
                        {
                            ArrayPool<float>.Shared.Return(scaled);
                        }
                    }
                }

                sentFrames += frames;
                var targetMs = sentFrames * 1000.0 / sampleRate;
                var waitMs = (int)Math.Floor(targetMs - sw.Elapsed.TotalMilliseconds);
                if (waitMs >= 2)
                {
                    await Task.Delay(waitMs, token).ConfigureAwait(false);
                }
            }

            return targets.Count;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(stereo);
            ArrayPool<byte>.Shared.Return(ssarBuffer);
            foreach (var session in targets)
            {
                Interlocked.Exchange(ref session.IsChirping, 0);
            }
        }
    }

    private static string SanitizeLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        var sb = new StringBuilder(Math.Min(48, trimmed.Length));
        foreach (var ch in trimmed)
        {
            if (sb.Length >= 48)
            {
                break;
            }
            if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    public RelayServerStats GetStats()
    {
        var list = _clients.Values
            .Select(c =>
            {
                float rx, ry, rz;
                lock (c.RoleLock)
                {
                    rx = c.RoomX;
                    ry = c.RoomY;
                    rz = c.RoomZ;
                }
                return new RelayClientInfo(
                    c.Id,
                    c.RemoteEndPoint,
                    Interlocked.Read(ref c.PacketsSent),
                    Interlocked.Read(ref c.DroppedPackets),
                    c.ConnectedUtc)
                {
                    Role = c.Role,
                    SyncDelayMs = Volatile.Read(ref c.SyncDelayMs),
                    DisplayName = c.DisplayName,
                    RoomX = rx,
                    RoomY = ry,
                    RoomZ = rz,
                    GainTrim = Volatile.Read(ref c.GainTrim),
                    IsChirping = Volatile.Read(ref c.IsChirping) != 0
                };
            })
            .OrderBy(c => c.ConnectedUtc)
            .ToList();

        lock (_gate)
        {
            return new RelayServerStats(
                _listener is not null,
                _port,
                _primaryUrl,
                list.Count,
                Interlocked.Read(ref _totalSent),
                Interlocked.Read(ref _totalDropped),
                _lastError,
                list);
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

    public static IReadOnlyList<string> GetLocalLanAddresses()
    {
        var candidates = new List<(IPAddress Address, NetworkInterfaceType InterfaceType, bool HasIpv4Gateway)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                var interfaceType = ni.NetworkInterfaceType;
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    interfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var properties = ni.GetIPProperties();
                var hasIpv4Gateway = properties.GatewayAddresses.Any(gateway =>
                    gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !gateway.Address.Equals(IPAddress.Any));
                foreach (var unicast in properties.UnicastAddresses)
                {
                    candidates.Add((unicast.Address, interfaceType, hasIpv4Gateway));
                }
            }
        }
        catch (NetworkInformationException)
        {
        }

        return RankLanAddresses(candidates);
    }

    internal static IReadOnlyList<string> RankLanAddresses(
        IEnumerable<(IPAddress Address, NetworkInterfaceType InterfaceType, bool HasIpv4Gateway)> candidates)
    {
        return candidates
            .Where(candidate => candidate.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(candidate.Address) &&
                !candidate.Address.Equals(IPAddress.Any) &&
                !candidate.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            .OrderByDescending(candidate => candidate.InterfaceType == NetworkInterfaceType.Wireless80211)
            .ThenByDescending(candidate => candidate.HasIpv4Gateway)
            .Select(candidate => candidate.Address.ToString())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public static string GeneratePassword(int length = 8)
    {
        // Ambiguity-free alphanumeric alphabet (excludes 0/O, 1/I/l).
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";
        var safeLen = Math.Clamp(length, MinPasswordLength, 32);
        var chars = new char[safeLen];
        for (var i = 0; i < safeLen; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        return new string(chars);
    }

    internal static byte[] HashPassword(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            PasswordHashIterations,
            HashAlgorithmName.SHA256,
            32);

    public bool VerifyPassword(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxPasswordLength)
        {
            return false;
        }

        byte[]? salt;
        byte[]? expectedHash;
        lock (_gate)
        {
            salt = _passwordSalt;
            expectedHash = _passwordHash;
        }

        if (salt is null || expectedHash is null)
        {
            return false;
        }

        var actualHash = HashPassword(trimmed, salt);
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    private string IssueSessionToken(string remoteIp)
    {
        var now = DateTime.UtcNow;
        PruneSessionTokens(now);

        if (_sessionTokens.Count >= MaxSessionTokens)
        {
            var oldest = _sessionTokens.OrderBy(kv => kv.Value.ExpiresUtc).FirstOrDefault();
            if (!string.IsNullOrEmpty(oldest.Key))
            {
                _sessionTokens.TryRemove(oldest.Key, out _);
            }
        }

        var bytes = RandomNumberGenerator.GetBytes(24);
        var token = Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        _sessionTokens[token] = new SessionTokenEntry(remoteIp, now + SessionTokenTtl);
        return token;
    }

    private bool ConsumeSessionToken(string? token, string remoteIp)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var now = DateTime.UtcNow;
        PruneSessionTokens(now);

        if (!_sessionTokens.TryRemove(token, out var entry))
        {
            return false;
        }

        return entry.ExpiresUtc > now &&
               string.Equals(entry.RemoteIp, remoteIp, StringComparison.Ordinal);
    }

    private void PruneSessionTokens(DateTime nowUtc)
    {
        foreach (var pair in _sessionTokens)
        {
            if (pair.Value.ExpiresUtc <= nowUtc)
            {
                _sessionTokens.TryRemove(pair.Key, out _);
            }
        }
    }

    private void PruneAuthAttempts(DateTime nowUtc)
    {
        foreach (var pair in _authAttempts)
        {
            var state = pair.Value;
            bool remove;
            lock (state)
            {
                remove = state.LockoutUntilUtc <= nowUtc &&
                         nowUtc - state.LastFailedUtc > AuthAttemptRetention;
            }

            if (remove)
            {
                _authAttempts.TryRemove(pair.Key, out _);
            }
        }
    }

    private bool IsIpLockedOut(string ip)
    {
        if (!_authAttempts.TryGetValue(ip, out var state))
        {
            return false;
        }

        var now = DateTime.UtcNow;
        lock (state)
        {
            if (state.LockoutUntilUtc > now)
            {
                return true;
            }

            if (state.LockoutUntilUtc != DateTime.MinValue)
            {
                state.FailedCount = 0;
                state.LockoutUntilUtc = DateTime.MinValue;
            }
            return false;
        }
    }

    private bool CheckAuthWithRateLimit(string ip, string? candidate, out string failStatus, out string failMessage)
    {
        var now = DateTime.UtcNow;
        if (_authAttempts.Count > 32)
        {
            PruneAuthAttempts(now);
        }

        if (IsIpLockedOut(ip))
        {
            failStatus = "429 Too Many Requests";
            failMessage = "Too many failed attempts. Wait 30 seconds and try again.";
            return false;
        }

        if (VerifyPassword(candidate))
        {
            _authAttempts.TryRemove(ip, out _);
            failStatus = string.Empty;
            failMessage = string.Empty;
            return true;
        }

        if (_authAttempts.Count >= MaxTrackedAuthIps && !_authAttempts.ContainsKey(ip))
        {
            PruneAuthAttempts(now);
            if (_authAttempts.Count >= MaxTrackedAuthIps)
            {
                failStatus = "429 Too Many Requests";
                failMessage = "Too many authentication requests. Try again shortly.";
                return false;
            }
        }

        var state = _authAttempts.GetOrAdd(ip, _ => new AuthAttemptState());
        lock (state)
        {
            state.LastFailedUtc = now;
            state.FailedCount++;
            if (state.FailedCount >= MaxFailedAuthAttempts)
            {
                state.LockoutUntilUtc = now + AuthLockoutDuration;
                failStatus = "429 Too Many Requests";
                failMessage = "Too many failed attempts. Wait 30 seconds and try again.";
                return false;
            }
        }

        failStatus = "401 Unauthorized";
        failMessage = "Wrong password.";
        return false;
    }

    public static string ComputeWebSocketAcceptKey(string secWebSocketKey)
    {
        var combined = secWebSocketKey.Trim() + WebSocketGuid;
        var hash = SHA1.HashData(Encoding.ASCII.GetBytes(combined));
        return Convert.ToBase64String(hash);
    }

    public static int EncodeWebSocketFrame(Span<byte> destination, ReadOnlySpan<byte> payload, byte opcode = 0x02)
    {
        var headerLen = payload.Length <= 125 ? 2 : payload.Length <= 65535 ? 4 : 10;
        var total = headerLen + payload.Length;
        if (destination.Length < total)
        {
            throw new ArgumentException("Destination buffer is too small for WebSocket frame.", nameof(destination));
        }

        destination[0] = (byte)(0x80 | (opcode & 0x0F)); // FIN + opcode
        if (payload.Length <= 125)
        {
            destination[1] = (byte)payload.Length;
        }
        else if (payload.Length <= 65535)
        {
            destination[1] = 126;
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), (ushort)payload.Length);
        }
        else
        {
            destination[1] = 127;
            BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(2, 8), (ulong)payload.Length);
        }

        payload.CopyTo(destination.Slice(headerLen));
        return total;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                lock (_gate) { _lastError = ex.Message; }
                if (token.IsCancellationRequested)
                {
                    break;
                }
                continue;
            }

            if (Interlocked.Increment(ref _pendingConnections) > MaxPendingConnections)
            {
                Interlocked.Decrement(ref _pendingConnections);
                tcp.Dispose();
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleConnectionAsync(tcp, token).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingConnections);
                }
            }, token);
        }
    }

    private async Task HandleConnectionAsync(TcpClient tcp, CancellationToken token)
    {
        string? requestText;
        NetworkStream stream;
        try
        {
            tcp.NoDelay = true;
            stream = tcp.GetStream();
            requestText = await ReadHttpHeaderAsync(stream, HeaderReadTimeout, token).ConfigureAwait(false);
        }
        catch
        {
            tcp.Dispose();
            return;
        }

        if (string.IsNullOrWhiteSpace(requestText))
        {
            tcp.Dispose();
            return;
        }

        var lines = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            tcp.Dispose();
            return;
        }

        var requestParts = lines[0].Split(' ');
        if (requestParts.Length < 2)
        {
            tcp.Dispose();
            return;
        }

        var method = requestParts[0];
        var rawPath = requestParts[1];
        var qIndex = rawPath.IndexOf('?');
        var pathOnly = qIndex >= 0 ? rawPath[..qIndex] : rawPath;
        var query = qIndex >= 0 ? rawPath[(qIndex + 1)..] : string.Empty;
        var remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        string? suppliedPassword = null;
        if (headers.TryGetValue("X-SoundShare-Password", out var pwdHeader) && !string.IsNullOrEmpty(pwdHeader))
        {
            suppliedPassword = pwdHeader;
        }
        else if (headers.TryGetValue("Authorization", out var authHeader) &&
                 authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            suppliedPassword = authHeader["Bearer ".Length..].Trim();
        }

        if (pathOnly.Equals("/auth", StringComparison.OrdinalIgnoreCase))
        {
            if (!method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteHttpResponseAsync(stream, "405 Method Not Allowed", "application/json",
                    JsonSerializer.Serialize(new { ok = false, error = "Use POST /auth." }), token).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (CheckAuthWithRateLimit(remoteIp, suppliedPassword, out var failStatus, out var failMessage))
            {
                var sessionToken = IssueSessionToken(remoteIp);
                await WriteHttpResponseAsync(stream, "200 OK", "application/json",
                    JsonSerializer.Serialize(new { ok = true, token = sessionToken }), token).ConfigureAwait(false);
            }
            else
            {
                await WriteHttpResponseAsync(stream, failStatus, "application/json",
                    JsonSerializer.Serialize(new { ok = false, error = failMessage }), token).ConfigureAwait(false);
            }
            tcp.Dispose();
            return;
        }

        if (pathOnly.Equals("/ws", StringComparison.OrdinalIgnoreCase) &&
            headers.TryGetValue("Upgrade", out var upgrade) &&
            upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase) &&
            headers.TryGetValue("Sec-WebSocket-Key", out var wsKey))
        {
            var wsToken = ExtractQueryParam(query, "token");
            bool authorized;
            string failStatus = "401 Unauthorized";
            string failMessage = "Authentication required.";

            if (!string.IsNullOrEmpty(wsToken))
            {
                if (IsIpLockedOut(remoteIp))
                {
                    authorized = false;
                    failStatus = "429 Too Many Requests";
                    failMessage = "Too many failed attempts. Wait 30 seconds and try again.";
                }
                else
                {
                    authorized = ConsumeSessionToken(wsToken, remoteIp);
                    if (!authorized)
                    {
                        failMessage = "Invalid or expired session token.";
                    }
                }
            }
            else
            {
                // Native clients authenticate via X-SoundShare-Password or Authorization: Bearer headers.
                // Password query parameters are intentionally rejected to avoid leaking secrets in URLs.
                authorized = CheckAuthWithRateLimit(remoteIp, suppliedPassword, out failStatus, out failMessage);
            }

            if (!authorized)
            {
                await WriteHttpResponseAsync(stream, failStatus, "text/plain", failMessage, token).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (Volatile.Read(ref _clientCount) >= MaxClients)
            {
                await WriteHttpResponseAsync(stream, "503 Service Unavailable", "text/plain",
                    $"Relay server is full ({MaxClients} max clients).", token).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            var accept = ComputeWebSocketAcceptKey(wsKey);
            var response =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n";

            try
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token).ConfigureAwait(false);
            }
            catch
            {
                tcp.Dispose();
                return;
            }

            await RunWebSocketSessionAsync(tcp, token).ConfigureAwait(false);
            return;
        }

        if (pathOnly is "/" or "/index.html")
        {
            var html = BuildPlayerHtml();
            await WriteHttpResponseAsync(stream, "200 OK", "text/html; charset=utf-8", html, token).ConfigureAwait(false);
        }
        else if (pathOnly.Equals("/health", StringComparison.OrdinalIgnoreCase))
        {
            var clockUs = (ulong)_clock.Elapsed.TotalMicroseconds;
            var health = FormattableString.Invariant($"{{\"ok\":true,\"authRequired\":true,\"clockUs\":{clockUs}}}");
            await WriteHttpResponseAsync(stream, "200 OK", "application/json", health, token).ConfigureAwait(false);
        }
        else
        {
            await WriteHttpResponseAsync(stream, "404 Not Found", "text/plain", "Not found", token).ConfigureAwait(false);
        }

        tcp.Dispose();
    }

    private async Task RunWebSocketSessionAsync(TcpClient tcp, CancellationToken token)
    {
        var session = new ClientSession(tcp);
        _clients[session.Id] = session;
        Interlocked.Increment(ref _clientCount);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var writerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var frame in session.SendQueue.Reader.ReadAllAsync(linked.Token).ConfigureAwait(false))
                {
                    await SendRawFrameAsync(session, frame, linked.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref session.PacketsSent);
                    Interlocked.Increment(ref _totalSent);
                }
            }
            catch
            {
                // Client disconnected or network stalled; fall through to cleanup.
            }
            finally
            {
                linked.Cancel();
            }
        }, linked.Token);

        var header = new byte[2];
        var extLen = new byte[8];
        var maskKey = new byte[4];
        var payloadBuf = ArrayPool<byte>.Shared.Rent(MaxClientFramePayload);
        try
        {
            while (!linked.Token.IsCancellationRequested)
            {
                if (!await ReadExactOrEofAsync(session.Stream, header.AsMemory(0, 2), linked.Token).ConfigureAwait(false))
                {
                    break;
                }

                var opcode = (byte)(header[0] & 0x0F);
                var masked = (header[1] & 0x80) != 0;
                ulong payloadLen = (ulong)(header[1] & 0x7F);

                if (payloadLen == 126)
                {
                    if (!await ReadExactOrEofAsync(session.Stream, extLen.AsMemory(0, 2), linked.Token).ConfigureAwait(false))
                    {
                        break;
                    }
                    payloadLen = BinaryPrimitives.ReadUInt16BigEndian(extLen.AsSpan(0, 2));
                }
                else if (payloadLen == 127)
                {
                    if (!await ReadExactOrEofAsync(session.Stream, extLen.AsMemory(0, 8), linked.Token).ConfigureAwait(false))
                    {
                        break;
                    }
                    payloadLen = BinaryPrimitives.ReadUInt64BigEndian(extLen.AsSpan(0, 8));
                }

                if (payloadLen > MaxClientFramePayload)
                {
                    break;
                }

                if (masked && !await ReadExactOrEofAsync(session.Stream, maskKey.AsMemory(0, 4), linked.Token).ConfigureAwait(false))
                {
                    break;
                }

                var len = (int)payloadLen;
                if (len > 0 && !await ReadExactOrEofAsync(session.Stream, payloadBuf.AsMemory(0, len), linked.Token).ConfigureAwait(false))
                {
                    break;
                }

                if (masked)
                {
                    for (var i = 0; i < len; i++)
                    {
                        payloadBuf[i] ^= maskKey[i & 3];
                    }
                }

                if (opcode == 0x08)
                {
                    var closeFrame = new byte[] { 0x88, 0x00 };
                    try { await SendRawFrameAsync(session, closeFrame, linked.Token).ConfigureAwait(false); } catch { }
                    break;
                }

                if (opcode == 0x09 && len <= 125)
                {
                    var pongFrame = new byte[2 + len];
                    EncodeWebSocketFrame(pongFrame, payloadBuf.AsSpan(0, len), opcode: 0x0A);
                    await SendRawFrameAsync(session, pongFrame, linked.Token).ConfigureAwait(false);
                }
                else if (opcode == 0x01 && len > 0)
                {
                    HandleClientTextMessage(session, Encoding.UTF8.GetString(payloadBuf, 0, len));
                }
            }
        }
        catch
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payloadBuf);
            linked.Cancel();
            if (_clients.TryRemove(session.Id, out _))
            {
                Interlocked.Decrement(ref _clientCount);
            }
            var dropped = Interlocked.Read(ref session.DroppedPackets);
            if (dropped > 0)
            {
                Interlocked.Add(ref _totalDropped, dropped);
            }
            session.CloseTransport();
            try { await writerTask.ConfigureAwait(false); } catch { }
            session.Dispose();
        }
    }

    private static void HandleClientTextMessage(ClientSession session, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp))
            {
                return;
            }

            if (string.Equals(typeProp.GetString(), "hello", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("name", out var nameProp) &&
                nameProp.ValueKind == JsonValueKind.String)
            {
                // The browser listener handles the sync control on its own playback clock.
                session.AppliesClientSyncDelay = true;
                var cleaned = SanitizeLabel(nameProp.GetString());
                if (!string.IsNullOrEmpty(cleaned))
                {
                    session.DisplayName = cleaned;
                }
            }
        }
        catch
        {
        }
    }

    private static async Task SendRawFrameAsync(ClientSession session, byte[] frame, CancellationToken token)
    {
        await session.WriteLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await session.Stream.WriteAsync(frame, token).ConfigureAwait(false);
        }
        finally
        {
            session.WriteLock.Release();
        }
    }

    private static async Task<bool> ReadExactOrEofAsync(NetworkStream stream, Memory<byte> destination, CancellationToken token)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var n = await stream.ReadAsync(destination[offset..], token).ConfigureAwait(false);
            if (n <= 0)
            {
                return false;
            }
            offset += n;
        }
        return true;
    }

    private static async Task<string?> ReadHttpHeaderAsync(NetworkStream stream, TimeSpan timeout, CancellationToken token)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(timeout);

        var buffer = new byte[MaxHeaderBytes];
        var total = 0;

        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), timeoutCts.Token).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0)
            {
                return text[..end];
            }
        }

        return null;
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        string status,
        string contentType,
        string body,
        CancellationToken token)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var header =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";

        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token).ConfigureAwait(false);
            await stream.WriteAsync(bodyBytes, token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static string? ExtractQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query))
        {
            return null;
        }

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return null;
    }

    public static string BuildPlayerHtml() => $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1">
<meta name="theme-color" content="#0A0D14">
<title>SoundShare Listener</title>
<style>
  * { box-sizing: border-box; font-family: -apple-system, Segoe UI, Roboto, sans-serif; }
  body { margin: 0; min-height: 100vh; display: flex; align-items: center; justify-content: center;
         background: radial-gradient(circle at 15% 0%, #11343a, #0A0D14 55%); color: #ECF2FB; padding: 18px; }
  .card { width: 100%; max-width: 420px; background: rgba(18,24,38,.94); border: 1px solid rgba(255,255,255,.12);
          border-radius: 22px; padding: 24px; box-shadow: 0 24px 60px rgba(0,0,0,.55); }
  h1 { margin: 0 0 4px; font-size: 20px; letter-spacing: -.01em; }
  .sub { margin: 0 0 14px; font-size: 12.5px; color: #94A3B8; line-height: 1.45; }
  .badge { display: inline-block; font-size: 10.5px; font-weight: 700; padding: 4px 10px; border-radius: 99px;
           background: rgba(94,234,212,.14); color: #5EEAD4; margin-bottom: 12px; letter-spacing: .04em; }
  button.primary { width: 100%; height: 48px; border: 0; border-radius: 14px; font-size: 15px; font-weight: 600; cursor: pointer;
                   background: linear-gradient(135deg, #5EEAD4, #38BDF8); color: #05121A; margin-top: 8px; }
  button.primary.stop { background: linear-gradient(135deg, #FB7185, #F43F5E); color: #fff; }
  .pwd-row { display: flex; gap: 6px; margin-bottom: 8px; }
  .ghost { background: rgba(255,255,255,.09); color: #CBD5E1; border: 1px solid rgba(255,255,255,.14);
           border-radius: 10px; cursor: pointer; font-size: 12px; font-weight: 600; padding: 0 12px; }
  input[type=password], input[type=text] { width: 100%; padding: 11px 12px; border-radius: 12px;
      border: 1px solid rgba(255,255,255,.18); background: rgba(255,255,255,.06); color: #ECF2FB; font-size: 14px; }
  .err { display: none; color: #FB7185; font-size: 12px; margin: 2px 0 8px; }
  .divider { height: 1px; background: rgba(255,255,255,.09); margin: 16px 0; }
  .eyebrow { font-size: 10.5px; font-weight: 700; color: #64748B; letter-spacing: .08em; margin-bottom: 8px; }
  .presets { display: grid; grid-template-columns: repeat(3, 1fr); gap: 6px; margin-bottom: 12px; }
  .chip { background: rgba(255,255,255,.07); color: #CBD5E1; border: 1px solid transparent; border-radius: 9px;
          padding: 7px 4px; font-size: 12px; font-weight: 600; cursor: pointer; text-align: center; }
  .chip.active { background: rgba(94,234,212,.18); border-color: rgba(94,234,212,.55); color: #5EEAD4; }
  .row { display: flex; justify-content: space-between; align-items: center; margin-top: 10px; font-size: 12.5px; color: #CBD5E1; }
  .row .val { color: #5EEAD4; font-variant-numeric: tabular-nums; font-size: 12px; }
  input[type=range] { width: 100%; margin-top: 4px; accent-color: #5EEAD4; }
  .switch-row { display: flex; justify-content: space-between; align-items: center; margin-top: 12px; font-size: 12.5px; color: #CBD5E1; }
  .stats { margin-top: 14px; font-size: 11.5px; color: #64748B; text-align: center; }
  .latency { margin-top: 8px; font-size: 12.5px; color: #CBD5E1; text-align: center; font-variant-numeric: tabular-nums; }
  .tuning { opacity: .65; transition: opacity .2s; }
  .tuning.live { opacity: 1; }
  .mini-btns { display: flex; gap: 6px; margin-top: 10px; }
  .mini-btns button { flex: 1; height: 34px; }
</style>
</head>
<body>
<div class="card">
  <div class="badge" id="status">LOCKED · PASSWORD REQUIRED</div>
  <div class="badge" id="roleBadge" style="margin-left:6px;display:none;background:rgba(56,189,248,.16);color:#38BDF8;">MIRROR</div>
  <h1>SoundShare Listener</h1>
  <p class="sub">No app install required. Enter the host password to stream audio and tune EQ, stereo width, and sync just for this device.</p>

  <div class="pwd-row">
    <input id="devName" type="text" autocomplete="off" placeholder="Device name (e.g. Corner Phone L)" maxlength="48">
  </div>

  <div class="pwd-row">
    <input id="pin" type="password" autocomplete="off" placeholder="Server password" maxlength="64">
    <button id="showPwd" type="button" class="ghost">Show</button>
  </div>
  <div id="authErr" class="err"></div>
  <button id="toggle" class="primary">Unlock &amp; Play</button>
  <div id="latency" class="latency" hidden title="Estimated time from host capture to the browser's audio output. Headphones and speakers can add further delay."></div>

  <div class="divider"></div>
  <div class="tuning" id="tuning">
    <div class="eyebrow">PERSONAL AUDIO TUNING (THIS DEVICE ONLY)</div>
    <div class="presets" id="presets">
      <button class="chip active" data-preset="flat" type="button">Flat</button>
      <button class="chip" data-preset="music" type="button">Music</button>
      <button class="chip" data-preset="movie" type="button">Movie</button>
      <button class="chip" data-preset="game" type="button">Game</button>
      <button class="chip" data-preset="night" type="button">Night</button>
      <button class="chip" data-preset="custom" type="button">Custom</button>
    </div>

    <div class="row"><span>Volume</span><span class="val" id="volVal">100%</span></div>
    <input id="vol" type="range" min="0" max="150" value="100">

    <div class="row"><span>Bass (100 Hz)</span><span class="val" id="bassVal">0 dB</span></div>
    <input id="bass" type="range" min="-12" max="12" step="0.5" value="0">

    <div class="row"><span>Dialogue (2.2 kHz)</span><span class="val" id="midVal">0 dB</span></div>
    <input id="mid" type="range" min="-6" max="12" step="0.5" value="0">

    <div class="row"><span>Treble (8 kHz)</span><span class="val" id="trebVal">0 dB</span></div>
    <input id="treb" type="range" min="-12" max="12" step="0.5" value="0">

    <div class="row"><span>Stereo Width</span><span class="val" id="widthVal">100%</span></div>
    <input id="width" type="range" min="0" max="200" step="5" value="100">

    <div class="row"><span>Sync / Jitter buffer</span><span class="val" id="bufVal">90 ms</span></div>
    <input id="buf" type="range" min="30" max="450" step="5" value="90">
    <div class="lat-chips" id="latChips" style="display:grid;grid-template-columns:repeat(4,1fr);gap:5px;margin-top:6px;">
      <button class="chip" data-buf="50" type="button">Fast 50</button>
      <button class="chip" data-buf="80" type="button">Low 80</button>
      <button class="chip" data-buf="120" type="button">Smooth 120</button>
      <button class="chip" data-buf="200" type="button">Safe 200</button>
    </div>

    <div class="row"><span>Extra Sync Delay (align BT speakers)</span><span class="val" id="delayVal">0 ms</span></div>
    <input id="syncDelay" type="range" min="0" max="500" step="1" value="0">
    <div class="lat-chips" style="display:grid;grid-template-columns:repeat(4,1fr);gap:5px;margin-top:6px;">
      <button class="chip" id="dMinus10" type="button">-10 ms</button>
      <button class="chip" id="dMinus1" type="button">-1 ms</button>
      <button class="chip" id="dPlus1" type="button">+1 ms</button>
      <button class="chip" id="dPlus10" type="button">+10 ms</button>
    </div>

    <div class="switch-row">
      <span>Night mode (compress loud peaks)</span>
      <input id="night" type="checkbox" style="width:18px;height:18px;accent-color:#5EEAD4;">
    </div>

    <div class="mini-btns">
      <button id="muteBtn" class="ghost" type="button">Mute</button>
      <button id="resetBtn" class="ghost" type="button">Reset Tuning</button>
    </div>
  </div>

  <div class="stats" id="stats">Protected · SSAR v1 WebSocket · Settings saved locally</div>
</div>
<script>
const $ = (id) => document.getElementById(id);
const PRESETS = {
  flat:   { bass: 0,    mid: 0,   treb: 0,    width: 100, night: false },
  music:  { bass: 3.5,  mid: 1,   treb: 2.5,  width: 120, night: false },
  movie:  { bass: 4,    mid: 3.5, treb: 1.5,  width: 135, night: true  },
  game:   { bass: 2,    mid: 3,   treb: 4,    width: 145, night: false },
  night:  { bass: -3,   mid: 5,   treb: -1,   width: 90,  night: true  }
};
const PREF_KEY = 'soundshare_listener_prefs_v1';

let active = false, authRejected = false, muted = false, currentPreset = 'flat', sessionToken = null;
let ws = null, ctx = null, bassNode = null, midNode = null, trebNode = null, compNode = null, gainNode = null;
let nextTime = 0, pkts = 0, retryMs = 600, retryTimer = null, wakeLock = null;
let targetLeadSec = 0.09, widthFactor = 1.0;
let clockSample = null, lastPlaybackAt = -Infinity, latencyTimer = null;

function effectiveLeadSec() {
  return targetLeadSec + (Number($('syncDelay').value) || 0) / 1000;
}

function detectDeviceName() {
  const ua = navigator.userAgent || '';
  if (/iPad/i.test(ua)) return 'iPad';
  if (/iPhone/i.test(ua)) return 'iPhone';
  if (/Android/i.test(ua)) return /Mobile/i.test(ua) ? 'Android Phone' : 'Android Tablet';
  if (/Windows/i.test(ua)) return 'Windows PC';
  if (/Mac/i.test(ua)) return 'Mac';
  return 'Web Listener';
}

function sendHello(socket) {
  if (!socket || socket.readyState !== WebSocket.OPEN) return;
  const name = ($('devName').value || '').trim() || detectDeviceName();
  try { socket.send(JSON.stringify({ type: 'hello', name: name.slice(0, 48) })); } catch {}
}

function handleControlMessage(text) {
  let msg;
  try { msg = JSON.parse(text); } catch { return; }
  if (!msg || !msg.type) return;
  if (msg.type === 'sync' && Number.isFinite(msg.delayMs)) {
    const d = Math.max(0, Math.min(500, Math.round(msg.delayMs)));
    $('syncDelay').value = d;
    if (ctx) nextTime = ctx.currentTime + effectiveLeadSec();
    updateLabels();
    savePrefs();
  } else if (msg.type === 'role' && msg.role) {
    const badge = $('roleBadge');
    const lbl = (msg.label || msg.role).toUpperCase();
    let suffix = '';
    if (Number.isFinite(msg.x) && Number.isFinite(msg.y)) {
      const deg = Math.round(Math.atan2(msg.x, msg.y) * 180 / Math.PI);
      if (msg.z >= 0.45) suffix = ' · TOP';
      else if (msg.z <= -0.45) suffix = ' · SUB';
      else if (Math.abs(msg.x) > 0.1 || Math.abs(msg.y) > 0.1) suffix = ` · ${deg > 0 ? '+' : ''}${deg}°`;
    }
    badge.textContent = lbl + suffix;
    badge.style.display = 'inline-block';
  }
}
// Coalesce small WebSocket chunks into ~20 ms AudioBuffers to eliminate micro-buffer crackling.
let coalCh = 0, coalSr = 0, coalLen = 0, coalCap = 0, coalBufs = null, coalFirstView = null;

function resetCoalescer() {
  coalCh = 0; coalSr = 0; coalLen = 0; coalCap = 0; coalBufs = null; coalFirstView = null;
}

function flushCoalesced(forceSnap) {
  if (!ctx || !coalBufs || coalLen <= 0) return;
  const frames = coalLen, ch = coalCh, sr = coalSr;
  const ab = ctx.createBuffer(ch, frames, sr);
  const currentTime = ctx.currentTime;
  const effLead = effectiveLeadSec();
  const snapped = forceSnap || nextTime < currentTime + 0.015 || nextTime > currentTime + effLead + 0.16;
  const fadeSamples = snapped ? Math.min(64, Math.floor(frames / 2)) : 0;

  for (let c = 0; c < ch; c++) {
    const dst = ab.getChannelData(c);
    dst.set(coalBufs[c].subarray(0, frames));
    // Soft fade-in after an underrun/drift snap prevents harsh clicks and pops.
    for (let i = 0; i < fadeSamples; i++) {
      dst[i] *= i / fadeSamples;
    }
  }

  if (snapped) {
    nextTime = currentTime + effLead;
  }

  const src = ctx.createBufferSource();
  src.buffer = ab;
  src.connect(bassNode);
  src.start(nextTime);
  if (coalFirstView) {
    updateLatency(coalFirstView, performance.now(), (nextTime - currentTime) * 1000);
  }
  nextTime += ab.duration;
  coalLen = 0;
  coalFirstView = null;
}

function fmtDb(v) { v = Number(v); return Math.abs(v) < 0.05 ? '0 dB' : (v > 0 ? '+' : '') + v.toFixed(1) + ' dB'; }
function setStatus(text, color) { $('status').textContent = text; $('status').style.color = color; }
function showError(msg) { const e = $('authErr'); e.style.display = msg ? 'block' : 'none'; e.textContent = msg || ''; }

async function sampleRelayClock(socket) {
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 2000);
  try {
    const sentAt = performance.now();
    const res = await fetch('/health', { cache: 'no-store', signal: controller.signal });
    if (!res.ok) return;
    const { clockUs } = await res.json();
    const receivedAt = performance.now();
    if (ws === socket && socket.readyState === WebSocket.OPEN &&
        Number.isSafeInteger(clockUs) && clockUs >= 0 && receivedAt - sentAt <= 250) {
      clockSample = { offsetMs: clockUs / 1000 - (sentAt + receivedAt) / 2, receivedAt };
    }
  } catch {} finally { clearTimeout(timeout); }
}

function resetLatency() {
  clearInterval(latencyTimer);
  clockSample = null;
  lastPlaybackAt = -Infinity;
  $('latency').hidden = true;
}

function updateLatency(view, queuedAt, bufferMs) {
  if (queuedAt - lastPlaybackAt < 250) return;
  lastPlaybackAt = queuedAt;
  let estimate = '';
  if (clockSample && queuedAt - clockSample.receivedAt <= 10000) {
    const timestampUs = view.getUint32(12, true) + view.getUint32(16, true) * 4294967296;
    const outputMs = ((ctx.baseLatency || 0) + (ctx.outputLatency || 0)) * 1000;
    const relayMs = Math.max(0, queuedAt + clockSample.offsetMs - timestampUs / 1000 + bufferMs + outputMs);
    estimate = `Est. relay delay ${Math.round(relayMs)} ms · `;
  }
  const meter = $('latency');
  meter.textContent = `${estimate}Playback buffer ${Math.round(bufferMs)} ms`;
  meter.hidden = false;
}

function updateLabels() {
  targetLeadSec = Number($('buf').value) / 1000;
  widthFactor = Number($('width').value) / 100;
  $('volVal').textContent = $('vol').value + '%';
  $('bassVal').textContent = fmtDb($('bass').value);
  $('midVal').textContent = fmtDb($('mid').value);
  $('trebVal').textContent = fmtDb($('treb').value);
  $('widthVal').textContent = $('width').value + '%';
  $('bufVal').textContent = $('buf').value + ' ms';
  $('delayVal').textContent = $('syncDelay').value + ' ms';
  $('muteBtn').textContent = muted ? 'Unmute' : 'Mute';
  document.querySelectorAll('#presets .chip').forEach(b => b.classList.toggle('active', b.dataset.preset === currentPreset));
  const curBuf = Number($('buf').value);
  document.querySelectorAll('#latChips .chip').forEach(b => b.classList.toggle('active', Number(b.dataset.buf) === curBuf));
}

function savePrefs() {
  try {
    localStorage.setItem(PREF_KEY, JSON.stringify({
      preset: currentPreset, vol: $('vol').value, bass: $('bass').value,
      mid: $('mid').value, treb: $('treb').value, width: $('width').value,
      buf: $('buf').value, syncDelay: $('syncDelay').value,
      devName: $('devName').value, night: $('night').checked
    }));
  } catch {}
}

function loadPrefs() {
  try {
    const p = JSON.parse(localStorage.getItem(PREF_KEY) || 'null');
    if (p) {
      currentPreset = p.preset || 'flat';
      if (p.vol != null) $('vol').value = p.vol;
      if (p.bass != null) $('bass').value = p.bass;
      if (p.mid != null) $('mid').value = p.mid;
      if (p.treb != null) $('treb').value = p.treb;
      if (p.width != null) $('width').value = p.width;
      if (p.buf != null) $('buf').value = p.buf;
      if (p.syncDelay != null) $('syncDelay').value = p.syncDelay;
      if (p.devName) $('devName').value = p.devName;
      if (p.night != null) $('night').checked = !!p.night;
    }
    if (!$('devName').value) $('devName').value = detectDeviceName();
  } catch {}
}

function applyAudioNodes() {
  if (!ctx) return;
  const t = ctx.currentTime;
  if (bassNode) bassNode.gain.setTargetAtTime(Number($('bass').value), t, 0.012);
  if (midNode) midNode.gain.setTargetAtTime(Number($('mid').value), t, 0.012);
  if (trebNode) trebNode.gain.setTargetAtTime(Number($('treb').value), t, 0.012);
  if (gainNode) gainNode.gain.setTargetAtTime(muted ? 0 : Number($('vol').value) / 100, t, 0.012);
  if (compNode) {
    const night = $('night').checked;
    compNode.threshold.value = night ? -22 : 0;
    compNode.ratio.value = night ? 4.5 : 1;
    compNode.knee.value = night ? 12 : 0;
  }
}

document.querySelectorAll('#presets .chip').forEach(btn => {
  btn.onclick = () => {
    const name = btn.dataset.preset;
    const preset = PRESETS[name];
    if (!preset) return;
    currentPreset = name;
    $('bass').value = preset.bass;
    $('mid').value = preset.mid;
    $('treb').value = preset.treb;
    $('width').value = preset.width;
    $('night').checked = preset.night;
    updateLabels(); applyAudioNodes(); savePrefs();
  };
});

document.querySelectorAll('#latChips .chip').forEach(btn => {
  btn.onclick = () => {
    $('buf').value = btn.dataset.buf;
    if (ctx) nextTime = ctx.currentTime + Number(btn.dataset.buf) / 1000;
    updateLabels(); savePrefs();
  };
});

['bass', 'mid', 'treb', 'width'].forEach(id => {
  $(id).oninput = () => { currentPreset = 'custom'; updateLabels(); applyAudioNodes(); savePrefs(); };
});
$('vol').oninput = () => { updateLabels(); applyAudioNodes(); savePrefs(); };
$('buf').oninput = () => { updateLabels(); savePrefs(); };
$('syncDelay').oninput = () => { updateLabels(); savePrefs(); };
$('devName').onchange = () => { savePrefs(); sendHello(ws); };
function nudgeDelay(delta) {
  const next = Math.max(0, Math.min(500, (Number($('syncDelay').value) || 0) + delta));
  $('syncDelay').value = next;
  if (ctx) nextTime = ctx.currentTime + effectiveLeadSec();
  updateLabels(); savePrefs();
}
$('dMinus10').onclick = () => nudgeDelay(-10);
$('dMinus1').onclick = () => nudgeDelay(-1);
$('dPlus1').onclick = () => nudgeDelay(1);
$('dPlus10').onclick = () => nudgeDelay(10);
$('night').onchange = () => { currentPreset = 'custom'; updateLabels(); applyAudioNodes(); savePrefs(); };
$('muteBtn').onclick = () => { muted = !muted; updateLabels(); applyAudioNodes(); };
$('resetBtn').onclick = () => {
  currentPreset = 'flat'; muted = false;
  $('vol').value = 100; $('bass').value = 0; $('mid').value = 0;
  $('treb').value = 0; $('width').value = 100; $('buf').value = 90; $('syncDelay').value = 0; $('night').checked = false;
  updateLabels(); applyAudioNodes(); savePrefs();
};

$('showPwd').onclick = () => {
  const isPwd = $('pin').type === 'password';
  $('pin').type = isPwd ? 'text' : 'password';
  $('showPwd').textContent = isPwd ? 'Hide' : 'Show';
};

async function requestWake() {
  try { if ('wakeLock' in navigator) wakeLock = await navigator.wakeLock.request('screen'); } catch {}
}

function buildAudioGraph() {
  const AudioCtx = window.AudioContext || window.webkitAudioContext;
  // 'balanced' avoids Chrome/Android micro-quantum crackling caused by 'interactive'.
  try { ctx = new AudioCtx({ latencyHint: 'balanced' }); }
  catch { ctx = new AudioCtx(); }
  bassNode = ctx.createBiquadFilter(); bassNode.type = 'lowshelf'; bassNode.frequency.value = 100;
  midNode = ctx.createBiquadFilter(); midNode.type = 'peaking'; midNode.frequency.value = 2200; midNode.Q.value = 1.1;
  trebNode = ctx.createBiquadFilter(); trebNode.type = 'highshelf'; trebNode.frequency.value = 8000;
  compNode = ctx.createDynamicsCompressor();
  compNode.attack.value = 0.005; compNode.release.value = 0.16;
  gainNode = ctx.createGain();
  bassNode.connect(midNode);
  midNode.connect(trebNode);
  trebNode.connect(compNode);
  compNode.connect(gainNode);
  gainNode.connect(ctx.destination);
  applyAudioNodes();
}

function disconnectUi(msg, color) {
  active = false;
  sessionToken = null;
  clearTimeout(retryTimer);
  resetLatency();
  resetCoalescer();
  if (ws) { try { ws.close(); } catch {} ws = null; }
  if (ctx) { try { ctx.close(); } catch {} ctx = null; }
  if (wakeLock) { try { wakeLock.release(); } catch {} wakeLock = null; }
  $('tuning').classList.remove('live');
  $('toggle').textContent = 'Unlock & Play';
  $('toggle').classList.remove('stop');
  setStatus(msg || 'LOCKED · PASSWORD REQUIRED', color || '#94A3B8');
}

async function fetchSessionToken(pwd) {
  const res = await fetch('/auth', { method: 'POST', headers: { 'X-SoundShare-Password': pwd } });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) {
    return { ok: false, error: data.error || 'Access denied.', fatal: res.status === 401 || res.status === 403 || res.status === 429 };
  }
  if (!data.token) {
    return { ok: false, error: 'Server did not issue a session token.', fatal: true };
  }
  return { ok: true, token: data.token };
}

async function reconnectWithToken() {
  if (!active || authRejected) return;
  const pwd = ($('pin').value || '').trim();
  if (!pwd) { disconnectUi('LOCKED · PASSWORD REQUIRED', '#94A3B8'); return; }
  try {
    const auth = await fetchSessionToken(pwd);
    if (!active) return;
    if (!auth.ok) {
      if (auth.fatal) {
        authRejected = true;
        showError(auth.error);
        disconnectUi('ACCESS DENIED', '#FB7185');
        return;
      }
      scheduleReconnect();
      return;
    }
    sessionToken = auth.token;
    connect();
  } catch {
    if (active) scheduleReconnect();
  }
}

function scheduleReconnect() {
  if (!active || authRejected) return;
  setStatus('RECONNECTING...', '#FBBF24');
  retryTimer = setTimeout(reconnectWithToken, retryMs);
  retryMs = Math.min(5000, retryMs * 1.6);
}

function connect() {
  if (!active || authRejected || !sessionToken) return;
  const proto = location.protocol === 'https:' ? 'wss://' : 'ws://';
  const tok = encodeURIComponent(sessionToken);
  sessionToken = null;
  ws = new WebSocket(proto + location.host + '/ws?token=' + tok);
  const socket = ws;
  socket.binaryType = 'arraybuffer';

  socket.onopen = () => {
    if (ws !== socket) return;
    retryMs = 600;
    nextTime = 0;
    resetCoalescer();
    showError('');
    setStatus('CONNECTED · LIVE', '#5EEAD4');
    $('tuning').classList.add('live');
    sendHello(socket);
    let nextClockSample = 0;
    latencyTimer = setInterval(() => {
      const now = performance.now();
      if (now - lastPlaybackAt >= 2000) $('latency').hidden = true;
      if (now >= nextClockSample) {
        nextClockSample = now + 3000;
        sampleRelayClock(socket);
      }
    }, 500);
  };
  socket.onclose = () => {
    if (ws !== socket) return;
    resetLatency();
    if (!active || authRejected) { setStatus('LOCKED · PASSWORD REQUIRED', '#94A3B8'); return; }
    scheduleReconnect();
  };
  socket.onerror = () => { try { socket.close(); } catch {} };
  socket.onmessage = (ev) => {
    if (ws !== socket) return;
    if (typeof ev.data === 'string') { handleControlMessage(ev.data); return; }
    if (!ctx || !(ev.data instanceof ArrayBuffer) || ev.data.byteLength < 24) return;
    const view = new DataView(ev.data);
    if (view.getUint8(0) !== 83 || view.getUint8(1) !== 83 || view.getUint8(2) !== 65 || view.getUint8(3) !== 82) return;
    const ch = view.getUint8(5);
    const frames = view.getUint16(20, true);
    const sr = view.getUint16(22, true) * 100;
    if (ch < 1 || ch > 8 || frames < 1 || sr < 8000 || ev.data.byteLength < 24 + frames * ch * 2) return;

    const targetCoal = Math.max(960, Math.round(sr * 0.02));
    if (coalCh !== ch || coalSr !== sr || !coalBufs || coalCap < targetCoal + frames) {
      coalCh = ch;
      coalSr = sr;
      coalCap = Math.max(targetCoal * 2, frames * 2);
      coalBufs = Array.from({ length: ch }, () => new Float32Array(coalCap));
      coalLen = 0;
      coalFirstView = null;
    }

    if (coalLen === 0) {
      coalFirstView = view;
    }

    if (ch === 2 && Math.abs(widthFactor - 1) > 0.01) {
      const dstL = coalBufs[0], dstR = coalBufs[1];
      for (let f = 0; f < frames; f++) {
        const l = view.getInt16(24 + f * 4, true) / 32768.0;
        const r = view.getInt16(24 + f * 4 + 2, true) / 32768.0;
        const mid = 0.5 * (l + r), side = 0.5 * (l - r) * widthFactor;
        dstL[coalLen + f] = Math.max(-1, Math.min(1, mid + side));
        dstR[coalLen + f] = Math.max(-1, Math.min(1, mid - side));
      }
    } else {
      for (let c = 0; c < ch; c++) {
        const dst = coalBufs[c];
        for (let f = 0; f < frames; f++) {
          dst[coalLen + f] = view.getInt16(24 + (f * ch + c) * 2, true) / 32768.0;
        }
      }
    }
    coalLen += frames;

    if (coalLen >= targetCoal) {
      flushCoalesced(false);
    }

    pkts++;
    if ((pkts & 31) === 0) $('stats').textContent = pkts + ' packets · ' + sr + ' Hz · ' + ch + ' ch';
  };
}

$('toggle').onclick = async () => {
  if (active) { disconnectUi('DISCONNECTED', '#94A3B8'); return; }
  const pwd = ($('pin').value || '').trim();
  if (!pwd) { showError('Enter the server password first.'); return; }
  showError('');
  setStatus('VERIFYING PASSWORD...', '#FBBF24');
  let auth;
  try {
    auth = await fetchSessionToken(pwd);
  } catch {
    showError('Could not reach host server.');
    setStatus('OFFLINE', '#FB7185');
    return;
  }
  if (!auth.ok) {
    showError(auth.error);
    authRejected = true;
    setStatus('ACCESS DENIED', '#FB7185');
    return;
  }
  authRejected = false;
  sessionToken = auth.token;
  buildAudioGraph();
  if (ctx.state === 'suspended') await ctx.resume();
  pkts = 0; active = true;
  $('toggle').textContent = 'Disconnect';
  $('toggle').classList.add('stop');
  requestWake();
  connect();
};

loadPrefs();
updateLabels();
</script>
</body>
</html>
""";
}
