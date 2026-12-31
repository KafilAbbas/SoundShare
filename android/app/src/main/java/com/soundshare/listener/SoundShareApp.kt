package com.soundshare.listener

import android.app.Application
import com.soundshare.listener.data.PreferencesRepository
import com.soundshare.listener.data.RelayStreamClient
import com.soundshare.listener.data.TuningPreferencesRepository
import java.util.concurrent.atomic.AtomicReference

/**
 * Manual app-level dependency container so the project builds cleanly in Android Studio
 * with zero annotation-processing/KSP setup overhead.
 * Holds transient session credentials in memory only (never in Intents or on disk).
 */
class SoundShareApp : Application() {
    lateinit var preferencesRepository: PreferencesRepository
        private set

    lateinit var relayStreamClient: RelayStreamClient
        private set

    private val stagedPassword = AtomicReference<String?>(null)

    override fun onCreate() {
        super.onCreate()
        preferencesRepository = TuningPreferencesRepository(applicationContext)
        relayStreamClient = RelayStreamClient()
    }

    fun stageSessionPassword(password: String) {
        stagedPassword.set(password)
    }

    fun consumeSessionPassword(): String? = stagedPassword.getAndSet(null)
}
