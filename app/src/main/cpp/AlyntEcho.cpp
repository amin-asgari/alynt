#include "api/echo_canceller3_factory.h"
#include "audio_processing/audio_buffer.h"
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <memory>

namespace {
constexpr int N = 480;
struct Engine {
    webrtc::Environment env;
    webrtc::AudioBuffer playback{48000, 2, 48000, 2, 48000, 2};
    webrtc::AudioBuffer capture{48000, 1, 48000, 1, 48000, 1};
    std::unique_ptr<webrtc::EchoControl> aec;
    Engine() {
        webrtc::EchoCanceller3Config config;
        // Both channels are already available. Avoid switching filters and
        // relearning the acoustic path two seconds into a stereo stream.
        config.multi_channel.detect_stereo_content = false;
        config.delay.default_delay = 4;
        config.filter.refined.length_blocks = 20;
        config.filter.coarse.length_blocks = 20;
        config.filter.initial_state_seconds = 1.0f;
        auto& suppression = config.suppressor;
        auto& voice = suppression.dominant_nearend_detection;
        voice.trigger_threshold = 6;
        voice.enr_threshold = .48f;
        voice.snr_threshold = 18.f;
        voice.hold_duration = 65;
        suppression.nearend_tuning.mask_hf = { .30f, .65f, .3f };
        suppression.nearend_tuning.mask_lf = { 1.20f, 1.60f, .3f };
        suppression.nearend_tuning.max_inc_factor = 3.f;
        suppression.normal_tuning.mask_lf = { .23f, .36f, .3f };
        aec = webrtc::EchoCanceller3Factory(config, config).Create(env, 48000, 2, 1);
    }
    void run(int16_t* mic, const int16_t* stereo, bool changed) {
        for (int i=0; i<N; ++i) {
            playback.channels()[0][i]=stereo[2*i];
            playback.channels()[1][i]=stereo[2*i+1];
            capture.channels()[0][i]=mic[i];
        }
        playback.SplitIntoFrequencyBands();
        aec->AnalyzeRender(&playback);
        aec->AnalyzeCapture(&capture);
        capture.SplitIntoFrequencyBands();
        aec->ProcessCapture(&capture, changed);
        capture.MergeFrequencyBands();
        for (int i=0; i<N; ++i)
            mic[i]=static_cast<int16_t>(std::clamp(std::nearbyint(capture.channels()[0][i]),-32768.f,32767.f));
    }
};
}

#ifdef __ANDROID__
#include <jni.h>
#define METHOD(name) Java_io_alynt_app_media_EchoEngine_##name
extern "C" JNIEXPORT jlong JNICALL METHOD(create)(JNIEnv*, jobject) {
    try { return reinterpret_cast<jlong>(new Engine()); } catch (...) { return 0; }
}
extern "C" JNIEXPORT void JNICALL METHOD(destroy)(JNIEnv*, jobject, jlong ptr) {
    delete reinterpret_cast<Engine*>(ptr);
}
extern "C" JNIEXPORT void JNICALL METHOD(process)(JNIEnv* env, jobject, jlong ptr, jbyteArray mic, jshortArray ref, jboolean changed) {
    if (!ptr || env->GetArrayLength(mic)!=N*2 || env->GetArrayLength(ref)!=N*2) return;
    int16_t input[N], stereo[N*2];
    env->GetByteArrayRegion(mic,0,N*2,reinterpret_cast<jbyte*>(input));
    env->GetShortArrayRegion(ref,0,N*2,stereo);
    reinterpret_cast<Engine*>(ptr)->run(input,stereo,changed);
    env->SetByteArrayRegion(mic,0,N*2,reinterpret_cast<jbyte*>(input));
}
#else
#include "test_aec3.inc"
#endif
