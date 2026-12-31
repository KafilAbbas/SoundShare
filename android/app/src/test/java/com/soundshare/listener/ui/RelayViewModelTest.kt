package com.soundshare.listener.ui

import com.soundshare.listener.data.PreferencesRepository
import com.soundshare.listener.domain.AudioPreset
import com.soundshare.listener.domain.AudioTuningSettings
import com.soundshare.listener.domain.RelayConnectionSnapshot
import com.soundshare.listener.domain.SavedListenerPrefs
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class RelayViewModelTest {

    private val testDispatcher = StandardTestDispatcher()

    private class FakePreferencesRepository : PreferencesRepository {
        val flow = MutableStateFlow(SavedListenerPrefs(host = "192.168.1.42", port = 48200))
        override val prefs: Flow<SavedListenerPrefs> = flow
        var lastSavedHost: String? = null
        var lastSavedPort: Int? = null
        var lastSavedTuning: AudioTuningSettings? = null

        override suspend fun saveConnection(host: String, port: Int) {
            lastSavedHost = host
            lastSavedPort = port
        }

        override suspend fun saveTuning(tuning: AudioTuningSettings) {
            lastSavedTuning = tuning
        }
    }

    private class FakeTuningSink : RelayTuningSink {
        val flow = MutableStateFlow(RelayConnectionSnapshot())
        override val connectionState: StateFlow<RelayConnectionSnapshot> = flow.asStateFlow()
        var lastTuning: AudioTuningSettings? = null

        override fun updateTuning(tuning: AudioTuningSettings) {
            lastTuning = tuning
        }
    }

    @Before
    fun setup() {
        Dispatchers.setMain(testDispatcher)
    }

    @After
    fun tearDown() {
        Dispatchers.resetMain()
    }

    @Test
    fun onToggleConnect_validInputs_emitsStartServiceEventAndSavesHostOnly() = runTest {
        val repo = FakePreferencesRepository()
        val sink = FakeTuningSink()
        val vm = RelayViewModel(repo, sink)
        val events = mutableListOf<ListenerUiEvent>()
        val job = launch { vm.events.collect { events.add(it) } }

        advanceUntilIdle()
        vm.onPasswordChanged("MySecret1")
        vm.onToggleConnect()
        advanceUntilIdle()

        assertNull(vm.uiState.value.inputError)
        assertEquals(1, events.size)
        assertTrue(events[0] is ListenerUiEvent.StartService)
        val start = events[0] as ListenerUiEvent.StartService
        assertEquals("http://192.168.1.42:48200/auth", start.endpoint.authUrl)
        assertEquals("ws://192.168.1.42:48200/ws", start.endpoint.wsUrl)
        assertEquals("MySecret1", start.password)
        assertEquals("192.168.1.42", repo.lastSavedHost)
        assertEquals(48200, repo.lastSavedPort)

        job.cancel()
    }

    @Test
    fun onToggleConnect_shortPasswordOrPublicHttp_setsValidationError() = runTest {
        val repo = FakePreferencesRepository()
        val sink = FakeTuningSink()
        val vm = RelayViewModel(repo, sink)
        advanceUntilIdle()

        vm.onPasswordChanged("123")
        vm.onToggleConnect()
        assertNotNull(vm.uiState.value.inputError)

        vm.onHostChanged("http://example.com:48200")
        vm.onPasswordChanged("ValidPass1")
        vm.onToggleConnect()
        assertNotNull(vm.uiState.value.inputError)
    }

    @Test
    fun presetAndSliderEdit_switchesToCustomAndPersists() = runTest {
        val repo = FakePreferencesRepository()
        val sink = FakeTuningSink()
        val vm = RelayViewModel(repo, sink)
        advanceUntilIdle()

        vm.onPresetSelected(AudioPreset.MOVIE)
        advanceUntilIdle()
        assertEquals(AudioPreset.MOVIE, vm.uiState.value.tuning.preset)
        assertTrue(vm.uiState.value.tuning.nightMode)

        vm.onBassChanged(6f)
        advanceUntilIdle()
        assertEquals(AudioPreset.CUSTOM, vm.uiState.value.tuning.preset)
        assertEquals(6f, vm.uiState.value.tuning.bassDb, 0.001f)
        assertEquals(6f, repo.lastSavedTuning?.bassDb ?: 0f, 0.001f)
        assertEquals(6f, sink.lastTuning?.bassDb ?: 0f, 0.001f)
    }
}
