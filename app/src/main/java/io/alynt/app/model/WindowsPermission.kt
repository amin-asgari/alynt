package io.alynt.app.model

enum class WindowsPermissionState(val wireName: String) {
    UNKNOWN("unknown"),
    REQUESTED("requested"),
    GRANTED("granted"),
    DENIED("denied"),
    REVOKED("revoked"),
    ;

    companion object {
        fun fromWireName(value: String): WindowsPermissionState =
            entries.firstOrNull { it.wireName == value } ?: UNKNOWN
    }
}

data class WindowsPermission(
    val state: WindowsPermissionState = WindowsPermissionState.UNKNOWN,
    val remembered: Boolean = false,
) {
    val isGranted: Boolean get() = state == WindowsPermissionState.GRANTED
}
