package io.alynt.app.media

import android.media.AudioTrack
import android.media.AudioTimestamp
import kotlin.math.abs
import kotlin.math.roundToInt

/** Single reader at the microphone clock. Only PCM accepted by AudioTrack is a reference. */
internal class PlaybackReference {
    private val ring by lazy { ShortArray(65536 * 2) }
    private var end = 0L
    private var cursor = Double.NaN
    private var rate = 48000
    private var channels = 2
    private var lastWrite = 0L
    private var owner: AudioTrack? = null
    private var head = 0L
    private var lastHeadTime = 0L
    private val time = AudioTimestamp()

    @Synchronized fun begin(track: AudioTrack?, hz: Int = 48000, count: Int = 2) {
        owner = track
        rate = hz
        channels = count
        end = 0
        cursor = Double.NaN
        head = 0
        lastHeadTime = 0
        lastWrite = 0
    }

    @Synchronized fun written(track: AudioTrack, pcm: ByteArray, offset: Int, bytes: Int) {
        if (owner !== track) return
        fun sample(i: Int) = (pcm[i].toInt() and 255) or (pcm[i + 1].toInt() shl 8)
        val stride = 2 * channels
        for (i in offset..offset + bytes - stride step stride) {
            val base = (end++ and 65535L).toInt() * 2
            ring[base] = sample(i).toShort()
            ring[base + 1] = if (channels == 1) ring[base] else sample(i + 2).toShort()
        }
        lastWrite = System.nanoTime()
        if (lastWrite - lastHeadTime > 50_000_000L) {
            if (runCatching { track.getTimestamp(time) }.getOrDefault(false) &&
                abs(lastWrite - time.nanoTime) < 100_000_000L) {
                head = time.framePosition
                lastHeadTime = time.nanoTime
            } else {
                head = track.playbackHeadPosition.toLong() and 0xffffffffL
                lastHeadTime = lastWrite
            }
        }
    }

    var reset = false
        private set

    @Synchronized fun read(dst: ShortArray, captureStartNs: Long): Boolean {
        reset = false
        if (end == 0L || System.nanoTime() - lastWrite > 240_000_000L) {
            cursor = Double.NaN
            dst.fill(0)
            return false
        }
        // Keep render slightly ahead of the captured echo. Use both hardware
        // timestamps on the monotonic timebase. Never replay a stale tail.
        val predicted = head + (captureStartNs - lastHeadTime) * (rate / 1e9)
        val desired = minOf(predicted + rate * 0.018, end - rate * 0.010).coerceAtLeast(0.0)
        if (!cursor.isFinite() || (System.nanoTime() - lastWrite < 35_000_000L && abs(cursor - desired) > rate * 0.035)) {
            cursor = desired
            reset = true
        }
        // Do not chase individual timestamp jitters. Most phones use the same
        // sample clock for speaker and microphone.
        val skew = (desired - cursor) / rate
        val correction = if (abs(skew) < 0.002) 0.0 else (skew * .05).coerceIn(-.0002, .0002)
        val speed = (rate / 48000.0) * (1.0 + correction)
        for (i in dst.indices step 2) {
            val k = cursor.toLong()
            val index = (k and 65535L).toInt() * 2
            val next = if (k + 1 < end) (index + 2) and 131071 else index
            for (ch in 0..1) {
                dst[i + ch] = if (k >= end || k < end - 65536) 0 else {
                    val x = ring[index + ch].toInt()
                    val y = ring[next + ch].toInt()
                    (x + (cursor - k) * (y - x)).roundToInt().toShort()
                }
            }
            cursor += speed
        }
        return true
    }
}

internal object EchoEngine {
    val available = runCatching { System.loadLibrary("webrtc_aec3") }.isSuccess
    external fun create(): Long
    external fun destroy(handle: Long)
    external fun process(handle: Long, mic: ByteArray, speaker: ShortArray, reset: Boolean)
}
