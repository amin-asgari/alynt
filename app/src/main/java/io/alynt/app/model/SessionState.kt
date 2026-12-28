package io.alynt.app.model

sealed interface SessionState {
    data object Stopped : SessionState
    data class Starting(val port: Int) : SessionState
    data class Listening(val port: Int) : SessionState
    data class Authenticating(val endpoint: Endpoint) : SessionState
    data class Connected(
        val endpoint: Endpoint,
        val sessionId: String,
        val connectedAtMillis: Long,
    ) : SessionState
    data class Error(
        val port: Int,
        val reason: String,
    ) : SessionState
}
