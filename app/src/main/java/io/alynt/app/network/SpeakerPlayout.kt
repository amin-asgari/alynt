package io.alynt.app.network

/** Fixed whole-frame packets. The audio device clocks the reader, independent of UDP bursts. */
internal class SpeakerPlayout(val hz: Int, val channels: Int, val frames: Int, bufferFrames: Int = 0) {
    val bytes = frames * channels * 2
    private val slots = arrayOfNulls<MediaProtocol.Frame>(64)
    // Leave a reorder window even after the first AudioTrack writes fill its FIFO.
    private val lead = ((bufferFrames + hz / 65) / frames).coerceIn(2, 16)
    private val parity = arrayOfNulls<MediaProtocol.Frame>(32)
    private var previous: MediaProtocol.Frame? = null
    var repaired = 0L
        private set
    private val fade = (hz / 500).coerceIn(1, frames)
    private val tail = IntArray(channels)
    private var expected = 0
    private var newest = 0
    private var started = false
    private var playing = false
    private var blend = true
    private var misses = 0
    var lost = 0L
        private set
    var late = 0L
        private set
    var skips = 0L
        private set

    @Synchronized fun offer(frame: MediaProtocol.Frame) {
        if (frame.payload.size != bytes) return
        val id = frame.sequence
        if (!started) {
            started = true
            expected = id
            newest = id
        }
        if (id - expected < 0) {
            if (!playing && newest - id in 1..lead) expected = id
            else { late++; return }
        }
        if (id - newest > 0) newest = id
        if (slots[id and 63]?.sequence != id) slots[id and 63] = frame
    }

    @Synchronized fun offerRepair(frame: MediaProtocol.Frame) {
        if (frame.payload.size != bytes || (frame.sequence and 1) != 0) return
        parity[(frame.sequence ushr 1) and 31] = frame
    }

    private fun recover(id: Int): MediaProtocol.Frame? {
        val end = id + (id and 1)
        val repair = parity[(end ushr 1) and 31]?.takeIf { it.sequence == end } ?: return null
        val partner = (if (end == id) previous else slots[end and 63])
            ?.takeIf { it.sequence == end - (if (id == end) 1 else 0) } ?: return null
        val pcm = ByteArray(bytes) { (repair.payload[it].toInt() xor partner.payload[it].toInt()).toByte() }
        repaired++
        return MediaProtocol.Frame(MediaProtocol.Kind.SPEAKER_PCM, id, payload = pcm)
    }

    @Synchronized fun waitingForPacket() = playing && newest - expected < 0

    @Synchronized fun pull(dst: ByteArray): Boolean {
        require(dst.size == bytes)
        val ahead = newest - expected
        if (!started || (!playing && ahead < lead)) return false
        playing = true
        if (ahead > lead * 3 + 2) {
            skips += ahead - lead
            expected = newest - lead
            blend = true
        }
        val slot = expected and 63
        val next = slots[slot]?.takeIf { it.sequence == expected } ?: recover(expected)
        previous = next
        expected++
        if (next != null) {
            next.payload.copyInto(dst)
            slots[slot] = null
            misses = 0
        } else {
            dst.fill(0)
            lost++
            misses++
        }
        for (ch in 0 until channels) {
            if (blend || next == null) {
                for (i in 0 until fade) {
                    val pos = 2 * (i * channels + ch)
                    val value = (tail[ch] * (fade-1-i) + sample(dst,pos) * (i+1)) / fade
                    dst[pos] = value.toByte()
                    dst[pos+1] = (value shr 8).toByte()
                }
            }
            tail[ch] = sample(dst, bytes - 2 * (channels - ch))
        }
        blend = next == null
        if (misses >= 2 && ahead < 0) {
            slots.fill(null)
            parity.fill(null)
            previous = null
            playing = false
            started = false
            misses = 0
        }
        return true
    }

    private fun sample(p: ByteArray, i: Int) = (p[i].toInt() and 255) or (p[i+1].toInt() shl 8)
}
