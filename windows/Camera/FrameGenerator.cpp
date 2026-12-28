#include "pch.h"
#include "FrameGenerator.h"
HRESULT FrameGenerator::Generate(IMFSample* sample, REFGUID format, IMFSample** outSample) {
    std::lock_guard lock(gate);
    auto now=MFGetSystemTime();
    if(next>now) Sleep(static_cast<DWORD>((next-now)/10000));
    next=MFGetSystemTime()+333333;
    wil::com_ptr_nothrow<IMFMediaBuffer> buf;
    RETURN_IF_FAILED(sample->GetBufferByIndex(0,&buf));
    wil::com_ptr_nothrow<IMF2DBuffer> surface;
    RETURN_IF_FAILED(buf->QueryInterface(IID_PPV_ARGS(&surface)));
    BYTE* dest=nullptr;
    LONG stride=0;
    RETURN_IF_FAILED(surface->Lock2D(&dest,&stride));
    auto unlock=wil::scope_exit([&]{surface->Unlock2D();});
    const bool rgb=format==MFVideoFormat_RGB32;
    RETURN_HR_IF(MF_E_INVALIDMEDIATYPE,!rgb && format!=MFVideoFormat_NV12);
    RETURN_HR_IF(E_INVALIDARG,rgb ? (std::abs(stride)<Width*4) : (stride<Width));
    auto clear=[&] {
        for(int y=0;y<Height;++y) memset(dest+y*stride,rgb?0:16,rgb?Width*4:Width);
        if(!rgb) for(int y=Height;y<Height+Height/2;++y) memset(dest+y*stride,128,Width);
    };
    if(data) InterlockedExchange64(&data->consumer,GetTickCount64());
    LONG before=data ? InterlockedCompareExchange(&data->generation,0,0):0;
    if(!data || !data->tick || GetTickCount64()-data->tick>550) clear();
    else {
        for(int row=0; row<Height; ++row){
            auto p=data->pixels[before&1]+(Height-1-row)*Width*4;
            auto out=dest+row*stride;
            auto uv=rgb ? nullptr:dest+(Height+row/2)*stride;
            for(int x=0;x<Width;x++,p+=4){
                int r=p[0],g=p[1],b=p[2];
                if(rgb){*out++=BYTE(b); *out++=BYTE(g); *out++=BYTE(r); *out++=255;}
                else {
                    *out++=BYTE(((66*r+129*g+25*b+128)>>8)+16);
                    if(!((row|x)&1)) {
                        *uv++=BYTE(((-38*r-74*g+112*b+128)>>8)+128);
                        *uv++=BYTE(((112*r-94*g-18*b+128)>>8)+128);
                    }
                }
            }
        }
        if(ULONG(InterlockedCompareExchange(&data->generation,0,0))-ULONG(before)>1u) clear();
    }
    sample->AddRef();
    *outSample=sample;
    return S_OK;
}
