package io.alynt.app.model

enum class RemotePointerAction(val wireName: String) {
    MOVE("move"),
    LEFT_CLICK("left_click"),
    RIGHT_CLICK("right_click"),
}

data class RemotePointerEvent(
    val action: RemotePointerAction,
    val normalizedDeltaX: Float = 0f,
    val normalizedDeltaY: Float = 0f,
)
