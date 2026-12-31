using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SoundShare.Engine.Spatial;

namespace SoundShare.Engine.Network;

public readonly record struct AudioPacketHeader(
    uint Sequence,
    ulong TimestampUs,
    uint SampleRate,
    byte Channels,
    OutputRole Role,
    ushort FrameCount);

public readonly record struct NetworkStreamStats(
    bool Active,
    string? Target,
    int Port,
    long PacketsSent,
    long DroppedPackets,
    string? Error);

/// <summary>
/// Real-time MTU-safe UDP audio transmitter for wireless SoundShare receiver nodes
/// (e.g., phones or companion PCs acting as surround/height speakers over LAN).
/// Binary header ("SSAR", 24 bytes) + interleaved little-endian PCM16 payload (&lt;= 1400 bytes total).
/// </summary>
public sealed class AudioStreamServer : IDisposable
{
    public const int HeaderSize = 24;
    public const int MaxPacketBytes = 1400;
    public const int DefaultPort = 48100;
    public const byte ProtocolVersion = 1;

    private static ReadOnlySpan<byte> Magic => "SSAR"u8;

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Socket? _socket;
    private IPEndPoint? _endpoint;
    private string? _targetHost;
    private int _port = DefaultPort;
    private uint _sequence;
    private long _packetsSent;
    private long _droppedPackets;
    private string? _error;
    private int _disposed;

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _socket is not null && _endpoint is not null;
            }
        }
    }

    public void Start(string host, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");
        }

        if (!IPAddress.TryParse(host.Trim(), out var ip))
        {
            var addresses = Dns.GetHostAddresses(host.Trim());
            ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                 ?? addresses.FirstOrDefault()
                 ?? throw new InvalidOperationException($"Could not resolve host '{host}'.");
        }

        var socket = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
        {
            Blocking = false
        };

        try
        {
            if (ip.Equals(IPAddress.Broadcast))
            {
                socket.EnableBroadcast = true;
            }

            socket.Connect(new IPEndPoint(ip, port));
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        Socket? old;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            old = _socket;
            _socket = socket;
            _endpoint = new IPEndPoint(ip, port);
            _targetHost = host.Trim();
            _port = port;
            _sequence = 0;
            _packetsSent = 0;
            _droppedPackets = 0;
            _error = null;
            _clock.Restart();
        }

        old?.Dispose();
    }

    public void Stop()
    {
        Socket? socket;
        lock (_gate)
        {
            socket = _socket;
            _socket = null;
            _endpoint = null;
        }

        socket?.Dispose();
    }

    public void SendFloatSamples(float[] samples, int sampleCount, int sampleRate, int channels, OutputRole role)
    {
        if (sampleCount <= 0 || channels <= 0 || sampleRate <= 0)
        {
            return;
        }

        Socket? socket;
        uint seqStart;
        ulong timestampUs;
        lock (_gate)
        {
            socket = _socket;
            if (socket is null)
            {
                return;
            }

            seqStart = _sequence;
            timestampUs = (ulong)(_clock.Elapsed.TotalMilliseconds * 1000.0);
        }

        var clampedChannels = Math.Min(channels, 8);
        var frameBytes = clampedChannels * 2;
        var maxFramesPerPacket = Math.Max(1, (MaxPacketBytes - HeaderSize) / frameBytes);
        var totalFrames = Math.Min(sampleCount, samples.Length) / channels;
        if (totalFrames <= 0)
        {
            return;
        }

        var packetBuffer = ArrayPool<byte>.Shared.Rent(MaxPacketBytes);
        long sent = 0;
        long dropped = 0;
        string? lastError = null;
        var seq = seqStart;

        try
        {
            var frameOffset = 0;
            while (frameOffset < totalFrames)
            {
                var frames = Math.Min(maxFramesPerPacket, totalFrames - frameOffset);
                var packetLength = EncodePcm16Packet(
                    packetBuffer,
                    samples.AsSpan(frameOffset * channels, frames * channels),
                    channels,
                    clampedChannels,
                    frames,
                    seq++,
                    timestampUs,
                    (uint)sampleRate,
                    role);

                try
                {
                    socket.Send(packetBuffer, 0, packetLength, SocketFlags.None);
                    sent++;
                }
                catch (SocketException ex)
                {
                    dropped++;
                    lastError = ex.Message;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                frameOffset += frames;
                timestampUs += (ulong)(frames * 1_000_000L / sampleRate);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packetBuffer);
        }

        lock (_gate)
        {
            if (ReferenceEquals(_socket, socket))
            {
                _sequence = seq;
                _packetsSent += sent;
                _droppedPackets += dropped;
                if (lastError is not null)
                {
                    _error = lastError;
                }
            }
        }
    }

    public NetworkStreamStats GetStats()
    {
        lock (_gate)
        {
            return new NetworkStreamStats(
                _socket is not null,
                _targetHost,
                _port,
                _packetsSent,
                _droppedPackets,
                _error);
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

    public static int EncodePcm16Packet(
        Span<byte> destination,
        ReadOnlySpan<float> sourceSamples,
        int sourceChannels,
        int wireChannels,
        int frames,
        uint sequence,
        ulong timestampUs,
        uint sampleRate,
        OutputRole role)
    {
        var payloadBytes = frames * wireChannels * 2;
        var totalBytes = HeaderSize + payloadBytes;
        if (destination.Length < totalBytes)
        {
            throw new ArgumentException("Destination buffer is too small for the encoded packet.", nameof(destination));
        }

        Magic.CopyTo(destination);
        destination[4] = ProtocolVersion;
        destination[5] = (byte)Math.Clamp(wireChannels, 1, 255);
        destination[6] = (byte)(Enum.IsDefined(role) ? role : OutputRole.Mirror);
        destination[7] = 0; // reserved flags
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), sequence);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(12, 8), timestampUs);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(20, 2), (ushort)frames);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(22, 2), (ushort)Math.Clamp(sampleRate / 100, 0, ushort.MaxValue));

        var payloadOffset = HeaderSize;
        for (var f = 0; f < frames; f++)
        {
            var srcBase = f * sourceChannels;
            for (var ch = 0; ch < wireChannels; ch++)
            {
                var sample = ch < sourceChannels && srcBase + ch < sourceSamples.Length
                    ? sourceSamples[srcBase + ch]
                    : 0f;
                if (!float.IsFinite(sample))
                {
                    sample = 0f;
                }
                sample = Math.Clamp(sample, -1f, 1f);
                BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(payloadOffset, 2), (short)(sample * 32767f));
                payloadOffset += 2;
            }
        }

        return totalBytes;
    }

    public static bool TryParseHeader(byte[] packet, int length, out AudioPacketHeader header)
    {
        if (packet is null || length < 0 || length > packet.Length)
        {
            header = default;
            return false;
        }

        return TryParseHeader(packet.AsSpan(0, length), out header);
    }

    public static bool TryParseHeader(ReadOnlySpan<byte> packet, out AudioPacketHeader header)
    {
        header = default;
        if (packet.Length < HeaderSize || !packet[..4].SequenceEqual(Magic) || packet[4] != ProtocolVersion)
        {
            return false;
        }

        var channels = packet[5];
        var role = Enum.IsDefined((OutputRole)packet[6]) ? (OutputRole)packet[6] : OutputRole.Mirror;
        var sequence = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(8, 4));
        var timestampUs = BinaryPrimitives.ReadUInt64LittleEndian(packet.Slice(12, 8));
        var frames = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(20, 2));
        var sampleRate = (uint)BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(22, 2)) * 100u;

        if (channels == 0 || packet.Length < HeaderSize + frames * channels * 2)
        {
            return false;
        }

        header = new AudioPacketHeader(sequence, timestampUs, sampleRate, channels, role, frames);
        return true;
    }
}
