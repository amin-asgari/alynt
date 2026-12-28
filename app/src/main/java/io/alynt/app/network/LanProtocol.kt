package io.alynt.app.network

import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.EOFException
import java.io.IOException
import java.nio.charset.StandardCharsets

internal object LanProtocol {
    private const val MAGIC = 0x414C4E54 // ASCII ALNT
    private const val VERSION = 1
    private const val MAX_PAYLOAD_BYTES = 65_536

    enum class Kind(val code: Int) {
        UNKNOWN(0),
        HELLO(1),
        ACCEPT(2),
        REJECT(3),
        PING(4),
        PONG(5),
        FEATURE(6),
        GOODBYE(7),
        PERMISSION(8),
        PERMISSION_REQUEST(9),
        REMOTE_INPUT(10),
        CLIPBOARD_BEGIN(11),
        CLIPBOARD_CHUNK(12),
        CLIPBOARD_END(13),
        ;

        companion object {
            fun fromCode(code: Int): Kind = entries.firstOrNull { it.code == code } ?: UNKNOWN
        }
    }

    data class Frame(
        val kind: Kind,
        val payload: String = "",
    )

    fun write(output: DataOutputStream, frame: Frame) {
        val payload = frame.payload.toByteArray(StandardCharsets.UTF_8)
        require(payload.size <= MAX_PAYLOAD_BYTES) { "Payload is larger than 64 KiB" }

        output.writeInt(MAGIC)
        output.writeByte(VERSION)
        output.writeByte(frame.kind.code)
        output.writeShort(0)
        output.writeInt(payload.size)
        output.write(payload)
        output.flush()
    }

    fun read(input: DataInputStream): Frame {
        val magic = try {
            input.readInt()
        } catch (error: EOFException) {
            throw ProtocolException("Peer closed the connection", error)
        }
        if (magic != MAGIC) throw ProtocolException("Invalid protocol magic")

        val version = input.readUnsignedByte()
        if (version != VERSION) throw ProtocolException("Unsupported protocol version: $version")

        val kind = Kind.fromCode(input.readUnsignedByte())
        input.readUnsignedShort() // Reserved flags.
        val payloadLength = input.readInt()
        if (payloadLength !in 0..MAX_PAYLOAD_BYTES) {
            throw ProtocolException("Invalid payload length: $payloadLength")
        }

        val payload = ByteArray(payloadLength)
        input.readFully(payload)
        return Frame(kind, String(payload, StandardCharsets.UTF_8))
    }
}

internal class ProtocolException(message: String, cause: Throwable? = null) : IOException(message, cause)
