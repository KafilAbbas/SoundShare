package com.soundshare.listener.data

import com.soundshare.listener.audio.AudioTrackPlayer
import com.soundshare.listener.audio.AudioTuningProcessor
import com.soundshare.listener.domain.AudioTuningSettings
import com.soundshare.listener.domain.ConnectionPhase
import com.soundshare.listener.domain.RelayConnectionSnapshot
import com.soundshare.listener.domain.RelayEndpoint
import com.soundshare.listener.domain.SsarPacketParser
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import org.json.JSONObject
import java.io.IOException
import java.net.URLEncoder
import java.nio.charset.StandardCharsets
import java.util.Locale
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference
import kotlin.coroutines.resume

/**
 * Connects to a password-protected SoundShare Relay Server using the two-step flow:
 *  1) POST /auth with X-SoundShare-Password header -> receives single-use IP-bound session token
 *  2) Open WebSocket /ws?token=<token> (password never appears in URLs)
 *  3) Parse SSAR v1 PCM16 frames, downmix >2ch safely to stereo, apply DSP, and feed AudioTrackPlayer
 */
class RelayStreamClient(
    private val audioPlayer: AudioTrackPlayer = AudioTrackPlayer(),
    private val dspProcessor: AudioTuningProcessor = AudioTuningProcessor(),
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO,
    private val httpClient: OkHttpClient = OkHttpClient.Builder()
        .connectTimeout(5, TimeUnit.SECONDS)
        .readTimeout(10, TimeUnit.SECONDS)
        .writeTimeout(5, TimeUnit.SECONDS)
        .pingInterval(10, TimeUnit.SECONDS)
        .retryOnConnectionFailure(false)
        .build()
) {
    private val _state = MutableStateFlow(RelayConnectionSnapshot())
    val state: StateFlow<RelayConnectionSnapshot> = _state.asStateFlow()

    private val currentTuning = AtomicReference(AudioTuningSettings())
    private val pausedByFocus = AtomicBoolean(false)
    private val packetsReceived = AtomicLong(0L)
    private val droppedPackets = AtomicLong(0L)

    @Volatile
    private var activeSocket: WebSocket? = null

    fun updateTuning(tuning: AudioTuningSettings) {
        currentTuning.set(tuning.clamped())
    }

    /**
     * Transitions state synchronously before the foreground service starts observing,
     * preventing a stale terminal phase (AUTH_FAILED / RATE_LIMITED / ERROR) from stopping
     * a brand-new session before runSession launches.
     */
    fun prepareForStart(endpoint: RelayEndpoint) {
        _state.value = RelayConnectionSnapshot(
            phase = ConnectionPhase.AUTHENTICATING,
            statusText = "Verifying password…",
            activeEndpoint = endpoint.displayLabel
        )
    }

    fun setPausedForAudioFocus(paused: Boolean) {
        pausedByFocus.set(paused)
        if (paused) {
            audioPlayer.pause()
        } else {
            audioPlayer.resume()
        }
    }

    fun cancelActiveSocket() {
        val ws = activeSocket
        activeSocket = null
        ws?.cancel()
    }

    suspend fun runSession(endpoint: RelayEndpoint, password: String) = withContext(ioDispatcher) {
        packetsReceived.set(0L)
        droppedPackets.set(0L)
        var retryMs = 600L

        try {
            while (isActive) {
                _state.value = RelayConnectionSnapshot(
                    phase = if (retryMs == 600L) ConnectionPhase.AUTHENTICATING else ConnectionPhase.RECONNECTING,
                    statusText = if (retryMs == 600L) "Verifying password…" else "Reconnecting…",
                    packetsReceived = packetsReceived.get(),
                    droppedPackets = droppedPackets.get(),
                    activeEndpoint = endpoint.displayLabel
                )

                val authResult = requestSessionToken(endpoint.authUrl, password)
                when (authResult) {
                    is AuthResult.Success -> {
                        retryMs = 600L
                        val closed = streamWithToken(endpoint, authResult.token)
                        if (closed.fatalError != null) {
                            _state.update {
                                it.copy(
                                    phase = closed.phase,
                                    statusText = closed.fatalError,
                                    errorMessage = closed.fatalError
                                )
                            }
                            break
                        }
                    }

                    is AuthResult.Rejected -> {
                        val phase = if (authResult.statusCode == 429) {
                            ConnectionPhase.RATE_LIMITED
                        } else {
                            ConnectionPhase.AUTH_FAILED
                        }
                        _state.value = RelayConnectionSnapshot(
                            phase = phase,
                            statusText = authResult.message,
                            errorMessage = authResult.message,
                            activeEndpoint = endpoint.displayLabel
                        )
                        break
                    }

                    is AuthResult.TransientError -> {
                        _state.update {
                            it.copy(
                                phase = ConnectionPhase.RECONNECTING,
                                statusText = "Retrying in ${String.format(Locale.US, "%.1f", retryMs / 1000.0)}s…",
                                errorMessage = authResult.message,
                                activeEndpoint = endpoint.displayLabel
                            )
                        }
                    }
                }

                if (!isActive) break
                delay(retryMs)
                retryMs = (retryMs * 1.6).toLong().coerceAtMost(5000L)
            }
        } catch (ce: CancellationException) {
            throw ce
        } finally {
            cancelActiveSocket()
            audioPlayer.release()
            val cur = _state.value
            if (cur.phase != ConnectionPhase.AUTH_FAILED &&
                cur.phase != ConnectionPhase.RATE_LIMITED &&
                cur.phase != ConnectionPhase.ERROR
            ) {
                _state.value = RelayConnectionSnapshot(
                    phase = ConnectionPhase.DISCONNECTED,
                    statusText = "Locked · password required"
                )
            }
        }
    }

    private sealed interface AuthResult {
        data class Success(val token: String) : AuthResult
        data class Rejected(val statusCode: Int, val message: String) : AuthResult
        data class TransientError(val message: String) : AuthResult
    }

    private data class StreamEnd(val phase: ConnectionPhase, val fatalError: String? = null)

    private suspend fun requestSessionToken(authUrl: String, password: String): AuthResult =
        suspendCancellableCoroutine { cont ->
            val emptyBody = "".toRequestBody("text/plain".toMediaType())
            val req = Request.Builder()
                .url(authUrl)
                .post(emptyBody)
                .header("X-SoundShare-Password", password)
                .build()

            val call = httpClient.newCall(req)
            cont.invokeOnCancellation { call.cancel() }

            call.enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    if (cont.isActive) {
                        cont.resume(AuthResult.TransientError(e.message ?: "Could not reach host server."))
                    }
                }

                override fun onResponse(call: Call, response: Response) {
                    val result = try {
                        response.use { resp ->
                            val bodyText = resp.body?.string().orEmpty()
                            if (resp.isSuccessful) {
                                val token = runCatching {
                                    JSONObject(bodyText).optString("token", "")
                                }.getOrDefault("")
                                if (token.isNotEmpty()) {
                                    AuthResult.Success(token)
                                } else {
                                    AuthResult.TransientError("Server did not return a session token.")
                                }
                            } else {
                                val msg = runCatching {
                                    JSONObject(bodyText).optString("error", "")
                                }.getOrNull()?.takeIf { it.isNotBlank() }
                                    ?: when (resp.code) {
                                        401, 403 -> "Wrong password — access denied."
                                        429 -> "Too many failed attempts. Wait 30 seconds and try again."
                                        else -> "Auth failed (HTTP ${resp.code})."
                                    }
                                if (resp.code == 401 || resp.code == 403 || resp.code == 429) {
                                    AuthResult.Rejected(resp.code, msg)
                                } else {
                                    AuthResult.TransientError(msg)
                                }
                            }
                        }
                    } catch (ex: Exception) {
                        AuthResult.TransientError(ex.message ?: "Invalid server response.")
                    }

                    if (cont.isActive) {
                        cont.resume(result)
                    }
                }
            })
        }

    private suspend fun streamWithToken(endpoint: RelayEndpoint, token: String): StreamEnd =
        suspendCancellableCoroutine { cont ->
            val encodedToken = URLEncoder.encode(token, StandardCharsets.UTF_8.name())
            val wsRequest = Request.Builder()
                .url("${endpoint.wsUrl}?token=$encodedToken")
                .build()

            var pcmScratch = ShortArray(2048)
            var stereoScratch = ShortArray(2048)
            var audioPriorityApplied = false

            _state.update {
                it.copy(
                    phase = ConnectionPhase.CONNECTING,
                    statusText = "Connecting to ${endpoint.displayLabel}…",
                    errorMessage = null,
                    activeEndpoint = endpoint.displayLabel
                )
            }

            val ws = httpClient.newWebSocket(
                wsRequest,
                object : WebSocketListener() {
                    override fun onOpen(webSocket: WebSocket, response: Response) {
                        _state.update {
                            it.copy(
                                phase = ConnectionPhase.LIVE,
                                statusText = "Connected · live audio",
                                errorMessage = null,
                                activeEndpoint = endpoint.displayLabel
                            )
                        }
                    }

                    override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                        if (pausedByFocus.get()) return
                        if (!audioPriorityApplied) {
                            audioPriorityApplied = true
                            runCatching {
                                android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_AUDIO)
                            }
                        }
                        if (bytes.size > SsarPacketParser.MAX_PACKET_BYTES * 2) {
                            droppedPackets.incrementAndGet()
                            return
                        }

                        val raw = bytes.toByteArray()
                        val header = SsarPacketParser.parseHeader(raw, raw.size) ?: run {
                            droppedPackets.incrementAndGet()
                            return
                        }

                        val sampleCount = header.frameCount * header.channels
                        if (pcmScratch.size < sampleCount) {
                            pcmScratch = ShortArray(sampleCount)
                        }

                        SsarPacketParser.decodePcm16(raw, header, pcmScratch)

                        val outChannels: Int
                        val outSamples: ShortArray
                        val outCount: Int
                        if (header.channels > 2) {
                            val needed = header.frameCount * 2
                            if (stereoScratch.size < needed) {
                                stereoScratch = ShortArray(needed)
                            }
                            foldToStereo(pcmScratch, header.frameCount, header.channels, stereoScratch)
                            outChannels = 2
                            outSamples = stereoScratch
                            outCount = needed
                        } else {
                            outChannels = header.channels
                            outSamples = pcmScratch
                            outCount = sampleCount
                        }

                        val tuning = currentTuning.get()
                        dspProcessor.processInPlace(
                            samples = outSamples,
                            sampleCount = outCount,
                            sampleRateHz = header.sampleRateHz,
                            channelCount = outChannels,
                            rawSettings = tuning
                        )

                        val ok = audioPlayer.write(
                            samples = outSamples,
                            sampleCount = outCount,
                            sampleRateHz = header.sampleRateHz,
                            channels = outChannels,
                            targetBufferMs = tuning.jitterBufferMs
                        )
                        if (!ok) {
                            droppedPackets.incrementAndGet()
                        }

                        val count = packetsReceived.incrementAndGet()
                        if ((count and 15L) == 0L || count == 1L) {
                            _state.update {
                                it.copy(
                                    phase = ConnectionPhase.LIVE,
                                    packetsReceived = count,
                                    droppedPackets = droppedPackets.get(),
                                    sampleRateHz = header.sampleRateHz,
                                    channels = header.channels
                                )
                            }
                        }
                    }

                    override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                        activeSocket = null
                        if (cont.isActive) {
                            cont.resume(StreamEnd(ConnectionPhase.RECONNECTING))
                        }
                    }

                    override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                        activeSocket = null
                        val code = response?.code ?: 0
                        if (cont.isActive) {
                            when (code) {
                                401, 403 -> cont.resume(StreamEnd(ConnectionPhase.AUTH_FAILED, "Session rejected — check password."))
                                429 -> cont.resume(StreamEnd(ConnectionPhase.RATE_LIMITED, "Too many failed attempts. Wait 30 seconds."))
                                503 -> cont.resume(StreamEnd(ConnectionPhase.ERROR, "Host relay server is full."))
                                else -> cont.resume(StreamEnd(ConnectionPhase.RECONNECTING))
                            }
                        }
                    }
                }
            )

            activeSocket = ws
            cont.invokeOnCancellation {
                activeSocket = null
                ws.cancel()
            }
        }

    private fun foldToStereo(src: ShortArray, frames: Int, channels: Int, dst: ShortArray) {
        var si = 0
        var di = 0
        for (f in 0 until frames) {
            var l = src[si].toDouble()
            var r = src[si + 1].toDouble()
            when (channels) {
                3 -> {
                    val c = src[si + 2].toDouble() * 0.7071
                    l += c
                    r += c
                }
                4 -> {
                    // Quad: FL, FR, RL, RR
                    l += src[si + 2].toDouble() * 0.5
                    r += src[si + 3].toDouble() * 0.5
                }
                else -> {
                    // 5.1 / 7.1+ bed: FL, FR, C, LFE, SL, SR, [BL, BR]
                    if (channels > 2) {
                        val c = src[si + 2].toDouble() * 0.7071
                        l += c
                        r += c
                    }
                    if (channels > 3) {
                        val lfe = src[si + 3].toDouble() * 0.35
                        l += lfe
                        r += lfe
                    }
                    for (ch in 4 until channels) {
                        val s = src[si + ch].toDouble() * 0.5
                        if ((ch and 1) == 0) l += s else r += s
                    }
                }
            }
            dst[di] = l.toInt().coerceIn(-32767, 32767).toShort()
            dst[di + 1] = r.toInt().coerceIn(-32767, 32767).toShort()
            si += channels
            di += 2
        }
    }
}
