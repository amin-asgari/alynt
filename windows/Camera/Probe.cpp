#include "CameraHost.cpp"
#include <cstdio>
#include <mferror.h>
#undef CHECK
#define CHECK(x) do { HRESULT hr_=(x); if(FAILED(hr_)){printf("%d %s: %08X\n",__LINE__,#x,hr_); return 1;} }while(false)

int List(){
    ComPtr<IMFAttributes> cfg;
    CHECK(MFCreateAttributes(&cfg,1));
    CHECK(cfg->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID));
    IMFActivate** list=nullptr;
    UINT32 count=0;
    CHECK(MFEnumDeviceSources(cfg.Get(),&list,&count));
    printf("Media Foundation camera count: %u\n",count);
    bool found=false;
    for(UINT32 i=0;i<count;i++){
        WCHAR name[256]{};
        if(SUCCEEDED(list[i]->GetString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME,name,256,nullptr))) {
            printf("  %ls\n",name);
            if(wcsstr(name,L"Alynt Camera"))found=true;
        }
        list[i]->Release();
    }
    CoTaskMemFree(list);
    return found?0:2;
}

int Test(bool nv12){
    auto h=LoadLibraryW(L"AlyntCameraSource.dll");
    if(!h) return 3;
    auto get=reinterpret_cast<HRESULT(__stdcall*)(REFCLSID,REFIID,void**)>(GetProcAddress(h,"DllGetClassObject"));
    if(!get)return 4;
    GUID clsid,id;
    CHECK(CLSIDFromString(SourceId,&clsid));
    CHECK(CoCreateGuid(&id));
    ComPtr<IClassFactory> factory;
    CHECK(get(clsid,IID_PPV_ARGS(&factory)));
    ComPtr<IMFActivate> activation;
    CHECK(factory->CreateInstance(nullptr,IID_PPV_ARGS(&activation)));
    CHECK(activation->SetGUID(AlyntSession,id));
    HANDLE token;
    if(!OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&token))return 5;
    DWORD size=0;
    GetTokenInformation(token,TokenUser,nullptr,0,&size);
    std::vector<BYTE> storage(size);
    if(!GetTokenInformation(token,TokenUser,storage.data(),size,&size))return 6;
    CloseHandle(token);
    PWSTR sid=nullptr;
    if(!ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(storage.data())->User.Sid,&sid))return 7;
    CHECK(activation->SetString(AlyntWriter,sid));
    LocalFree(sid);
    ComPtr<IMFMediaSource> source;
    CHECK(activation->ActivateObject(IID_PPV_ARGS(&source)));
    ComPtr<IMFSampleAllocatorControl> ctrl;
    CHECK(source.As(&ctrl));
    ComPtr<IMFVideoSampleAllocatorEx> allocator;
    CHECK(MFCreateVideoSampleAllocatorEx(IID_PPV_ARGS(&allocator)));
    CHECK(ctrl->SetDefaultAllocator(0,allocator.Get()));
    ComPtr<IMFPresentationDescriptor> pd;
    CHECK(source->CreatePresentationDescriptor(&pd));
    CHECK(pd->SelectStream(0));
    BOOL selected;
    ComPtr<IMFStreamDescriptor> sd;
    CHECK(pd->GetStreamDescriptorByIndex(0,&selected,&sd));
    ComPtr<IMFMediaTypeHandler> handler;
    CHECK(sd->GetMediaTypeHandler(&handler));
    ComPtr<IMFMediaType> type;
    CHECK(handler->GetMediaTypeByIndex(nv12?1:0,&type));
    CHECK(handler->SetCurrentMediaType(type.Get()));
    PROPVARIANT start{};
    CHECK(source->Start(pd.Get(),nullptr,&start));
    ComPtr<IMFMediaEvent> event;
    CHECK(source->GetEvent(MF_EVENT_FLAG_NO_WAIT,&event));
    PROPVARIANT value{};
    CHECK(event->GetValue(&value));
    if(value.vt!=VT_UNKNOWN) return 8;
    ComPtr<IMFMediaStream> stream;
    CHECK(value.punkVal->QueryInterface(IID_PPV_ARGS(&stream)));
    PropVariantClear(&value);
    CHECK(stream->GetEvent(MF_EVENT_FLAG_NO_WAIT,&event));
    Host host;
    host.name=MappingName(id,true);
    std::vector<BYTE> pixels(FrameBytes);
    for(int i=0; i<FrameBytes; i+=4) pixels[i]=255;
    for(int frame=0;frame<4;++frame){
        if(frame==3) ClearCamera(&host);
        if(frame==1 && !WriteCamera(&host,pixels.data(),FrameBytes)){
            printf("No exchange. Last error %lu\n",GetLastError());return 9;
        }
        CHECK(stream->RequestSample(nullptr));
        CHECK(stream->GetEvent(MF_EVENT_FLAG_NO_WAIT,&event));
        CHECK(event->GetValue(&value));
        if(value.vt!=VT_UNKNOWN)return 10;
        ComPtr<IMFSample> sample;
        CHECK(value.punkVal->QueryInterface(IID_PPV_ARGS(&sample)));
        PropVariantClear(&value);
        ComPtr<IMFMediaBuffer> buf;
        CHECK(sample->GetBufferByIndex(0,&buf));
        ComPtr<IMF2DBuffer> surface;
        CHECK(buf.As(&surface));
        BYTE* data;LONG stride;
        CHECK(surface->Lock2D(&data,&stride));
        auto pixel=data[nv12?0:2];
        printf("%s frame %d stride %ld value %d\n",nv12?"NV12":"RGB32",frame,stride,pixel);
        CHECK(surface->Unlock2D());
        if(pixel!=((frame==0 || frame==3)?(nv12?16:0):(nv12?82:255)))return 11;
    }
    CHECK(source->Stop());
    CHECK(source->Shutdown());
    CHECK(activation->ShutdownObject());
    return 0;
}
int wmain(int argc,wchar_t**argv){
    CHECK(CoInitializeEx(nullptr,COINIT_MULTITHREADED));
    CHECK(MFStartup(MF_VERSION));
    int result=0;
    if(argc==2 && !wcscmp(argv[1],L"list")) result=List();
    else if(argc==2 && !wcscmp(argv[1],L"check")){
        Host host;
        CHECK(host.Open());
        result=List();
    } else {
        result=Test(false);
        if(!result) result=Test(true);
    }
    MFShutdown();
    CoUninitialize();
    return result;
}
