package io.alynt.app.model

enum class Feature(
    val wireName: String,
    val title: String,
    val description: String,
) {
    PHONE_MIC(
        wireName = "phone_mic",
        title = "Microphone",
        description = "Send microphone audio to Windows",
    ),
    PHONE_SPEAKER(
        wireName = "phone_speaker",
        title = "Speaker",
        description = "Play Windows audio on this phone",
    ),
    PHONE_CAMERA(
        wireName = "phone_camera",
        title = "Camera",
        description = "Use this camera as a Windows webcam",
    ),
    SCREEN_VIEW(
        wireName = "screen_view",
        title = "Screen",
        description = "View the Windows display on this phone",
    ),
    REMOTE_CONTROL(
        wireName = "remote_control",
        title = "Remote control",
        description = "Control pointer and keyboard input",
    ),
    CLIPBOARD_SYNC(
        wireName = "clipboard_sync",
        title = "Clipboard",
        description = "Share copied text across devices",
    ),
}
