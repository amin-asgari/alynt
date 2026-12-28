#pragma once
#include <windows.h>
#include <string>
inline constexpr GUID AlyntSession = {0xe50b9967,0xb70c,0x4ab5,{0x95,0x34,0x54,0x77,0x84,0x69,0xaf,0x15}};
inline constexpr GUID AlyntWriter = {0xa8e567cc,0x81b3,0x44da,{0x83,0x5e,0x04,0xc1,0x1b,0xa7,0xd7,0x70}};
constexpr wchar_t SourceId[]=L"{8A332858-C89B-4FA9-AB95-90FDBE331D41}";
constexpr int Width=1920,Height=1080,FrameBytes=Width*Height*4;
struct SharedFrame {
    volatile LONG generation;
    LONG reserved;
    volatile LONG64 tick, consumer;
    BYTE pixels[2][FrameBytes]; // bottom-up RGBA
};
inline std::wstring MappingName(GUID session, bool local=false) {
    wchar_t id[40]{};
    StringFromGUID2(session,id,40);
    return std::wstring(local ? L"Local\\Alynt.Camera.v1." : L"Global\\Alynt.Camera.v1.")+id;
}
