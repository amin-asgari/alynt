package io.alynt.app.clipboard

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import io.alynt.app.FeatureStateRepository
import io.alynt.app.model.Feature
import io.alynt.app.model.SessionState
import io.alynt.app.network.ClipboardTransfer
import io.alynt.app.network.LanSessionController
import java.nio.charset.StandardCharsets
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class ClipboardSyncManager(
    context: Context,
    private val controller: LanSessionController,
    featureStateRepository: FeatureStateRepository,
) : ClipboardManager.OnPrimaryClipChangedListener {
    private val clipboard = context.getSystemService(ClipboardManager::class.java)
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    @Volatile private var active = false
    private var ignoredRemoteHash: String? = null
    private var lastPublishedHash: String? = null

    init {
        clipboard.addPrimaryClipChangedListener(this)

        scope.launch {
            combine(featureStateRepository.states, controller.state) { features, session ->
                features[Feature.CLIPBOARD_SYNC] == true && session is SessionState.Connected
            }
                .distinctUntilChanged()
                .collect { enabled ->
                    active = enabled
                    ignoredRemoteHash = null
                    lastPublishedHash = null
                    if (enabled) publishCurrentIfAvailable()
                }
        }

        scope.launch {
            controller.remoteClipboardTexts.collect { text ->
                if (active) applyRemoteText(text)
            }
        }
    }

    override fun onPrimaryClipChanged() {
        publishCurrentClipboard()
    }

    /**
     * Android 10+ only lets the focused app (or the default IME) read clipboard data.
     * MainActivity calls this again when Alynt regains focus so a copy made in another
     * app is delivered as soon as Android permits Alynt to read it.
     */
    fun publishCurrentClipboard() {
        scope.launch { publishCurrentIfAvailable() }
    }

    private fun publishCurrentIfAvailable() {
        if (!active) return
        val text = readPrimaryText() ?: return
        val hash = hash(text)
        if (hash == ignoredRemoteHash) {
            ignoredRemoteHash = null
            lastPublishedHash = hash
            return
        }
        if (hash == lastPublishedHash) return
        lastPublishedHash = hash
        controller.sendClipboardText(text)
    }

    private fun readPrimaryText(): String? = runCatching {
        val clip = clipboard.primaryClip ?: return@runCatching null
        if (clip.itemCount == 0) return@runCatching null
        clip.getItemAt(0).text?.toString()
    }.getOrNull()

    private suspend fun applyRemoteText(text: String) = withContext(Dispatchers.Main.immediate) {
        ignoredRemoteHash = hash(text)
        runCatching {
            clipboard.setPrimaryClip(ClipData.newPlainText("Alynt", text))
        }.onFailure {
            ignoredRemoteHash = null
        }
    }

    private fun hash(text: String): String =
        ClipboardTransfer.sha256(text.toByteArray(StandardCharsets.UTF_8))
}
