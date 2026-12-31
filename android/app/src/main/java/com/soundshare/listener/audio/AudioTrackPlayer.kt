package com.soundshare.listener.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.os.Build

/**
 * Low-latency PCM16 AudioTrack sink sized dynamically by the user's Sync / Jitter buffer setting.
 * Recreates the AudioTrack cleanly whenever sample rate, channel count, or target buffer changes.
 */
class AudioTrackPlayer {
    private var track: AudioTrack? = null
    private var currentSampleRate = 0
    private var currentChannels = 0
    private var currentBufferMs = 0

    @Synchronized
    fun write(samples: ShortArray, sampleCount: Int, sampleRateHz: Int, channels: Int, targetBufferMs: Int): Boolean {
        if (sampleCount <= 0 || sampleRateHz <= 0 || channels <= 0) return false
        val clampedBufferMs = targetBufferMs.coerceIn(40, 450)
        val outChannels = if (channels == 1) 1 else 2

        if (track == null ||
            currentSampleRate != sampleRateHz ||
            currentChannels != outChannels ||
            kotlin.math.abs(currentBufferMs - clampedBufferMs) >= 20
        ) {
            recreateTrack(sampleRateHz, outChannels, clampedBufferMs)
        }

        val active = track ?: return false
        return try {
            val written = active.write(samples, 0, sampleCount, AudioTrack.WRITE_BLOCKING)
            written >= 0
        } catch (_: IllegalStateException) {
            false
        }
    }

    @Synchronized
    fun pause() {
        try {
            track?.pause()
            track?.flush()
        } catch (_: IllegalStateException) {
        }
    }

    @Synchronized
    fun resume() {
        try {
            val active = track ?: return
            if (active.playState != AudioTrack.PLAYSTATE_PLAYING) {
                active.play()
            }
        } catch (_: IllegalStateException) {
        }
    }

    @Synchronized
    fun release() {
        val old = track
        track = null
        currentSampleRate = 0
        currentChannels = 0
        currentBufferMs = 0
        if (old != null) {
            try {
                old.stop()
            } catch (_: IllegalStateException) {
            }
            old.release()
        }
    }

    private fun recreateTrack(sampleRateHz: Int, channels: Int, bufferMs: Int) {
        release()

        val channelMask = if (channels == 1) AudioFormat.CHANNEL_OUT_MONO else AudioFormat.CHANNEL_OUT_STEREO
        val minBytes = AudioTrack.getMinBufferSize(sampleRateHz, channelMask, AudioFormat.ENCODING_PCM_16BIT)
            .coerceAtLeast(2048)
        val desiredBytes = ((sampleRateHz.toLong() * channels * 2L * bufferMs) / 1000L).toInt()
        val bufferBytes = maxOf(minBytes, desiredBytes)

        val attributes = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
            .build()

        val format = AudioFormat.Builder()
            .setSampleRate(sampleRateHz)
            .setChannelMask(channelMask)
            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .build()

        val builder = AudioTrack.Builder()
            .setAudioAttributes(attributes)
            .setAudioFormat(format)
            .setBufferSizeInBytes(bufferBytes)
            .setTransferMode(AudioTrack.MODE_STREAM)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            builder.setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
        }

        val created = builder.build()
        created.play()

        track = created
        currentSampleRate = sampleRateHz
        currentChannels = channels
        currentBufferMs = bufferMs
    }
}
