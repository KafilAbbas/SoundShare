package com.soundshare.listener.audio

import com.soundshare.listener.domain.AudioPreset
import com.soundshare.listener.domain.AudioTuningSettings
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

class AudioTuningProcessorTest {

    @Test
    fun processInPlace_flatBypass_leavesSamplesUnchanged() {
        val processor = AudioTuningProcessor()
        val samples = shortArrayOf(1000, -1000, 5000, -5000, 12000, -12000)
        val original = samples.copyOf()

        processor.processInPlace(samples, samples.size, 48_000, 2, AudioTuningSettings())

        assertEquals(original.toList(), samples.toList())
    }

    @Test
    fun processInPlace_muted_outputsSilence() {
        val processor = AudioTuningProcessor()
        val samples = shortArrayOf(10000, -10000, 20000, -20000)

        processor.processInPlace(
            samples,
            samples.size,
            48_000,
            2,
            AudioTuningSettings(muted = true)
        )

        assertTrue(samples.all { it.toInt() == 0 })
    }

    @Test
    fun processInPlace_stereoWidthZero_collapsesToMono() {
        val processor = AudioTuningProcessor()
        val samples = shortArrayOf(20000, -10000, 8000, 4000)

        processor.processInPlace(
            samples,
            samples.size,
            48_000,
            2,
            AudioTuningSettings(stereoWidthPct = 0)
        )

        assertTrue(abs(samples[0] - samples[1]) <= 1)
        assertTrue(abs(samples[2] - samples[3]) <= 1)
    }

    @Test
    fun processInPlace_extremeBoostAndVolume_clampsWithoutWraparound() {
        val processor = AudioTuningProcessor()
        val samples = ShortArray(200) { if (it % 2 == 0) 30000 else -30000 }

        processor.processInPlace(
            samples,
            samples.size,
            48_000,
            2,
            AudioTuningSettings(bassDb = 12f, dialogueDb = 12f, trebleDb = 12f, volumePct = 150)
        )

        assertTrue(samples.all { it.toInt() in -32767..32767 })
        // Positive input frame must not wrap to negative short!
        assertTrue(samples[0] > 0)
    }

    @Test
    fun processInPlace_nightMode_reducesLoudPeaks() {
        val processor = AudioTuningProcessor()
        val loud = ShortArray(4000) { 28000 }
        processor.processInPlace(
            loud,
            loud.size,
            48_000,
            2,
            AudioTuningSettings(nightMode = true)
        )

        // After compressor attack settles, output should be noticeably attenuated below 28000.
        assertTrue("Expected attenuated peak, got ${loud.last()}", loud.last() < 20000)
    }

    @Test
    fun presetMovie_matchesDesktopAndWebValues() {
        val movie = AudioTuningSettings.fromPreset(AudioPreset.MOVIE, AudioTuningSettings())
        assertEquals(4f, movie.bassDb, 0.001f)
        assertEquals(3.5f, movie.dialogueDb, 0.001f)
        assertEquals(1.5f, movie.trebleDb, 0.001f)
        assertEquals(135, movie.stereoWidthPct)
        assertTrue(movie.nightMode)
    }

    @Test
    fun processInPlace_monoBoostWithLowVolume_doesNotProduceNaNOrClip() {
        val processor = AudioTuningProcessor()
        val samples = ShortArray(200) { 28000 }

        processor.processInPlace(
            samples,
            samples.size,
            48_000,
            1,
            AudioTuningSettings(bassDb = 12f, volumePct = 25)
        )

        assertTrue(samples.all { it.toInt() in 0..32767 })
        // With 25% volume, output stays well below full scale despite +12 dB boost.
        assertTrue("Expected attenuated mono output, got ${samples.last()}", samples.last() < 26000)
    }
}
