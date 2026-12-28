#include <stdint.h>
#include <stdlib.h>
#include "speex/speex_echo.h"
#include "speex/speex_preprocess.h"

enum { RATE=48000, FRAME=480 };
typedef struct {
    SpeexEchoState *aec;
    SpeexPreprocessState *residual;
} Echo;

static Echo *open_echo(void) {
    Echo *e = calloc(1,sizeof(Echo));
    if(!e) return NULL;
    int rate=RATE, noise=0, far=-38, talk=-10, off=0;
    e->aec=speex_echo_state_init(FRAME, FRAME*18);
    speex_echo_ctl(e->aec, SPEEX_ECHO_SET_SAMPLING_RATE, &rate);
    e->residual=speex_preprocess_state_init(FRAME,RATE);
    speex_preprocess_ctl(e->residual,SPEEX_PREPROCESS_SET_ECHO_STATE,e->aec);
    speex_preprocess_ctl(e->residual,SPEEX_PREPROCESS_SET_AGC,&off);
    speex_preprocess_ctl(e->residual,SPEEX_PREPROCESS_SET_NOISE_SUPPRESS,&noise);
    speex_preprocess_ctl(e->residual,SPEEX_PREPROCESS_SET_ECHO_SUPPRESS,&far);
    speex_preprocess_ctl(e->residual,SPEEX_PREPROCESS_SET_ECHO_SUPPRESS_ACTIVE,&talk);
    return e;
}
static void close_echo(Echo *e) {
    if(!e) return;
    speex_preprocess_state_destroy(e->residual);
    speex_echo_state_destroy(e->aec);
    free(e);
}

static void filter(Echo *e, const int16_t *microphone, const int16_t *speaker, int16_t *output) {
    speex_echo_cancellation(e->aec,microphone,speaker,output);
    speex_preprocess_run(e->residual,output);
}

#ifdef __ANDROID__
#include <jni.h>
#define METHOD(name) Java_io_alynt_app_media_EchoEngine_##name
JNIEXPORT jlong JNICALL METHOD(create)(JNIEnv *env, jobject obj) {
    return (jlong)(intptr_t)open_echo();
}
JNIEXPORT void JNICALL METHOD(destroy)(JNIEnv *env,jobject obj,jlong handle) {
    close_echo((Echo*)(intptr_t)handle);
}
JNIEXPORT void JNICALL METHOD(process)(JNIEnv *env,jobject obj,jlong handle,jbyteArray mic,jshortArray ref) {
    if(!handle || (*env)->GetArrayLength(env,mic)!=FRAME*2 || (*env)->GetArrayLength(env,ref)!=FRAME) return;
    int16_t in[FRAME],play[FRAME],out[FRAME];
    (*env)->GetByteArrayRegion(env,mic,0,FRAME*2,(jbyte*)in);
    (*env)->GetShortArrayRegion(env,ref,0,FRAME,play);
    filter((Echo*)(intptr_t)handle,in,play,out);
    (*env)->SetByteArrayRegion(env,mic,0,FRAME*2,(jbyte*)out);
}
#endif
