package io.alynt.app.media

import org.junit.Assert.assertEquals
import org.junit.Test

class EchoRouteTest {
    @Test fun autoUsesStereoOnlyForPcPlayback() {
        val mode = MicrophoneProcessingMode.VOICE_FOCUS
        assertEquals(EchoRoute.PC, echoRoute(mode, true, true))
        assertEquals(EchoRoute.PHONE, echoRoute(mode, false, true))
        assertEquals(EchoRoute.PHONE, echoRoute(mode, true, false))
    }

    @Test fun explicitChoiceSurvivesSpeakerChange() {
        for (playing in listOf(true, false)) {
            assertEquals(EchoRoute.PHONE, echoRoute(MicrophoneProcessingMode.DEVICE, playing, true))
            assertEquals(EchoRoute.RAW, echoRoute(MicrophoneProcessingMode.NATURAL, playing, true))
        }
    }
}
