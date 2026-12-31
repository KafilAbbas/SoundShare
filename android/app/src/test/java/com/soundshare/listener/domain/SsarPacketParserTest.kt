package com.soundshare.listener.domain

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test
import java.nio.ByteBuffer
import java.nio.ByteOrder

class SsarPacketParserTest {

    private fun buildPacket(
        magic: String = "SSAR",
        version: Byte = 1,
        channels: Byte = 2,
        role: Byte = 0,
        sequence: Int = 42,
        timestampUs: Long = 123_456L,
        frames: Short = 4,
        sampleRateHz: Int = 48_000,
        samples: ShortArray = ShortArray(frames * channels) { (it * 1000).toShort() }
    ): ByteArray {
        val buf = ByteBuffer.allocate(24 + samples.size * 2).order(ByteOrder.LITTLE_ENDIAN)
        magic.toByteArray(Charsets.US_ASCII).forEach { buf.put(it) }
        buf.put(version)
        buf.put(channels)
        buf.put(role)
        buf.put(0) // reserved flags
        buf.putInt(sequence)
        buf.putLong(timestampUs)
        buf.putShort(frames)
        buf.putShort((sampleRateHz / 100).toShort())
        samples.forEach { buf.putShort(it) }
        return buf.array()
    }

    @Test
    fun parseHeader_validStereoPacket_returnsExpectedFields() {
        val packet = buildPacket(sequence = 77, timestampUs = 987_654L, frames = 4, sampleRateHz = 48_000)
        val header = SsarPacketParser.parseHeader(packet)

        assertNotNull(header)
        assertEquals(77L, header!!.sequence)
        assertEquals(987_654L, header.timestampUs)
        assertEquals(48_000, header.sampleRateHz)
        assertEquals(2, header.channels)
        assertEquals(4, header.frameCount)
        assertEquals(16, header.payloadBytes)
    }

    @Test
    fun decodePcm16_signedSamples_roundTripExact() {
        val expected = shortArrayOf(0, 1234, -1234, 32767, -32768, 42, -99, 16000)
        val packet = buildPacket(channels = 2, frames = 4, samples = expected)
        val header = SsarPacketParser.parseHeader(packet)!!
        val decoded = ShortArray(expected.size)

        val count = SsarPacketParser.decodePcm16(packet, header, decoded)

        assertEquals(expected.size, count)
        assertEquals(expected.toList(), decoded.toList())
    }

    @Test
    fun parseHeader_invalidMagicOrVersionOrChannels_returnsNull() {
        assertNull(SsarPacketParser.parseHeader(buildPacket(magic = "NOPE")))
        assertNull(SsarPacketParser.parseHeader(buildPacket(version = 2)))
        assertNull(SsarPacketParser.parseHeader(buildPacket(channels = 0)))
        assertNull(SsarPacketParser.parseHeader(buildPacket(channels = 9)))
        assertNull(SsarPacketParser.parseHeader(ByteArray(12)))
    }

    @Test
    fun parseHeader_truncatedPayload_returnsNull() {
        val packet = buildPacket(channels = 2, frames = 10)
        val truncated = packet.copyOf(packet.size - 2)
        assertNull(SsarPacketParser.parseHeader(truncated))
    }

    @Test
    fun parseHeader_uint32HighBitSequence_parsesUnsigned() {
        val packet = buildPacket(sequence = -1) // 0xFFFFFFFF
        val header = SsarPacketParser.parseHeader(packet)!!
        assertEquals(4_294_967_295L, header.sequence)
    }
}
