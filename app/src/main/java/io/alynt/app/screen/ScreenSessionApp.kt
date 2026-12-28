package io.alynt.app.screen

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.asPaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.foundation.layout.requiredSize
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.input.pointer.changedToUpIgnoreConsumed
import androidx.compose.ui.input.pointer.positionChange
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.TextFieldValue
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.tooling.preview.Preview
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import io.alynt.app.R
import io.alynt.app.model.Endpoint
import io.alynt.app.model.RemotePointerAction
import io.alynt.app.model.SessionState
import io.alynt.app.model.WindowsPermission
import io.alynt.app.model.WindowsPermissionState
import io.alynt.app.ui.theme.AlyntTheme
import io.alynt.app.ui.theme.Error
import io.alynt.app.ui.theme.OnBackground
import io.alynt.app.ui.theme.OnSurfaceMuted
import io.alynt.app.ui.theme.Outline
import io.alynt.app.ui.theme.Primary
import io.alynt.app.ui.theme.Success
import io.alynt.app.ui.theme.SurfaceRaised
import io.alynt.app.ui.theme.Warning
import kotlinx.coroutines.delay
import androidx.compose.foundation.gestures.calculateZoom
import androidx.compose.foundation.gestures.calculateCentroid
import androidx.compose.foundation.gestures.calculatePan
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.draw.clipToBounds

@Composable
fun ScreenSessionApp(
    state: ScreenSessionUiState,
    isInPipMode: Boolean,
    onBack: () -> Unit,
    onEnterPip: () -> Unit,
    onPointerEvent: (RemotePointerAction, Float, Float) -> Unit,
    onRemoteText: (String) -> Unit,
    onRemoteKey: (String) -> Unit,
) {
    CompositionLocalProvider(LocalLayoutDirection provides LayoutDirection.Ltr) {
        if (isInPipMode) {
            ScreenViewport(
                state = state,
                remoteInputEnabled = false,
                compact = true,
                showStatus = false,
                onPointerEvent = onPointerEvent,
            )
            return@CompositionLocalProvider
        }

        val safePadding = WindowInsets.safeDrawing.asPaddingValues()
        var controlsVisible by remember { mutableStateOf(true) }
        var keyboardVisible by remember { mutableStateOf(false) }
        var visibilityGeneration by remember { mutableIntStateOf(0) }

        fun revealControls() {
            controlsVisible = true
            visibilityGeneration++
        }

        LaunchedEffect(controlsVisible, visibilityGeneration, keyboardVisible) {
            if (controlsVisible && !keyboardVisible) {
                delay(CONTROL_AUTO_HIDE_MILLIS)
                controlsVisible = false
            }
        }

        Box(
            modifier = Modifier
                .fillMaxSize()
                .background(Color.Black),
        ) {
            ScreenViewport(
                state = state,
                remoteInputEnabled = state.canControl,
                compact = false,
                showStatus = controlsVisible,
                onPointerEvent = onPointerEvent,
            )

            AnimatedVisibility(
                visible = controlsVisible,
                enter = fadeIn(),
                exit = fadeOut(),
                modifier = Modifier
                    .align(Alignment.TopCenter)
                    .padding(
                        start = safePadding.calculateLeftPadding(LayoutDirection.Ltr) + 8.dp,
                        top = safePadding.calculateTopPadding() + 8.dp,
                        end = safePadding.calculateRightPadding(LayoutDirection.Ltr) + 8.dp,
                    ),
            ) {
                ScreenToolbar(
                    state = state,
                    onBack = onBack,
                    onEnterPip = onEnterPip,
                    onKeyboard = {
                        keyboardVisible = true
                        controlsVisible = true
                    },
                    onHide = { controlsVisible = false },
                )
            }

            AnimatedVisibility(
                visible = !controlsVisible,
                enter = fadeIn(),
                exit = fadeOut(),
                modifier = Modifier
                    .align(Alignment.TopEnd)
                    .padding(
                        top = safePadding.calculateTopPadding() + 10.dp,
                        end = safePadding.calculateRightPadding(LayoutDirection.Ltr) + 10.dp,
                    ),
            ) {
                Surface(
                    onClick = ::revealControls,
                    modifier = Modifier
                        .size(48.dp)
                        .semantics { contentDescription = "Show screen controls" },
                    shape = CircleShape,
                    color = SurfaceRaised.copy(alpha = 0.92f),
                    border = BorderStroke(1.dp, Outline),
                ) {
                    Icon(
                        painter = painterResource(R.drawable.ic_feature_control),
                        contentDescription = null,
                        tint = Primary,
                        modifier = Modifier.padding(13.dp),
                    )
                }
            }

            if (keyboardVisible && state.canControl) {
                RemoteKeyboardCapture(
                    modifier = Modifier
                        .align(Alignment.BottomCenter)
                        .padding(
                            start = safePadding.calculateLeftPadding(LayoutDirection.Ltr) + 12.dp,
                            end = safePadding.calculateRightPadding(LayoutDirection.Ltr) + 12.dp,
                            bottom = safePadding.calculateBottomPadding() + 10.dp,
                        ),
                    onText = onRemoteText,
                    onKey = onRemoteKey,
                    onHide = {
                        keyboardVisible = false
                        revealControls()
                    },
                )
            }
        }
    }
}

@Composable
private fun ScreenToolbar(
    state: ScreenSessionUiState,
    onBack: () -> Unit,
    onEnterPip: () -> Unit,
    onKeyboard: () -> Unit,
    onHide: () -> Unit,
) {
    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(18.dp),
        color = SurfaceRaised.copy(alpha = 0.94f),
        border = BorderStroke(1.dp, Outline),
    ) {
        BoxWithConstraints {
            val compactToolbar = maxWidth < 620.dp
            if (compactToolbar) {
                Column(modifier = Modifier.padding(horizontal = 6.dp, vertical = 4.dp)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        TextButton(onClick = onBack, modifier = Modifier.height(48.dp)) {
                            Text("Back", maxLines = 1)
                        }
                        ConnectionSummary(state = state, modifier = Modifier.weight(1f))
                        TextButton(onClick = onHide, modifier = Modifier.height(48.dp)) {
                            Text("Hide", maxLines = 1)
                        }
                    }
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(2.dp),
                    ) {
                        ToolbarTextAction("Float", onEnterPip, Modifier.weight(1f))
                        ToolbarTextAction("Keyboard", onKeyboard, Modifier.weight(1f), state.canControl)
                    }
                }
            } else {
                Row(
                    modifier = Modifier.padding(horizontal = 6.dp, vertical = 4.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(2.dp),
                ) {
                    ToolbarTextAction("Back", onBack)
                    ConnectionSummary(state = state, modifier = Modifier.weight(1f))
                    ToolbarTextAction("Float", onEnterPip)
                    ToolbarTextAction("Keyboard", onKeyboard, enabled = state.canControl)
                    ToolbarTextAction("Hide", onHide)
                }
            }
        }
    }
}

@Composable
private fun ConnectionSummary(state: ScreenSessionUiState, modifier: Modifier = Modifier) {
    Column(modifier = modifier.padding(horizontal = 4.dp)) {
        Text(
            text = "Windows",
            style = MaterialTheme.typography.labelLarge,
            color = OnBackground,
            maxLines = 1,
        )
        Text(
            text = if (state.isConnected) "Connected" else "Waiting",
            style = MaterialTheme.typography.labelSmall,
            color = if (state.isConnected) Success else OnSurfaceMuted,
            maxLines = 1,
        )
    }
}

@Composable
private fun ToolbarTextAction(
    label: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
) {
    TextButton(
        onClick = onClick,
        enabled = enabled,
        modifier = modifier.height(48.dp),
    ) {
        Text(label, maxLines = 1)
    }
}

@Composable
private fun ScreenViewport(
    state: ScreenSessionUiState,
    remoteInputEnabled: Boolean,
    compact: Boolean,
    showStatus: Boolean,
    onPointerEvent: (RemotePointerAction, Float, Float) -> Unit,
    modifier: Modifier = Modifier,
) {
    var zoom by remember(state.dimensions, compact) { mutableStateOf(1f) }
    var pan by remember(state.dimensions, compact) { mutableStateOf(Offset.Zero) }
    Box(
        modifier = modifier
            .fillMaxSize()
            .clipToBounds()
            .background(Color.Black)
            .remoteTrackpadInput(remoteInputEnabled, state.dimensions, onPointerEvent,
                zoom = { zoom }) { factor, pivot, delta, half ->
                val next = (zoom * factor).coerceIn(1f, 5f)
                val moved = (pan - pivot) * (next / zoom) + pivot + delta
                val limit = half * (next - 1f)
                pan = Offset(moved.x.coerceIn(-limit.x, limit.x), moved.y.coerceIn(-limit.y, limit.y))
                zoom = next
            },
    ) {
        Box(Modifier.fillMaxSize().graphicsLayer {
            scaleX = zoom
            scaleY = zoom
            translationX = pan.x
            translationY = pan.y
        }) {
            val dims = state.dimensions
            if (state.canShowScreen && dims != null && state.video != null) {
                BoxWithConstraints(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                    val x = maxWidth / dims.first
                    val y = maxHeight / dims.second
                    val scale = minOf(x, y)
                    io.alynt.app.ui.VideoSurface(state.video, Modifier.requiredSize(scale * dims.first, scale * dims.second))
                }
            } else state.frame?.takeIf { state.canShowScreen }?.let { frame ->
                Image(
                    bitmap = frame.asImageBitmap(),
                    contentDescription = "Live Windows screen",
                    modifier = Modifier.fillMaxSize(),
                    contentScale = ContentScale.Fit,
                )
            }
        }

        if (!state.canShowScreen) {
            Column(
                modifier = Modifier
                    .align(Alignment.Center)
                    .padding(20.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                Icon(
                    painter = painterResource(R.drawable.ic_feature_screen),
                    contentDescription = null,
                    tint = Primary,
                    modifier = Modifier.size(if (compact) 24.dp else 32.dp),
                )
                if (!compact) {
                    Spacer(Modifier.height(12.dp))
                    Text(
                        text = screenMessage(state),
                        style = MaterialTheme.typography.bodyMedium,
                        color = OnSurfaceMuted,
                        textAlign = TextAlign.Center,
                    )
                }
            }
        }

        if (!compact && showStatus) {
            AccessBadge(
                state = state,
                modifier = Modifier
                    .align(Alignment.BottomStart)
                    .padding(14.dp),
            )
        }
    }
}

@Composable
private fun RemoteKeyboardCapture(
    onText: (String) -> Unit,
    onKey: (String) -> Unit,
    onHide: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val focusRequester = remember { FocusRequester() }
    val focusManager = LocalFocusManager.current
    val keyboard = LocalSoftwareKeyboardController.current
    var value by remember { mutableStateOf(TextFieldValue()) }
    var committedText by remember { mutableStateOf("") }

    LaunchedEffect(Unit) {
        focusRequester.requestFocus()
        keyboard?.show()
    }

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(16.dp),
        color = SurfaceRaised.copy(alpha = 0.96f),
        border = BorderStroke(1.dp, Primary.copy(alpha = 0.45f)),
    ) {
        Row(
            modifier = Modifier.padding(start = 14.dp, end = 6.dp, top = 6.dp, bottom = 6.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                text = "Typing on Windows",
                modifier = Modifier.weight(1f),
                style = MaterialTheme.typography.labelLarge,
                color = OnBackground,
            )
            BasicTextField(
                value = value,
                onValueChange = { updated ->
                    value = updated
                    if (updated.composition == null) {
                        val common = commonPrefixLength(committedText, updated.text)
                        repeat(committedText.length - common) { onKey("backspace") }
                        if (updated.text.length > common) onText(updated.text.substring(common))
                        committedText = updated.text
                        if (updated.text.length > 256) {
                            value = TextFieldValue("", selection = TextRange.Zero)
                            committedText = ""
                        }
                    }
                },
                modifier = Modifier
                    .size(1.dp)
                    .alpha(0f)
                    .focusRequester(focusRequester),
                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Done),
                keyboardActions = KeyboardActions(
                    onDone = {
                        onKey("enter")
                        keyboard?.hide()
                        focusManager.clearFocus(force = true)
                        onHide()
                    },
                ),
                singleLine = true,
            )
            TextButton(
                onClick = {
                    keyboard?.hide()
                    focusManager.clearFocus(force = true)
                    onHide()
                },
                modifier = Modifier.height(48.dp),
            ) { Text("Hide keyboard") }
        }
    }
}

private fun commonPrefixLength(first: String, second: String): Int {
    val limit = minOf(first.length, second.length)
    var index = 0
    while (index < limit && first[index] == second[index]) index++
    return index
}

@Composable
private fun AccessBadge(
    state: ScreenSessionUiState,
    modifier: Modifier = Modifier,
) {
    val (label, color) = when {
        state.canControl -> "Trackpad control active" to Success
        !state.remoteControlEnabled -> "View only" to OnSurfaceMuted
        state.remoteControlPermission.state == WindowsPermissionState.REQUESTED ->
            "Waiting for remote-control approval" to Warning
        state.remoteControlPermission.state == WindowsPermissionState.DENIED ||
            state.remoteControlPermission.state == WindowsPermissionState.REVOKED ->
            "Remote control blocked by Windows" to Error
        else -> "Remote control unavailable" to OnSurfaceMuted
    }

    Surface(
        modifier = modifier,
        shape = RoundedCornerShape(100.dp),
        color = SurfaceRaised.copy(alpha = 0.94f),
        border = BorderStroke(1.dp, color.copy(alpha = 0.42f)),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 11.dp, vertical = 7.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Box(Modifier.size(7.dp).background(color, CircleShape))
            Spacer(Modifier.width(7.dp))
            Text(
                text = label,
                style = MaterialTheme.typography.labelMedium,
                color = color,
                fontWeight = FontWeight.Medium,
            )
        }
    }
}

private fun screenMessage(state: ScreenSessionUiState): String = when {
    !state.screenEnabled -> "Screen viewing is off"
    !state.isConnected -> "Waiting for Windows"
    state.screenPermission.state == WindowsPermissionState.REQUESTED -> "Waiting for Windows approval"
    state.screenPermission.state == WindowsPermissionState.DENIED -> "Screen access was denied by Windows"
    state.screenPermission.state == WindowsPermissionState.REVOKED -> "Screen access was revoked by Windows"
    state.isScreenAuthorized && !state.videoAvailable -> "Waiting for Windows video"
    else -> "Screen access is not available"
}

private fun Modifier.remoteTrackpadInput(
    enabled: Boolean,
    dimensions: Pair<Int, Int>?,
    onPointerEvent: (RemotePointerAction, Float, Float) -> Unit,
    zoom: () -> Float,
    transform: (Float, Offset, Offset, Offset) -> Unit,
): Modifier = pointerInput(enabled, dimensions) {
    awaitEachGesture {
        val down = awaitFirstDown(requireUnconsumed = true)
        down.consume()
        val half = Offset(size.width / 2f, size.height / 2f)
        var multi = false
        var moved = false
        var held = false
        val deadline = android.os.SystemClock.uptimeMillis() + viewConfiguration.longPressTimeoutMillis
        while (true) {
            val event = if (enabled && !multi && !moved && !held) {
                withTimeoutOrNull((deadline - android.os.SystemClock.uptimeMillis()).coerceAtLeast(1L)) {
                    awaitPointerEvent()
                }
            } else awaitPointerEvent()
            if (event == null) {
                held = true
                onPointerEvent(RemotePointerAction.RIGHT_CLICK, 0f, 0f)
                continue
            }
            if (event.changes.any { it.isConsumed }) break
            val count = event.changes.count { it.pressed }
            if (event.changes.size > 1) multi = true
            if (multi) {
                if (count >= 2) {
                    val center = event.calculateCentroid(useCurrent = false)
                    val scale = event.calculateZoom()
                    if (center.x.isFinite() && center.y.isFinite() && scale.isFinite()) {
                        transform(scale, center - half, event.calculatePan(), half)
                    }
                }
            } else if (enabled && !held) {
                val point = event.changes.firstOrNull { it.id == down.id } ?: break
                val total = point.position - down.position
                if (moved || total.getDistance() > viewConfiguration.touchSlop) {
                    val delta = if (moved) point.positionChange() else total
                    moved = true
                    if (delta != Offset.Zero) onPointerEvent(
                        RemotePointerAction.MOVE,
                        delta.x / size.width.coerceAtLeast(1) / zoom(),
                        delta.y / size.height.coerceAtLeast(1) / zoom(),
                    )
                } else if (point.changedToUpIgnoreConsumed()) {
                    // Let Windows apply the user's own double-click interval.
                    onPointerEvent(RemotePointerAction.LEFT_CLICK, 0f, 0f)
                }
            }
            event.changes.forEach { it.consume() }
            if (count == 0) break
        }
    }
}

@Preview(
    name = "Screen viewer — authorized",
    widthDp = 812,
    heightDp = 375,
    showBackground = true,
    backgroundColor = 0xFF000000,
)
@Composable
private fun ScreenSessionPreview() {
    AlyntTheme {
        ScreenSessionApp(
            state = ScreenSessionUiState(
                session = SessionState.Connected(
                    endpoint = Endpoint("192.168.1.20", 51_204),
                    sessionId = "preview",
                    connectedAtMillis = 0,
                ),
                screenEnabled = true,
                remoteControlEnabled = true,
                screenPermission = WindowsPermission(WindowsPermissionState.GRANTED, remembered = true),
                remoteControlPermission = WindowsPermission(
                    WindowsPermissionState.GRANTED,
                    remembered = true,
                ),
            ),
            isInPipMode = false,
            onBack = {},
            onEnterPip = {},
            onPointerEvent = { _, _, _ -> },
            onRemoteText = {},
            onRemoteKey = {},
        )
    }
}

private const val CONTROL_AUTO_HIDE_MILLIS = 5_000L
