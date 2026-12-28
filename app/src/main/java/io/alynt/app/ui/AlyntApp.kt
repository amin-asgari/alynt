package io.alynt.app.ui

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import androidx.compose.runtime.collectAsState
import androidx.compose.ui.graphics.graphicsLayer
import android.graphics.Matrix
import androidx.annotation.DrawableRes
import androidx.compose.foundation.Image
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.drag
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.asPaddingValues
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyGridScope
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExposedDropdownMenuBox
import androidx.compose.material3.ExposedDropdownMenuDefaults
import androidx.compose.material3.MenuAnchorType
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.produceState
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.ProgressBarRangeInfo
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.progressBarRangeInfo
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.setProgress
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.tooling.preview.Preview
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.alynt.app.R
import io.alynt.app.media.CameraResolution
import io.alynt.app.media.CameraPreviewFrame
import io.alynt.app.media.CameraFacing
import io.alynt.app.media.MediaSettingsRepository
import io.alynt.app.model.Endpoint
import io.alynt.app.model.Feature
import io.alynt.app.requiresWindowsPermission
import io.alynt.app.model.SessionState
import io.alynt.app.model.WindowsPermission
import io.alynt.app.model.WindowsPermissionState
import io.alynt.app.ui.theme.AlyntTheme
import io.alynt.app.ui.theme.Background
import io.alynt.app.ui.theme.Error
import io.alynt.app.ui.theme.OnBackground
import io.alynt.app.ui.theme.OnSurfaceMuted
import io.alynt.app.ui.theme.Outline
import io.alynt.app.ui.theme.Primary
import io.alynt.app.ui.theme.PrimarySoft
import io.alynt.app.ui.theme.Success
import io.alynt.app.ui.theme.SurfaceRaised
import io.alynt.app.ui.theme.Warning
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

@Composable
fun AlyntApp(
    state: MainUiState,
    onListenerChanged: (Boolean) -> Unit,
    onFeatureChanged: (Feature, Boolean) -> Unit,
    onOpenScreen: () -> Unit,
    onMicrophoneGainChanged: (Float) -> Unit,
    onSwitchCamera: () -> Unit,
    onCameraResolutionChanged: (CameraResolution) -> Unit,
) {
    val safePadding = WindowInsets.safeDrawing.asPaddingValues()

    CompositionLocalProvider(LocalLayoutDirection provides LayoutDirection.Ltr) {
        LazyVerticalGrid(
            columns = GridCells.Adaptive(minSize = 96.dp),
            modifier = Modifier
                .fillMaxSize()
                .background(Background),
            contentPadding = PaddingValues(
                start = 16.dp + safePadding.calculateLeftPadding(LayoutDirection.Ltr),
                top = 14.dp + safePadding.calculateTopPadding(),
                end = 16.dp + safePadding.calculateRightPadding(LayoutDirection.Ltr),
                bottom = 24.dp + safePadding.calculateBottomPadding(),
            ),
            horizontalArrangement = Arrangement.spacedBy(10.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp),
        ) {
            fullWidthItem { Header(state) }
            fullWidthItem {
                PhoneAddressCard(
                    localIp = state.localIp,
                    listenerEnabled = state.listenerEnabled,
                    onListenerChanged = onListenerChanged,
                )
            }
            fullWidthItem {
                Text(
                    text = "Features",
                    modifier = Modifier.padding(top = 10.dp, bottom = 2.dp),
                    style = MaterialTheme.typography.titleLarge,
                    color = OnBackground,
                )
            }
            items(Feature.entries, key = Feature::wireName) { feature ->
                FeatureTile(
                    feature = feature,
                    checked = state.features[feature] == true,
                    enabled = state.listenerEnabled && (!feature.requiresWindowsPermission() ||
                        (state.session is SessionState.Connected && state.windowsPermissions[feature]?.isGranted == true)),
                    onCheckedChange = { onFeatureChanged(feature, it) },
                )
            }
            state.captureError?.let { message ->
                fullWidthItem {
                    Text(
                        text = message,
                        color = Error,
                        style = MaterialTheme.typography.bodyMedium,
                        modifier = Modifier.padding(vertical = 4.dp),
                    )
                }
            }
            if (state.features[Feature.PHONE_MIC] == true) {
                fullWidthItem {
                    MicrophoneSettingsPanel(
                        gainDb = state.mediaSettings.microphoneGainDb,
                        onGainChanged = onMicrophoneGainChanged,
                    )
                }
            }
            if (state.features[Feature.PHONE_CAMERA] == true) {
                fullWidthItem {
                    CameraSettingsPanel(
                        state = state,
                        onSwitchCamera = onSwitchCamera,
                        onResolutionChanged = onCameraResolutionChanged,
                    )
                }
            }
            if (state.features[Feature.SCREEN_VIEW] == true ||
                state.features[Feature.REMOTE_CONTROL] == true
            ) {
                fullWidthItem {
                    WindowsAccessPanel(
                        state = state,
                        onOpenScreen = onOpenScreen,
                    )
                }
            }
        }
    }
}

private fun LazyGridScope.fullWidthItem(content: @Composable () -> Unit) {
    item(span = { GridItemSpan(maxLineSpan) }) { content() }
}

@Composable
private fun Header(state: MainUiState) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(vertical = 6.dp),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Icon(
                painter = painterResource(R.drawable.ic_alynt_logo),
                contentDescription = null,
                tint = Color.Unspecified,
                modifier = Modifier
                    .width(34.dp)
                    .height(28.dp),
            )
            Spacer(Modifier.width(10.dp))
            Text(
                text = "Alynt",
                style = MaterialTheme.typography.titleLarge,
                color = OnBackground,
            )
        }
        StatusBadge(state)
    }
}

@Composable
private fun StatusBadge(state: MainUiState) {
    val (label, color) = when (state.session) {
        SessionState.Stopped -> if (state.listenerEnabled) "Starting" to Warning else "Off" to OnSurfaceMuted
        is SessionState.Starting -> "Starting" to Warning
        is SessionState.Listening -> "Ready" to Primary
        is SessionState.Authenticating -> "Verifying" to Warning
        is SessionState.Connected -> "Connected" to Success
        is SessionState.Error -> "Error" to Error
    }

    Surface(
        shape = RoundedCornerShape(100.dp),
        color = color.copy(alpha = 0.09f),
        border = BorderStroke(1.dp, color.copy(alpha = 0.28f)),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Box(
                modifier = Modifier
                    .size(6.dp)
                    .clip(CircleShape)
                    .background(color),
            )
            Spacer(Modifier.width(6.dp))
            Text(
                text = label,
                style = MaterialTheme.typography.labelMedium,
                color = color,
            )
        }
    }
}

@Composable
private fun PhoneAddressCard(
    localIp: String?,
    listenerEnabled: Boolean,
    onListenerChanged: (Boolean) -> Unit,
) {
    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(16.dp),
        color = SurfaceRaised,
        border = BorderStroke(
            width = 1.dp,
            color = if (listenerEnabled) Primary.copy(alpha = 0.52f) else Outline,
        ),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 18.dp, vertical = 17.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = "PHONE IP",
                    style = MaterialTheme.typography.labelSmall,
                    color = OnSurfaceMuted,
                    fontWeight = FontWeight.SemiBold,
                    letterSpacing = 1.1.sp,
                )
                Spacer(Modifier.height(5.dp))
                Text(
                    text = localIp ?: "—",
                    color = OnBackground,
                    fontFamily = FontFamily.Monospace,
                    fontSize = 20.sp,
                    fontWeight = FontWeight.SemiBold,
                    maxLines = 1,
                )
            }
            Spacer(Modifier.width(16.dp))
            Switch(
                checked = listenerEnabled,
                onCheckedChange = onListenerChanged,
                modifier = Modifier.semantics {
                    contentDescription = "Allow Windows connections"
                },
                colors = SwitchDefaults.colors(
                    checkedThumbColor = OnBackground,
                    checkedTrackColor = Primary,
                    uncheckedThumbColor = OnSurfaceMuted,
                    uncheckedTrackColor = Outline,
                ),
            )
        }
    }
}

@Composable
private fun FeatureTile(
    feature: Feature,
    checked: Boolean,
    enabled: Boolean,
    onCheckedChange: (Boolean) -> Unit,
) {
    val haptics = LocalHapticFeedback.current

    Surface(
        modifier = Modifier
            .fillMaxWidth()
            .heightIn(min = 112.dp)
            .aspectRatio(1f)
            .alpha(if (enabled) 1f else 0.48f)
            .semantics(mergeDescendants = true) {
                stateDescription = if (checked) "On" else "Off"
            }
            .toggleable(
                value = checked,
                enabled = enabled,
                role = Role.Switch,
                onValueChange = { value ->
                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                    onCheckedChange(value)
                },
            ),
        shape = RoundedCornerShape(18.dp),
        color = if (checked) PrimarySoft else SurfaceRaised,
        border = BorderStroke(
            width = if (checked) 1.5.dp else 1.dp,
            color = if (checked) Primary.copy(alpha = 0.82f) else Outline,
        ),
    ) {
        Box(modifier = Modifier.fillMaxSize()) {
            SelectionMark(
                checked = checked,
                modifier = Modifier
                    .align(Alignment.TopEnd)
                    .padding(10.dp),
            )
            Column(
                modifier = Modifier
                    .align(Alignment.Center)
                    .padding(10.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.Center,
            ) {
                Box(
                    modifier = Modifier
                        .size(32.dp)
                        .clip(RoundedCornerShape(10.dp))
                        .background(if (checked) Primary.copy(alpha = 0.16f) else Background),
                    contentAlignment = Alignment.Center,
                ) {
                    Icon(
                        painter = painterResource(feature.iconResource()),
                        contentDescription = null,
                        tint = if (checked) Primary else OnSurfaceMuted,
                        modifier = Modifier.size(16.dp),
                    )
                }
                Spacer(Modifier.height(8.dp))
                Text(
                    text = feature.title,
                    style = MaterialTheme.typography.labelLarge,
                    color = if (checked || enabled) OnBackground else OnSurfaceMuted,
                    textAlign = TextAlign.Center,
                    maxLines = 2,
                )
            }
        }
    }
}

@Composable
private fun MicrophoneSettingsPanel(
    gainDb: Float,
    onGainChanged: (Float) -> Unit,
) {
    Surface(
        modifier = Modifier
            .fillMaxWidth()
            .semantics(mergeDescendants = true) {},
        shape = RoundedCornerShape(16.dp),
        color = SurfaceRaised,
        border = BorderStroke(1.dp, Outline),
    ) {
        Column(modifier = Modifier.padding(horizontal = 16.dp, vertical = 12.dp)) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    text = "Mic level",
                    style = MaterialTheme.typography.labelLarge,
                    color = OnBackground,
                )
                Spacer(Modifier.width(12.dp))
                MinimalGainSlider(
                    value = gainDb,
                    onValueChange = onGainChanged,
                    valueRange = MediaSettingsRepository.MIN_GAIN_DB..MediaSettingsRepository.MAX_GAIN_DB,
                    modifier = Modifier
                        .weight(1f)
                        .height(48.dp),
                )
                Spacer(Modifier.width(8.dp))
                Surface(
                    onClick = { onGainChanged(0f) },
                    modifier = Modifier.size(width = 58.dp, height = 48.dp),
                    shape = RoundedCornerShape(10.dp),
                    color = Color.Transparent,
                ) {
                    Box(contentAlignment = Alignment.CenterEnd) {
                        Text(
                            text = if (gainDb == 0f) "0 dB" else
                                "${if (gainDb > 0) "+" else ""}${"%.1f".format(java.util.Locale.US, gainDb)} dB",
                            style = MaterialTheme.typography.labelMedium,
                            color = if (gainDb == 0f) OnSurfaceMuted else Primary,
                            textAlign = TextAlign.End,
                        )
                    }
                }
            }

        }
    }
}

@Composable
private fun MinimalGainSlider(
    value: Float,
    onValueChange: (Float) -> Unit,
    valueRange: ClosedFloatingPointRange<Float>,
    modifier: Modifier = Modifier,
) {
    val fraction = ((value - valueRange.start) /
        (valueRange.endInclusive - valueRange.start)).coerceIn(0f, 1f)
    Canvas(
        modifier = modifier
            .pointerInput(valueRange) {
                fun update(pointerX: Float) {
                    val nextFraction = (pointerX / size.width.coerceAtLeast(1)).coerceIn(0f, 1f)
                    onValueChange(
                        valueRange.start +
                            nextFraction * (valueRange.endInclusive - valueRange.start),
                    )
                }
                awaitEachGesture {
                    val down = awaitFirstDown(requireUnconsumed = false)
                    update(down.position.x)
                    drag(down.id) { change ->
                        update(change.position.x)
                        change.consume()
                    }
                }
            }
            .semantics {
                contentDescription = "Microphone gain"
                stateDescription = "${"%.1f".format(java.util.Locale.US, value)} decibels"
                progressBarRangeInfo = ProgressBarRangeInfo(value, valueRange)
                setProgress { requested ->
                    onValueChange(requested.coerceIn(valueRange.start, valueRange.endInclusive))
                    true
                }
            },
    ) {
        val centerY = size.height / 2f
        val thumbRadius = 6.dp.toPx()
        val lineStart = thumbRadius
        val lineEnd = (size.width - thumbRadius).coerceAtLeast(lineStart)
        val thumbX = lineStart + (lineEnd - lineStart) * fraction
        drawLine(
            color = Outline,
            start = androidx.compose.ui.geometry.Offset(lineStart, centerY),
            end = androidx.compose.ui.geometry.Offset(lineEnd, centerY),
            strokeWidth = 2.dp.toPx(),
        )
        drawLine(
            color = Primary,
            start = androidx.compose.ui.geometry.Offset(lineStart, centerY),
            end = androidx.compose.ui.geometry.Offset(thumbX, centerY),
            strokeWidth = 2.dp.toPx(),
        )
        drawCircle(
            color = Primary,
            radius = thumbRadius,
            center = androidx.compose.ui.geometry.Offset(thumbX, centerY),
        )
        drawCircle(
            color = OnBackground,
            radius = 2.dp.toPx(),
            center = androidx.compose.ui.geometry.Offset(thumbX, centerY),
        )
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun CameraSettingsPanel(
    state: MainUiState,
    onSwitchCamera: () -> Unit,
    onResolutionChanged: (CameraResolution) -> Unit,
) {
    val settings = state.mediaSettings
    val activeFacing = state.cameraVideo?.activeFacing?.collectAsState()?.value
    val selectedCapability = state.cameraCapabilities.firstOrNull {
        it.cameraId == settings.cameraId
    }
    val selectedResolution = selectedCapability?.resolutions?.firstOrNull {
        it.key == settings.cameraResolutionKey
    }
    var qualityMenuExpanded by remember(settings.cameraId) { mutableStateOf(false) }
    val canSwitchFacing = state.cameraCapabilities.any { it.facing == CameraFacing.FRONT } &&
        state.cameraCapabilities.any { it.facing == CameraFacing.BACK }

    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(16.dp),
        color = SurfaceRaised,
        border = BorderStroke(1.dp, Outline),
    ) {
        Column(modifier = Modifier.padding(16.dp)) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Text(
                    text = when (activeFacing ?: selectedCapability?.facing) {
                        CameraFacing.FRONT -> "Front camera"
                        CameraFacing.BACK -> "Back camera"
                        else -> "Camera"
                    },
                    modifier = Modifier.weight(1f),
                    style = MaterialTheme.typography.titleMedium,
                    color = OnBackground,
                )
                if (canSwitchFacing) {
                    TextButton(onClick = onSwitchCamera) {
                        Text("Switch")
                    }
                }
            }

            CameraPreview(
                frame = state.cameraPreview,
                renderer = state.cameraVideo,
                modifier = Modifier
                    .align(Alignment.CenterHorizontally)
                    .widthIn(max = 480.dp)
                    .fillMaxWidth()
                    .aspectRatio(16f / 9f),
            )

            Spacer(Modifier.height(12.dp))
            if (selectedResolution != null) {
                Box(Modifier.fillMaxWidth()) {
                    Surface(
                        onClick = { qualityMenuExpanded = true },
                        modifier = Modifier.fillMaxWidth().height(52.dp),
                        shape = RoundedCornerShape(12.dp),
                        color = Background,
                        border = BorderStroke(1.dp, if (qualityMenuExpanded) Primary else Outline),
                    ) {
                        Row(Modifier.padding(horizontal = 16.dp), verticalAlignment = Alignment.CenterVertically) {
                            Text("Quality", color = OnSurfaceMuted, modifier = Modifier.weight(1f))
                            Text(selectedResolution.label, color = OnBackground)
                            Spacer(Modifier.width(10.dp))
                            ExposedDropdownMenuDefaults.TrailingIcon(expanded = qualityMenuExpanded)
                        }
                    }
                    androidx.compose.material3.DropdownMenu(
                        expanded = qualityMenuExpanded,
                        onDismissRequest = { qualityMenuExpanded = false },
                        modifier = Modifier.widthIn(min = 192.dp),
                    ) {
                        selectedCapability.resolutions.forEach { resolution ->
                            DropdownMenuItem(
                                text = {
                                    Text(
                                        resolution.label,
                                        color = if (resolution.key == settings.cameraResolutionKey) Primary else OnBackground,
                                    )
                                },
                                onClick = {
                                    qualityMenuExpanded = false
                                    if (resolution.key != selectedResolution.key) onResolutionChanged(resolution)
                                },
                            )
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun CameraPreview(
    frame: CameraPreviewFrame?,
    renderer: io.alynt.app.media.VideoRenderer?,
    modifier: Modifier = Modifier,
) {
    val preview by produceState<ImageBitmap?>(initialValue = null, key1 = frame?.sequence) {
        value = frame?.let { current ->
            withContext(Dispatchers.Default) {
                val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
                BitmapFactory.decodeByteArray(current.jpeg, 0, current.jpeg.size, options)
                var sampleSize = 1
                while (maxOf(options.outWidth, options.outHeight) / sampleSize > 768) sampleSize *= 2
                options.inJustDecodeBounds = false
                options.inSampleSize = sampleSize
                val decoded = BitmapFactory.decodeByteArray(current.jpeg, 0, current.jpeg.size, options)
                    ?: return@withContext null
                if (current.rotationDegrees % 360 == 0) {
                    decoded.asImageBitmap()
                } else {
                    val matrix = Matrix().apply { postRotate(current.rotationDegrees.toFloat()) }
                    val rotated = Bitmap.createBitmap(
                        decoded,
                        0,
                        0,
                        decoded.width,
                        decoded.height,
                        matrix,
                        true,
                    )
                    if (rotated !== decoded) decoded.recycle()
                    rotated.asImageBitmap()
                }
            }
        }
    }

    Surface(
        modifier = modifier,
        shape = RoundedCornerShape(14.dp),
        color = Color.Black,
        border = BorderStroke(1.dp, Outline),
    ) {
        val image = preview
        if (frame == null && renderer != null) {
            val angle by renderer.rotation.collectAsState()
            VideoSurface(renderer, Modifier.fillMaxSize().graphicsLayer {
                rotationZ = angle.toFloat()
                val factor = if (angle % 180 == 0) 1f else 9f / 16f
                scaleX = factor
                scaleY = factor
            })
        } else if (image == null || frame == null) {
            Box(Modifier.fillMaxSize())
        } else {
            Image(
                bitmap = image,
                contentDescription = "Phone camera preview",
                modifier = Modifier.fillMaxSize(),
                contentScale = ContentScale.Fit,
            )
        }
    }
}

@Composable
private fun SelectionMark(
    checked: Boolean,
    modifier: Modifier = Modifier,
) {
    Surface(
        modifier = modifier.size(14.dp),
        shape = CircleShape,
        color = if (checked) Primary else Color.Transparent,
        border = BorderStroke(
            width = 1.dp,
            color = if (checked) Primary else OnSurfaceMuted.copy(alpha = 0.5f),
        ),
    ) {
        if (checked) {
            Box(contentAlignment = Alignment.Center) {
                Box(
                    modifier = Modifier
                        .size(4.dp)
                        .clip(CircleShape)
                        .background(OnBackground),
                )
            }
        }
    }
}

@Composable
private fun WindowsAccessPanel(
    state: MainUiState,
    onOpenScreen: () -> Unit,
) {
    Surface(
        modifier = Modifier
            .fillMaxWidth()
            .padding(top = 4.dp),
        shape = RoundedCornerShape(16.dp),
        color = SurfaceRaised,
        border = BorderStroke(1.dp, Outline),
    ) {
        Column(modifier = Modifier.padding(14.dp)) {
            if (state.features[Feature.SCREEN_VIEW] == true) {
                WindowsAccessRow(
                    label = "Windows screen",
                    permission = state.windowsPermissions[Feature.SCREEN_VIEW] ?: WindowsPermission(),
                    connected = state.session is SessionState.Connected,
                    action = {
                        TextButton(onClick = onOpenScreen) {
                            Text("Open")
                        }
                    },
                )
            }
            if (state.features[Feature.SCREEN_VIEW] == true &&
                state.features[Feature.REMOTE_CONTROL] == true
            ) {
                Spacer(Modifier.height(8.dp))
            }
            if (state.features[Feature.REMOTE_CONTROL] == true) {
                WindowsAccessRow(
                    label = "Remote control",
                    permission = state.windowsPermissions[Feature.REMOTE_CONTROL] ?: WindowsPermission(),
                    connected = state.session is SessionState.Connected,
                )
            }
        }
    }
}

@Composable
private fun WindowsAccessRow(
    label: String,
    permission: WindowsPermission,
    connected: Boolean,
    action: (@Composable () -> Unit)? = null,
) {
    val status = windowsPermissionLabel(permission, connected)
    val statusColor = windowsPermissionColor(permission, connected)

    Row(
        modifier = Modifier
            .fillMaxWidth()
            .height(48.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(
            modifier = Modifier
                .size(8.dp)
                .clip(CircleShape)
                .background(statusColor),
        )
        Spacer(Modifier.width(10.dp))
        Column(modifier = Modifier.weight(1f)) {
            Text(
                text = label,
                style = MaterialTheme.typography.labelLarge,
                color = OnBackground,
            )
            Text(
                text = status,
                style = MaterialTheme.typography.labelSmall,
                color = statusColor,
            )
        }
        action?.invoke()
    }
}

private fun windowsPermissionLabel(
    permission: WindowsPermission,
    connected: Boolean,
): String = when {
    !connected -> "Waiting for Windows"
    permission.state == WindowsPermissionState.REQUESTED -> "Waiting for approval"
    permission.state == WindowsPermissionState.GRANTED && permission.remembered -> "Allowed by Windows"
    permission.state == WindowsPermissionState.GRANTED -> "Allowed for this session"
    permission.state == WindowsPermissionState.DENIED -> "Denied by Windows"
    permission.state == WindowsPermissionState.REVOKED -> "Revoked by Windows"
    else -> "Not authorized"
}

private fun windowsPermissionColor(
    permission: WindowsPermission,
    connected: Boolean,
): Color = when {
    !connected -> OnSurfaceMuted
    permission.state == WindowsPermissionState.GRANTED -> Success
    permission.state == WindowsPermissionState.REQUESTED -> Warning
    permission.state == WindowsPermissionState.DENIED ||
        permission.state == WindowsPermissionState.REVOKED -> Error
    else -> OnSurfaceMuted
}

@DrawableRes
private fun Feature.iconResource(): Int = when (this) {
    Feature.PHONE_MIC -> R.drawable.ic_feature_mic
    Feature.PHONE_SPEAKER -> R.drawable.ic_feature_speaker
    Feature.PHONE_CAMERA -> R.drawable.ic_feature_camera
    Feature.SCREEN_VIEW -> R.drawable.ic_feature_screen
    Feature.REMOTE_CONTROL -> R.drawable.ic_feature_control
    Feature.CLIPBOARD_SYNC -> R.drawable.ic_feature_clipboard
}

@Preview(
    name = "Alynt — listening",
    widthDp = 375,
    heightDp = 812,
    showBackground = true,
    backgroundColor = 0xFF07070B,
    locale = "en",
)
@Composable
private fun AlyntListeningPreview() {
    AlyntPreviewContent(
        MainUiState(
            localIp = "192.168.1.42",
            listenerEnabled = true,
            session = SessionState.Listening(Endpoint.DEFAULT_PORT),
        ),
    )
}

@Preview(
    name = "Alynt — landscape connected",
    widthDp = 812,
    heightDp = 375,
    showBackground = true,
    backgroundColor = 0xFF07070B,
    locale = "en",
)
@Composable
private fun AlyntLandscapePreview() {
    AlyntPreviewContent(
        MainUiState(
            localIp = "192.168.1.42",
            listenerEnabled = true,
            features = Feature.entries.associateWith { it == Feature.PHONE_MIC || it == Feature.PHONE_CAMERA },
            windowsPermissions = mapOf(
                Feature.SCREEN_VIEW to WindowsPermission(WindowsPermissionState.GRANTED, remembered = true),
                Feature.REMOTE_CONTROL to WindowsPermission(
                    WindowsPermissionState.GRANTED,
                    remembered = true,
                ),
            ),
            session = SessionState.Connected(
                endpoint = Endpoint("192.168.1.20", 51_204),
                sessionId = "preview",
                connectedAtMillis = 0,
            ),
        ),
    )
}

@Preview(
    name = "Alynt — large text",
    widthDp = 375,
    heightDp = 812,
    fontScale = 1.5f,
    showBackground = true,
    backgroundColor = 0xFF07070B,
    locale = "en",
)
@Composable
private fun AlyntLargeTextPreview() {
    AlyntListeningPreview()
}

@Composable
private fun AlyntPreviewContent(state: MainUiState) {
    AlyntTheme {
        AlyntApp(
            state = state,
            onListenerChanged = {},
            onFeatureChanged = { _, _ -> },
            onOpenScreen = {},
            onMicrophoneGainChanged = {},
            onSwitchCamera = {},
            onCameraResolutionChanged = {},
        )
    }
}
