package io.alynt.app.model

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class EndpointTest {
    @Test
    fun `accepts private IPv4 and valid port`() {
        val result = Endpoint.parse("192.168.1.24", "45821")

        assertEquals(
            EndpointParseResult.Valid(Endpoint("192.168.1.24", 45_821)),
            result,
        )
    }

    @Test
    fun `rejects public IPv4`() {
        assertTrue(Endpoint.parse("8.8.8.8", "45821") is EndpointParseResult.NotLocalAddress)
    }

    @Test
    fun `rejects malformed IPv4`() {
        assertTrue(Endpoint.parse("192.168.1", "45821") is EndpointParseResult.InvalidHost)
        assertTrue(Endpoint.parse("192.168.001.1", "45821") is EndpointParseResult.InvalidHost)
        assertTrue(Endpoint.parse("192.168.1.300", "45821") is EndpointParseResult.InvalidHost)
    }

    @Test
    fun `rejects reserved low port`() {
        assertTrue(Endpoint.parse("10.0.0.2", "80") is EndpointParseResult.InvalidPort)
    }
}
