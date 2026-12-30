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
        var frameBytes = FrameBytes(format);
        if (frameBytes <= 0)
        {
            return 0;
        }

        var frames = byteCount / frameBytes;
        var samples = frames * format.Channels;

        if (IsFloat(format) && format.BitsPerSample == 32)
        {
            Buffer.BlockCopy(source, 0, destination, 0, samples * 4);
            return samples;
        }

        switch (format.BitsPerSample)
        {
            case 16:
                for (var i = 0; i < samples; i++)
                {
                    destination[i] = BitConverter.ToInt16(source, i * 2) / 32768f;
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
                    destination[i] = BitConverter.ToInt32(source, i * 4) / 2147483648f;
                }
                break;
            default:
                return 0;
        }

        return samples;
    }

    public static void WriteSample(byte[] destination, int offset, WaveFormat format, float sample)
    {
        sample = sample > 1f ? 1f : sample < -1f ? -1f : sample;

        if (IsFloat(format) && format.BitsPerSample == 32)
        {
            var bits = BitConverter.SingleToInt32Bits(sample);
            destination[offset] = (byte)bits;
            destination[offset + 1] = (byte)(bits >> 8);
            destination[offset + 2] = (byte)(bits >> 16);
            destination[offset + 3] = (byte)(bits >> 24);
            return;
        }

        switch (format.BitsPerSample)
        {
            case 16:
            {
                var value = (short)(sample * 32767f);
                destination[offset] = (byte)value;
                destination[offset + 1] = (byte)(value >> 8);
                break;
            }
            case 24:
            {
                var value = (int)(sample * 8388607f);
                destination[offset] = (byte)value;
                destination[offset + 1] = (byte)(value >> 8);
                destination[offset + 2] = (byte)(value >> 16);
                break;
            }
            case 32:
            {
                var value = (int)(sample * 2147483647f);
                destination[offset] = (byte)value;
                destination[offset + 1] = (byte)(value >> 8);
                destination[offset + 2] = (byte)(value >> 16);
                destination[offset + 3] = (byte)(value >> 24);
                break;
            }
        }
    }

    public static void WriteSilence(byte[] destination, int offset, int count) =>
        Array.Clear(destination, offset, count);
}
