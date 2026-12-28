package io.alynt.app.network

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class LanProtocolTest {
    @Test
    fun `frame round trips utf8 payload`() {
        val bytes = ByteArrayOutputStream()
        val expected = LanProtocol.Frame(LanProtocol.Kind.HELLO, "name=Unicode Unicode")

        LanProtocol.write(DataOutputStream(bytes), expected)
        val actual = LanProtocol.read(DataInputStream(ByteArrayInputStream(bytes.toByteArray())))

        assertEquals(expected, actual)
    }

    @Test
    fun `rejects invalid magic`() {
        val bytes = ByteArrayOutputStream().also { stream ->
            DataOutputStream(stream).apply {
                writeInt(0x12345678)
                writeByte(1)
                writeByte(1)
                writeShort(0)
                writeInt(0)
            }
        }

        assertThrows(ProtocolException::class.java) {
            LanProtocol.read(DataInputStream(ByteArrayInputStream(bytes.toByteArray())))
        }
    }

    @Test
    fun `unknown future message kind is ignored safely`() {
        val bytes = ByteArrayOutputStream().also { stream ->
            DataOutputStream(stream).apply {
                writeInt(0x414C4E54)
                writeByte(1)
                writeByte(99)
                writeShort(0)
                writeInt(4)
                write("test".toByteArray())
            }
        }

        val frame = LanProtocol.read(DataInputStream(ByteArrayInputStream(bytes.toByteArray())))
        assertEquals(LanProtocol.Kind.UNKNOWN, frame.kind)
        assertEquals("test", frame.payload)
    }

    @Test
    fun `chunked clipboard preserves large unicode text`() {
        val expected = "Alynt • Unicode • 🚀\n".repeat(12_000)
        val assembler = ClipboardTransferAssembler()
        var actual: String? = null

        ClipboardTransfer.frames(expected).forEach { frame ->
            assembler.accept(frame)?.let { value -> actual = value }
        }

        assertEquals(expected, actual)
    }
}
