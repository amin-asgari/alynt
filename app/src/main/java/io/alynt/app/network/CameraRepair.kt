package io.alynt.app.network

/** A full-size fragment holds XOR parity. Sequence identifies the IDR and
 * timestamp carries the total payload size and group index. */
internal object CameraRepair {
    fun packet(frame: MediaProtocol.Frame, group: Int): ByteArray {
        val parity = ByteArray(1200)
        val begin = group * 9600
        val end = minOf(frame.payload.size, begin + 9600)
        for (i in begin until end) {
            val p = (i - begin) % 1200
            parity[p] = (parity[p].toInt() xor frame.payload[i].toInt()).toByte()
        }
        val metadata = (frame.payload.size.toLong() shl 16) or group.toLong()
        return MediaProtocol.encode(MediaProtocol.Frame(MediaProtocol.Kind.CAMERA_REPAIR,
            frame.sequence, metadata, parity, frame.flags)).single()
    }
}
