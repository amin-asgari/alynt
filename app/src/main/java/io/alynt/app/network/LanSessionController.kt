package io.alynt.app.network

import android.content.Context
import android.util.Base64
import android.util.Log
import io.alynt.app.media.MediaSettingsRepository
import io.alynt.app.model.Endpoint
import io.alynt.app.model.Feature
import io.alynt.app.model.FeatureUpdate
import io.alynt.app.model.RemotePointerEvent
import io.alynt.app.model.SessionState
import io.alynt.app.model.WindowsPermission
import io.alynt.app.model.WindowsPermissionState
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.nio.charset.StandardCharsets
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import kotlin.coroutines.cancellation.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

class LanSessionController(
    private val context: Context,
    mediaSettingsRepository: MediaSettingsRepository,
) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val mutableCaptureErrors = MutableSharedFlow<Pair<Feature, String>>(extraBufferCapacity = 8)
    val captureErrors = mutableCaptureErrors.asSharedFlow()
    private val mediaServer = LanMediaServer(context, scope, mediaSettingsRepository, { feature, reason ->
        mutableCaptureErrors.tryEmit(feature to reason)
    }) {
        val sessionId = activeSessionId
        val peerAddress = activePeerAddress
        if (sessionId == null || peerAddress == null) null
        else MediaAuthorization(sessionId, peerAddress)
    }
    private val writeLock = Any()
    private val clipboardSendMutex = Mutex()
    private val clipboardAssembler = ClipboardTransferAssembler()
    private val socketLock = Any()
    private val stopRequested = AtomicBoolean(true)
    private val operationGeneration = AtomicLong(0)
    @Volatile private var requestedPort: Int? = null
    @Volatile private var peerSupportsClipboardText = false
    @Volatile private var activeSessionId: String? = null
    @Volatile private var activePeerAddress: InetAddress? = null

    private var listenerJob: Job? = null
    private var serverSocket: ServerSocket? = null
    private var activeSocket: Socket? = null
    private var activeOutput: DataOutputStream? = null

    private val mutableState = MutableStateFlow<SessionState>(SessionState.Stopped)
    val state: StateFlow<SessionState> = mutableState.asStateFlow()
    private val mutableWindowsPermissions = MutableStateFlow(defaultWindowsPermissions())
    val windowsPermissions: StateFlow<Map<Feature, WindowsPermission>> =
        mutableWindowsPermissions.asStateFlow()
    private val mutableRemoteFeatureUpdates = MutableSharedFlow<FeatureUpdate>(extraBufferCapacity = 16)
    val remoteFeatureUpdates: SharedFlow<FeatureUpdate> = mutableRemoteFeatureUpdates.asSharedFlow()
    private val mutableRemoteClipboardTexts = MutableSharedFlow<String>(extraBufferCapacity = 2)
    val remoteClipboardTexts: SharedFlow<String> = mutableRemoteClipboardTexts.asSharedFlow()
    val cameraVideo = mediaServer.cameraVideo
    val screenVideo = mediaServer.screenVideo
    val screenFrame = mediaServer.screenFrame
    val cameraPreview = mediaServer.cameraPreview
    val mediaConnected = mediaServer.connected
    private val featureMessages = Channel<Pair<SessionState.Connected, LanProtocol.Frame>>(Channel.UNLIMITED)

    init {
        scope.launch {
            for ((session, frame) in featureMessages) {
                if (state.value == session) sendFrame(frame)
            }
        }
    }

    fun startListening(port: Int = Endpoint.DEFAULT_PORT) {
        if (!stopRequested.get() && requestedPort == port) return

        val generation = operationGeneration.incrementAndGet()
        requestedPort = port
        stopRequested.set(false)
        mutableState.value = SessionState.Starting(port)
        scope.launch {
            closeSockets()
            listenerJob?.cancelAndJoin()
            if (operationGeneration.get() != generation) return@launch
            listenerJob = launch { listenLoop(port) }
        }
    }

    fun stopListening() {
        operationGeneration.incrementAndGet()
        requestedPort = null
        stopRequested.set(true)
        mediaServer.resetRequestedFeatures()
        mediaServer.stop()
        scope.launch {
            sendFrame(LanProtocol.Frame(LanProtocol.Kind.GOODBYE))
            closeSockets()
            listenerJob?.cancelAndJoin()
            listenerJob = null
            mutableState.value = SessionState.Stopped
        }
    }

    fun setFeatureEnabled(feature: Feature, enabled: Boolean, captureError: String? = null) {
        val session = state.value as? SessionState.Connected ?: return
        val enabledValue = if (enabled) "1" else "0"
        val errorField = captureError?.let { ";error=$it" }.orEmpty()
        featureMessages.trySend(
            session to LanProtocol.Frame(
                kind = LanProtocol.Kind.FEATURE,
                payload = "name=${feature.wireName};enabled=$enabledValue$errorField",
            ),
        )
    }

    /**
     * Applies phone-owned media features only after ConnectionService has updated
     * its foreground-service types. Android requires the microphone/camera type to
     * be active before those while-in-use resources are opened.
     */
    fun applyPhoneFeatureStates(features: Map<Feature, Boolean>) {
        mediaServer.setPhoneFeatureEnabled(Feature.PHONE_SPEAKER, features[Feature.PHONE_SPEAKER] == true)
        mediaServer.setPhoneFeatureEnabled(Feature.SCREEN_VIEW, features[Feature.SCREEN_VIEW] == true)
        mediaServer.setPhoneFeatureEnabled(
            Feature.PHONE_MIC,
            features[Feature.PHONE_MIC] == true,
        )
        mediaServer.setPhoneFeatureEnabled(
            Feature.PHONE_CAMERA,
            features[Feature.PHONE_CAMERA] == true,
        )
    }

    fun requestWindowsPermission(feature: Feature) {
        if (feature != Feature.SCREEN_VIEW && feature != Feature.REMOTE_CONTROL) return
        val current = mutableWindowsPermissions.value[feature] ?: WindowsPermission()
        if (current.isGranted || current.state == WindowsPermissionState.REQUESTED) return

        mutableWindowsPermissions.value = mutableWindowsPermissions.value + (
            feature to WindowsPermission(state = WindowsPermissionState.REQUESTED)
        )
        scope.launch {
            sendFrame(
                LanProtocol.Frame(
                    kind = LanProtocol.Kind.PERMISSION_REQUEST,
                    payload = "name=${feature.wireName}",
                ),
            )
        }
    }

    fun sendRemotePointerEvent(event: RemotePointerEvent) {
        if (mutableState.value !is SessionState.Connected) return
        if (mutableWindowsPermissions.value[Feature.REMOTE_CONTROL]?.isGranted != true) return

        val payload = if (event.action == io.alynt.app.model.RemotePointerAction.MOVE) {
            val dx = event.normalizedDeltaX.coerceIn(-1f, 1f)
            val dy = event.normalizedDeltaY.coerceIn(-1f, 1f)
            "type=pointer;action=${event.action.wireName};dx=$dx;dy=$dy"
        } else {
            "type=pointer;action=${event.action.wireName}"
        }
        val session = state.value as? SessionState.Connected ?: return
        featureMessages.trySend(
            session to LanProtocol.Frame(
                    kind = LanProtocol.Kind.REMOTE_INPUT,
                    payload = payload,
            ),
        )
    }

    fun sendRemoteText(text: String) {
        if (text.isEmpty() || mutableState.value !is SessionState.Connected) return
        if (mutableWindowsPermissions.value[Feature.REMOTE_CONTROL]?.isGranted != true) return
        val encoded = Base64.encodeToString(text.toByteArray(StandardCharsets.UTF_8), Base64.NO_WRAP)
        val session = state.value as? SessionState.Connected ?: return
        featureMessages.trySend(
            session to LanProtocol.Frame(
                    kind = LanProtocol.Kind.REMOTE_INPUT,
                    payload = "type=text;data=$encoded",
            ),
        )
    }

    fun sendRemoteKey(key: String) {
        if (key !in setOf("backspace", "enter")) return
        if (mutableState.value !is SessionState.Connected) return
        if (mutableWindowsPermissions.value[Feature.REMOTE_CONTROL]?.isGranted != true) return
        val session = state.value as? SessionState.Connected ?: return
        featureMessages.trySend(
            session to LanProtocol.Frame(
                    kind = LanProtocol.Kind.REMOTE_INPUT,
                    payload = "type=key;key=$key",
            ),
        )
    }

    fun sendClipboardText(text: String) {
        if (mutableState.value !is SessionState.Connected) return
        if (!peerSupportsClipboardText) return
        scope.launch {
            clipboardSendMutex.withLock {
                val output = synchronized(socketLock) { activeOutput } ?: return@withLock
                runCatching {
                    synchronized(writeLock) {
                        ClipboardTransfer.frames(text).forEach { frame -> LanProtocol.write(output, frame) }
                    }
                }
            }
        }
    }

    private suspend fun listenLoop(port: Int) {
        try {
            val server = ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(port), CLIENT_BACKLOG)
            }
            synchronized(socketLock) { serverSocket = server }

            while (currentCoroutineContext().isActive && !stopRequested.get()) {
                mutableState.value = SessionState.Listening(port)
                val client = server.accept()
                if (stopRequested.get()) {
                    runCatching { client.close() }
                    break
                }

                try {
                    runSession(client)
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (error: Exception) {
                    Log.w(TAG, "Windows session ended: ${error.message}", error)
                    // A rejected or dropped peer must not stop the phone listener.
                } finally {
                    closeActiveClient()
                }
            }
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (error: Exception) {
            if (!stopRequested.get()) {
                mutableState.value = SessionState.Error(
                    port = port,
                    reason = error.message ?: "Unable to start the LAN listener",
                )
            }
        } finally {
            closeSockets()
            if (stopRequested.get()) mutableState.value = SessionState.Stopped
        }
    }

    private fun runSession(socket: Socket) {
        synchronized(socketLock) { activeSocket = socket }
        socket.tcpNoDelay = true
        socket.keepAlive = true
        socket.soTimeout = HANDSHAKE_TIMEOUT_MS

        val endpoint = Endpoint(
            host = socket.inetAddress.hostAddress ?: "unknown",
            port = socket.port,
        )
        val input = DataInputStream(BufferedInputStream(socket.getInputStream(), BUFFER_SIZE))
        val output = DataOutputStream(BufferedOutputStream(socket.getOutputStream(), BUFFER_SIZE))
        synchronized(socketLock) { activeOutput = output }

        mutableState.value = SessionState.Authenticating(endpoint)
        val hello = LanProtocol.read(input)
        if (hello.kind != LanProtocol.Kind.HELLO) {
            sendFrameBlocking(
                output,
                LanProtocol.Frame(LanProtocol.Kind.REJECT, "Windows must start with HELLO"),
            )
            throw ProtocolException("Expected HELLO, received ${hello.kind}")
        }

        val helloFields = parseFields(hello.payload)
        peerSupportsClipboardText = helloFields["caps"]
            ?.split(',')
            ?.any { it == CAPABILITY_CLIPBOARD_TEXT_V1 } == true

        val sessionId = UUID.randomUUID().toString()
        activeSessionId = sessionId
        activePeerAddress = socket.inetAddress
        val caps = helloFields["caps"].orEmpty().split(',')
        val mediaPort = mediaServer.openSession(socket.localAddress, "camera_avc" in caps)
        mutableWindowsPermissions.value = defaultWindowsPermissions()
        sendFrameBlocking(
            output,
            LanProtocol.Frame(
                LanProtocol.Kind.ACCEPT,
                "session=$sessionId;app=android-v1.4.0;caps=" +
                    "$CAPABILITY_CLIPBOARD_TEXT_V1,$CAPABILITY_SCREEN_MJPEG_V1," +
                    "$CAPABILITY_SPEAKER_PCM_V1,$CAPABILITY_MIC_PCM_V1," +
                    "$CAPABILITY_CAMERA_JPEG_V1,$CAPABILITY_MEDIA_UDP_V2;" +
                    "media_port=${mediaPort ?: 0};video_port=${mediaServer.videoPort};screen_avc=1",
            ),
        )
        mutableState.value = SessionState.Connected(
            endpoint = endpoint,
            sessionId = sessionId,
            connectedAtMillis = System.currentTimeMillis(),
        )

        socket.soTimeout = HEARTBEAT_INTERVAL_MS
        while (!stopRequested.get()) {
            val frame = try {
                LanProtocol.read(input)
            } catch (_: SocketTimeoutException) {
                sendFrameBlocking(output, LanProtocol.Frame(LanProtocol.Kind.PING))
                continue
            }

            when (frame.kind) {
                LanProtocol.Kind.PING -> sendFrameBlocking(output, LanProtocol.Frame(LanProtocol.Kind.PONG))
                LanProtocol.Kind.PONG -> Unit
                LanProtocol.Kind.FEATURE -> handleFeatureFrame(frame.payload)
                LanProtocol.Kind.PERMISSION -> handlePermissionFrame(frame.payload)
                LanProtocol.Kind.CLIPBOARD_BEGIN,
                LanProtocol.Kind.CLIPBOARD_CHUNK,
                LanProtocol.Kind.CLIPBOARD_END,
                -> handleClipboardFrame(frame)
                LanProtocol.Kind.GOODBYE -> return
                LanProtocol.Kind.REJECT -> throw ProtocolException(frame.payload.ifBlank { "Session rejected" })
                LanProtocol.Kind.UNKNOWN -> Log.d(TAG, "Ignoring a message kind added by a newer peer")
                else -> Unit
            }
        }
    }

    private fun sendFrame(frame: LanProtocol.Frame) {
        val output = synchronized(socketLock) { activeOutput } ?: return
        runCatching { sendFrameBlocking(output, frame) }
    }

    private fun sendFrameBlocking(output: DataOutputStream, frame: LanProtocol.Frame) {
        synchronized(writeLock) { LanProtocol.write(output, frame) }
    }

    private fun handleFeatureFrame(payload: String) {
        val fields = parseFields(payload)
        val feature = Feature.entries.firstOrNull { it.wireName == fields["name"] } ?: return
        // Camera and microphone are enabled locally after Android grants consent.
        if (feature == Feature.PHONE_MIC || feature == Feature.PHONE_CAMERA) return
        val enabled = when (fields["enabled"]) {
            "1", "true" -> true
            "0", "false" -> false
            else -> return
        }
        mutableRemoteFeatureUpdates.tryEmit(FeatureUpdate(feature, enabled))
    }

    private fun handlePermissionFrame(payload: String) {
        val fields = parseFields(payload)
        val feature = Feature.entries.firstOrNull { it.wireName == fields["name"] } ?: return
        if (feature != Feature.SCREEN_VIEW && feature != Feature.REMOTE_CONTROL) return

        mutableWindowsPermissions.value = mutableWindowsPermissions.value + (
            feature to WindowsPermission(
                state = WindowsPermissionState.fromWireName(fields["state"].orEmpty()),
                remembered = fields["remembered"] == "1" || fields["remembered"] == "true",
            )
        )
    }

    private fun handleClipboardFrame(frame: LanProtocol.Frame) {
        clipboardAssembler.accept(frame)?.let { text ->
            mutableRemoteClipboardTexts.tryEmit(text)
        }
    }

    private fun parseFields(payload: String): Map<String, String> = payload
        .split(';')
        .mapNotNull { field ->
            val separator = field.indexOf('=')
            if (separator <= 0) null else field.substring(0, separator) to field.substring(separator + 1)
        }
        .toMap()

    private fun closeSockets() {
        val server = synchronized(socketLock) {
            serverSocket.also { serverSocket = null }
        }
        runCatching { server?.close() }
        closeActiveClient()
    }

    private fun closeActiveClient() {
        clipboardAssembler.reset()
        peerSupportsClipboardText = false
        activeSessionId = null
        activePeerAddress = null
        mediaServer.closeSession()
        val socket = synchronized(socketLock) {
            activeOutput = null
            activeSocket.also { activeSocket = null }
        }
        runCatching { socket?.close() }
    }

    companion object {
        private const val CLIENT_BACKLOG = 1
        private const val HANDSHAKE_TIMEOUT_MS = 7_000
        private const val HEARTBEAT_INTERVAL_MS = 20_000
        private const val BUFFER_SIZE = 32 * 1_024
        private const val CAPABILITY_CLIPBOARD_TEXT_V1 = "clipboard_text_v1"
        private const val CAPABILITY_SCREEN_MJPEG_V1 = "screen_mjpeg_v1"
        private const val CAPABILITY_SPEAKER_PCM_V1 = "speaker_pcm_v1"
        private const val CAPABILITY_MIC_PCM_V1 = "mic_pcm_v1"
        private const val CAPABILITY_CAMERA_JPEG_V1 = "camera_jpeg_v1"
        private const val CAPABILITY_MEDIA_UDP_V2 = "media_udp_v2"
        private const val TAG = "AlyntSession"

        private fun defaultWindowsPermissions(): Map<Feature, WindowsPermission> = mapOf(
            Feature.SCREEN_VIEW to WindowsPermission(),
            Feature.REMOTE_CONTROL to WindowsPermission(),
        )
    }
}
