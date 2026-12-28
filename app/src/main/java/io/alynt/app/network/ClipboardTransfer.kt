package io.alynt.app.network

import java.io.ByteArrayOutputStream
import java.nio.charset.CodingErrorAction
import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import java.util.Base64
import java.util.UUID

internal object ClipboardTransfer {
    private const val CHUNK_BYTES = 32 * 1024

    fun frames(text: String): Sequence<LanProtocol.Frame> = sequence {
        val bytes = text.toByteArray(StandardCharsets.UTF_8)
        val transferId = UUID.randomUUID().toString().replace("-", "")
        val hash = sha256(bytes)

        yield(
            LanProtocol.Frame(
                LanProtocol.Kind.CLIPBOARD_BEGIN,
                "id=$transferId;bytes=${bytes.size};sha256=$hash",
            ),
        )

        var index = 0
        var offset = 0
        while (offset < bytes.size) {
            val count = minOf(CHUNK_BYTES, bytes.size - offset)
            val encoded = Base64.getEncoder().encodeToString(bytes.copyOfRange(offset, offset + count))
            yield(
                LanProtocol.Frame(
                    LanProtocol.Kind.CLIPBOARD_CHUNK,
                    "id=$transferId;index=$index;data=$encoded",
                ),
            )
            index++
            offset += count
        }

        yield(LanProtocol.Frame(LanProtocol.Kind.CLIPBOARD_END, "id=$transferId;chunks=$index"))
    }

    fun sha256(bytes: ByteArray): String = MessageDigest.getInstance("SHA-256")
        .digest(bytes)
        .joinToString("") { byte -> "%02x".format(byte) }
}

internal class ClipboardTransferAssembler {
    private var transferId: String? = null
    private var expectedHash: String? = null
    private var expectedBytes = 0L
    private var nextChunk = 0
    private var buffer: ByteArrayOutputStream? = null

    @Synchronized
    fun accept(frame: LanProtocol.Frame): String? = when (frame.kind) {
        LanProtocol.Kind.CLIPBOARD_BEGIN -> begin(frame.payload)
        LanProtocol.Kind.CLIPBOARD_CHUNK -> append(frame.payload)
        LanProtocol.Kind.CLIPBOARD_END -> complete(frame.payload)
        else -> null
    }

    @Synchronized
    fun reset() {
        resetInternal()
    }

    private fun begin(payload: String): String? {
        val fields = parseFields(payload)
        val id = fields["id"]
        val bytes = fields["bytes"]?.toLongOrNull()
        val hash = fields["sha256"]
        if (id?.length != 32 || bytes == null || bytes < 0 ||
            hash?.matches(Regex("[0-9a-fA-F]{64}")) != true
        ) {
            resetInternal()
            return null
        }

        resetInternal()
        transferId = id
        expectedBytes = bytes
        expectedHash = hash.lowercase()
        buffer = ByteArrayOutputStream()
        return null
    }

    private fun append(payload: String): String? {
        val output = buffer ?: return null
        val fields = parseFields(payload)
        if (fields["id"] != transferId || fields["index"]?.toIntOrNull() != nextChunk) {
            resetInternal()
            return null
        }

        val bytes = runCatching { Base64.getDecoder().decode(fields["data"]) }.getOrNull()
        if (bytes == null || output.size().toLong() + bytes.size > expectedBytes) {
            resetInternal()
            return null
        }
        output.write(bytes)
        nextChunk++
        return null
    }

    private fun complete(payload: String): String? {
        val output = buffer ?: return null
        val fields = parseFields(payload)
        if (fields["id"] != transferId || fields["chunks"]?.toIntOrNull() != nextChunk ||
            output.size().toLong() != expectedBytes
        ) {
            resetInternal()
            return null
        }

        val bytes = output.toByteArray()
        if (ClipboardTransfer.sha256(bytes) != expectedHash) {
            resetInternal()
            return null
        }

        val text = runCatching {
            StandardCharsets.UTF_8.newDecoder()
                .onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT)
                .decode(java.nio.ByteBuffer.wrap(bytes))
                .toString()
        }.getOrNull()
        resetInternal()
        return text
    }

    private fun resetInternal() {
        buffer?.close()
        buffer = null
        transferId = null
        expectedHash = null
        expectedBytes = 0
        nextChunk = 0
    }

    private fun parseFields(payload: String): Map<String, String> = payload
        .split(';')
        .mapNotNull { field ->
            val separator = field.indexOf('=')
            if (separator <= 0) null else field.substring(0, separator) to field.substring(separator + 1)
        }
        .toMap()
}
