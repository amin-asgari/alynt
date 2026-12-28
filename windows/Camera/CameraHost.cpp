#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfvirtualcamera.h>
#include <sddl.h>
#include <wrl/client.h>
#include <vector>
#include <memory>
#include "CameraShared.h"
using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
#define CHECK(x) do { HRESULT _hr=(x); if(FAILED(_hr)) return _hr; }while(false)

struct Host {
    ComPtr<IMFVirtualCamera> camera;
    HANDLE mapping=nullptr;
    SharedFrame* data=nullptr;
    std::wstring name,localName;
    ULONGLONG retry=0;
    bool started=false;
    HRESULT Open(){
        CHECK(MFStartup(MF_VERSION));
        started=true;
        GUID id{};
        CHECK(CoCreateGuid(&id));
        name=MappingName(id);
        localName=MappingName(id,true);
        HANDLE token;
        if(!OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&token)) return HRESULT_FROM_WIN32(GetLastError());
        DWORD n=0;
        GetTokenInformation(token,TokenUser,nullptr,0,&n);
        std::vector<BYTE> storage(n);
        auto ok=GetTokenInformation(token,TokenUser,storage.data(),n,&n);
        CloseHandle(token);
        if(!ok) return E_ACCESSDENIED;
        PWSTR sid=nullptr;
        if(!ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(storage.data())->User.Sid,&sid))return E_ACCESSDENIED;
        std::wstring user(sid);
        LocalFree(sid);
        CHECK(MFCreateVirtualCamera(MFVirtualCameraType_SoftwareCameraSource,
            MFVirtualCameraLifetime_Session,MFVirtualCameraAccess_CurrentUser,
            L"Alynt Camera",SourceId,nullptr,0,&camera));
        CHECK(camera->SetGUID(AlyntSession,id));
        CHECK(camera->SetString(AlyntWriter,user.c_str()));
        return camera->Start(nullptr);
    }
    bool Active(){
        auto now=GetTickCount64();
        if(!data && now>=retry){
            retry=now+40;
            mapping=OpenFileMappingW(FILE_MAP_WRITE|FILE_MAP_READ,FALSE,name.c_str());
            if(!mapping && !localName.empty()) mapping=OpenFileMappingW(FILE_MAP_WRITE|FILE_MAP_READ,FALSE,localName.c_str());
            if(mapping){
                data=static_cast<SharedFrame*>(MapViewOfFile(mapping,FILE_MAP_READ|FILE_MAP_WRITE,0,0,sizeof(SharedFrame)));
                if(!data){ CloseHandle(mapping); mapping=nullptr; }
            }
        }
        if(!data) return false;
        LONG64 tick=InterlockedCompareExchange64(&data->consumer,0,0);
        return tick && tick+800>=now;
    }
    ~Host(){
        if(data){
            InterlockedExchange64(&data->tick,0);
            UnmapViewOfFile(data);
        }
        if(mapping) CloseHandle(mapping);
        if(camera){ camera->Stop(); camera->Shutdown(); camera.Reset(); }
        if(started) MFShutdown();
    }
};
API HRESULT StartCamera(Host** out){
    *out=nullptr;
    try {
        auto host=std::make_unique<Host>();
        CHECK(host->Open());
        *out=host.release();
        return S_OK;
    } catch(...) {return E_FAIL;}
}
API int CameraActive(Host* host){return host && host->Active();}
API void ClearCamera(Host* host){
    if (!host || !host->data) return;
    auto frame=host->data;
    InterlockedExchange64(&frame->tick,0);
    SecureZeroMemory(frame->pixels,sizeof(frame->pixels));
}
API void StopCamera(Host* host){ delete host; }
API int WriteCamera(Host* host,const BYTE* rgba,int length){
    if(!host||!rgba||length!=FrameBytes||!host->Active())return 0;
    auto frame=host->data;
    auto slot=(frame->generation&1)^1;
    memcpy(frame->pixels[slot],rgba,FrameBytes);
    InterlockedExchange64(&frame->tick,GetTickCount64());
    InterlockedIncrement(&frame->generation);
    return 1;
}
