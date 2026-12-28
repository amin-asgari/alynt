package io.alynt.app.network

import org.junit.Assert.*
import org.junit.Test

class SpeakerPlayoutTest {
    private val q = SpeakerPlayout(48000, 2, 240)
    private val dst = ByteArray(q.bytes)
    private fun send(id: Int) {
        val p = ByteArray(q.bytes)
        for (i in p.indices step 4) {
            p[i + 1] = id.toByte()
            p[i + 3] = (-id).toByte()
        }
        q.offer(MediaProtocol.Frame(MediaProtocol.Kind.SPEAKER_PCM, id, payload = p))
    }
    private fun read(id: Int) {
        assertTrue(q.pull(dst))
        assertEquals(id.toByte(), dst[dst.size-3])
        assertEquals((-id).toByte(), dst.last())
    }
    @Test fun reorderAndDuplicate() {
        send(2); send(1); send(3)
        assertFalse(q.pull(dst))
        send(4); send(3)
        read(1); read(2); read(3); read(4)
        send(4); assertEquals(1L,q.late)
    }
    @Test fun lossAndRestart() {
        send(10); send(12); send(13)
        read(10); read(0)
        assertTrue(dst[1] > 0 && dst[3] < 0)
        read(12); read(13)
        assertTrue(q.waitingForPacket())
        read(0); read(0)
        assertFalse(q.pull(dst))
        for (i in 99..102) send(i)
        read(99)
    }
    @Test fun wrapAndBurst() {
        for(i in 0..3) send(Int.MAX_VALUE-1+i)
        read(Int.MAX_VALUE-1); read(Int.MAX_VALUE); read(Int.MIN_VALUE)
        for (i in 1..25) send(Int.MIN_VALUE+i)
        read(Int.MIN_VALUE+22)
        assertTrue(q.skips>0)
    }
    @Test fun eitherPacketCanBeRecovered() {
        for (missing in 3..4) {
            val stream = SpeakerPlayout(48000, 2, 240)
            for (id in 1..6) if (id != missing) stream.offer(
                MediaProtocol.Frame(MediaProtocol.Kind.SPEAKER_PCM, id, payload = ByteArray(stream.bytes) { id.toByte() }))
            stream.offerRepair(MediaProtocol.Frame(MediaProtocol.Kind.SPEAKER_REPAIR, 4,
                payload = ByteArray(stream.bytes) { (3 xor 4).toByte() }))
            for (id in 1..6) {
                assertTrue(stream.pull(dst))
                assertEquals(id.toByte(), dst.last())
            }
            assertEquals(1L, stream.repaired)
            assertEquals(0L, stream.lost)
        }
    }
}
