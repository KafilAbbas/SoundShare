package com.soundshare.listener.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.ServiceInfo
import android.media.AudioAttributes
import android.media.AudioFocusRequest
import android.media.AudioManager
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.soundshare.listener.MainActivity
import com.soundshare.listener.R
import com.soundshare.listener.SoundShareApp
import com.soundshare.listener.domain.ConnectionPhase
import com.soundshare.listener.domain.RelayEndpoint
import com.soundshare.listener.domain.RelayUrlParser
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch

/**
 * Foreground playback service (mediaPlayback) so live Wi-Fi audio keeps playing
 * smoothly when the screen locks, across rotations, or on tablets in split-screen.
 * Passwords are handed off via SoundShareApp in-memory atomic slot — never in Intents or disk.
 */
class AudioRelayService : Service() {

    companion object {
        const val ACTION_START = "com.soundshare.listener.action.START"
        const val ACTION_STOP = "com.soundshare.listener.action.STOP"

        const val EXTRA_AUTH_URL = "extra_auth_url"
        const val EXTRA_WS_URL = "extra_ws_url"
        const val EXTRA_LABEL = "extra_label"
        const val EXTRA_ENCRYPTED = "extra_encrypted"

        private const val CHANNEL_ID = "soundshare_playback"
        private const val NOTIFICATION_ID = 48200

        fun buildStartIntent(context: Context, endpoint: RelayEndpoint): Intent =
            Intent(context, AudioRelayService::class.java).apply {
                action = ACTION_START
                putExtra(EXTRA_AUTH_URL, endpoint.authUrl)
                putExtra(EXTRA_WS_URL, endpoint.wsUrl)
                putExtra(EXTRA_LABEL, endpoint.displayLabel)
                putExtra(EXTRA_ENCRYPTED, endpoint.isEncrypted)
            }

        fun buildStopIntent(context: Context): Intent =
            Intent(context, AudioRelayService::class.java).apply {
                action = ACTION_STOP
            }
    }

    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var streamJob: Job? = null
    private var statusObserverJob: Job? = null
    private var audioManager: AudioManager? = null
    private var audioFocusRequest: AudioFocusRequest? = null
    private var wifiLock: WifiManager.WifiLock? = null
    private var noisyReceiverRegistered = false

    private val app
        get() = application as SoundShareApp

    private val relayClient
        get() = app.relayStreamClient

    private val becomingNoisyReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            if (intent?.action == AudioManager.ACTION_AUDIO_BECOMING_NOISY) {
                stopRelayAndSelf()
            }
        }
    }

    private val audioFocusListener = AudioManager.OnAudioFocusChangeListener { focusChange ->
        when (focusChange) {
            AudioManager.AUDIOFOCUS_LOSS -> stopRelayAndSelf()
            AudioManager.AUDIOFOCUS_LOSS_TRANSIENT,
            AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK -> relayClient.setPausedForAudioFocus(true)
            AudioManager.AUDIOFOCUS_GAIN -> relayClient.setPausedForAudioFocus(false)
        }
    }

    override fun onCreate() {
        super.onCreate()
        audioManager = getSystemService(AUDIO_SERVICE) as? AudioManager
        ensureNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopRelayAndSelf()
                return START_NOT_STICKY
            }

            ACTION_START -> {
                val authUrl = intent.getStringExtra(EXTRA_AUTH_URL).orEmpty()
                val wsUrl = intent.getStringExtra(EXTRA_WS_URL).orEmpty()
                val label = intent.getStringExtra(EXTRA_LABEL).orEmpty()
                val encrypted = intent.getBooleanExtra(EXTRA_ENCRYPTED, false)
                val password = app.consumeSessionPassword().orEmpty()

                if (authUrl.isBlank() || wsUrl.isBlank() || password.length < RelayUrlParser.MIN_PASSWORD_LENGTH) {
                    stopSelf()
                    return START_NOT_STICKY
                }

                val endpoint = RelayEndpoint(authUrl, wsUrl, label, encrypted)
                if (!startForegroundSafe(buildNotification("Connecting to $label…"))) {
                    stopSelf()
                    return START_NOT_STICKY
                }
                startStreaming(endpoint, password)
                return START_NOT_STICKY
            }

            else -> {
                stopSelf()
                return START_NOT_STICKY
            }
        }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onDestroy() {
        stopResources()
        serviceScope.cancel()
        super.onDestroy()
    }

    private fun startStreaming(endpoint: RelayEndpoint, password: String) {
        streamJob?.cancel()
        statusObserverJob?.cancel()

        // Reset any stale terminal phase BEFORE observing state to prevent instant self-stop.
        relayClient.prepareForStart(endpoint)
        requestAudioFocus()
        acquireWifiLock()
        registerBecomingNoisyReceiver()
        relayClient.setPausedForAudioFocus(false)

        statusObserverJob = serviceScope.launch {
            relayClient.state.collectLatest { snap ->
                updateNotification(snap.statusText)
                if (snap.phase == ConnectionPhase.AUTH_FAILED ||
                    snap.phase == ConnectionPhase.RATE_LIMITED ||
                    snap.phase == ConnectionPhase.ERROR
                ) {
                    stopResources()
                    stopForeground(STOP_FOREGROUND_REMOVE)
                    stopSelf()
                }
            }
        }

        streamJob = serviceScope.launch {
            relayClient.runSession(endpoint, password)
            if (relayClient.state.value.phase == ConnectionPhase.DISCONNECTED) {
                stopResources()
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
            }
        }
    }

    private fun stopRelayAndSelf() {
        stopResources()
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    private fun stopResources() {
        statusObserverJob?.cancel()
        statusObserverJob = null
        streamJob?.cancel()
        streamJob = null
        relayClient.cancelActiveSocket()
        unregisterBecomingNoisyReceiver()
        abandonAudioFocus()
        releaseWifiLock()
    }

    private fun startForegroundSafe(notification: Notification): Boolean {
        return try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                startForeground(
                    NOTIFICATION_ID,
                    notification,
                    ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
                )
            } else {
                startForeground(NOTIFICATION_ID, notification)
            }
            true
        } catch (_: SecurityException) {
            false
        }
    }

    private fun updateNotification(text: String) {
        val manager = getSystemService(NOTIFICATION_SERVICE) as? NotificationManager ?: return
        manager.notify(NOTIFICATION_ID, buildNotification(text))
    }

    private fun buildNotification(contentText: String): Notification {
        val openAppIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val stopPendingIntent = PendingIntent.getService(
            this,
            1,
            buildStopIntent(this),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(contentText)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(openAppIntent)
            .addAction(0, getString(R.string.action_disconnect), stopPendingIntent)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
            .build()
    }

    private fun ensureNotificationChannel() {
        val channel = NotificationChannel(
            CHANNEL_ID,
            getString(R.string.notification_channel_name),
            NotificationManager.IMPORTANCE_LOW
        ).apply {
            description = getString(R.string.notification_channel_desc)
            setShowBadge(false)
        }
        val manager = getSystemService(NOTIFICATION_SERVICE) as? NotificationManager
        manager?.createNotificationChannel(channel)
    }

    private fun requestAudioFocus() {
        val am = audioManager ?: return
        val request = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN)
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                    .build()
            )
            .setOnAudioFocusChangeListener(audioFocusListener)
            .build()
        audioFocusRequest = request
        am.requestAudioFocus(request)
    }

    private fun abandonAudioFocus() {
        val am = audioManager ?: return
        val request = audioFocusRequest ?: return
        am.abandonAudioFocusRequest(request)
        audioFocusRequest = null
    }

    @Suppress("DEPRECATION")
    private fun acquireWifiLock() {
        if (wifiLock?.isHeld == true) return
        val wm = applicationContext.getSystemService(WIFI_SERVICE) as? WifiManager ?: return
        val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            WifiManager.WIFI_MODE_FULL_LOW_LATENCY
        } else {
            WifiManager.WIFI_MODE_FULL_HIGH_PERF
        }
        wifiLock = wm.createWifiLock(mode, "SoundShareListener:WifiLock").apply {
            setReferenceCounted(false)
            acquire()
        }
    }

    private fun releaseWifiLock() {
        try {
            wifiLock?.takeIf { it.isHeld }?.release()
        } catch (_: RuntimeException) {
        }
        wifiLock = null
    }

    private fun registerBecomingNoisyReceiver() {
        if (noisyReceiverRegistered) return
        ContextCompat.registerReceiver(
            this,
            becomingNoisyReceiver,
            IntentFilter(AudioManager.ACTION_AUDIO_BECOMING_NOISY),
            ContextCompat.RECEIVER_NOT_EXPORTED
        )
        noisyReceiverRegistered = true
    }

    private fun unregisterBecomingNoisyReceiver() {
        if (!noisyReceiverRegistered) return
        try {
            unregisterReceiver(becomingNoisyReceiver)
        } catch (_: IllegalArgumentException) {
        }
        noisyReceiverRegistered = false
    }
}
