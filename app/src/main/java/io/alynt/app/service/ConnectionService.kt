package io.alynt.app.service

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.content.pm.PackageManager
import android.os.IBinder
import android.util.Log
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import io.alynt.app.AlyntApplication
import io.alynt.app.MainActivity
import io.alynt.app.R
import io.alynt.app.model.Endpoint
import io.alynt.app.model.Feature
import io.alynt.app.model.SessionState
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch

class ConnectionService : Service() {
    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val controller by lazy { (application as AlyntApplication).container.sessionController }
    private val featureRepository by lazy {
        (application as AlyntApplication).container.featureStateRepository
    }
    private var notificationJob: Job? = null
    private var featureJob: Job? = null
    private var latestState: SessionState = SessionState.Starting(Endpoint.DEFAULT_PORT)
    private var activeForegroundTypes: Int = 0

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
        notificationJob = serviceScope.launch {
            controller.state.collectLatest { state ->
                latestState = state
                updateNotification(state)
            }
        }
        featureJob = serviceScope.launch {
            featureRepository.states.collectLatest { features ->
                updatePhoneCapture(features)
            }
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP_LISTENER) {
            setListenerRequested(false)
            activeForegroundTypes = 0
            controller.stopListening()
            stopForeground(STOP_FOREGROUND_REMOVE)
            stopSelf()
            return START_NOT_STICKY
        }

        val shouldListen = intent?.action == ACTION_START_LISTENER || isListenerRequested(this)
        if (!shouldListen) {
            stopSelf()
            return START_NOT_STICKY
        }

        if (activeForegroundTypes == 0) promoteForeground(BASE_TYPES)
        setListenerRequested(true)
        updatePhoneCapture(featureRepository.states.value)
        controller.startListening(Endpoint.DEFAULT_PORT)
        return START_STICKY
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onDestroy() {
        notificationJob?.cancel()
        featureJob?.cancel()
        controller.stopListening()
        serviceScope.cancel()
        super.onDestroy()
    }

    private fun updateNotification(state: SessionState) {
        if (state is SessionState.Stopped) return
        val manager = getSystemService(NotificationManager::class.java)
        runCatching { manager.notify(NOTIFICATION_ID, buildNotification(state)) }
    }

    private fun updatePhoneCapture(features: Map<Feature, Boolean>) {
        if (activeForegroundTypes == 0) return
        val approved = features.toMutableMap()
        for ((feature, permission, type) in CAPTURE_TYPES) {
            if (features[feature] != true) continue
            val reason = when {
                !hasPermission(permission) ->
                    "Allow ${feature.title.lowercase()} access in Android settings and try again."
                activeForegroundTypes and type == 0 && !tryPromoteCapture(type) ->
                    "Open Alynt on your phone to start ${feature.title.lowercase()} streaming."
                else -> null
            }
            if (reason != null) {
                approved[feature] = false
                featureRepository.rejectPhoneCapture(feature, reason)
            }
        }
        controller.applyPhoneFeatureStates(approved)
        val desiredTypes = CAPTURE_TYPES.fold(BASE_TYPES) { types, (feature, _, type) ->
            if (approved[feature] == true) types or type else types
        }
        if (activeForegroundTypes != desiredTypes) promoteForeground(desiredTypes)
    }

    private fun tryPromoteCapture(type: Int): Boolean = try {
        promoteForeground(activeForegroundTypes or type)
        true
    } catch (error: SecurityException) {
        Log.w(TAG, "Android rejected the capture foreground service type", error)
        false
    }

    private fun promoteForeground(types: Int) {
        ServiceCompat.startForeground(this, NOTIFICATION_ID, buildNotification(latestState), types)
        activeForegroundTypes = types
    }

    private fun hasPermission(permission: String): Boolean =
        ContextCompat.checkSelfPermission(this, permission) == PackageManager.PERMISSION_GRANTED

    private fun buildNotification(state: SessionState): Notification {
        val contentText = when (state) {
            SessionState.Stopped -> getString(R.string.notification_stopped)
            is SessionState.Starting -> getString(R.string.notification_starting)
            is SessionState.Listening -> getString(R.string.notification_waiting)
            is SessionState.Authenticating -> getString(
                R.string.notification_authenticating,
                state.endpoint.host,
            )
            is SessionState.Connected -> getString(
                R.string.notification_connected,
                state.endpoint.host,
            )
            is SessionState.Error -> getString(R.string.notification_error)
        }

        val openIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(getString(R.string.notification_title))
            .setContentText(contentText)
            .setContentIntent(openIntent)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
            .build()
    }

    private fun createNotificationChannel() {
        val channel = NotificationChannel(
            CHANNEL_ID,
            getString(R.string.notification_channel_name),
            NotificationManager.IMPORTANCE_LOW,
        ).apply {
            description = getString(R.string.notification_channel_description)
            setShowBadge(false)
        }
        getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
    }

    private fun setListenerRequested(enabled: Boolean) {
        getSharedPreferences(PREFERENCES, MODE_PRIVATE).edit()
            .putBoolean(KEY_LISTENER_REQUESTED, enabled)
            .apply()
    }

    companion object {
        private const val CHANNEL_ID = "alynt_connection"
        private const val NOTIFICATION_ID = 7_201
        private const val ACTION_START_LISTENER = "io.alynt.app.action.START_LISTENER"
        private const val ACTION_STOP_LISTENER = "io.alynt.app.action.STOP_LISTENER"
        private const val PREFERENCES = "alynt_connection_service"
        private const val KEY_LISTENER_REQUESTED = "listener_requested"
        private const val TAG = "AlyntConnection"
        private const val BASE_TYPES = ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE or
            ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
        private val CAPTURE_TYPES = listOf(
            Triple(Feature.PHONE_MIC, Manifest.permission.RECORD_AUDIO, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE),
            Triple(Feature.PHONE_CAMERA, Manifest.permission.CAMERA, ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA),
        )

        fun startListener(context: Context) {
            val intent = Intent(context, ConnectionService::class.java)
                .setAction(ACTION_START_LISTENER)
            ContextCompat.startForegroundService(context, intent)
        }

        fun stopListener(context: Context) {
            context.startService(
                Intent(context, ConnectionService::class.java).setAction(ACTION_STOP_LISTENER),
            )
        }

        fun isListenerRequested(context: Context): Boolean = context
            .getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)
            .getBoolean(KEY_LISTENER_REQUESTED, false)
    }
}
