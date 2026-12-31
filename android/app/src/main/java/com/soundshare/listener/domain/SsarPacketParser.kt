package com.soundshare.listener.domain

/**
 * Pure-Kotlin parser for SoundShare Audio Relay (SSAR) v1 packets:
 *  - Bytes 0..3:   ASCII "SSAR"
 *  - Byte  4:      protocol version (1)
 *  - Byte  5:      channel count (1..8)
 *  - Byte  6:      output role
 *  - Byte  7:      reserved flags
 *  - Bytes 8..11:  uint32 little-endian sequence
 *  - Bytes 12..19: uint64 little-endian timestampUs
 *  - Bytes 20..21: uint16 little-endian frame count
 *  - Bytes 22..23: uint16 little-endian sampleRate / 100
 *  - Bytes 24..:   interleaved signed 16-bit little-endian PCM payload
 */
data class SsarPacketHeader(
    val sequence: Long,
    val timestampUs: Long,
    val sampleRateHz: Int,
    val channels: Int,
    val role: Int,
    val frameCount: Int
) {
    val payloadBytes: Int get() = frameCount * channels * 2
}

object SsarPacketParser {
    const val HEADER_SIZE = 24
    const val PROTOCOL_VERSION = 1
    const val MAX_CHANNELS = 8
    const val MIN_SAMPLE_RATE_HZ = 8000
    const val MAX_SAMPLE_RATE_HZ = 192000
    const val MAX_PACKET_BYTES = 1400

    private const val MAGIC_0 = 'S'.code.toByte()
    private const val MAGIC_1 = 'S'.code.toByte()
    private const val MAGIC_2 = 'A'.code.toByte()
    private const val MAGIC_3 = 'R'.code.toByte()

    fun parseHeader(bytes: ByteArray, length: Int = bytes.size): SsarPacketHeader? {
        if (length < HEADER_SIZE || length > bytes.size) {
            return null
        }
        if (bytes[0] != MAGIC_0 || bytes[1] != MAGIC_1 || bytes[2] != MAGIC_2 || bytes[3] != MAGIC_3) {
            return null
        }
        if ((bytes[4].toInt() and 0xFF) != PROTOCOL_VERSION) {
            return null
        }

        val channels = bytes[5].toInt() and 0xFF
        val role = bytes[6].toInt() and 0xFF
        if (channels < 1 || channels > MAX_CHANNELS) {
            return null
        }

        val sequence = readUInt32Le(bytes, 8)
        val timestampUs = readInt64Le(bytes, 12)
        val frames = readUInt16Le(bytes, 20)
        val sampleRateHz = readUInt16Le(bytes, 22) * 100

        if (frames < 1 || sampleRateHz < MIN_SAMPLE_RATE_HZ || sampleRateHz > MAX_SAMPLE_RATE_HZ) {
            return null
        }

        val payloadBytes = frames.toLong() * channels.toLong() * 2L
        if (HEADER_SIZE + payloadBytes > length.toLong()) {
            return null
        }

        return SsarPacketHeader(
            sequence = sequence,
            timestampUs = timestampUs,
            sampleRateHz = sampleRateHz,
            channels = channels,
            role = role,
            frameCount = frames
        )
    }

    /**
     * Decodes little-endian PCM16 payload samples into [outSamples].
     * Returns total number of decoded samples (frameCount * channels).
     */
    fun decodePcm16(
        packet: ByteArray,
        header: SsarPacketHeader,
        outSamples: ShortArray
    ): Int {
        val sampleCount = header.frameCount * header.channels
        require(outSamples.size >= sampleCount) { "Output buffer too small: ${outSamples.size} < $sampleCount" }

        var src = HEADER_SIZE
        for (i in 0 until sampleCount) {
            val lo = packet[src].toInt() and 0xFF
            val hi = packet[src + 1].toInt()
            outSamples[i] = ((hi shl 8) or lo).toShort()
            src += 2
        }
        return sampleCount
    }

    private fun readUInt16Le(bytes: ByteArray, offset: Int): Int =
        (bytes[offset].toInt() and 0xFF) or
            ((bytes[offset + 1].toInt() and 0xFF) shl 8)

    private fun readUInt32Le(bytes: ByteArray, offset: Int): Long =
        (bytes[offset].toLong() and 0xFFL) or
            ((bytes[offset + 1].toLong() and 0xFFL) shl 8) or
            ((bytes[offset + 2].toLong() and 0xFFL) shl 16) or
            ((bytes[offset + 3].toLong() and 0xFFL) shl 24)

    private fun readInt64Le(bytes: ByteArray, offset: Int): Long =
        (bytes[offset].toLong() and 0xFFL) or
            ((bytes[offset + 1].toLong() and 0xFFL) shl 8) or
            ((bytes[offset + 2].toLong() and 0xFFL) shl 16) or
            ((bytes[offset + 3].toLong() and 0xFFL) shl 24) or
            ((bytes[offset + 4].toLong() and 0xFFL) shl 32) or
            ((bytes[offset + 5].toLong() and 0xFFL) shl 40) or
            ((bytes[offset + 6].toLong() and 0xFFL) shl 48) or
            ((bytes[offset + 7].toLong() and 0xFFL) shl 56)
}
