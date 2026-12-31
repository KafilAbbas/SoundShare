package com.soundshare.listener.ui

import androidx.lifecycle.ViewModel
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.viewModelScope
import com.soundshare.listener.data.PreferencesRepository
import com.soundshare.listener.domain.AudioPreset
import com.soundshare.listener.domain.AudioTuningSettings
import com.soundshare.listener.domain.ConnectionPhase
import com.soundshare.listener.domain.RelayConnectionSnapshot
import com.soundshare.listener.domain.RelayEndpoint
import com.soundshare.listener.domain.RelayUrlParser
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

data class ListenerUiState(
    val hostInput: String = "",
    val portInput: String = RelayUrlParser.DEFAULT_PORT.toString(),
    val passwordInput: String = "",
    val passwordVisible: Boolean = false,
    val inputError: String? = null,
    val connection: RelayConnectionSnapshot = RelayConnectionSnapshot(),
    val tuning: AudioTuningSettings = AudioTuningSettings()
) {
    val isConnectedOrConnecting: Boolean get() = connection.isActive
    val canEditConnection: Boolean get() = !connection.isActive
}

sealed interface ListenerUiEvent {
    data class StartService(val endpoint: RelayEndpoint, val password: String) : ListenerUiEvent
    data object StopService : ListenerUiEvent
}

interface RelayTuningSink {
    val connectionState: StateFlow<RelayConnectionSnapshot>
    fun updateTuning(tuning: AudioTuningSettings)
}

class RelayViewModel(
    private val preferencesRepository: PreferencesRepository,
    private val tuningSink: RelayTuningSink
) : ViewModel() {

    private val _uiState = MutableStateFlow(ListenerUiState())
    val uiState: StateFlow<ListenerUiState> = _uiState.asStateFlow()

    private val _events = MutableSharedFlow<ListenerUiEvent>(replay = 0, extraBufferCapacity = 1)
    val events: SharedFlow<ListenerUiEvent> = _events.asSharedFlow()

    private var saveTuningJob: Job? = null
    private var pendingPermissionStart: Pair<RelayEndpoint, String>? = null

    init {
        viewModelScope.launch {
            val saved = preferencesRepository.prefs.first()
            _uiState.update { state ->
                state.copy(
                    hostInput = saved.host,
                    portInput = saved.port.toString(),
                    tuning = saved.tuning
                )
            }
            tuningSink.updateTuning(saved.tuning)
        }

        viewModelScope.launch {
            tuningSink.connectionState.collect { snapshot ->
                _uiState.update { state ->
                    state.copy(connection = snapshot)
                }
            }
        }
    }

    fun onHostChanged(value: String) {
        _uiState.update { it.copy(hostInput = value, inputError = null) }
    }

    fun onPortChanged(value: String) {
        val digitsOnly = value.filter { it.isDigit() }.take(5)
        _uiState.update { it.copy(portInput = digitsOnly, inputError = null) }
    }

    fun onPasswordChanged(value: String) {
        _uiState.update {
            it.copy(
                passwordInput = value.take(RelayUrlParser.MAX_PASSWORD_LENGTH),
                inputError = null
            )
        }
    }

    fun onTogglePasswordVisibility() {
        _uiState.update { it.copy(passwordVisible = !it.passwordVisible) }
    }

    fun onToggleConnect() {
        val state = _uiState.value
        if (state.isConnectedOrConnecting) {
            _events.tryEmit(ListenerUiEvent.StopService)
            return
        }

        val port = state.portInput.toIntOrNull()
        if (port == null || port !in 1..65535) {
            _uiState.update { it.copy(inputError = "Port must be between 1 and 65535.") }
            return
        }

        val endpointResult = RelayUrlParser.parse(state.hostInput, port)
        val endpoint = endpointResult.getOrElse { ex ->
            _uiState.update { it.copy(inputError = ex.message ?: "Invalid host address.") }
            return
        }

        val password = state.passwordInput.trim()
        if (password.length < RelayUrlParser.MIN_PASSWORD_LENGTH) {
            _uiState.update {
                it.copy(inputError = "Password must be at least ${RelayUrlParser.MIN_PASSWORD_LENGTH} characters.")
            }
            return
        }

        _uiState.update { it.copy(inputError = null) }
        viewModelScope.launch {
            preferencesRepository.saveConnection(state.hostInput, port)
        }
        _events.tryEmit(ListenerUiEvent.StartService(endpoint, password))
    }

    fun onPresetSelected(preset: AudioPreset) {
        updateTuningAndPersist { current -> AudioTuningSettings.fromPreset(preset, current) }
    }

    fun onVolumeChanged(value: Int) {
        updateTuningAndPersist { current -> current.copy(volumePct = value) }
    }

    fun onBassChanged(value: Float) {
        updateTuningAndPersist { current -> current.copy(preset = AudioPreset.CUSTOM, bassDb = value) }
    }

    fun onDialogueChanged(value: Float) {
        updateTuningAndPersist { current -> current.copy(preset = AudioPreset.CUSTOM, dialogueDb = value) }
    }

    fun onTrebleChanged(value: Float) {
        updateTuningAndPersist { current -> current.copy(preset = AudioPreset.CUSTOM, trebleDb = value) }
    }

    fun onStereoWidthChanged(value: Int) {
        updateTuningAndPersist { current -> current.copy(preset = AudioPreset.CUSTOM, stereoWidthPct = value) }
    }

    fun onJitterBufferChanged(value: Int) {
        updateTuningAndPersist { current -> current.copy(jitterBufferMs = value) }
    }

    fun onNightModeChanged(enabled: Boolean) {
        updateTuningAndPersist { current -> current.copy(preset = AudioPreset.CUSTOM, nightMode = enabled) }
    }

    fun onToggleMute() {
        updateTuningAndPersist(persist = false) { current -> current.copy(muted = !current.muted) }
    }

    fun onResetTuning() {
        updateTuningAndPersist { AudioTuningSettings() }
    }

    fun stagePendingPermissionStart(endpoint: RelayEndpoint, password: String) {
        pendingPermissionStart = endpoint to password
    }

    fun consumePendingPermissionStart(): Pair<RelayEndpoint, String>? {
        val value = pendingPermissionStart
        pendingPermissionStart = null
        return value
    }

    private fun updateTuningAndPersist(
        persist: Boolean = true,
        transform: (AudioTuningSettings) -> AudioTuningSettings
    ) {
        val next = transform(_uiState.value.tuning).clamped()
        _uiState.update { it.copy(tuning = next) }
        tuningSink.updateTuning(next)
        if (persist) {
            saveTuningJob?.cancel()
            saveTuningJob = viewModelScope.launch {
                delay(300L)
                preferencesRepository.saveTuning(next)
            }
        }
    }

    companion object {
        fun factory(
            preferencesRepository: PreferencesRepository,
            tuningSink: RelayTuningSink
        ): ViewModelProvider.Factory = object : ViewModelProvider.Factory {
            @Suppress("UNCHECKED_CAST")
            override fun <T : ViewModel> create(modelClass: Class<T>): T {
                return RelayViewModel(preferencesRepository, tuningSink) as T
            }
        }
    }
}
