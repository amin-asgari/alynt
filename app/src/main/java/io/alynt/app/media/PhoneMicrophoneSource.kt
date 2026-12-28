package io.alynt.app.media

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.media.audiofx.AcousticEchoCanceler
import android.media.audiofx.AutomaticGainControl
import android.media.audiofx.NoiseSuppressor
import android.os.Process
import android.os.SystemClock
import android.util.Log
import androidx.core.content.ContextCompat
import io.alynt.app.network.MediaProtocol
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.atomic.AtomicInteger
import kotlin.math.abs
import kotlin.math.pow
import kotlin.math.sign
import kotlin.math.tanh
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

internal enum class EchoRoute { RAW, PC, PHONE }

internal fun echoRoute(mode: MicrophoneProcessingMode, playback: Boolean, software: Boolean) = when (mode) {
    MicrophoneProcessingMode.NATURAL -> EchoRoute.RAW
    MicrophoneProcessingMode.DEVICE -> EchoRoute.PHONE
    MicrophoneProcessingMode.VOICE_FOCUS -> if (playback && software) EchoRoute.PC else EchoRoute.PHONE
}

internal class PhoneMicrophoneSource(
    private val context: Context,
    private val scope: CoroutineScope,
    private val publishFrame: (MediaProtocol.Frame) -> Unit,
    private val playback: PlaybackReference,
    private val settingsEchoAvailable: (Boolean) -> Unit,
    private val onCaptureError: (String) -> Unit,
) {
    private val gate = Any()
    private val sequence = AtomicInteger()
    @Volatile private var captureJob: Job? = null
    private var recorder: AudioRecord? = null
    @Volatile private var requested = false
    @Volatile private var mediaConnected = false
    @Volatile private var gainDb = 0f
    @Volatile private var processingMode = MicrophoneProcessingMode.NATURAL
    @Volatile private var denoiseEnabled = false
    @Volatile private var echoCancellationEnabled = false
    fun setRequested(value: Boolean) {
        requested = value
        sync()
    }

    fun setMediaConnected(value: Boolean) {
        mediaConnected = value
        sync()
    }

    fun setGainDb(value: Float) {
        if (gainDb == value) return
        gainDb = value.coerceIn(MediaSettingsRepository.MIN_GAIN_DB, MediaSettingsRepository.MAX_GAIN_DB)
        if (captureJob?.isActive == true) publishConfiguration()
    }

    @Volatile private var pcPlayback = false
    fun setProcessingMode(value: MicrophoneProcessingMode) {
        if (processingMode == value) return
        processingMode = value
        refreshRoute()
    }

    fun setPcPlayback(value: Boolean) {
        if (pcPlayback == value) return
        pcPlayback = value
        refreshRoute()
    }

    private fun route() = if (processingMode == MicrophoneProcessingMode.NATURAL) EchoRoute.RAW
        else echoRoute(processingMode, pcPlayback, EchoEngine.available)
    private var runningRoute: EchoRoute? = null
    private fun refreshRoute() = synchronized(gate) {
        if (captureJob != null && runningRoute != route()) {
            captureJob?.cancel()
            runCatching { recorder?.stop() }
        }
    }

    fun stop() {
        requested = false
        mediaConnected = false
        sync()
    }

    private fun sync() {
        synchronized(gate) {
            val shouldRun = scope.isActive && requested && mediaConnected && hasPermission()
            if (shouldRun && captureJob == null) {
                val selected = route()
                runningRoute = selected
                val job = scope.launch(Dispatchers.IO, start = CoroutineStart.LAZY) {
                    try {
                        captureLoop(selected)
                    } catch (cancelled: CancellationException) {
                        throw cancelled
                    } catch (error: Exception) {
                        Log.e(TAG, "Microphone capture stopped", error)
                        if (currentCoroutineContext().isActive && requested && mediaConnected) {
                            onCaptureError("Could not start or read the phone microphone. Check microphone access and try again.")
                        }
                    }
                }
                captureJob = job
                job.invokeOnCompletion { cause ->
                    synchronized(gate) {
                        if (captureJob === job) captureJob = null
                    }
                    if (cause is CancellationException) sync()
                }
                job.start()
            } else if (!shouldRun && captureJob != null) {
                captureJob?.cancel()
                runCatching { recorder?.stop() }
            }
        }
    }

    private suspend fun captureLoop(selected: EchoRoute) {
        val tid = Process.myTid()
        val previous = Process.getThreadPriority(tid)
        try {
            runCatching { Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO) }
            try {
                recordFrames(selected)
            } catch (failure: Exception) {
                currentCoroutineContext().ensureActive()
                if (selected == EchoRoute.RAW) throw failure
                Log.w(TAG, "Requested echo path unavailable, trying normal microphone", failure)
                recordFrames(EchoRoute.RAW)
            }
        } finally {
            runCatching { Process.setThreadPriority(tid, previous) }
        }
    }

    private suspend fun recordFrames(selected: EchoRoute) {
        val minimumBuffer = AudioRecord.getMinBufferSize(
            SAMPLE_RATE,
            AudioFormat.CHANNEL_IN_MONO,
            AudioFormat.ENCODING_PCM_16BIT,
        )
        check(minimumBuffer > 0) { "Android rejected the requested microphone format" }

        // Android can reference device playback in its voice communication path.
        // Never stack platform AEC and WebRTC or change the global audio route.
        val deviceProcessing = selected == EchoRoute.PHONE
        val audioRecord = AudioRecord.Builder()
            .setAudioSource(if (deviceProcessing) MediaRecorder.AudioSource.VOICE_COMMUNICATION
                else MediaRecorder.AudioSource.MIC)
            .setAudioFormat(
                AudioFormat.Builder()
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .setSampleRate(SAMPLE_RATE)
                    .setChannelMask(AudioFormat.CHANNEL_IN_MONO)
                    .build(),
            )
            .setBufferSizeInBytes(maxOf(minimumBuffer * 2, FRAME_BYTES * 4))
            .build()

        if (audioRecord.state != AudioRecord.STATE_INITIALIZED) {
            audioRecord.release()
            error("Unable to initialize the phone microphone")
        }

        synchronized(gate) { recorder = audioRecord }
        val echoCanceler = if (
            AcousticEchoCanceler.isAvailable()
        ) {
            runCatching { AcousticEchoCanceler.create(audioRecord.audioSessionId) }
                .getOrNull()
                ?.also { effect -> runCatching { effect.enabled = deviceProcessing } }
        } else {
            null
        }
        val automaticGainControl = if (AutomaticGainControl.isAvailable()) {
            runCatching { AutomaticGainControl.create(audioRecord.audioSessionId) }
                .getOrNull()
                ?.also { effect -> runCatching { effect.enabled = false } }
        } else {
            null
        }
        echoCancellationEnabled = runCatching { echoCanceler?.enabled == true }.getOrDefault(false)
        val noise = runCatching { NoiseSuppressor.create(audioRecord.audioSessionId) }.getOrNull()
        runCatching { noise?.enabled = deviceProcessing }
        val engine = if (selected == EchoRoute.PC && EchoEngine.available) runCatching { EchoEngine.create() }.getOrDefault(0L) else 0L
        val reference = ShortArray(SAMPLES_PER_FRAME * 2)
        val stamp = android.media.AudioTimestamp()
        var consumed = 0L
        var inferredStart = 0L
        val platformAec = echoCancellationEnabled
        val denoise = runCatching { noise?.enabled == true }.getOrDefault(false)
        denoiseEnabled = denoise
        if (selected != EchoRoute.RAW) settingsEchoAvailable(EchoEngine.available || echoCanceler != null || noise != null)
        try {
            val captureContext = currentCoroutineContext()
            synchronized(gate) {
                captureContext.ensureActive()
                audioRecord.startRecording()
            }
            check(audioRecord.recordingState == AudioRecord.RECORDSTATE_RECORDING) { "Microphone did not enter recording state" }
            publishConfiguration()
            var lastConfigurationAt = SystemClock.elapsedRealtime()
            val buffer = ByteArray(FRAME_BYTES)
            var first = true
            var software = false
            var filled = 0
            var previous = 0
            var ramp = true
            while (currentCoroutineContext().isActive && requested && mediaConnected) {
                val count = audioRecord.read(buffer, filled, buffer.size - filled, AudioRecord.READ_BLOCKING)
                if (!currentCoroutineContext().isActive || !requested || !mediaConnected) break
                check(count >= 0) { "AudioRecord read failed with status $count" }
                filled += count
                if (filled < buffer.size) continue
                filled = 0
                val now = SystemClock.elapsedRealtime()
                val clock = System.nanoTime()
                if (engine != 0L && (inferredStart == 0L || consumed % 4800L == 0L)) {
                    if (runCatching { audioRecord.getTimestamp(stamp, android.media.AudioTimestamp.TIMEBASE_MONOTONIC) }
                            .getOrDefault(-1) == AudioRecord.SUCCESS && stamp.framePosition > 0) {
                        inferredStart = stamp.nanoTime - (stamp.framePosition * 1_000_000_000.0 / SAMPLE_RATE).toLong()
                    }
                }
                val frameStart = inferredStart + (consumed * 1_000_000_000.0 / SAMPLE_RATE).toLong()
                consumed += SAMPLES_PER_FRAME
                val captureTime = if (clock - frameStart in 0L..150_000_000L) frameStart else clock - 10_000_000L
                val useSoftware = engine != 0L && playback.read(reference, captureTime)
                if (first || software != useSoftware || now - lastConfigurationAt >= 2_000) {
                    if (first || software != useSoftware) {
                        echoCancellationEnabled = useSoftware || platformAec
                        ramp = true
                        Log.i(TAG, "Mic route=$selected aec=$echoCancellationEnabled ns=$denoise")
                    }
                    first = false
                    software = useSoftware
                    publishConfiguration()
                    lastConfigurationAt = now
                }
                val payload = buffer.copyOf()
                if (software) EchoEngine.process(engine, payload, reference, playback.reset || ramp)
                if (ramp) {
                    val samples = ByteBuffer.wrap(payload).order(ByteOrder.LITTLE_ENDIAN).asShortBuffer()
                    for (i in 0 until 96) samples.put(i, ((samples[i] * (i+1) + previous * (95-i)) / 96).toShort())
                    ramp = false
                }
                previous = (payload[payload.size - 2].toInt() and 255) or (payload.last().toInt() shl 8)
                applyDigitalGain(payload, gainDb)
                publishFrame(
                    MediaProtocol.Frame(
                        kind = MediaProtocol.Kind.MIC_PCM,
                        sequence = sequence.incrementAndGet(),
                        timestampMicros = SystemClock.elapsedRealtimeNanos() / 1_000L,
                        payload = payload,
                    ),
                )
            }
        } finally {
            synchronized(gate) {
                if (recorder === audioRecord) recorder = null
            }
            runCatching { audioRecord.stop() }
            if (engine != 0L) EchoEngine.destroy(engine)
            echoCanceler?.release()
            noise?.release()
            automaticGainControl?.release()
            echoCancellationEnabled = false
            denoiseEnabled = false
            audioRecord.release()
        }
    }

    private fun publishConfiguration() {
        val configuration = "rate=$SAMPLE_RATE;channels=1;format=s16;frame_ms=$FRAME_MILLIS;" +
            "gain_db=${"%.1f".format(java.util.Locale.US, gainDb)};" +
            "processing=${processingMode.wireName};aec=$echoCancellationEnabled;" +
            "noise_suppression=$denoiseEnabled;agc=false"
        publishFrame(
            MediaProtocol.Frame(
                kind = MediaProtocol.Kind.MIC_CONFIG,
                payload = configuration.toByteArray(Charsets.UTF_8),
            ),
        )
    }

    private fun hasPermission(): Boolean = ContextCompat.checkSelfPermission(
        context,
        Manifest.permission.RECORD_AUDIO,
    ) == PackageManager.PERMISSION_GRANTED

    private fun applyDigitalGain(payload: ByteArray, gainDb: Float) {
        if (gainDb == 0f) return
        val gain = 10.0.pow(gainDb / 20.0).toFloat()
        val samples = ByteBuffer.wrap(payload).order(ByteOrder.LITTLE_ENDIAN).asShortBuffer()
        for (index in 0 until samples.limit()) {
            val normalized = samples[index] / 32768f * gain
            val magnitude = abs(normalized)
            val limited = if (magnitude <= SOFT_LIMIT_START) {
                normalized
            } else {
                normalized.sign * (
                    SOFT_LIMIT_START +
                        (1f - SOFT_LIMIT_START) *
                        tanh((magnitude - SOFT_LIMIT_START) / (1f - SOFT_LIMIT_START))
                    )
            }
            samples.put(index, (limited.coerceIn(-1f, 0.999969f) * 32768f).toInt().toShort())
        }
    }

    companion object {
        private const val SAMPLE_RATE = 48_000
        private const val FRAME_MILLIS = 10
        private const val SAMPLES_PER_FRAME = SAMPLE_RATE * FRAME_MILLIS / 1_000
        private const val FRAME_BYTES = SAMPLES_PER_FRAME * 2
        private const val SOFT_LIMIT_START = 0.9f
        private const val TAG = "AlyntMicrophone"
    }
}
