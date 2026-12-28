package io.alynt.app

import io.alynt.app.model.Feature
import io.alynt.app.model.SessionState
import io.alynt.app.network.LanSessionController
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch

class FeatureStateRepository(
    private val controller: LanSessionController,
) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val mutableStates = MutableStateFlow(Feature.entries.associateWith { false })
    val states: StateFlow<Map<Feature, Boolean>> = mutableStates.asStateFlow()
    private val mutableCaptureError = MutableStateFlow<String?>(null)
    val captureError: StateFlow<String?> = mutableCaptureError.asStateFlow()

    init {
        scope.launch {
            controller.captureErrors.collect { (feature, reason) -> rejectPhoneCapture(feature, reason) }
        }
        scope.launch {
            controller.remoteFeatureUpdates.collect { update ->
                if (!update.feature.requiresWindowsPermission()) {
                    mutableStates.value = mutableStates.value + (update.feature to update.enabled)
                }
            }
        }
        scope.launch {
            controller.windowsPermissions.collect { permissions ->
                for (feature in Feature.entries) {
                    if (feature.requiresWindowsPermission() && permissions[feature]?.isGranted != true &&
                        mutableStates.value[feature] == true) setLocalFeature(feature, false)
                }
            }
        }
        scope.launch {
            controller.state.collect { session ->
                if (session is SessionState.Connected) syncToWindows()
                else mutableStates.value = mutableStates.value.mapValues { (key, value) ->
                    value && !key.requiresWindowsPermission()
                }
            }
        }
    }

    fun setLocalFeature(feature: Feature, enabled: Boolean) {
        if (enabled && feature.requiresWindowsPermission() &&
            (controller.state.value !is SessionState.Connected ||
                controller.windowsPermissions.value[feature]?.isGranted != true)) return
        if (feature == Feature.PHONE_MIC || feature == Feature.PHONE_CAMERA) {
            mutableCaptureError.value = null
        }
        val current = mutableStates.value
        val changes = buildMap {
            put(feature, enabled)
            if (feature == Feature.SCREEN_VIEW && enabled && current[Feature.SCREEN_VIEW] != true) {
                put(Feature.PHONE_SPEAKER, true)
            }
        }
        if (controller.state.value is SessionState.Connected) {
            changes.forEach { (changedFeature, changedValue) ->
                controller.setFeatureEnabled(changedFeature, changedValue)
            }
        }
        mutableStates.value = current + changes
    }

    fun reset() {
        mutableStates.value = Feature.entries.associateWith { false }
        mutableCaptureError.value = null
    }

    fun rejectPhoneCapture(feature: Feature, reason: String) {
        if (mutableStates.value[feature] != true) return
        mutableStates.value = mutableStates.value + (feature to false)
        mutableCaptureError.value = reason
        if (controller.state.value is SessionState.Connected) {
            controller.setFeatureEnabled(feature, false, captureError = reason)
        }
    }

    private fun syncToWindows() {
        mutableStates.value.forEach { (feature, enabled) ->
            controller.setFeatureEnabled(feature, enabled)
        }
    }
}

fun Feature.requiresWindowsPermission(): Boolean =
    this == Feature.SCREEN_VIEW || this == Feature.REMOTE_CONTROL
