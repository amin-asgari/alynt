package io.alynt.app.network

import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.LinkedHashMap

/** Loss-tolerant media framing for LAN UDP datagrams. Control stays on reliable TCP. */
internal object MediaProtocol {
    private const val MAGIC = 0x414C594D // ASCII ALYM
    private const val VERSION = 2
    private const val HEADER_BYTES = 28
    private const val MAX_FRAGMENT_PAYLOAD_BYTES = 1_200
    const val MAX_DATAGRAM_BYTES = HEADER_BYTES + MAX_FRAGMENT_PAYLOAD_BYTES
    private const val MAX_PAYLOAD_BYTES = 12 * 1024 * 1024

    enum class Kind(val code: Int) {
        UNKNOWN(0),
        HELLO(1),
        ACCEPT(2),
        REJECT(3),
        SCREEN_JPEG(10),
        SPEAKER_CONFIG(20),
        SPEAKER_PCM(21),
        SPEAKER_REPAIR(22),
        MIC_CONFIG(30),
        MIC_PCM(31),
        CAMERA_CONFIG(40),
        CAMERA_JPEG(41),
        CAMERA_AVC(42),
        SCREEN_AVC(11),
        SCREEN_SYNC(12),
        CAMERA_SYNC(43),
        CAMERA_REPAIR(44),
        ;

        companion object {
            fun fromCode(code: Int): Kind = entries.firstOrNull { it.code == code } ?: UNKNOWN
        }
    }

    data class Frame(
        val kind: Kind,
        val sequence: Int = 0,
        val timestampMicros: Long = 0,
        val payload: ByteArray = ByteArray(0),
        val flags: Int = 0,
    )

    data class Fragment(
        val kind: Kind,
        val sequence: Int,
        val timestampMicros: Long,
        val totalPayloadBytes: Int,
        val index: Int,
        val count: Int,
        val flags: Int,
        val payload: ByteArray,
    )

    fun encode(frame: Frame): List<ByteArray> {
        require(frame.payload.size <= MAX_PAYLOAD_BYTES) { "Media payload is larger than 12 MiB" }
        val fragmentCount = maxOf(
            1,
            (frame.payload.size + MAX_FRAGMENT_PAYLOAD_BYTES - 1) / MAX_FRAGMENT_PAYLOAD_BYTES,
        )
        require(fragmentCount <= 0xFFFF) { "Media frame needs too many UDP fragments" }

        return List(fragmentCount) { index ->
            val offset = index * MAX_FRAGMENT_PAYLOAD_BYTES
            val fragmentLength = minOf(MAX_FRAGMENT_PAYLOAD_BYTES, frame.payload.size - offset)
                .coerceAtLeast(0)
            ByteBuffer.allocate(HEADER_BYTES + fragmentLength)
                .order(ByteOrder.BIG_ENDIAN)
                .apply {
                    putInt(MAGIC)
                    put(VERSION.toByte())
                    put(frame.kind.code.toByte())
                    putShort(frame.flags.toShort())
                    putInt(frame.sequence)
                    putLong(frame.timestampMicros)
                    putInt(frame.payload.size)
                    putShort(index.toShort())
                    putShort(fragmentCount.toShort())
                    if (fragmentLength > 0) put(frame.payload, offset, fragmentLength)
                }
                .array()
        }
    }

    fun decode(datagram: ByteArray, length: Int = datagram.size): Fragment {
        if (length !in HEADER_BYTES..MAX_DATAGRAM_BYTES) {
            throw MediaProtocolException("Invalid UDP media datagram length: $length")
        }
        val buffer = ByteBuffer.wrap(datagram, 0, length).order(ByteOrder.BIG_ENDIAN)
        if (buffer.int != MAGIC) throw MediaProtocolException("Invalid media protocol magic")
        val version = buffer.get().toInt() and 0xFF
        if (version != VERSION) throw MediaProtocolException("Unsupported media protocol version: $version")
        val kind = Kind.fromCode(buffer.get().toInt() and 0xFF)
        val flags = buffer.short.toInt() and 65535
        val sequence = buffer.int
        val timestampMicros = buffer.long
        val totalPayloadBytes = buffer.int
        val fragmentIndex = buffer.short.toInt() and 0xFFFF
        val fragmentCount = buffer.short.toInt() and 0xFFFF
        val fragmentPayloadBytes = length - HEADER_BYTES

        if (totalPayloadBytes !in 0..MAX_PAYLOAD_BYTES || fragmentCount <= 0 ||
            fragmentIndex >= fragmentCount || fragmentPayloadBytes > MAX_FRAGMENT_PAYLOAD_BYTES
        ) {
            throw MediaProtocolException("Invalid UDP media fragment metadata")
        }
        val expectedCount = maxOf(
            1,
            (totalPayloadBytes + MAX_FRAGMENT_PAYLOAD_BYTES - 1) / MAX_FRAGMENT_PAYLOAD_BYTES,
        )
        if (fragmentCount != expectedCount || fragmentPayloadBytes != minOf(MAX_FRAGMENT_PAYLOAD_BYTES, totalPayloadBytes - fragmentIndex * MAX_FRAGMENT_PAYLOAD_BYTES)) {
            throw MediaProtocolException("UDP media fragment count does not match payload size")
        }
        val payload = ByteArray(fragmentPayloadBytes)
        buffer.get(payload)
        return Fragment(
            kind = kind,
            sequence = sequence,
            timestampMicros = timestampMicros,
            totalPayloadBytes = totalPayloadBytes,
            index = fragmentIndex,
            count = fragmentCount,
            flags = flags,
            payload = payload,
        )
    }
}

internal class MediaFrameAssembler {
    private data class Key(val kind: MediaProtocol.Kind, val sequence: Int)
    private data class Pending(
        val createdNanos: Long,
        val timestampMicros: Long,
        val totalPayloadBytes: Int,
        val fragments: Array<ByteArray?>,
        var receivedBytes: Int = 0,
        var receivedCount: Int = 0,
    )

    private val pending = LinkedHashMap<Key, Pending>()

    fun accept(fragment: MediaProtocol.Fragment): MediaProtocol.Frame? {
        if (fragment.count == 1) return MediaProtocol.Frame(fragment.kind, fragment.sequence,
            fragment.timestampMicros, fragment.payload, fragment.flags)
        if (fragment.index == 0 || pending.isEmpty()) prune()
        val key = Key(fragment.kind, fragment.sequence)
        val value = pending.getOrPut(key) {
            while (pending.size >= MAX_PENDING_FRAMES) {
                pending.remove(pending.entries.first().key)
            }
            Pending(
                createdNanos = System.nanoTime(),
                timestampMicros = fragment.timestampMicros,
                totalPayloadBytes = fragment.totalPayloadBytes,
                fragments = arrayOfNulls(fragment.count),
            )
        }
        if (value.totalPayloadBytes != fragment.totalPayloadBytes ||
            value.fragments.size != fragment.count
        ) {
            pending.remove(key)
            return null
        }
        if (value.fragments[fragment.index] == null) {
            value.fragments[fragment.index] = fragment.payload
            value.receivedBytes += fragment.payload.size
            value.receivedCount++
        }
        if (value.receivedCount != value.fragments.size ||
            value.receivedBytes != value.totalPayloadBytes
        ) return null

        val payload = ByteArray(value.totalPayloadBytes)
        var offset = 0
        value.fragments.forEach { part ->
            val bytes = part ?: return null
            bytes.copyInto(payload, offset)
            offset += bytes.size
        }
        pending.remove(key)
        return MediaProtocol.Frame(
            kind = fragment.kind,
            sequence = fragment.sequence,
            timestampMicros = value.timestampMicros,
            payload = payload,
            flags = fragment.flags,
        )
    }

    fun reset() = pending.clear()

    private fun prune() {
        val cutoff = System.nanoTime() - FRAME_TIMEOUT_NANOS
        val iterator = pending.entries.iterator()
        while (iterator.hasNext()) {
            if (iterator.next().value.createdNanos < cutoff) iterator.remove()
        }
    }

    companion object {
        private const val MAX_PENDING_FRAMES = 6
        private const val FRAME_TIMEOUT_NANOS = 120_000_000L
    }
}

internal class MediaProtocolException(message: String, cause: Throwable? = null) :
    IOException(message, cause)
