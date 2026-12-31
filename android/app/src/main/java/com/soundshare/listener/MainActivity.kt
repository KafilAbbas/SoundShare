package com.soundshare.listener

import android.Manifest
import android.app.AlertDialog
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.soundshare.listener.domain.AudioTuningSettings
import com.soundshare.listener.domain.RelayConnectionSnapshot
import com.soundshare.listener.domain.RelayEndpoint
import com.soundshare.listener.service.AudioRelayService
import com.soundshare.listener.ui.ListenerScreen
import com.soundshare.listener.ui.ListenerUiEvent
import com.soundshare.listener.ui.RelayTuningSink
import com.soundshare.listener.ui.RelayViewModel
import com.soundshare.listener.ui.theme.SoundShareTheme
import kotlinx.coroutines.flow.StateFlow

class MainActivity : ComponentActivity() {

    private val viewModel: RelayViewModel by viewModels {
        val app = application as SoundShareApp
        val sink = object : RelayTuningSink {
            override val connectionState: StateFlow<RelayConnectionSnapshot>
                get() = app.relayStreamClient.state

            override fun updateTuning(tuning: AudioTuningSettings) {
                app.relayStreamClient.updateTuning(tuning)
            }
        }
        RelayViewModel.factory(app.preferencesRepository, sink)
    }

    private val notificationPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { _ ->
        // Audio playback works whether or not notifications are granted.
        val pending = viewModel.consumePendingPermissionStart()
        if (pending != null) {
            startRelayService(pending.first, pending.second)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        enableEdgeToEdge()
        super.onCreate(savedInstanceState)

        setContent {
            SoundShareTheme {
                val state by viewModel.uiState.collectAsStateWithLifecycle()

                LaunchedEffect(Unit) {
                    viewModel.events.collect { event ->
                        when (event) {
                            is ListenerUiEvent.StartService -> requestStartWithNotificationCheck(event.endpoint, event.password)
                            is ListenerUiEvent.StopService -> stopService(AudioRelayService.buildStopIntent(this@MainActivity))
                        }
                    }
                }

                ListenerScreen(
                    state = state,
                    onHostChanged = viewModel::onHostChanged,
                    onPortChanged = viewModel::onPortChanged,
                    onPasswordChanged = viewModel::onPasswordChanged,
                    onTogglePasswordVisibility = viewModel::onTogglePasswordVisibility,
                    onToggleConnect = viewModel::onToggleConnect,
                    onPresetSelected = viewModel::onPresetSelected,
                    onVolumeChanged = viewModel::onVolumeChanged,
                    onBassChanged = viewModel::onBassChanged,
                    onDialogueChanged = viewModel::onDialogueChanged,
                    onTrebleChanged = viewModel::onTrebleChanged,
                    onStereoWidthChanged = viewModel::onStereoWidthChanged,
                    onJitterBufferChanged = viewModel::onJitterBufferChanged,
                    onNightModeChanged = viewModel::onNightModeChanged,
                    onToggleMute = viewModel::onToggleMute,
                    onResetTuning = viewModel::onResetTuning
                )
            }
        }
    }

    private fun requestStartWithNotificationCheck(endpoint: RelayEndpoint, password: String) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
            startRelayService(endpoint, password)
            return
        }

        val permission = Manifest.permission.POST_NOTIFICATIONS
        when {
            ContextCompat.checkSelfPermission(this, permission) == PackageManager.PERMISSION_GRANTED -> {
                startRelayService(endpoint, password)
            }
            shouldShowRequestPermissionRationale(permission) -> {
                viewModel.stagePendingPermissionStart(endpoint, password)
                showNotificationRationaleDialog(permission)
            }
            else -> {
                viewModel.stagePendingPermissionStart(endpoint, password)
                notificationPermissionLauncher.launch(permission)
            }
        }
    }

    private fun showNotificationRationaleDialog(permission: String) {
        AlertDialog.Builder(this)
            .setTitle("Playback notification")
            .setMessage("Allow notifications so you can see live playback status and disconnect quickly while the screen is locked.")
            .setPositiveButton("Continue") { _, _ ->
                notificationPermissionLauncher.launch(permission)
            }
            .setNegativeButton("Not now") { _, _ ->
                val pending = viewModel.consumePendingPermissionStart()
                if (pending != null) {
                    startRelayService(pending.first, pending.second)
                }
            }
            .setNeutralButton("Settings") { _, _ ->
                viewModel.consumePendingPermissionStart()
                val intent = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS).apply {
                    data = Uri.fromParts("package", packageName, null)
                }
                startActivity(intent)
            }
            .show()
    }

    private fun startRelayService(endpoint: RelayEndpoint, password: String) {
        val app = application as SoundShareApp
        app.stageSessionPassword(password)
        val intent = AudioRelayService.buildStartIntent(this, endpoint)
        ContextCompat.startForegroundService(this, intent)
    }
}
