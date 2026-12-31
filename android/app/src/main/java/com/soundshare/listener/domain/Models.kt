package com.soundshare.listener.domain

enum class AudioPreset(
    val label: String,
    val bassDb: Float,
    val dialogueDb: Float,
    val trebleDb: Float,
    val stereoWidthPct: Int,
    val nightMode: Boolean
) {
    FLAT("Flat", 0f, 0f, 0f, 100, false),
    MUSIC("Music", 3.5f, 1f, 2.5f, 120, false),
    MOVIE("Movie", 4f, 3.5f, 1.5f, 135, true),
    GAME("Game", 2f, 3f, 4f, 145, false),
    NIGHT("Night", -3f, 5f, -1f, 90, true),
    CUSTOM("Custom", 0f, 0f, 0f, 100, false);

    companion object {
        fun fromNameOrFlat(name: String?): AudioPreset =
            entries.firstOrNull { it.name.equals(name, ignoreCase = true) } ?: FLAT
    }
}

data class AudioTuningSettings(
    val preset: AudioPreset = AudioPreset.FLAT,
    val volumePct: Int = 100,
    val bassDb: Float = 0f,
    val dialogueDb: Float = 0f,
    val trebleDb: Float = 0f,
    val stereoWidthPct: Int = 100,
    val jitterBufferMs: Int = 120,
    val nightMode: Boolean = false,
    val muted: Boolean = false
) {
    fun clamped(): AudioTuningSettings = copy(
        volumePct = volumePct.coerceIn(0, 150),
        bassDb = if (bassDb.isFinite()) bassDb.coerceIn(-12f, 12f) else 0f,
        dialogueDb = if (dialogueDb.isFinite()) dialogueDb.coerceIn(-6f, 12f) else 0f,
        trebleDb = if (trebleDb.isFinite()) trebleDb.coerceIn(-12f, 12f) else 0f,
        stereoWidthPct = stereoWidthPct.coerceIn(0, 200),
        jitterBufferMs = jitterBufferMs.coerceIn(40, 450)
    )

    companion object {
        fun fromPreset(preset: AudioPreset, current: AudioTuningSettings): AudioTuningSettings {
            if (preset == AudioPreset.CUSTOM) {
                return current.copy(preset = AudioPreset.CUSTOM)
            }
            return current.copy(
                preset = preset,
                bassDb = preset.bassDb,
                dialogueDb = preset.dialogueDb,
                trebleDb = preset.trebleDb,
                stereoWidthPct = preset.stereoWidthPct,
                nightMode = preset.nightMode
            ).clamped()
        }
    }
}

enum class ConnectionPhase {
    DISCONNECTED,
    AUTHENTICATING,
    CONNECTING,
    LIVE,
    RECONNECTING,
    AUTH_FAILED,
    RATE_LIMITED,
    ERROR
}

data class RelayConnectionSnapshot(
    val phase: ConnectionPhase = ConnectionPhase.DISCONNECTED,
    val statusText: String = "Locked · password required",
    val errorMessage: String? = null,
    val packetsReceived: Long = 0L,
    val droppedPackets: Long = 0L,
    val sampleRateHz: Int = 0,
    val channels: Int = 0,
    val activeEndpoint: String? = null
) {
    val isActive: Boolean
        get() = phase == ConnectionPhase.AUTHENTICATING ||
            phase == ConnectionPhase.CONNECTING ||
            phase == ConnectionPhase.LIVE ||
            phase == ConnectionPhase.RECONNECTING
}

data class SavedListenerPrefs(
    val host: String = "",
    val port: Int = 48200,
    val tuning: AudioTuningSettings = AudioTuningSettings()
)

data class RelayEndpoint(
    val authUrl: String,
    val wsUrl: String,
    val displayLabel: String,
    val isEncrypted: Boolean
)
