package io.alynt.app.media

import android.content.Context
import android.media.audiofx.AcousticEchoCanceler
import android.media.audiofx.NoiseSuppressor
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

enum class CameraFacing(val wireName: String) {
    BACK("back"),
    FRONT("front"),
}

enum class MicrophoneProcessingMode(val wireName: String, val label: String) {
    NATURAL("natural", "Natural"),
    VOICE_FOCUS("voice_focus", "Auto"),
    DEVICE("device", "Phone"),
}

/** A mode that the selected camera actually exposes through Camera2/CameraX. */
data class CameraResolution(
    val key: String,
    val label: String,
    val width: Int,
    val height: Int,
    val maxStableFps: Int,
)

data class CameraCapability(
    val cameraId: String,
    val facing: CameraFacing,
    val resolutions: List<CameraResolution>,
)

data class CameraPreviewFrame(
    val jpeg: ByteArray,
    val rotationDegrees: Int,
    val sequence: Int,
)

data class MicrophoneProcessingAvailability(
    val acousticEchoCancellation: Boolean,
    val noiseSuppression: Boolean,
) {
    val voiceFocusAvailable: Boolean
        get() = acousticEchoCancellation
}

data class MediaSettings(
    val microphoneGainDb: Float = 0f,
    val echoUnavailable: Boolean = false,
    val microphoneProcessingMode: MicrophoneProcessingMode = MicrophoneProcessingMode.NATURAL,
    val cameraId: String? = null,
    val cameraResolutionKey: String? = null,
)

class MediaSettingsRepository(context: Context) {
    private val preferences = context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)
    private val mutableSettings = MutableStateFlow(load())
    val settings: StateFlow<MediaSettings> = mutableSettings.asStateFlow()

    private val mutableCameraCapabilities = MutableStateFlow<List<CameraCapability>>(emptyList())
    val cameraCapabilities: StateFlow<List<CameraCapability>> =
        mutableCameraCapabilities.asStateFlow()

    val microphoneProcessingAvailability = MicrophoneProcessingAvailability(
        acousticEchoCancellation = EchoEngine.available || AcousticEchoCanceler.isAvailable() || NoiseSuppressor.isAvailable(),
        noiseSuppression = NoiseSuppressor.isAvailable(),
    )

    init {
        if (!microphoneProcessingAvailability.voiceFocusAvailable &&
            mutableSettings.value.microphoneProcessingMode != MicrophoneProcessingMode.NATURAL
        ) {
            update(mutableSettings.value.copy(microphoneProcessingMode = MicrophoneProcessingMode.NATURAL))
        }
    }

    internal fun reportEchoSupport(available: Boolean) {
        val current = mutableSettings.value
        update(current.copy(echoUnavailable = !available,
            microphoneProcessingMode = if (available) current.microphoneProcessingMode else MicrophoneProcessingMode.NATURAL))
    }

    fun setMicrophoneGainDb(value: Float) = update(
        mutableSettings.value.copy(microphoneGainDb = value.coerceIn(MIN_GAIN_DB, MAX_GAIN_DB)),
    )

    fun setMicrophoneProcessingMode(value: MicrophoneProcessingMode) {
        val supported = value == MicrophoneProcessingMode.NATURAL ||
            microphoneProcessingAvailability.voiceFocusAvailable
        if (supported) update(mutableSettings.value.copy(microphoneProcessingMode = value))
    }


    fun switchCameraFacing() {
        val cameras = mutableCameraCapabilities.value
        val current = selectedCamera()
        val targetFacing = if (current?.facing == CameraFacing.FRONT) {
            CameraFacing.BACK
        } else {
            CameraFacing.FRONT
        }
        val next = cameras.firstOrNull { it.facing == targetFacing } ?: return
        val currentQuality = mutableSettings.value.cameraResolutionKey
        val resolution = next.resolutions.firstOrNull { it.key == currentQuality } ?: recommendedResolution(next)
        update(
            mutableSettings.value.copy(
                cameraId = next.cameraId,
                cameraResolutionKey = resolution?.key,
            ),
        )
    }

    fun setCameraId(value: String) {
        val camera = mutableCameraCapabilities.value.firstOrNull { it.cameraId == value } ?: return
        update(
            mutableSettings.value.copy(
                cameraId = camera.cameraId,
                cameraResolutionKey = recommendedResolution(camera)?.key,
            ),
        )
    }

    fun setCameraResolution(value: CameraResolution) {
        val selected = selectedCamera() ?: return
        if (selected.resolutions.any { it.key == value.key }) {
            update(mutableSettings.value.copy(cameraResolutionKey = value.key))
        }
    }

    internal fun updateCameraCapabilities(value: List<CameraCapability>) {
        mutableCameraCapabilities.value = value
        if (value.isEmpty()) return

        val current = mutableSettings.value
        val selected = value.firstOrNull { it.cameraId == current.cameraId }
            ?: value.firstOrNull { it.facing == CameraFacing.BACK }
            ?: value.first()
        val resolution = selected.resolutions.firstOrNull { it.key == current.cameraResolutionKey }
            ?: recommendedResolution(selected)
        val next = current.copy(
            cameraId = selected.cameraId,
            cameraResolutionKey = resolution?.key,
        )
        if (next != current) update(next)
    }

    fun selectedCamera(): CameraCapability? = mutableCameraCapabilities.value
        .firstOrNull { it.cameraId == mutableSettings.value.cameraId }

    fun selectedResolution(settings: MediaSettings = mutableSettings.value): CameraResolution? =
        mutableCameraCapabilities.value
            .firstOrNull { it.cameraId == settings.cameraId }
            ?.resolutions
            ?.firstOrNull { it.key == settings.cameraResolutionKey }

    private fun recommendedResolution(camera: CameraCapability): CameraResolution? =
        camera.resolutions.firstOrNull { it.width == 1_920 && it.height == 1_080 }
            ?: camera.resolutions.filter { it.width <= 1_920 && it.height <= 1_080 }
                .maxByOrNull { it.width.toLong() * it.height }
            ?: camera.resolutions.minByOrNull { it.width.toLong() * it.height }

    private fun update(value: MediaSettings) {
        if (value == mutableSettings.value) return
        mutableSettings.value = value
        preferences.edit()
            .putFloat(KEY_MICROPHONE_GAIN_DB, value.microphoneGainDb)
            .putString(KEY_MICROPHONE_PROCESSING_MODE, value.microphoneProcessingMode.name)
            .putString(KEY_CAMERA_ID, value.cameraId)
            .putString(KEY_CAMERA_RESOLUTION, value.cameraResolutionKey)
            .apply()
    }

    private fun load(): MediaSettings = MediaSettings(
        microphoneGainDb = preferences.getFloat(KEY_MICROPHONE_GAIN_DB, 0f)
            .coerceIn(MIN_GAIN_DB, MAX_GAIN_DB),
        microphoneProcessingMode = MicrophoneProcessingMode.NATURAL,
        cameraId = preferences.getString(KEY_CAMERA_ID, null),
        cameraResolutionKey = preferences.getString(KEY_CAMERA_RESOLUTION, null),
    )

    companion object {
        const val MIN_GAIN_DB = -24f
        const val MAX_GAIN_DB = 12f
        private const val PREFERENCES = "alynt_media_settings"
        private const val KEY_MICROPHONE_GAIN_DB = "microphone_gain_db"
        private const val KEY_MICROPHONE_PROCESSING_MODE = "microphone_processing_mode"
        private const val KEY_CAMERA_ID = "camera_id_v2"
        private const val KEY_CAMERA_RESOLUTION = "camera_resolution_v2"
    }
}
