package io.alynt.app.ui.theme

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable

private val AlyntDarkColors = darkColorScheme(
    primary = Primary,
    onPrimary = Background,
    primaryContainer = PrimarySoft,
    onPrimaryContainer = OnBackground,
    secondary = Secondary,
    onSecondary = Background,
    secondaryContainer = SecondarySoft,
    onSecondaryContainer = OnBackground,
    background = Background,
    onBackground = OnBackground,
    surface = Surface,
    onSurface = OnBackground,
    surfaceVariant = SurfaceRaised,
    onSurfaceVariant = OnSurfaceMuted,
    outline = Outline,
    error = Error,
    onError = Background,
)

@Composable
fun AlyntTheme(content: @Composable () -> Unit) {
    MaterialTheme(
        colorScheme = AlyntDarkColors,
        typography = AlyntTypography,
        content = content,
    )
}
