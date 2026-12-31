package com.soundshare.listener.audio

import com.soundshare.listener.domain.AudioTuningSettings
import kotlin.math.abs
import kotlin.math.exp
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.pow

/**
 * Pure-Kotlin real-time personal DSP chain matching SoundShare Desktop & Web Player:
 * Mid-Side stereo width -> 3-band RBJ EQ -> Night Mode dynamics compressor -> Volume/Mute + Limiter.
 * Designed for zero per-packet heap allocation on the audio receive thread.
 */
class AudioTuningProcessor {
    private var sampleRate = 0
    private var channels = 0
    private var lastBass = Float.NaN
    private var lastDialogue = Float.NaN
    private var lastTreble = Float.NaN

    private var bassFilters: Array<BiquadFilter> = emptyArray()
    private var midFilters: Array<BiquadFilter> = emptyArray()
    private var trebleFilters: Array<BiquadFilter> = emptyArray()
    private var env = 0.0
    private var attackCoeff = 0.0
    private var releaseCoeff = 0.0
    private var frameScratch = DoubleArray(8)

    fun processInPlace(
        samples: ShortArray,
        sampleCount: Int,
        sampleRateHz: Int,
        channelCount: Int,
        rawSettings: AudioTuningSettings
    ) {
        if (sampleCount <= 0 || channelCount <= 0 || sampleRateHz <= 0) return
        val settings = rawSettings.clamped()

        if (settings.muted || settings.volumePct == 0) {
            samples.fill(0, 0, minOf(sampleCount, samples.size))
            return
        }

        ensureConfigured(sampleRateHz, channelCount, settings)

        val frames = minOf(sampleCount, samples.size) / channelCount
        val widthFactor = settings.stereoWidthPct / 100.0
        val applyWidth = channelCount == 2 && abs(widthFactor - 1.0) > 0.005
        val applyEq = abs(settings.bassDb) >= 0.05f ||
            abs(settings.dialogueDb) >= 0.05f ||
            abs(settings.trebleDb) >= 0.05f
        val gain = settings.volumePct / 100.0
        val nightMode = settings.nightMode

        if (!applyWidth && !applyEq && !nightMode && settings.volumePct == 100) {
            return
        }

        var idx = 0
        for (f in 0 until frames) {
            // Read frame as normalized doubles.
            val framePeak: Double
            if (channelCount == 2) {
                var l = samples[idx] / 32768.0
                var r = samples[idx + 1] / 32768.0

                if (applyWidth) {
                    val mid = 0.5 * (l + r)
                    val side = 0.5 * (l - r) * widthFactor
                    l = mid + side
                    r = mid - side
                }

                if (applyEq) {
                    l = trebleFilters[0].process(midFilters[0].process(bassFilters[0].process(l)))
                    r = trebleFilters[1].process(midFilters[1].process(bassFilters[1].process(r)))
                }

                framePeak = max(abs(l), abs(r))
                val compGain = if (nightMode) computeCompressorGain(framePeak) else 1.0
                val outL = l * compGain * gain
                val outR = r * compGain * gain
                samples[idx] = toSafePcm16(outL)
                samples[idx + 1] = toSafePcm16(outR)
                idx += 2
            } else {
                var peak = 0.0
                for (c in 0 until channelCount) {
                    var s = samples[idx + c] / 32768.0
                    if (applyEq) {
                        s = trebleFilters[c].process(midFilters[c].process(bassFilters[c].process(s)))
                    }
                    frameScratch[c] = s
                    val a = abs(s)
                    if (a > peak) peak = a
                }
                val totalGain = (if (nightMode) computeCompressorGain(peak) else 1.0) * gain
                for (c in 0 until channelCount) {
                    samples[idx + c] = toSafePcm16(frameScratch[c] * totalGain)
                }
                idx += channelCount
            }
        }
    }

    private fun computeCompressorGain(peak: Double): Double {
        val coeff = if (peak > env) attackCoeff else releaseCoeff
        env = coeff * env + (1.0 - coeff) * peak
        if (env < 1e-6) {
            return 1.0
        }
        val envDb = 20.0 * log10(env)
        val thresholdDb = -22.0
        val ratio = 4.5
        if (envDb <= thresholdDb) {
            return 1.0
        }
        val gainReductionDb = (envDb - thresholdDb) * (1.0 - 1.0 / ratio)
        return 10.0.pow(-gainReductionDb / 20.0)
    }

    private fun ensureConfigured(rate: Int, ch: Int, settings: AudioTuningSettings) {
        val formatChanged = rate != sampleRate || ch != channels
        if (formatChanged) {
            sampleRate = rate
            channels = ch
            bassFilters = Array(ch) { BiquadFilter() }
            midFilters = Array(ch) { BiquadFilter() }
            trebleFilters = Array(ch) { BiquadFilter() }
            if (frameScratch.size < ch) {
                frameScratch = DoubleArray(ch)
            }
            env = 0.0
            attackCoeff = exp(-1.0 / (0.005 * rate))
            releaseCoeff = exp(-1.0 / (0.160 * rate))
            lastBass = Float.NaN
            lastDialogue = Float.NaN
            lastTreble = Float.NaN
        }

        if (settings.bassDb != lastBass || settings.dialogueDb != lastDialogue || settings.trebleDb != lastTreble) {
            lastBass = settings.bassDb
            lastDialogue = settings.dialogueDb
            lastTreble = settings.trebleDb
            for (c in 0 until ch) {
                bassFilters[c].setLowShelf(rate, 100.0, settings.bassDb.toDouble())
                midFilters[c].setPeakingEq(rate, 2200.0, settings.dialogueDb.toDouble(), q = 1.1)
                trebleFilters[c].setHighShelf(rate, 8000.0, settings.trebleDb.toDouble())
            }
        }
    }

    private fun toSafePcm16(value: Double): Short {
        if (!value.isFinite()) return 0
        val scaled = value * 32767.0
        return scaled.toInt().coerceIn(-32767, 32767).toShort()
    }
}
