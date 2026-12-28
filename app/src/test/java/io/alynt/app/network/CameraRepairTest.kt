package io.alynt.app.network

import org.junit.Assert.*
import org.junit.Test

class CameraRepairTest {
    @Test fun everySingleErasureIncludingShortTail() {
        val data = ByteArray(19373) { (it * 17 + it / 257).toByte() }
        val frame = MediaProtocol.Frame(MediaProtocol.Kind.CAMERA_AVC, 92, 123, data, 44)
        val parts = MediaProtocol.encode(frame).map { MediaProtocol.decode(it) }
        for (missing in parts.indices) {
            val group = missing / 8
            val f = MediaProtocol.decode(CameraRepair.packet(frame, group))
            assertEquals(MediaProtocol.Kind.CAMERA_REPAIR, f.kind)
            assertEquals(92, f.sequence)
            assertEquals(44, f.flags)
            assertEquals(data.size.toLong(), f.timestampMicros ushr 16)
            assertEquals(group, f.timestampMicros.toInt() and 65535)
            for (part in parts.filter { it.index / 8 == group && it.index != missing }) {
                for (i in part.payload.indices) f.payload[i] = (f.payload[i].toInt() xor part.payload[i].toInt()).toByte()
            }
            assertArrayEquals(parts[missing].payload, f.payload.copyOf(parts[missing].payload.size))
        }
    }
}
