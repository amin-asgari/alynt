// Raw Annex B access units. One transform per stream, used from one worker.
#define NOMINMAX
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mftransform.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>
#include <algorithm>
#include <memory>
#include <mutex>
#include <vector>
using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
static void check(HRESULT hr) { if (FAILED(hr)) throw hr; }
static void init() {
    thread_local struct Apartment {
        HRESULT hr = CoInitializeEx(nullptr,COINIT_MULTITHREADED);
        ~Apartment() { if (SUCCEEDED(hr)) CoUninitialize(); }
    } apartment;
    (void)apartment;
    static HRESULT start = MFStartup(MF_VERSION);
    check(start);
}

static ComPtr<IMFMediaType> type(GUID format,int w,int h) {
    ComPtr<IMFMediaType> t;
    check(MFCreateMediaType(&t));
    check(t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    check(t->SetGUID(MF_MT_SUBTYPE,format));
    check(MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, w,h));
    check(MFSetAttributeRatio(t.Get(),MF_MT_FRAME_RATE,60,1));
    check(MFSetAttributeRatio(t.Get(),MF_MT_PIXEL_ASPECT_RATIO,1,1));
    check(t->SetUINT32(MF_MT_INTERLACE_MODE,MFVideoInterlace_Progressive));
    return t;
}
static ComPtr<IMFSample> sample(DWORD length) {
    ComPtr<IMFSample> s;
    ComPtr<IMFMediaBuffer> b;
    check(MFCreateSample(&s));
    check(MFCreateMemoryBuffer(length,&b));
    check(s->AddBuffer(b.Get()));
    return s;
}
static BYTE clip(int v) { return (BYTE)std::clamp(v,0,255); }
static void toNv12(const BYTE* bgra,int pitch,BYTE* y,int w,int h) {
    BYTE* uv=y+w*h;
    for(int row=0;row<h;row++) {
        const BYTE* p=bgra+row*pitch;
        for(int x=0;x<w;x++,p+=4) {
            int b=p[0],g=p[1],r=p[2];
            *y++=BYTE(((66*r+129*g+25*b+128)>>8)+16);
            if(!((row|x)&1)) {
                // Chroma covers the entire 2x2 cell, including thin coloured text.
                b=(b+p[4]+p[pitch]+p[pitch+4]+2)>>2;
                g=(g+p[5]+p[pitch+1]+p[pitch+5]+2)>>2;
                r=(r+p[6]+p[pitch+2]+p[pitch+6]+2)>>2;
                *uv++=BYTE(((-38*r-74*g+112*b+128)>>8)+128);
                *uv++=BYTE(((112*r-94*g-18*b+128)>>8)+128);
            }
        }
    }
}

struct Stream {
    ComPtr<IMFTransform> mft;
    int w,h,pitch,lines;
    bool encode;
    LONGLONG pts=0;
    std::vector<BYTE> pixels;
    Stream(bool enc,int width,int height):w(width),h(height),pitch(w),lines(h),encode(enc) {
        init();
        check(CoCreateInstance(enc?CLSID_CMSH264EncoderMFT:CLSID_CMSH264DecoderMFT,
            nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&mft)));
        ComPtr<IMFAttributes> attrs;
        if(SUCCEEDED(mft->GetAttributes(&attrs))) attrs->SetUINT32(MF_LOW_LATENCY,TRUE);
        ComPtr<ICodecAPI> api;
        if(SUCCEEDED(mft.As(&api))){
            VARIANT v{}; v.vt=VT_BOOL; v.boolVal=VARIANT_TRUE;
            api->SetValue(&CODECAPI_AVLowLatencyMode,&v);
            if(enc){
                v.vt=VT_UI4; v.ulVal=0;
                api->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount,&v);
                v.ulVal=60;
                api->SetValue(&CODECAPI_AVEncMPVGOPSize,&v);
            }
        }
        auto avc=type(MFVideoFormat_H264,w,h);
        if(enc) {
            check(avc->SetUINT32(MF_MT_AVG_BITRATE,std::clamp(w*h*13,8000000,28000000)));
            check(avc->SetUINT32(MF_MT_MPEG2_PROFILE,eAVEncH264VProfile_Base));
            check(mft->SetOutputType(0,avc.Get(),0));
            check(mft->SetInputType(0,type(MFVideoFormat_NV12,w,h).Get(),0));
        } else {
            check(mft->SetInputType(0,avc.Get(),0));
            chooseOutput();
        }
        check(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0));
        check(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0));
    }
    void chooseOutput() {
        for(int i=0;;i++) {
            ComPtr<IMFMediaType> t;
            check(mft->GetOutputAvailableType(0,i,&t));
            GUID g; check(t->GetGUID(MF_MT_SUBTYPE,&g));
            if(g!=MFVideoFormat_NV12) continue;
            UINT32 width,height;
            check(MFGetAttributeSize(t.Get(),MF_MT_FRAME_SIZE,&width,&height));
            if(width<w || height<h || width>4096 || height>4096) throw E_INVALIDARG;
            pitch=(int)MFGetAttributeUINT32(t.Get(),MF_MT_DEFAULT_STRIDE,width);
            lines=height;
            if(pitch<w || pitch>8192) throw E_INVALIDARG;
            check(mft->SetOutputType(0,t.Get(),0));
            return;
        }
    }
    int process(const BYTE* src,int length,int stride,BYTE* dst,int capacity,int* key) {
        init();
        DWORD size=encode?w*h*3/2:length;
        auto s=sample(size);
        ComPtr<IMFMediaBuffer> b;
        check(s->GetBufferByIndex(0,&b));
        BYTE* ptr;
        check(b->Lock(&ptr,nullptr,nullptr));
        if(encode) toNv12(src,stride,ptr,w,h); else memcpy(ptr,src,length);
        b->Unlock();
        check(b->SetCurrentLength(size));
        s->SetSampleTime(pts);
        s->SetSampleDuration(166667);
        pts+=166667;
        check(mft->ProcessInput(0,s.Get(),0));
        for(int i=0;i<4;i++) {
            MFT_OUTPUT_STREAM_INFO info{};
            check(mft->GetOutputStreamInfo(0,&info));
            MFT_OUTPUT_DATA_BUFFER data{};
            ComPtr<IMFSample> out;
            if(!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
                out=sample(std::max(info.cbSize,(DWORD)(encode?w*h*2:pitch*lines*3/2)));
                data.pSample=out.Get();
            }
            DWORD status=0;
            HRESULT hr=mft->ProcessOutput(0,1,&data,&status);
            if(data.pEvents) data.pEvents->Release();
            if(!out && data.pSample) out.Attach(data.pSample);
            if(hr==MF_E_TRANSFORM_NEED_MORE_INPUT) return 0;
            if(hr==MF_E_TRANSFORM_STREAM_CHANGE && !encode) { chooseOutput(); continue; }
            check(hr);
            if(!out) return 0;
            ComPtr<IMFMediaBuffer> buf;
            check(out->ConvertToContiguousBuffer(&buf));
            DWORD n;
            check(buf->GetCurrentLength(&n));
            if(encode) {
                if(n>capacity) throw E_INVALIDARG;
                *key=MFGetAttributeUINT32(out.Get(),MFSampleExtension_CleanPoint,0);
            } else {
                if(n<pitch*lines*3/2) throw E_INVALIDARG;
                pixels.resize(n);
                dst=pixels.data();
            }
            check(buf->Lock(&ptr,nullptr,nullptr));
            memcpy(dst,ptr,n);
            buf->Unlock();
            return (int)n;
        }
        return 0;
    }
    // options: bit zero selects Unity's bottom-up RGBA, other bits are camera metadata.
    void render(BYTE* dest,int width,int height,int options) {
        const bool unity=options&1;
        const int flags=options>>1, rot=(flags&4)?(flags&3):0;
        const int rw=(rot&1)?h:w, rh=(rot&1)?w:h;
        const double dx=double(rw)/width, dy=double(rh)/height;
        const double step=(flags&32)?std::max(dx,dy):std::min(dx,dy);
        const BYTE* y=pixels.data();
        const BYTE* uv=y+pitch*lines;
        for(int row=0;row<height;row++){
            const double v=(row+.5-height*.5)*step+rh*.5;
            const int ry=int(v);
            BYTE* p=dest+(unity?height-1-row:row)*width*4;
            double u=(.5-width*.5)*step+rw*.5;
            for(int x=0;x<width;x++,p+=4,u+=step) {
                if(u<0 || u>=rw || v<0 || v>=rh) {
                    p[0]=p[1]=p[2]=0; p[3]=255;
                    continue;
                }
                int sx=int(u),sy=ry;
                if(rot==1){sx=ry;sy=h-1-int(u);}
                if(rot==2){sx=w-1-int(u);sy=h-1-ry;}
                if(rot==3){sx=w-1-ry;sy=int(u);}
                const BYTE* chroma=uv+(sy/2)*pitch;
                int c=298*(y[sy*pitch+sx]-16)+128;
                int d=chroma[sx&~1]-128,e=chroma[sx|1]-128;
                p[unity?0:2]=clip((c+409*e)>>8);
                p[1]=clip((c-100*d-208*e)>>8);
                p[unity?2:0]=clip((c+516*d)>>8);
                p[3]=255;
            }
        }
    }
};
API HRESULT Create(int encode,int w,int h,Stream** dst) {
    if(!dst || w<64 || h<64 || w>4096 || h>4096 || ((w|h)&1)) return E_INVALIDARG;
    try { *dst=new Stream(encode!=0,w,h); return S_OK; }
    catch(HRESULT hr){return hr;} catch(...){return E_FAIL;}
}
API void RequestKey(Stream* s) {
    ComPtr<ICodecAPI> api;
    if(s && s->encode && SUCCEEDED(s->mft.As(&api))){
        VARIANT v{}; v.vt=VT_UI4; v.ulVal=1;
        api->SetValue(&CODECAPI_AVEncVideoForceKeyFrame,&v);
    }
}
API void Destroy(Stream* s){ delete s; }
API int ProcessFrame(Stream* s,const BYTE* src,int n,int stride,BYTE* dst,int cap,int* key) {
    try { return s->process(src,n,stride,dst,cap,key); }
    catch(HRESULT hr){return hr;} catch(...){return E_FAIL;}
}
API void Render(Stream* s,BYTE* dst,int w,int h,int unity) {
    if(!s->pixels.empty()) s->render(dst,w,h,unity);
}
