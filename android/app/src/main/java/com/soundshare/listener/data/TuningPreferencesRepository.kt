package com.soundshare.listener.data

import android.content.Context
import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.floatPreferencesKey
import androidx.datastore.preferences.core.intPreferencesKey
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import com.soundshare.listener.domain.AudioPreset
import com.soundshare.listener.domain.AudioTuningSettings
import com.soundshare.listener.domain.RelayUrlParser
import com.soundshare.listener.domain.SavedListenerPrefs
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.catch
import kotlinx.coroutines.flow.flowOn
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.withContext
import java.io.IOException

private val Context.listenerPrefsDataStore: DataStore<Preferences> by preferencesDataStore(
    name = "soundshare_listener_prefs"
)

interface PreferencesRepository {
    val prefs: Flow<SavedListenerPrefs>
    suspend fun saveConnection(host: String, port: Int)
    suspend fun saveTuning(tuning: AudioTuningSettings)
}

/**
 * Persists host IP/port and personal audio tuning locally using DataStore.
 * Passwords are intentionally NEVER written to disk.
 */
class TuningPreferencesRepository(
    private val context: Context,
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO
) : PreferencesRepository {

    private object Keys {
        val HOST = stringPreferencesKey("host")
        val PORT = intPreferencesKey("port")
        val PRESET = stringPreferencesKey("preset")
        val VOLUME_PCT = intPreferencesKey("volume_pct")
        val BASS_DB = floatPreferencesKey("bass_db")
        val DIALOGUE_DB = floatPreferencesKey("dialogue_db")
        val TREBLE_DB = floatPreferencesKey("treble_db")
        val STEREO_WIDTH_PCT = intPreferencesKey("stereo_width_pct")
        val JITTER_BUFFER_MS = intPreferencesKey("jitter_buffer_ms")
        val NIGHT_MODE = booleanPreferencesKey("night_mode")
    }

    override val prefs: Flow<SavedListenerPrefs> = context.listenerPrefsDataStore.data
        .catch { ex ->
            if (ex is IOException) {
                emit(androidx.datastore.preferences.core.emptyPreferences())
            } else {
                throw ex
            }
        }
        .map { p ->
            val tuning = AudioTuningSettings(
                preset = AudioPreset.fromNameOrFlat(p[Keys.PRESET]),
                volumePct = p[Keys.VOLUME_PCT] ?: 100,
                bassDb = p[Keys.BASS_DB] ?: 0f,
                dialogueDb = p[Keys.DIALOGUE_DB] ?: 0f,
                trebleDb = p[Keys.TREBLE_DB] ?: 0f,
                stereoWidthPct = p[Keys.STEREO_WIDTH_PCT] ?: 100,
                jitterBufferMs = p[Keys.JITTER_BUFFER_MS] ?: 120,
                nightMode = p[Keys.NIGHT_MODE] ?: false,
                muted = false
            ).clamped()

            val storedPort = p[Keys.PORT] ?: RelayUrlParser.DEFAULT_PORT
            SavedListenerPrefs(
                host = p[Keys.HOST].orEmpty(),
                port = if (storedPort in 1..65535) storedPort else RelayUrlParser.DEFAULT_PORT,
                tuning = tuning
            )
        }
        .flowOn(ioDispatcher)

    override suspend fun saveConnection(host: String, port: Int) {
        withContext(ioDispatcher) {
            context.listenerPrefsDataStore.edit { p ->
                p[Keys.HOST] = host.trim()
                p[Keys.PORT] = if (port in 1..65535) port else RelayUrlParser.DEFAULT_PORT
            }
        }
    }

    override suspend fun saveTuning(tuning: AudioTuningSettings) {
        val clamped = tuning.clamped()
        withContext(ioDispatcher) {
            context.listenerPrefsDataStore.edit { p ->
                p[Keys.PRESET] = clamped.preset.name
                p[Keys.VOLUME_PCT] = clamped.volumePct
                p[Keys.BASS_DB] = clamped.bassDb
                p[Keys.DIALOGUE_DB] = clamped.dialogueDb
                p[Keys.TREBLE_DB] = clamped.trebleDb
                p[Keys.STEREO_WIDTH_PCT] = clamped.stereoWidthPct
                p[Keys.JITTER_BUFFER_MS] = clamped.jitterBufferMs
                p[Keys.NIGHT_MODE] = clamped.nightMode
            }
        }
    }
}
