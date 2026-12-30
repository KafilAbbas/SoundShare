using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace SoundShare.Engine.Audio;

internal static class PcmConvert
{
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    public static bool IsFloat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat ||
        (format is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubFormat);

    public static int FrameBytes(WaveFormat format) => format.Channels * (format.BitsPerSample / 8);

    public static int ToFloat(byte[] source, int byteCount, WaveFormat format, float[] destination)
    {
        if (byteCount <= 0 || source.Length == 0 || destination.Length == 0)
        {
            return 0;
        }

        var clampedBytes = Math.Min(byteCount, source.Length);
        return ToFloat(source.AsSpan(0, clampedBytes), format, destination.AsSpan());
    }

    public static int ToFloat(ReadOnlySpan<byte> source, WaveFormat format, Span<float> destination)
    {
        var frameBytes = FrameBytes(format);
        if (frameBytes <= 0 || source.IsEmpty || destination.IsEmpty)
        {
            return 0;
        }

        var frames = source.Length / frameBytes;
        var maxFrames = destination.Length / Math.Max(1, format.Channels);
        if (frames > maxFrames)
        {
            frames = maxFrames;
        }

        var samples = frames * format.Channels;
        if (samples <= 0)
        {
            return 0;
        }

        if (IsFloat(format) && format.BitsPerSample == 32)
        {
            source[..(samples * 4)].CopyTo(MemoryMarshal.AsBytes(destination));
            return samples;
        }

        switch (format.BitsPerSample)
        {
            case 16:
                for (var i = 0; i < samples; i++)
                {
                    destination[i] = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(i * 2, 2)) / 32768f;
                }
                break;
            case 24:
                for (var i = 0; i < samples; i++)
                {
                    var offset = i * 3;
                    var value = source[offset] | (source[offset + 1] << 8) | (source[offset + 2] << 16);
                    if ((value & 0x800000) != 0)
                    {
                        value |= unchecked((int)0xFF000000);
                    }
                    destination[i] = value / 8388608f;
                }
                break;
            case 32:
                for (var i = 0; i < samples; i++)
                {
                    destination[i] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(i * 4, 4)) / 2147483648f;
                }
                break;
            default:
                return 0;
        }

        return samples;
    }

    public static void WriteSample(byte[] destination, int offset, WaveFormat format, float sample)
    {
        if (!float.IsFinite(sample))
        {
            sample = 0f;
        }

        sample = sample > 1f ? 1f : sample < -1f ? -1f : sample;

        if (IsFloat(format) && format.BitsPerSample == 32)
        {
            BinaryPrimitives.WriteInt32LittleEndian(destination.AsSpan(offset, 4), BitConverter.SingleToInt32Bits(sample));
            return;
        }

        switch (format.BitsPerSample)
        {
            case 16:
                BinaryPrimitives.WriteInt16LittleEndian(destination.AsSpan(offset, 2), (short)(sample * 32767f));
                break;
            case 24:
            {
                var value = (int)(sample * 8388607f);
                destination[offset] = (byte)value;
                destination[offset + 1] = (byte)(value >> 8);
                destination[offset + 2] = (byte)(value >> 16);
                break;
            }
            case 32:
                BinaryPrimitives.WriteInt32LittleEndian(destination.AsSpan(offset, 4), (int)(sample * 2147483647f));
                break;
        }
    }

    public static void WriteSilence(byte[] destination, int offset, int count) =>
        Array.Clear(destination, offset, count);
}
