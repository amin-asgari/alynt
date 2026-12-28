package io.alynt.app.ui

import android.app.Application
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import io.alynt.app.AlyntApplication
import io.alynt.app.media.CameraCapability
import io.alynt.app.media.CameraPreviewFrame
import io.alynt.app.media.CameraResolution
import io.alynt.app.media.MediaSettings
import io.alynt.app.media.MicrophoneProcessingAvailability
import io.alynt.app.media.MicrophoneProcessingMode
import io.alynt.app.model.Feature
import io.alynt.app.model.SessionState
import io.alynt.app.model.WindowsPermission
import io.alynt.app.network.LocalAddressProvider
import io.alynt.app.service.ConnectionService
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.stateIn

class MainViewModel(application: Application) : AndroidViewModel(application) {
    private val container = (application as AlyntApplication).container
    private val controller = container.sessionController
    private val featureRepository = container.featureStateRepository
    private val mediaSettingsRepository = container.mediaSettingsRepository
    private val listenerRequested = MutableStateFlow(ConnectionService.isListenerRequested(application))
    private val localAddress = LocalAddressProvider(application)
        .observeIpv4Address()
        .stateIn(
            scope = viewModelScope,
            started = SharingStarted.WhileSubscribed(5_000),
            initialValue = null,
        )

    private val mediaState = combine(
        mediaSettingsRepository.settings,
        mediaSettingsRepository.cameraCapabilities,
        controller.cameraPreview,
    ) { settings, capabilities, cameraPreview ->
        MediaUiState(
            settings = settings,
            capabilities = capabilities,
            cameraPreview = cameraPreview,
            microphoneProcessingAvailability = mediaSettingsRepository.microphoneProcessingAvailability,
        )
    }

    val uiState = combine(
        localAddress,
        listenerRequested,
        featureRepository.states,
        controller.state,
        controller.windowsPermissions,
    ) { localIp, listenerEnabled, features, session, windowsPermissions ->
        BaseUiState(localIp, listenerEnabled, features, session, windowsPermissions)
    }.combine(mediaState) { base, media ->
        MainUiState(
            localIp = base.localIp,
            listenerEnabled = base.listenerEnabled,
            features = base.features,
            session = base.session,
            windowsPermissions = base.windowsPermissions,
            mediaSettings = media.settings,
            cameraCapabilities = media.capabilities,
            cameraPreview = media.cameraPreview,
            cameraVideo = controller.cameraVideo,
            microphoneProcessingAvailability = media.microphoneProcessingAvailability,
        )
    }.combine(featureRepository.captureError) { state, captureError ->
        state.copy(captureError = captureError)
    }.stateIn(
        scope = viewModelScope,
        started = SharingStarted.WhileSubscribed(5_000),
        initialValue = MainUiState(listenerEnabled = listenerRequested.value),
    )

    init {
        if (listenerRequested.value) {
            ConnectionService.startListener(application)
        }
    }

    fun setListenerEnabled(enabled: Boolean) {
        listenerRequested.value = enabled
        if (enabled) {
            ConnectionService.startListener(getApplication())
        } else {
            featureRepository.reset()
            ConnectionService.stopListener(getApplication())
        }
    }

    fun setFeatureEnabled(feature: Feature, enabled: Boolean) {
        if (!listenerRequested.value) return
        featureRepository.setLocalFeature(feature, enabled)
    }

    fun setMicrophoneGainDb(value: Float) = mediaSettingsRepository.setMicrophoneGainDb(value)

    fun setMicrophoneProcessingMode(value: MicrophoneProcessingMode) =
        mediaSettingsRepository.setMicrophoneProcessingMode(value)

    fun switchCameraFacing() = mediaSettingsRepository.switchCameraFacing()

    fun setCameraResolution(value: CameraResolution) = mediaSettingsRepository.setCameraResolution(value)
}

private data class MediaUiState(
    val settings: MediaSettings,
    val capabilities: List<CameraCapability>,
    val cameraPreview: CameraPreviewFrame?,
    val microphoneProcessingAvailability: MicrophoneProcessingAvailability,
)

private data class BaseUiState(
    val localIp: String?,
    val listenerEnabled: Boolean,
    val features: Map<Feature, Boolean>,
    val session: SessionState,
    val windowsPermissions: Map<Feature, WindowsPermission>,
)

data class MainUiState(
    val localIp: String? = null,
    val listenerEnabled: Boolean = false,
    val features: Map<Feature, Boolean> = Feature.entries.associateWith { false },
    val session: SessionState = SessionState.Stopped,
    val windowsPermissions: Map<Feature, WindowsPermission> = emptyMap(),
    val mediaSettings: MediaSettings = MediaSettings(),
    val cameraCapabilities: List<CameraCapability> = emptyList(),
    val cameraPreview: CameraPreviewFrame? = null,
    val cameraVideo: io.alynt.app.media.VideoRenderer? = null,
    val captureError: String? = null,
    val microphoneProcessingAvailability: MicrophoneProcessingAvailability =
        MicrophoneProcessingAvailability(
            acousticEchoCancellation = false,
            noiseSuppression = false,
        ),
)
