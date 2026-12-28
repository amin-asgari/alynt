package io.alynt.app.media

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.ImageFormat
import android.graphics.Rect
import android.graphics.YuvImage
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CaptureRequest
import android.os.PowerManager
import android.os.SystemClock
import android.util.Log
import android.util.Range
import android.util.Size
import android.media.MediaCodec
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.currentCoroutineContext
import android.view.Surface
import androidx.camera.camera2.interop.Camera2CameraInfo
import androidx.camera.camera2.interop.Camera2Interop
import androidx.camera.camera2.interop.ExperimentalCamera2Interop
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.ImageProxy
import androidx.camera.core.resolutionselector.AspectRatioStrategy
import androidx.camera.core.resolutionselector.ResolutionSelector
import androidx.camera.core.resolutionselector.ResolutionStrategy
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.core.content.ContextCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.LifecycleRegistry
import io.alynt.app.network.MediaProtocol
import java.io.ByteArrayOutputStream
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger
import kotlin.coroutines.resume
import kotlinx.coroutines.CancellationException
import kotlin.math.roundToInt
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext

@ExperimentalCamera2Interop
internal class PhoneCameraSource(
    private val context: Context,
    private val scope: CoroutineScope,
    private val settingsRepository: MediaSettingsRepository,
    private val publishFrame: (MediaProtocol.Frame) -> Unit,
    private val publishPreview: (CameraPreviewFrame?) -> Unit,
    private val video: VideoRenderer,
    private val onCaptureError: (String) -> Unit,
) {
    @Volatile private var deviceAngle = 0
    @Volatile private var sensorAngle = 90
    @Volatile private var front = false
    private val orientation = object : android.view.OrientationEventListener(context) {
        override fun onOrientationChanged(angle: Int) {
            if (angle < 0) return
            val change = (angle - deviceAngle + 360) % 360
            if (change in 56..304) deviceAngle = ((angle + 45) / 90 * 90) % 360
        }
    }
    private fun rotationDegrees() = (sensorAngle + (if (front) -deviceAngle else deviceAngle) + 360) % 360
    private fun orientationFlags(angle: Int) = 4 or (angle / 90) or 32

    private val lifecycleOwner = CameraLifecycleOwner()
    private val analyzerExecutor = Executors.newSingleThreadExecutor { task ->
        Thread(task, "AlyntCameraAnalyzer").apply { priority = Thread.NORM_PRIORITY + 1 }
    }
    private val sequence = AtomicInteger()
    private val powerManager = context.getSystemService(PowerManager::class.java)
    @Volatile private var cameraProvider: ProcessCameraProvider? = null
    private var bindingJob: Job? = null
    @Volatile private var requested = false
    @Volatile private var mediaConnected = false
    @Volatile private var settings = settingsRepository.settings.value
    @Volatile private var lastFrameNanos = 0L
    @Volatile private var lastConfiguration = ""
    @Volatile private var thermalStatus = powerManager.currentThermalStatus
    @Volatile private var activeAnalysis: ImageAnalysis? = null
    @Volatile var preferAvc = false
    private val engine = CameraEncoder(context)
    private val cameraLock = Mutex()
    private val fallbackModes = mutableSetOf<String>()
    @Volatile private var lastPreviewNanos = 0L

    private val thermalListener = PowerManager.OnThermalStatusChangedListener { status ->
        val previous = thermalStatus
        thermalStatus = status
        if ((previous < PowerManager.THERMAL_STATUS_SEVERE) !=
            (status < PowerManager.THERMAL_STATUS_SEVERE)
        ) {
            sync(rebind = true)
        }
    }

    init {
        powerManager.addThermalStatusListener(ContextCompat.getMainExecutor(context), thermalListener)
        scope.launch(Dispatchers.Main.immediate) {
            runCatching {
                val provider = awaitCameraProvider()
                cameraProvider = provider
                settingsRepository.updateCameraCapabilities(readCapabilities(provider))
            }.onFailure { error -> Log.w(TAG, "Unable to query camera capabilities", error) }
        }
    }

    fun requestSync() = engine.requestSync()

    fun setRequested(value: Boolean) {
        requested = value
        sync(rebind = false)
    }

    fun setMediaConnected(value: Boolean) {
        mediaConnected = value
        sync(rebind = false)
    }

    fun updateSettings(value: MediaSettings) {
        val cameraChanged = value.cameraId != settings.cameraId ||
            value.cameraResolutionKey != settings.cameraResolutionKey
        settings = value
        if (cameraChanged) sync(rebind = true)
    }

    fun stop() {
        requested = false
        mediaConnected = false
        sync(rebind = false)
    }

    private fun sync(rebind: Boolean) {
        scope.launch(Dispatchers.Main.immediate) { syncCamera(rebind) }
    }

    private fun syncCamera(rebind: Boolean) {
        val shouldRun = requested && mediaConnected && hasPermission()
        if (!shouldRun) {
            orientation.disable()
            video.reset()
            activeAnalysis = null
            publishPreview(null)
            bindingJob?.cancel()
            bindingJob = null
            cameraProvider?.unbindAll()
            lifecycleOwner.stop()
            return
        }
        if (orientation.canDetectOrientation()) orientation.enable()
        if (!rebind && (activeAnalysis != null || bindingJob?.isActive == true)) return
        bindingJob?.cancel()
        bindingJob = scope.launch(Dispatchers.Main.immediate) {
            try {
                cameraLock.withLock {
                    activeAnalysis = null
                    cameraProvider?.unbindAll()
                    publishPreview(null)
                    video.reset()
                    bindCamera()
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (error: Exception) {
                Log.e(TAG, "Unable to start phone camera", error)
                if (requested && mediaConnected) onCaptureError("Could not start the phone camera. Check camera access and try again.")
            }
        }
    }

    private suspend fun bindCamera() {
        val provider = cameraProvider ?: awaitCameraProvider().also { cameraProvider = it }
        if (settingsRepository.cameraCapabilities.value.isEmpty()) {
            settingsRepository.updateCameraCapabilities(readCapabilities(provider))
        }
        val selectedSettings = settingsRepository.settings.value
        val capability = settingsRepository.cameraCapabilities.value
            .firstOrNull { it.cameraId == selectedSettings.cameraId }
            ?: error("No compatible front or back camera mode")
        val requestedResolution = capability.resolutions
            .firstOrNull { it.key == selectedSettings.cameraResolutionKey }
            ?: capability.resolutions.firstOrNull()
            ?: error("No supported camera resolution")
        val resolution = thermallySafeResolution(capability, requestedResolution)
        val targetFps = thermallySafeFps(resolution.maxStableFps)
        val cameraInfo = provider.availableCameraInfos.first { info ->
            Camera2CameraInfo.from(info).cameraId == capability.cameraId
        }
        val camera2 = Camera2CameraInfo.from(cameraInfo)
        sensorAngle = camera2.getCameraCharacteristic(CameraCharacteristics.SENSOR_ORIENTATION) ?: 90
        front = capability.facing == CameraFacing.FRONT
        if (preferAvc && resolution.width <= 3840) {
            val modeKey = capability.cameraId + "/" + resolution.key + "/" + targetFps
            val rates = if (modeKey in fallbackModes) listOf(30) else listOf(targetFps, minOf(30, targetFps)).distinct()
            for (fps in rates) {
                var sent = false
                try {
                    val range = supportedFrameRateRange(camera2, fps)
                    engine.stream(capability.cameraId, resolution, fps, range) { bytes, pts, key ->
                        if (!mediaConnected || !requested || settingsRepository.settings.value.cameraId != capability.cameraId) return@stream
                        if (!sent) {
                            sent = true
                            if (fps == 30 && targetFps > 30) fallbackModes.add(modeKey)
                        }
                        video.activeFacing.value = capability.facing
                        if (key) {
                            val config = "width=${resolution.width};height=${resolution.height};format=avc;" +
                                "fps=$fps;rotation=${rotationDegrees()};facing=${capability.facing.wireName};quality=${resolution.label}"
                            publishFrame(MediaProtocol.Frame(MediaProtocol.Kind.CAMERA_CONFIG, payload = config.toByteArray()))
                        }
                        val frame = MediaProtocol.Frame(MediaProtocol.Kind.CAMERA_AVC, sequence.incrementAndGet(),
                            pts, bytes, orientationFlags(rotationDegrees()) or (if (key) 8 else 0))
                        publishFrame(frame)
                        video.submit(frame)
                    }
                    return
                } catch (error: Exception) {
                    currentCoroutineContext().ensureActive()
                    Log.w(TAG, "AVC capture unavailable at $fps fps", error)
                    if (sent) delay(100)
                }
            }
            video.reset()
        }
        val selector = CameraSelector.Builder()
            .addCameraFilter { infos ->
                infos.filter { info -> Camera2CameraInfo.from(info).cameraId == capability.cameraId }
            }
            .build()
        val targetSize = Size(resolution.width, resolution.height)
        val builder = ImageAnalysis.Builder()
            .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
            .setOutputImageFormat(ImageAnalysis.OUTPUT_IMAGE_FORMAT_NV21)
            .setResolutionSelector(
                ResolutionSelector.Builder()
                    .setAspectRatioStrategy(AspectRatioStrategy.RATIO_16_9_FALLBACK_AUTO_STRATEGY)
                    .setResolutionStrategy(
                        ResolutionStrategy(
                            targetSize,
                            ResolutionStrategy.FALLBACK_RULE_CLOSEST_LOWER_THEN_HIGHER,
                        ),
                    )
                    .build(),
            )
        val interop = Camera2Interop.Extender(builder)
        supportedFrameRateRange(camera2, targetFps)?.let { frameRateRange ->
            interop.setCaptureRequestOption(
                CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE,
                frameRateRange,
            )
        }
        val analysis: ImageAnalysis = builder.build()
        analysis.targetRotation = Surface.ROTATION_90
        val firstFrame = java.util.concurrent.atomic.AtomicBoolean(false)
        analysis.setAnalyzer(analyzerExecutor) { image ->
            analyzeFrame(image, capability, resolution, targetFps, firstFrame)
        }

        withContext(Dispatchers.Main.immediate) {
            activeAnalysis = null
            lifecycleOwner.start()
            provider.unbindAll()
            lastConfiguration = ""
            lastFrameNanos = 0L
            val bound = provider.bindToLifecycle(lifecycleOwner, selector, analysis)
            check(Camera2CameraInfo.from(bound.cameraInfo).cameraId == capability.cameraId)
            activeAnalysis = analysis
        }
        delay(4_000)
        if (activeAnalysis === analysis && !firstFrame.get() && requested && mediaConnected) {
            onCaptureError("The camera did not send any frames. Close other camera apps and try again.")
        }
    }

    private fun analyzeFrame(
        image: ImageProxy,
        capability: CameraCapability,
        resolution: CameraResolution,
        targetFps: Int,
        firstFrame: java.util.concurrent.atomic.AtomicBoolean,
    ) {
        try {
            val now = System.nanoTime()
            val minimumInterval = 900_000_000L / targetFps.coerceAtLeast(1)
            if (now - lastFrameNanos < minimumInterval) return
            lastFrameNanos = now

            if (!requested || !mediaConnected || settingsRepository.settings.value.cameraId != capability.cameraId) return
            val jpeg = image.toJpeg(jpegQuality(image.width, image.height)) ?: return
            firstFrame.set(true)
            video.activeFacing.value = capability.facing
            val rotation = rotationDegrees()
            val degraded = thermalStatus >= PowerManager.THERMAL_STATUS_SEVERE
            val width = image.cropRect.width()
            val height = image.cropRect.height()
            val configuration = "width=$width;height=$height;format=jpeg;" +
                "fps=$targetFps;rotation=$rotation;camera_id=${capability.cameraId};" +
                "facing=${capability.facing.wireName};" +
                "quality=${resolution.label};thermal_limited=$degraded"
            if (configuration != lastConfiguration) {
                lastConfiguration = configuration
                publishFrame(
                    MediaProtocol.Frame(
                        kind = MediaProtocol.Kind.CAMERA_CONFIG,
                        payload = configuration.toByteArray(Charsets.UTF_8),
                    ),
                )
            }
            val frameSequence = sequence.incrementAndGet()
            publishFrame(
                MediaProtocol.Frame(
                    kind = MediaProtocol.Kind.CAMERA_JPEG,
                    sequence = frameSequence,
                    timestampMicros = SystemClock.elapsedRealtimeNanos() / 1_000L,
                    payload = jpeg,
                    flags = orientationFlags(rotation),
                ),
            )
            if (now - lastPreviewNanos >= PREVIEW_INTERVAL_NANOS) {
                lastPreviewNanos = now
                if (requested && mediaConnected) publishPreview(CameraPreviewFrame(jpeg, rotation, frameSequence))
            }
        } catch (error: Exception) {
            Log.w(TAG, "Camera frame was dropped", error)
        } finally {
            image.close()
        }
    }

    private suspend fun awaitCameraProvider(): ProcessCameraProvider = suspendCancellableCoroutine { continuation ->
        val future = ProcessCameraProvider.getInstance(context)
        future.addListener(
            {
                runCatching { future.get() }
                    .onSuccess { continuation.resume(it) }
                    .onFailure { continuation.cancel(it) }
            },
            ContextCompat.getMainExecutor(context),
        )
        // CameraX shares its provider initialization across callers.
    }

    private fun readCapabilities(provider: ProcessCameraProvider): List<CameraCapability> {
        val cameraInfos = provider.availableCameraInfos
        val preferred = listOf(CameraSelector.DEFAULT_BACK_CAMERA, CameraSelector.DEFAULT_FRONT_CAMERA)
            .mapNotNull { selector -> runCatching { selector.filter(cameraInfos).firstOrNull() }.getOrNull() }
        return (preferred + cameraInfos).distinct().mapNotNull { info ->
            val camera2 = Camera2CameraInfo.from(info)
            val hardware = context.getSystemService(android.hardware.camera2.CameraManager::class.java)
            val actual = runCatching { hardware.getCameraCharacteristics(camera2.cameraId) }.getOrNull()
                ?: return@mapNotNull null
            val facing = when (actual[CameraCharacteristics.LENS_FACING]) {
                CameraCharacteristics.LENS_FACING_FRONT -> CameraFacing.FRONT
                CameraCharacteristics.LENS_FACING_BACK -> CameraFacing.BACK
                else -> return@mapNotNull null
            }
            val map = camera2.getCameraCharacteristic(
                CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP,
            ) ?: return@mapNotNull null
            val yuv = map.getOutputSizes(ImageFormat.YUV_420_888).orEmpty().toSet()
            val opaque = map.getOutputSizes(MediaCodec::class.java).orEmpty().toSet()
            val sizes = yuv + opaque
            val maximumAeFps = camera2.getCameraCharacteristic(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES)
                ?.maxOfOrNull { it.upper } ?: 30
            val resolutions = STANDARD_RESOLUTIONS.mapNotNull { standard ->
                if (Size(standard.width, standard.height) !in sizes) return@mapNotNull null
                val size = Size(standard.width, standard.height)
                val duration = if (size in opaque) map.getOutputMinFrameDuration(MediaCodec::class.java, size)
                    else map.getOutputMinFrameDuration(ImageFormat.YUV_420_888, size)
                val durationFps = if (duration > 0) (1_000_000_000.0 / duration).roundToInt() else maximumAeFps
                standard.copy(maxStableFps = minOf(durationFps, maximumAeFps, MAX_CAMERA_FPS).coerceAtLeast(1))
            }
            if (resolutions.isEmpty()) return@mapNotNull null
            CameraCapability(
                cameraId = camera2.cameraId,
                facing = facing,
                resolutions = resolutions,
            )
        }.distinctBy { it.facing }
    }

    private fun supportedFrameRateRange(
        camera: Camera2CameraInfo,
        targetFps: Int,
    ): Range<Int>? {
        val ranges = camera.getCameraCharacteristic(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES)
            ?: return null
        return ranges.filter { it.upper <= targetFps }
            .maxWithOrNull(compareBy<Range<Int>>({ it.upper }, { it.lower }))
            ?: ranges.filter { it.contains(targetFps) }.minByOrNull { it.upper }
    }

    private fun thermallySafeResolution(
        camera: CameraCapability,
        requested: CameraResolution,
    ): CameraResolution {
        if (thermalStatus < PowerManager.THERMAL_STATUS_SEVERE || requested.width <= 1_280) return requested
        return camera.resolutions.firstOrNull { it.width == 1_280 && it.height == 720 }
            ?: camera.resolutions.filter { it.width < requested.width }.maxByOrNull { it.width.toLong() * it.height }
            ?: requested
    }

    private fun thermallySafeFps(maxFps: Int): Int = when {
        thermalStatus >= PowerManager.THERMAL_STATUS_CRITICAL -> minOf(maxFps, 15)
        thermalStatus >= PowerManager.THERMAL_STATUS_SEVERE -> minOf(maxFps, 30)
        else -> minOf(maxFps, MAX_CAMERA_FPS)
    }.coerceAtLeast(1)

    private fun jpegQuality(width: Int, height: Int): Int {
        if (thermalStatus >= PowerManager.THERMAL_STATUS_SEVERE) return 70
        val pixels = width.toLong() * height
        return when {
            pixels <= 1_280L * 720 -> 86
            pixels <= 1_920L * 1_080 -> 82
            else -> 76
        }
    }

    private fun hasPermission(): Boolean = ContextCompat.checkSelfPermission(
        context,
        Manifest.permission.CAMERA,
    ) == PackageManager.PERMISSION_GRANTED

    private fun ImageProxy.toJpeg(quality: Int): ByteArray? {
        if (format != ImageFormat.YUV_420_888 || planes.size < 3) return null
        val crop = cropRect
        val outputWidth = crop.width() and 1.inv()
        val outputHeight = crop.height() and 1.inv()
        if (outputWidth <= 0 || outputHeight <= 0) return null
        val nv21 = ByteArray(outputWidth * outputHeight * 3 / 2)

        copyLumaRows(planes[0], crop.left, crop.top, outputWidth, outputHeight, nv21)
        if (!copyInterleavedVuRows(
                planes[2],
                crop.left / 2,
                crop.top / 2,
                outputWidth,
                outputHeight / 2,
                nv21,
                outputWidth * outputHeight,
            )
        ) {
            copyPlane(
                planes[2], crop.left / 2, crop.top / 2, outputWidth / 2, outputHeight / 2,
                nv21, outputWidth * outputHeight, 2,
            )
            copyPlane(
                planes[1], crop.left / 2, crop.top / 2, outputWidth / 2, outputHeight / 2,
                nv21, outputWidth * outputHeight + 1, 2,
            )
        }

        return ByteArrayOutputStream(outputWidth * outputHeight / 3).use { stream ->
            val yuv = YuvImage(nv21, ImageFormat.NV21, outputWidth, outputHeight, null)
            if (!yuv.compressToJpeg(Rect(0, 0, outputWidth, outputHeight), quality, stream)) null
            else stream.toByteArray()
        }
    }

    private fun copyLumaRows(
        plane: ImageProxy.PlaneProxy,
        left: Int,
        top: Int,
        width: Int,
        height: Int,
        output: ByteArray,
    ) {
        if (plane.pixelStride != 1) {
            copyPlane(plane, left, top, width, height, output, 0, 1)
            return
        }
        val buffer = plane.buffer.duplicate()
        val base = buffer.position()
        repeat(height) { row ->
            val source = base + (top + row) * plane.rowStride + left
            if (source < 0 || source + width > buffer.limit()) return
            buffer.position(source)
            buffer.get(output, row * width, width)
        }
    }

    private fun copyInterleavedVuRows(
        plane: ImageProxy.PlaneProxy,
        leftChroma: Int,
        topChroma: Int,
        rowBytes: Int,
        rows: Int,
        output: ByteArray,
        outputOffset: Int,
    ): Boolean {
        if (plane.pixelStride != 2) return false
        val buffer = plane.buffer.duplicate()
        val base = buffer.position()
        repeat(rows) { row ->
            val source = base + (topChroma + row) * plane.rowStride + leftChroma * 2
            if (source < 0 || source + rowBytes > buffer.limit()) return false
            buffer.position(source)
            buffer.get(output, outputOffset + row * rowBytes, rowBytes)
        }
        return true
    }

    private fun copyPlane(
        plane: ImageProxy.PlaneProxy,
        left: Int,
        top: Int,
        width: Int,
        height: Int,
        output: ByteArray,
        outputOffset: Int,
        outputPixelStride: Int,
    ) {
        val buffer = plane.buffer.duplicate()
        val base = buffer.position()
        var target = outputOffset
        for (row in 0 until height) {
            var source = base + (top + row) * plane.rowStride + left * plane.pixelStride
            for (column in 0 until width) {
                if (source >= buffer.limit() || target >= output.size) return
                output[target] = buffer.get(source)
                source += plane.pixelStride
                target += outputPixelStride
            }
        }
    }

    private class CameraLifecycleOwner : LifecycleOwner {
        private val registry = LifecycleRegistry(this).apply {
            currentState = Lifecycle.State.CREATED
        }
        override val lifecycle: Lifecycle get() = registry
        fun start() { registry.currentState = Lifecycle.State.STARTED }
        fun stop() { registry.currentState = Lifecycle.State.CREATED }
    }

    companion object {
        private const val MAX_CAMERA_FPS = 60
        private const val PREVIEW_INTERVAL_NANOS = 100_000_000L
        private const val TAG = "AlyntCamera"
        private val STANDARD_RESOLUTIONS = listOf(
            CameraResolution("sd", "SD", 640, 360, 30),
            CameraResolution("hd", "HD", 1_280, 720, 30),
            CameraResolution("fhd", "Full HD", 1_920, 1_080, 30),
            CameraResolution("qhd", "QHD", 2_560, 1_440, 30),
            CameraResolution("4k", "4K", 3_840, 2_160, 30),
        )
    }
}
