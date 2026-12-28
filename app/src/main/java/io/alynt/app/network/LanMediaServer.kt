package io.alynt.app.network

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.util.Log
import io.alynt.app.media.MediaSettingsRepository
import io.alynt.app.media.CameraPreviewFrame
import io.alynt.app.media.PhoneCameraSource
import io.alynt.app.media.PhoneMicrophoneSource
import io.alynt.app.model.Feature
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketException
import java.nio.charset.StandardCharsets
import java.util.concurrent.atomic.AtomicBoolean
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.yield

internal data class MediaAuthorization(
    val sessionId: String,
    val peerAddress: InetAddress,
)

/**
 * UDP media endpoint. Reliable state, permissions and clipboard remain on the TCP
 * control channel so dropped media packets never corrupt application state.
 */
internal class LanMediaServer(
    private val context: Context,
    private val scope: CoroutineScope,
    private val settingsRepository: MediaSettingsRepository,
    private val onCaptureError: (Feature, String) -> Unit,
    private val authorizationProvider: () -> MediaAuthorization?,
) {
    private val socketLock = Any()
    private val sendLock = Any()
    private val videoSendLock = Any()
    private var videoSocket: DatagramSocket? = null
    private var videoPeer: InetSocketAddress? = null
    val videoPort get() = videoSocket?.localPort ?: 0
    @Volatile private var speakerEnabled = false
    @Volatile private var screenEnabled = false
    @Volatile private var speakerFormat: String? = null
    private val videoAssembler = MediaFrameAssembler()
    val screenVideo = io.alynt.app.media.VideoRenderer()
    val cameraVideo = io.alynt.app.media.VideoRenderer()
    private val audioLock = Any()
    private val stopRequested = AtomicBoolean(true)
    private val speakerReady = Channel<Unit>(Channel.CONFLATED)
    @Volatile private var output: SpeakerPlayout? = null
    private val legacy = Channel<ByteArray>(12, BufferOverflow.DROP_OLDEST)
    private val audioDispatcher = java.util.concurrent.Executors.newSingleThreadExecutor { job ->
        Thread({
            runCatching { android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_AUDIO) }
            job.run()
        }, "AlyntPlayout").apply { isDaemon = true }
    }.asCoroutineDispatcher()
    private val screenJpegFrames = Channel<ByteArray>(
        capacity = 1,
        onBufferOverflow = BufferOverflow.DROP_OLDEST,
    )
    private val outboundMicFrames = Channel<MediaProtocol.Frame>(4, BufferOverflow.DROP_OLDEST)
    private val outboundRealtimeFrames = Channel<MediaProtocol.Frame>(
        capacity = 7,
        onBufferOverflow = BufferOverflow.DROP_OLDEST,
    )
    private val outboundVideoFrames = Channel<MediaProtocol.Frame>(
        capacity = 3,
        onBufferOverflow = BufferOverflow.DROP_OLDEST,
    )
    private val inboundAssembler = MediaFrameAssembler()
    private val playbackReference = io.alynt.app.media.PlaybackReference()
    private val microphoneSource = PhoneMicrophoneSource(context, scope, ::publishFrame, playbackReference, settingsRepository::reportEchoSupport) { reason ->
        onCaptureError(Feature.PHONE_MIC, reason)
    }
    private val cameraSource = PhoneCameraSource(
        context,
        scope,
        settingsRepository,
        ::publishFrame,
        ::publishCameraPreview,
        cameraVideo,
    ) { reason -> onCaptureError(Feature.PHONE_CAMERA, reason) }

    private var listenerJob: Job? = null
    private var udpSocket: DatagramSocket? = null
    private var activePeer: InetSocketAddress? = null
    private var speakerTrack: AudioTrack? = null

    private val mutableConnected = MutableStateFlow(false)
    val connected: StateFlow<Boolean> = mutableConnected.asStateFlow()
    private val mutableScreenFrame = MutableStateFlow<Bitmap?>(null)
    val screenFrame: StateFlow<Bitmap?> = mutableScreenFrame.asStateFlow()
    private val mutableCameraPreview = MutableStateFlow<CameraPreviewFrame?>(null)
    val cameraPreview: StateFlow<CameraPreviewFrame?> = mutableCameraPreview.asStateFlow()

    init {
        cameraVideo.requestSync = cameraSource::requestSync
        screenVideo.requestSync = {
            if (screenEnabled) publishFrame(MediaProtocol.Frame(MediaProtocol.Kind.SCREEN_SYNC))
        }
        scope.coroutineContext[Job]?.invokeOnCompletion { audioDispatcher.close() }
        scope.launch(audioDispatcher) {
            var scratch = ByteArray(0)
            for (signal in speakerReady) {
                while (isActive) {
                    val current: AudioTrack?
                    val queue: SpeakerPlayout?
                    synchronized(audioLock) { current = speakerTrack; queue = output }
                    val track = current ?: break
                    val packet = if (queue != null) {
                        if (scratch.size != queue.bytes) scratch = ByteArray(queue.bytes)
                        if (queue.waitingForPacket()) {
                            speakerReady.tryReceive()
                            if (queue.waitingForPacket()) kotlinx.coroutines.withTimeoutOrNull(7L) { speakerReady.receive() }
                            if (queue !== output) break
                        }
                        if (!queue.pull(scratch)) break
                        scratch
                    } else legacy.tryReceive().getOrNull() ?: break
                    var offset = 0
                    while (offset < packet.size) {
                        val written = runCatching {
                            track.write(packet, offset, packet.size - offset, AudioTrack.WRITE_BLOCKING)
                        }.getOrDefault(-1)
                        if (written <= 0) break
                        if (settingsRepository.settings.value.microphoneProcessingMode != io.alynt.app.media.MicrophoneProcessingMode.NATURAL &&
                            (queue != null || speakerFormat?.contains("format=s16") == true))
                            runCatching { playbackReference.written(track, packet, offset, written) }
                        offset += written
                    }
                }
            }
        }
        scope.launch {
            for (jpeg in screenJpegFrames) decodeScreenFrame(jpeg)
        }
        scope.launch {
            for (frame in outboundMicFrames) sendFrame(frame, isVideo = false)
        }
        scope.launch {
            for (frame in outboundRealtimeFrames) sendFrame(frame, isVideo = false)
        }
        scope.launch {
            for (frame in outboundVideoFrames) sendFrame(frame, isVideo = true)
        }
        scope.launch {
            settingsRepository.settings.collect { settings ->
                microphoneSource.setGainDb(settings.microphoneGainDb)
                microphoneSource.setProcessingMode(settings.microphoneProcessingMode)
                cameraSource.updateSettings(settings)
            }
        }
    }

    fun setPhoneFeatureEnabled(feature: Feature, enabled: Boolean) {
        when (feature) {
            Feature.PHONE_SPEAKER -> {
                speakerEnabled = enabled
                if (!enabled) releaseSpeaker()
            }
            Feature.SCREEN_VIEW -> {
                screenEnabled = enabled
                if (!enabled) {
                    screenVideo.reset()
                    mutableScreenFrame.value = null
                }
            }
            Feature.PHONE_MIC -> microphoneSource.setRequested(enabled)
            Feature.PHONE_CAMERA -> cameraSource.setRequested(enabled)
            else -> Unit
        }
    }

    fun resetRequestedFeatures() {
        microphoneSource.setRequested(false)
        cameraSource.setRequested(false)
    }

    /** Bind media to the same local interface the PC actually reached for control. */
    fun openSession(localAddress: InetAddress, avc: Boolean): Int? {
        closeSession()
        val socket = bindSocket(localAddress, MEDIA_PORT) ?: bindSocket(localAddress, 0) ?: return null
        synchronized(socketLock) {
            stopRequested.set(false)
            cameraSource.preferAvc = avc
            udpSocket = socket
            videoSocket = bindSocket(localAddress, MEDIA_PORT + 1) ?: bindSocket(localAddress, 0)
            videoSocket?.let { video -> scope.launch { receiveLoop(video) } }
            listenerJob = scope.launch { receiveLoop(socket) }
        }
        return socket.localPort
    }

    fun stop() {
        closeSession()
        microphoneSource.stop()
        cameraSource.stop()
    }

    fun closeSession() {
        stopRequested.set(true)
        synchronized(socketLock) {
            runCatching { udpSocket?.close() }
            udpSocket = null
            videoSocket?.close()
            videoSocket = null
            videoPeer = null
            listenerJob?.cancel()
            listenerJob = null
            disconnectClient()
        }
    }

    fun disconnectClient() {
        synchronized(socketLock) { activePeer = null }
        synchronized(inboundAssembler) { inboundAssembler.reset() }
        synchronized(videoAssembler) { videoAssembler.reset() }
        screenVideo.reset()
        cameraVideo.reset()
        mutableConnected.value = false
        mutableScreenFrame.value = null
        mutableCameraPreview.value = null
        releaseSpeaker()
        microphoneSource.setMediaConnected(false)
        cameraSource.setMediaConnected(false)
        while (legacy.tryReceive().isSuccess) Unit
        while (screenJpegFrames.tryReceive().isSuccess) Unit
        while (outboundMicFrames.tryReceive().isSuccess) Unit
        while (outboundRealtimeFrames.tryReceive().isSuccess) Unit
        while (outboundVideoFrames.tryReceive().isSuccess) Unit
    }

    private fun bindSocket(address: InetAddress, port: Int): DatagramSocket? {
        val socket = DatagramSocket(null)
        return try {
            socket.bind(InetSocketAddress(address, port))
            runCatching { socket.receiveBufferSize = SOCKET_BUFFER_BYTES }
            runCatching { socket.sendBufferSize = SOCKET_BUFFER_BYTES }
            socket
        } catch (error: Exception) {
            socket.close()
            Log.w(TAG, "Unable to bind UDP media port $port", error)
            null
        }
    }

    private fun receiveLoop(socket: DatagramSocket) {
        val buffer = ByteArray(MediaProtocol.MAX_DATAGRAM_BYTES)
        val packet = DatagramPacket(buffer, buffer.size)

        try {
            while (scope.isActive && !socket.isClosed) {
                packet.length = buffer.size
                socket.receive(packet)
                handleDatagram(socket, packet)
            }
        } catch (error: SocketException) {
            if (!stopRequested.get()) Log.w(TAG, "UDP media socket stopped", error)
        } catch (error: Exception) {
            if (!stopRequested.get()) Log.e(TAG, "UDP media receive loop failed", error)
        } finally {
            synchronized(socketLock) {
                if (udpSocket === socket) {
                    udpSocket = null
                    disconnectClient()
                }
            }
            runCatching { socket.close() }
        }
    }

    private fun handleDatagram(socket: DatagramSocket, packet: DatagramPacket) {
        val endpoint = packet.socketAddress as? InetSocketAddress ?: return
        val fragment = runCatching { MediaProtocol.decode(packet.data, packet.length) }
            .getOrElse { return }

        if (fragment.kind == MediaProtocol.Kind.HELLO) {
            if (fragment.count != 1) return
            handleHello(socket, endpoint, fragment)
            return
        }

        val assembler = synchronized(socketLock) {
            when {
                socket === videoSocket && endpoint == videoPeer && activePeer != null -> videoAssembler
                socket === udpSocket && endpoint == activePeer -> inboundAssembler
                else -> return
            }
        }
        val frame = synchronized(assembler) { assembler.accept(fragment) } ?: return
        if (assembler === videoAssembler && frame.kind != MediaProtocol.Kind.SCREEN_AVC &&
            frame.kind != MediaProtocol.Kind.SCREEN_JPEG) return
        when (frame.kind) {
            MediaProtocol.Kind.CAMERA_SYNC -> cameraSource.requestSync()
            MediaProtocol.Kind.SCREEN_JPEG -> if (screenEnabled) {
                if (screenVideo.dimensions.value != null) screenVideo.reset()
                screenJpegFrames.trySend(frame.payload)
            }
            MediaProtocol.Kind.SCREEN_AVC -> if (screenEnabled) {
                mutableScreenFrame.value = null
                screenVideo.submit(frame)
            }
            MediaProtocol.Kind.SPEAKER_CONFIG -> if (speakerEnabled) runCatching {
                configureSpeaker(frame.payload)
            }.onFailure { error ->
                Log.w(TAG, "Speaker configuration was rejected: ${error.message}", error)
                releaseSpeaker()
            }
            MediaProtocol.Kind.SPEAKER_REPAIR -> if (speakerEnabled) output?.offerRepair(frame)
            MediaProtocol.Kind.SPEAKER_PCM -> if (speakerEnabled) {
                val queue = output
                if (queue != null) queue.offer(frame) else if (speakerFormat != null) legacy.trySend(frame.payload)
                speakerReady.trySend(Unit)
            }
            else -> Unit
        }
    }

    private fun handleHello(
        socket: DatagramSocket,
        endpoint: InetSocketAddress,
        fragment: MediaProtocol.Fragment,
    ) {
        if (!isAuthorized(endpoint.address, fragment)) {
            sendFrameBlocking(
                socket,
                endpoint,
                MediaProtocol.Frame(
                    kind = MediaProtocol.Kind.REJECT,
                    sequence = fragment.sequence,
                    payload = "Invalid media session".toByteArray(StandardCharsets.UTF_8),
                ),
            )
            return
        }

        synchronized(socketLock) {
            if (!isAuthorized(endpoint.address, fragment)) return
            if (socket === videoSocket) {
                if (videoPeer != endpoint) synchronized(videoAssembler) { videoAssembler.reset() }
                videoPeer = endpoint
                sendFrameBlocking(socket, endpoint, MediaProtocol.Frame(MediaProtocol.Kind.ACCEPT, sequence = fragment.sequence))
                return
            }
            if (socket !== udpSocket) return
            if (fragment.flags and 16 != 0) videoPeer = null
            val previous = activePeer
            activePeer = endpoint
            if (previous != endpoint) {
                synchronized(inboundAssembler) { inboundAssembler.reset() }
                while (legacy.tryReceive().isSuccess) Unit
                releaseSpeaker()
            }
            sendFrameBlocking(
                socket,
                endpoint,
                MediaProtocol.Frame(MediaProtocol.Kind.ACCEPT, sequence = fragment.sequence),
            )
            markMediaConnected()
        }
    }

    private fun isAuthorized(address: InetAddress, fragment: MediaProtocol.Fragment): Boolean {
        val authorization = authorizationProvider() ?: return false
        return address == authorization.peerAddress &&
            String(fragment.payload, StandardCharsets.UTF_8) == "session=${authorization.sessionId}"
    }

    private fun markMediaConnected() {
        mutableConnected.value = true
        microphoneSource.setMediaConnected(true)
        cameraSource.setMediaConnected(true)
    }

    private fun decodeScreenFrame(payload: ByteArray) {
        if (payload.size < 4 || payload[0] != 0xFF.toByte() || payload[1] != 0xD8.toByte()) return
        val bitmap = BitmapFactory.decodeByteArray(payload, 0, payload.size) ?: return
        if (bitmap.width !in 160..4096 || bitmap.height !in 90..4096) return
        if (screenEnabled && mutableConnected.value) mutableScreenFrame.value = bitmap
    }

    private fun publishFrame(frame: MediaProtocol.Frame) {
        if (!mutableConnected.value) return
        if (frame.kind == MediaProtocol.Kind.MIC_PCM) {
            outboundMicFrames.trySend(frame)
        } else if (frame.kind == MediaProtocol.Kind.CAMERA_JPEG || frame.kind == MediaProtocol.Kind.CAMERA_AVC) {
            outboundVideoFrames.trySend(frame)
        } else {
            outboundRealtimeFrames.trySend(frame)
        }
    }

    private fun publishCameraPreview(frame: CameraPreviewFrame?) {
        mutableCameraPreview.value = frame
    }

    private suspend fun sendFrame(frame: MediaProtocol.Frame, isVideo: Boolean) {
        val (socket, endpoint) = synchronized(socketLock) {
            if (isVideo && videoPeer != null) (videoSocket ?: return) to (videoPeer ?: return)
            else (udpSocket ?: return) to (activePeer ?: return)
        }
        val repeats = if (frame.kind in CONFIG_KINDS) CONFIG_REPEAT_COUNT else 1
        repeat(repeats) {
            val packets = MediaProtocol.encode(frame)
            val protect = isVideo && frame.kind == MediaProtocol.Kind.CAMERA_AVC && frame.flags and 8 != 0
            packets.forEachIndexed { index, datagram ->
                runCatching {
                    synchronized(if (isVideo && socket === videoSocket) videoSendLock else sendLock) {
                        socket.send(DatagramPacket(datagram, datagram.size, endpoint))
                    }
                }.onFailure { error ->
                    if (!stopRequested.get()) Log.w(TAG, "Unable to publish UDP media", error)
                    return
                }
                if (protect && (index % 8 == 7 || index == packets.lastIndex) && packets.size > 1) {
                    // One recovery datagram per group. No retransmission delay on IDR loss.
                    val repair = CameraRepair.packet(frame, index / 8)
                    runCatching { socket.send(DatagramPacket(repair, repair.size, endpoint)) }
                }
                if (isVideo && index % 8 == 7) yield()
            }
        }
    }

    private fun sendFrameBlocking(
        socket: DatagramSocket,
        endpoint: InetSocketAddress,
        frame: MediaProtocol.Frame,
    ) {
        MediaProtocol.encode(frame).forEach { datagram ->
            synchronized(sendLock) {
                socket.send(DatagramPacket(datagram, datagram.size, endpoint))
            }
        }
    }

    private fun configureSpeaker(payload: ByteArray) {
        val format = String(payload, StandardCharsets.UTF_8)
        if (format == speakerFormat) return
        val fields = parseFields(format)
        val sampleRate = fields["rate"]?.toIntOrNull()?.takeIf { it in 8_000..192_000 } ?: return
        val channels = fields["channels"]?.toIntOrNull()?.takeIf { it == 1 || it == 2 } ?: return
        val encoding = when (fields["format"]) {
            "s16" -> AudioFormat.ENCODING_PCM_16BIT
            "f32" -> AudioFormat.ENCODING_PCM_FLOAT
            "s32" -> AudioFormat.ENCODING_PCM_32BIT
            else -> return
        }
        val channelMask = if (channels == 1) {
            AudioFormat.CHANNEL_OUT_MONO
        } else {
            AudioFormat.CHANNEL_OUT_STEREO
        }
        val minBuffer = AudioTrack.getMinBufferSize(sampleRate, channelMask, encoding)
        if (minBuffer <= 0) return
        val bytesPerSample = if (encoding == AudioFormat.ENCODING_PCM_16BIT) 2 else 4

        val frames = fields["packet_frames"]?.toIntOrNull()
        val queue = if (frames != null && encoding == AudioFormat.ENCODING_PCM_16BIT) {
            if (frames !in 1..(1200 / (channels * 2))) return
            SpeakerPlayout(sampleRate, channels, frames, maxOf(minBuffer / (channels * 2), sampleRate / 50))
        } else null
        val track = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                    .build(),
            )
            .setAudioFormat(
                AudioFormat.Builder()
                    .setEncoding(encoding)
                    .setSampleRate(sampleRate)
                    .setChannelMask(channelMask)
                    .build(),
            )
            .setTransferMode(AudioTrack.MODE_STREAM)
            .setBufferSizeInBytes(maxOf(minBuffer, sampleRate * channels * bytesPerSample / 50))
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
            .build()
        if (track.state != AudioTrack.STATE_INITIALIZED) {
            track.release()
            return
        }
        track.setVolume(1f)
        track.play()

        synchronized(audioLock) {
            runCatching { speakerTrack?.pause() }
            runCatching { speakerTrack?.flush() }
            runCatching { speakerTrack?.release() }
            if (speakerEnabled && mutableConnected.value) {
                playbackReference.begin(track.takeIf { encoding == AudioFormat.ENCODING_PCM_16BIT }, sampleRate, channels)
                microphoneSource.setPcPlayback(encoding == AudioFormat.ENCODING_PCM_16BIT)
                output = queue
                speakerTrack = track
                speakerFormat = format
            } else {
                track.release()
                speakerTrack = null
                speakerFormat = null
            }
        }
    }

    private fun releaseSpeaker() {
        val track = synchronized(audioLock) {
            output?.let { Log.i(TAG, "Speaker lost=" + it.lost + " late=" + it.late + " skipped=" + it.skips +
                " underruns=" + runCatching { speakerTrack?.underrunCount }.getOrNull()) }
            output = null
            while (legacy.tryReceive().isSuccess) Unit
            speakerFormat = null
            playbackReference.begin(null)
            microphoneSource.setPcPlayback(false)
            speakerTrack.also { speakerTrack = null }
        }
        runCatching { track?.pause() }
        runCatching { track?.flush() }
        runCatching { track?.release() }
    }

    private fun parseFields(payload: String): Map<String, String> = payload
        .split(';')
        .mapNotNull { field ->
            val separator = field.indexOf('=')
            if (separator <= 0) null else field.substring(0, separator) to field.substring(separator + 1)
        }
        .toMap()

    companion object {
        const val MEDIA_PORT = 45_822
        private const val SOCKET_BUFFER_BYTES = 4 * 1024 * 1024
        private const val CONFIG_REPEAT_COUNT = 3
        private val CONFIG_KINDS = setOf(
            MediaProtocol.Kind.MIC_CONFIG,
            MediaProtocol.Kind.CAMERA_CONFIG,
        )
        private const val TAG = "AlyntMediaUdp"
    }
}
