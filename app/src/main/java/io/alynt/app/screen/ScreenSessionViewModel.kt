package io.alynt.app.screen

import android.app.Application
import android.graphics.Bitmap
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import io.alynt.app.AlyntApplication
import io.alynt.app.model.Feature
import io.alynt.app.model.RemotePointerAction
import io.alynt.app.model.RemotePointerEvent
import io.alynt.app.model.SessionState
import io.alynt.app.model.WindowsPermission
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.stateIn

class ScreenSessionViewModel(application: Application) : AndroidViewModel(application) {
    private val container = (application as AlyntApplication).container
    private val controller = container.sessionController

    val uiState = combine(
        controller.state,
        container.featureStateRepository.states,
        controller.windowsPermissions,
        controller.screenFrame,
        controller.screenVideo.dimensions,
    ) { session, features, permissions, frame, size ->
        ScreenSessionUiState(
            session = session,
            screenEnabled = features[Feature.SCREEN_VIEW] == true,
            remoteControlEnabled = features[Feature.REMOTE_CONTROL] == true,
            screenPermission = permissions[Feature.SCREEN_VIEW] ?: WindowsPermission(),
            remoteControlPermission = permissions[Feature.REMOTE_CONTROL] ?: WindowsPermission(),
            frame = frame,
            video = controller.screenVideo,
            dimensions = size,
        )
    }.stateIn(
        scope = viewModelScope,
        started = SharingStarted.WhileSubscribed(5_000),
        initialValue = ScreenSessionUiState(),
    )

    fun sendPointerEvent(action: RemotePointerAction, deltaX: Float, deltaY: Float) {
        if (!uiState.value.canControl) return
        controller.sendRemotePointerEvent(
            RemotePointerEvent(
                action = action,
                normalizedDeltaX = deltaX,
                normalizedDeltaY = deltaY,
            ),
        )
    }

    fun sendRemoteText(text: String) {
        if (uiState.value.canControl) controller.sendRemoteText(text)
    }

    fun sendRemoteKey(key: String) {
        if (uiState.value.canControl) controller.sendRemoteKey(key)
    }
}

data class ScreenSessionUiState(
    val session: SessionState = SessionState.Stopped,
    val screenEnabled: Boolean = false,
    val remoteControlEnabled: Boolean = false,
    val screenPermission: WindowsPermission = WindowsPermission(),
    val remoteControlPermission: WindowsPermission = WindowsPermission(),
    val frame: Bitmap? = null,
    val video: io.alynt.app.media.VideoRenderer? = null,
    val dimensions: Pair<Int, Int>? = null,
) {
    val videoAvailable: Boolean get() = frame != null || dimensions != null
    val isConnected: Boolean get() = session is SessionState.Connected
    val isScreenAuthorized: Boolean get() =
        isConnected && screenEnabled && screenPermission.isGranted
    val canShowScreen: Boolean get() = isScreenAuthorized && videoAvailable
    val canControl: Boolean get() =
        canShowScreen && remoteControlEnabled && remoteControlPermission.isGranted
}
