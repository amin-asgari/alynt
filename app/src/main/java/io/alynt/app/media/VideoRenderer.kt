package io.alynt.app.media

import android.media.MediaCodec
import android.media.MediaFormat
import android.util.Log
import android.view.Surface
import io.alynt.app.network.MediaProtocol
import java.nio.ByteBuffer
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.MutableStateFlow

/** Annex B access units, with the coded width/height in the first four bytes. */
class VideoRenderer {
    internal var requestSync: () -> Unit = {}
    private var lastRequest = -1000L
    private fun refresh() {
        val now = android.os.SystemClock.elapsedRealtime()
        if (now - lastRequest < 200) return
        lastRequest = now
        requestSync()
    }
    private val frames = Channel<MediaProtocol.Frame?>(4, BufferOverflow.DROP_OLDEST)
    @Volatile private var surface: Surface? = null
    val activeFacing = MutableStateFlow<CameraFacing?>(null)
    val rotation = MutableStateFlow(0)
    val dimensions = MutableStateFlow<Pair<Int, Int>?>(null)

    fun attach(value: Surface?) {
        if (surface === value) return
        surface = value
        frames.trySend(null)
        if (value != null && dimensions.value != null) requestSync()
    }

    internal fun submit(frame: MediaProtocol.Frame) {
        if (frame.flags and 4 != 0) rotation.value = (frame.flags and 3) * 90
        if (frame.payload.size < 5) return
        val header = ByteBuffer.wrap(frame.payload)
        val width = header.short.toInt()
        val height = header.short.toInt()
        if (width !in 64..4096 || height !in 64..4096) return
        if (dimensions.value != (width to height)) dimensions.value = width to height
        if (surface != null) frames.trySend(frame)
    }

    fun reset() {
        activeFacing.value = null
        dimensions.value = null
        frames.trySend(null)
    }

    init {
        CoroutineScope(Dispatchers.IO + SupervisorJob()).launch {
            var codec: MediaCodec? = null
            var target: Surface? = null
            var size: Pair<Int, Int>? = null
            var previous = 0
            var waiting = true
            val info = MediaCodec.BufferInfo()
            fun release() {
                runCatching { codec?.release() }
                codec = null
                waiting = true
            }
            for (frame in frames) {
                val output = surface
                val current = dimensions.value
                if (frame == null || output == null || current == null || !output.isValid) {
                    release()
                    continue
                }
                try {
                    val key = frame.flags and 8 != 0
                    if (target !== output || current != size) release()
                    if (previous + 1 != frame.sequence) waiting = true
                    previous = frame.sequence
                    if (!key && waiting) {
                        refresh()
                        continue
                    }
                    if (codec == null) {
                        val format = MediaFormat.createVideoFormat("video/avc", current.first, current.second)
                        val decoder = MediaCodec.createDecoderByType("video/avc")
                        codec = decoder
                        if (decoder.codecInfo.getCapabilitiesForType("video/avc").isFeatureSupported("low-latency")) {
                            format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                        }
                        decoder.configure(format, output, null, 0)
                        decoder.start()
                        target = output
                        size = current
                    }
                    val decoder = checkNotNull(codec)
                    val index = decoder.dequeueInputBuffer(4_000)
                    if (index >= 0) {
                        val bytes = frame.payload
                        decoder.getInputBuffer(index)!!.apply { clear(); put(bytes, 4, bytes.size - 4) }
                        decoder.queueInputBuffer(index, 0, bytes.size - 4, frame.timestampMicros, 0)
                        waiting = false
                    } else waiting = true
                    var newest = -1
                    while (true) {
                        val out = decoder.dequeueOutputBuffer(info, if (newest < 0) 3000L else 0L)
                        if (out == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) continue
                        if (out < 0) break
                        if (newest >= 0) decoder.releaseOutputBuffer(newest, false)
                        newest = out
                    }
                    if (newest >= 0) decoder.releaseOutputBuffer(newest, true)
                } catch (e: Exception) {
                    Log.w("AlyntVideo", "Resetting video decoder", e)
                    release()
                }
            }
        }
    }
}
