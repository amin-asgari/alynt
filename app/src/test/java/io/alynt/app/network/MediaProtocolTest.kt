package io.alynt.app.network

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Test

class MediaProtocolTest {
    @Test
    fun `binary media frame round trips without UTF-8 conversion`() {
        val payload = ByteArray(128 * 1024) { index -> (index * 31).toByte() }
        val expected = MediaProtocol.Frame(
            kind = MediaProtocol.Kind.SCREEN_JPEG,
            sequence = 42,
            timestampMicros = 987_654_321,
            payload = payload,
        )
        val assembler = MediaFrameAssembler()
        var decoded: MediaProtocol.Frame? = null
        MediaProtocol.encode(expected).reversed().forEach { datagram ->
            assembler.accept(MediaProtocol.decode(datagram))?.let { decoded = it }
        }

        val result = requireNotNull(decoded)
        assertEquals(MediaProtocol.Kind.SCREEN_JPEG, result.kind)
        assertEquals(42, result.sequence)
        assertEquals(987_654_321, result.timestampMicros)
        assertArrayEquals(payload, result.payload)
    }

    @Test
    fun `future media kind is consumed as unknown`() {
        val datagram = MediaProtocol.encode(
            MediaProtocol.Frame(
                kind = MediaProtocol.Kind.HELLO,
                sequence = 7,
                timestampMicros = 11,
                payload = byteArrayOf(1, 2, 3),
            ),
        ).single().also { it[5] = 99.toByte() }

        val fragment = MediaProtocol.decode(datagram)
        val decoded = requireNotNull(MediaFrameAssembler().accept(fragment))
        assertEquals(MediaProtocol.Kind.UNKNOWN, decoded.kind)
        assertArrayEquals(byteArrayOf(1, 2, 3), decoded.payload)
    }

    @Test
    fun avcSyncFlagSurvivesReorderingAndLoss() {
        val assembler = MediaFrameAssembler()
        val key = MediaProtocol.Frame(MediaProtocol.Kind.SCREEN_AVC, 51, 22L, ByteArray(12345), 8)
        val missing = MediaProtocol.encode(key.copy(sequence = 50))
        assembler.accept(MediaProtocol.decode(missing.first()))
        val actual = MediaProtocol.encode(key).reversed().mapNotNull { assembler.accept(MediaProtocol.decode(it)) }.single()
        assertEquals(8, actual.flags)
        assertEquals(51, actual.sequence)
        assertArrayEquals(key.payload, actual.payload)
    }

    @Test
    fun quietPcmRoundTripsUnchanged() {
        val samples = ByteArray(960) { if (it % 2 == 0) 3 else 0 }
        val packet = MediaProtocol.encode(MediaProtocol.Frame(MediaProtocol.Kind.MIC_PCM, 1, 0, samples)).single()
        assertArrayEquals(samples, MediaFrameAssembler().accept(MediaProtocol.decode(packet))!!.payload)
    }

    @Test(expected = MediaProtocolException::class)
    fun truncatedFragmentRejected() {
        val packet = MediaProtocol.encode(MediaProtocol.Frame(MediaProtocol.Kind.CAMERA_AVC, payload = ByteArray(2000))).first()
        MediaProtocol.decode(packet, packet.size - 1)
    }
}
