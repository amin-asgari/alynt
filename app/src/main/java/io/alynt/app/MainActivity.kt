package io.alynt.app

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import io.alynt.app.model.Feature
import io.alynt.app.screen.ScreenSessionActivity
import io.alynt.app.ui.AlyntApp
import io.alynt.app.ui.MainViewModel
import io.alynt.app.ui.theme.AlyntTheme

class MainActivity : ComponentActivity() {
    private val viewModel: MainViewModel by viewModels()

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) {
            (application as AlyntApplication).container.clipboardSyncManager
                .publishCurrentClipboard()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
        )

        setContent {
            AlyntTheme {
                val context = LocalContext.current
                val uiState by viewModel.uiState.collectAsStateWithLifecycle()
                var pendingFeature by rememberSaveable { mutableStateOf<Feature?>(null) }
                var deniedFeature by rememberSaveable { mutableStateOf<Feature?>(null) }

                val permissionLauncher = rememberLauncherForActivityResult(
                    contract = ActivityResultContracts.RequestPermission(),
                ) { granted ->
                    pendingFeature?.let { feature ->
                        if (granted) {
                            viewModel.setFeatureEnabled(feature, true)
                        } else {
                            deniedFeature = feature
                        }
                    }
                    pendingFeature = null
                }

                val permissionSettingsLauncher = rememberLauncherForActivityResult(
                    contract = ActivityResultContracts.StartActivityForResult(),
                ) {
                    deniedFeature?.let { feature ->
                        val permission = feature.requiredPermission() ?: return@let
                        if (ContextCompat.checkSelfPermission(context, permission) ==
                            PackageManager.PERMISSION_GRANTED
                        ) {
                            viewModel.setFeatureEnabled(feature, true)
                            deniedFeature = null
                        }
                    }
                }

                val notificationLauncher = rememberLauncherForActivityResult(
                    contract = ActivityResultContracts.RequestPermission(),
                ) { /* A foreground service is allowed even if its notification is hidden. */ }

                AlyntApp(
                    state = uiState,
                    onListenerChanged = { enabled ->
                        viewModel.setListenerEnabled(enabled)
                        if (enabled && Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                            ContextCompat.checkSelfPermission(
                                context,
                                Manifest.permission.POST_NOTIFICATIONS,
                            ) != PackageManager.PERMISSION_GRANTED
                        ) {
                            notificationLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                        }
                    },
                    onFeatureChanged = { feature, enabled ->
                        val permission = feature.requiredPermission()
                        if (enabled && permission != null &&
                            ContextCompat.checkSelfPermission(context, permission) != PackageManager.PERMISSION_GRANTED
                        ) {
                            if (pendingFeature == null) {
                                if (shouldShowRequestPermissionRationale(permission)) {
                                    deniedFeature = feature
                                } else {
                                    deniedFeature = null
                                    pendingFeature = feature
                                    permissionLauncher.launch(permission)
                                }
                            }
                        } else {
                            viewModel.setFeatureEnabled(feature, enabled)
                        }
                    },
                    onOpenScreen = {
                        ScreenSessionActivity.open(context)
                    },
                    onMicrophoneGainChanged = viewModel::setMicrophoneGainDb,
                    onSwitchCamera = viewModel::switchCameraFacing,
                    onCameraResolutionChanged = viewModel::setCameraResolution,
                )

                deniedFeature?.let { feature ->
                    val permission = feature.requiredPermission() ?: return@let
                    val canAskAgain = shouldShowRequestPermissionRationale(permission)
                    AlertDialog(
                        onDismissRequest = { deniedFeature = null },
                        title = {
                            Text(
                                if (feature == Feature.PHONE_MIC) {
                                    "Microphone permission needed"
                                } else {
                                    "Camera permission needed"
                                },
                            )
                        },
                        text = {
                            Text(
                                if (canAskAgain) {
                                    "Alynt needs this permission before it can stream to Windows."
                                } else {
                                    "Android did not grant this permission. Open Alynt’s app settings, select Permissions, and allow access while using the app."
                                },
                            )
                        },
                        confirmButton = {
                            TextButton(
                                onClick = {
                                    if (canAskAgain) {
                                        pendingFeature = feature
                                        deniedFeature = null
                                        permissionLauncher.launch(permission)
                                    } else {
                                        permissionSettingsLauncher.launch(
                                            Intent(
                                                Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                                                Uri.parse("package:$packageName"),
                                            ),
                                        )
                                    }
                                },
                            ) {
                                Text(if (canAskAgain) "Try again" else "Open settings")
                            }
                        },
                        dismissButton = {
                            TextButton(onClick = { deniedFeature = null }) {
                                Text("Not now")
                            }
                        },
                    )
                }
            }
        }
    }
}

private fun Feature.requiredPermission(): String? = when (this) {
    Feature.PHONE_MIC -> Manifest.permission.RECORD_AUDIO
    Feature.PHONE_CAMERA -> Manifest.permission.CAMERA
    else -> null
}
