package io.alynt.app

import android.app.Application
import io.alynt.app.clipboard.ClipboardSyncManager
import io.alynt.app.media.MediaSettingsRepository
import io.alynt.app.network.LanSessionController

class AlyntApplication : Application() {
    lateinit var container: AppContainer
        private set

    override fun onCreate() {
        super.onCreate()
        val mediaSettingsRepository = MediaSettingsRepository(this)
        val sessionController = LanSessionController(this, mediaSettingsRepository)
        val featureStateRepository = FeatureStateRepository(sessionController)
        container = AppContainer(
            sessionController = sessionController,
            featureStateRepository = featureStateRepository,
            mediaSettingsRepository = mediaSettingsRepository,
            clipboardSyncManager = ClipboardSyncManager(
                context = this,
                controller = sessionController,
                featureStateRepository = featureStateRepository,
            ),
        )
    }
}

data class AppContainer(
    val sessionController: LanSessionController,
    val featureStateRepository: FeatureStateRepository,
    val mediaSettingsRepository: MediaSettingsRepository,
    val clipboardSyncManager: ClipboardSyncManager,
)
