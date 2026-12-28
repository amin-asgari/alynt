package io.alynt.app.model

data class Endpoint(
    val host: String,
    val port: Int,
) {
    val displayName: String = "$host:$port"

    companion object {
        const val DEFAULT_PORT = 45_821

        fun parse(hostInput: String, portInput: String): EndpointParseResult {
            val host = hostInput.trim()
            val octets = host.split('.')
            if (octets.size != 4) return EndpointParseResult.InvalidHost

            val values = octets.map { part ->
                if (part.isEmpty() || (part.length > 1 && part.startsWith('0'))) return EndpointParseResult.InvalidHost
                part.toIntOrNull()?.takeIf { it in 0..255 } ?: return EndpointParseResult.InvalidHost
            }

            val isPrivate = values[0] == 10 ||
                (values[0] == 172 && values[1] in 16..31) ||
                (values[0] == 192 && values[1] == 168) ||
                values[0] == 127 ||
                (values[0] == 169 && values[1] == 254)

            if (!isPrivate) return EndpointParseResult.NotLocalAddress

            val port = portInput.trim().toIntOrNull() ?: return EndpointParseResult.InvalidPort
            if (port !in 1_024..65_535) return EndpointParseResult.InvalidPort

            return EndpointParseResult.Valid(Endpoint(host, port))
        }
    }
}

sealed interface EndpointParseResult {
    data class Valid(val endpoint: Endpoint) : EndpointParseResult
    data object InvalidHost : EndpointParseResult
    data object NotLocalAddress : EndpointParseResult
    data object InvalidPort : EndpointParseResult
}
