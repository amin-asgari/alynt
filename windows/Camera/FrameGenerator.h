#pragma once
#include "CameraShared.h"
class FrameGenerator {
    std::wstring name, permissions;
    wil::unique_handle handle;
    SharedFrame* data = nullptr;
    LONGLONG next = 0;
    std::mutex gate;
public:
    ~FrameGenerator() { Stop(); }
    void Configure(GUID instance,PCWSTR writer) {
        PSID sid=nullptr;
        if(!ConvertStringSidToSidW(writer,&sid)) return;
        PWSTR canonical=nullptr;
        if(ConvertSidToStringSidW(sid,&canonical)) {
            DWORD session=0;
            ProcessIdToSessionId(GetCurrentProcessId(),&session);
            name=MappingName(instance,session!=0);
            permissions=std::wstring(L"D:P(A;;GA;;;LS)(A;;GA;;;SY)(A;;GRGW;;;")+canonical+L")";
            LocalFree(canonical);
        }
        LocalFree(sid);
    }
    HRESULT Start() {
        std::lock_guard lock(gate);
        next=0;
        if (name.empty()) return E_INVALIDARG;
        if (data) return S_OK;
        PSECURITY_DESCRIPTOR sd=nullptr;
        if(!ConvertStringSecurityDescriptorToSecurityDescriptorW(permissions.c_str(),SDDL_REVISION_1,&sd,nullptr)) return HRESULT_FROM_WIN32(GetLastError());
        SECURITY_ATTRIBUTES sa{sizeof(sa),sd,FALSE};
        handle.reset(CreateFileMappingW(INVALID_HANDLE_VALUE,name.starts_with(L"Local") ? nullptr : &sa,PAGE_READWRITE,0,sizeof(SharedFrame),name.c_str()));
        auto status=GetLastError();
        LocalFree(sd);
        if(!handle) return HRESULT_FROM_WIN32(status);
        if(handle) data=static_cast<SharedFrame*>(MapViewOfFile(handle.get(),FILE_MAP_READ|FILE_MAP_WRITE,0,0,sizeof(SharedFrame)));
        return data ? S_OK : HRESULT_FROM_WIN32(GetLastError());
    }
    void Stop() {
        std::lock_guard lock(gate);
        if(data) {InterlockedExchange64(&data->consumer,0); UnmapViewOfFile(data); data=nullptr;}
        handle.reset();
    }
    HRESULT Generate(IMFSample* sample, REFGUID format, IMFSample** outSample);
};
