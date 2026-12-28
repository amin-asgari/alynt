package io.alynt.app.media

import android.annotation.SuppressLint
import android.content.Context
import android.hardware.camera2.*
import android.hardware.camera2.params.OutputConfiguration
import android.hardware.camera2.params.SessionConfiguration
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.SystemClock
import android.util.Range
import java.nio.ByteBuffer
import java.util.concurrent.Executor
import kotlinx.coroutines.*

/** A single opaque camera stream avoids the extra YUV output and CPU JPEG compression. */
internal class CameraEncoder(context: Context) {
    private val forceSync = java.util.concurrent.atomic.AtomicBoolean()
    fun requestSync() { forceSync.set(true) }

    private val manager = context.getSystemService(CameraManager::class.java)
    private val executor = Executor { it.run() }

    @SuppressLint("MissingPermission")
    suspend fun stream(
        cameraId: String,
        mode: CameraResolution,
        fps: Int,
        range: Range<Int>?,
        onFrame: (ByteArray, Long, Boolean) -> Unit,
    ) = withContext(Dispatchers.IO) {
        val width = mode.width
        val height = mode.height
        val start = SystemClock.elapsedRealtime()
        var encoderRef: MediaCodec? = null
        var device: CameraDevice? = null
        var session: CameraCaptureSession? = null
        var surface: android.view.Surface? = null
        val alive = java.util.concurrent.atomic.AtomicBoolean(true)
        val failed = java.util.concurrent.atomic.AtomicBoolean(false)
        val opened = CompletableDeferred<CameraDevice>()
        try {
            manager.openCamera(cameraId, executor, object : CameraDevice.StateCallback() {
                override fun onOpened(camera: CameraDevice) {
                    if (!alive.get() || !opened.complete(camera)) camera.close()
                }
                override fun onDisconnected(camera: CameraDevice) = onError(camera, -1)
                override fun onError(camera: CameraDevice, error: Int) {
                    failed.set(true)
                    camera.close()
                    opened.completeExceptionally(IllegalStateException("Camera open failed: $error"))
                }
            })
            // Start the asynchronous camera open and configure the encoder concurrently.
            val encoder = MediaCodec.createEncoderByType("video/avc")
            encoderRef = encoder
            val format = MediaFormat.createVideoFormat("video/avc", width, height).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_BIT_RATE, (width.toLong() * height * fps / 8).coerceIn(2_000_000L, 42_000_000L).toInt())
                setFloat(MediaFormat.KEY_I_FRAME_INTERVAL, 1f)
                setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
                setInteger(MediaFormat.KEY_PRIORITY, 0)
            }
            encoder.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            val input = encoder.createInputSurface()
            surface = input
            encoder.start()
            device = withTimeout(3000) { opened.await() }
            val openedMs = SystemClock.elapsedRealtime() - start
            val active = checkNotNull(device)
            check(active.id == cameraId) { "Unexpected camera opened" }
            val request = active.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
                addTarget(input)
                range?.let { set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, it) }
            }.build()
            val configured = CompletableDeferred<CameraCaptureSession>()
            val config = SessionConfiguration(SessionConfiguration.SESSION_REGULAR,
                listOf(OutputConfiguration(input)), executor, object : CameraCaptureSession.StateCallback() {
                    override fun onConfigured(value: CameraCaptureSession) {
                        if (!alive.get() || !configured.complete(value)) value.close()
                    }
                    override fun onConfigureFailed(value: CameraCaptureSession) {
                        value.close()
                        configured.completeExceptionally(IllegalStateException("Camera stream not supported"))
                    }
                })
            config.sessionParameters = request
            if (fps > 30 && runCatching { active.isSessionConfigurationSupported(config) }.getOrNull() == false)
                error("Unsupported high-rate camera session")
            active.createCaptureSession(config)
            session = withTimeout(if (fps > 30) 1400L else 3000L) { configured.await() }
            checkNotNull(session).setSingleRepeatingRequest(request, executor, object : CameraCaptureSession.CaptureCallback() {})
            val info = MediaCodec.BufferInfo()
            var headers = ByteArray(0)
            var last = SystemClock.elapsedRealtime()
            val sessionMs = last - start
            var first = true
            forceSync.set(false)
            while (isActive) {
                check(!failed.get() && SystemClock.elapsedRealtime() - last < (if (first && fps > 30) 1250L else 3000L)) { "Camera stopped delivering samples" }
                if (forceSync.getAndSet(false)) {
                    runCatching {
                        encoder.setParameters(android.os.Bundle().apply {
                            putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0)
                        })
                    }
                }
                val index = encoder.dequeueOutputBuffer(info, 20000)
                if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                    val output = encoder.outputFormat
                    headers = listOf("csd-0", "csd-1").mapNotNull { output.getByteBuffer(it) }
                        .fold(ByteArray(0)) { all, b -> all + ByteArray(b.remaining()).also { b.duplicate().get(it) } }
                }
                if (index < 0) continue
                try {
                    if (info.size <= 0) continue
                    val buffer = encoder.getOutputBuffer(index) ?: continue
                    buffer.limit(info.offset + info.size)
                    buffer.position(info.offset)
                    if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                        headers = ByteArray(info.size).also { buffer.get(it) }
                        continue
                    }
                    val key = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
                    if (first) {
                        if (!key) { requestSync(); continue }
                        android.util.Log.i("AlyntCamera", "fps=$fps openedMs=$openedMs sessionMs=$sessionMs firstMs=" +
                            (SystemClock.elapsedRealtime()-start) + " bytes=" + info.size)
                        first = false
                    }
                    val packet = ByteBuffer.allocate(4 + info.size + if (key) headers.size else 0)
                    packet.putShort(width.toShort()).putShort(height.toShort())
                    if (key) packet.put(headers)
                    packet.put(buffer)
                    last = SystemClock.elapsedRealtime()
                    onFrame(packet.array(), info.presentationTimeUs, key)
                } finally {
                    encoder.releaseOutputBuffer(index, false)
                }
            }
        } finally {
            alive.set(false)
            runCatching { session?.close() }
            runCatching { device?.close() }
            if (device == null && !opened.cancelIfPending()) {
                withContext(NonCancellable) { runCatching { opened.await().close() } }
            }
            runCatching { surface?.release() }
            runCatching { encoderRef?.release() }
        }
    }

    private fun CompletableDeferred<CameraDevice>.cancelIfPending() =
        completeExceptionally(IllegalStateException("Camera open cancelled"))
}
