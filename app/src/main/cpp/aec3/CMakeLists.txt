cmake_minimum_required(VERSION 3.16)

set(PROJECT webrtc_aec3)
set(CMAKE_CXX_STANDARD 20)

project(${PROJECT} VERSION 0.1.0)

if(ANDROID)
    add_compile_options(-fvisibility=hidden -fexceptions -Wno-deprecated)
    if(ANDROID_ABI STREQUAL "arm64-v8a")
        add_definitions(-DWEBRTC_HAS_NEON)
    endif()
endif()

if(APPLE)
    add_definitions(-DWEBRTC_MAC -DWEBRTC_POSIX)
elseif(UNIX AND NOT APPLE)
    add_definitions(-DWEBRTC_LINUX -DWEBRTC_POSIX)
elseif(WIN32)
    add_definitions(-DWEBRTC_WIN)
endif()

# Collect all source files
file(GLOB_RECURSE AEC3_SRC
    ${CMAKE_CURRENT_SOURCE_DIR}/src/**/*.cc
    ${CMAKE_CURRENT_SOURCE_DIR}/src/**/*.c
    ${CMAKE_CURRENT_SOURCE_DIR}/src/**/*.cpp
    ${CMAKE_CURRENT_SOURCE_DIR}/src/**/*.h
)

# Exclude SIMD files on non-x86 platforms
if(NOT (CMAKE_SYSTEM_PROCESSOR MATCHES "x86_64|AMD64|amd64"))
    list(FILTER AEC3_SRC EXCLUDE REGEX ".*_avx2\\.cc$")
    list(FILTER AEC3_SRC EXCLUDE REGEX ".*_sse2\\.cc$")
    list(FILTER AEC3_SRC EXCLUDE REGEX ".*_sse\\.cc$")
endif()

# Exclude NEON files on non-ARM platforms
if(NOT (CMAKE_SYSTEM_PROCESSOR MATCHES "aarch64|arm64|ARM64"))
    list(FILTER AEC3_SRC EXCLUDE REGEX ".*_neon\\.cc$")
endif()

if(ANDROID)
    add_library(webrtc_aec3 SHARED ${AEC3_SRC} ../AlyntEcho.cpp)
    target_link_libraries(webrtc_aec3 log)
    target_link_options(webrtc_aec3 PRIVATE "-Wl,-z,max-page-size=16384")
else()
    add_executable(webrtc_aec3 ${AEC3_SRC} ../AlyntEcho.cpp)
endif()
if(CMAKE_CXX_COMPILER_ID MATCHES "Clang")
    foreach(source IN LISTS AEC3_SRC)
        if(source MATCHES "_avx2.cc$")
            set_source_files_properties(${source} PROPERTIES COMPILE_OPTIONS "-mavx2;-mfma")
        endif()
    endforeach()
endif()
target_include_directories(${PROJECT} PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/src/
    ${CMAKE_CURRENT_SOURCE_DIR}/src/api
    ${CMAKE_CURRENT_SOURCE_DIR}/src/base/rtc_base
    ${CMAKE_CURRENT_SOURCE_DIR}/src/base
    ${CMAKE_CURRENT_SOURCE_DIR}/src/base/system_wrappers/include
    ${CMAKE_CURRENT_SOURCE_DIR}/src/audio_processing
    ${CMAKE_CURRENT_SOURCE_DIR}/src/absl
    ${CMAKE_CURRENT_SOURCE_DIR}/src/base/jsoncpp/include
    ${CMAKE_CURRENT_SOURCE_DIR}/src/audio_processing/aec3/
    ${CMAKE_CURRENT_SOURCE_DIR}/src/audio_processing/resampler
    ${CMAKE_CURRENT_SOURCE_DIR}/src/audio_processing/logging
    ${CMAKE_CURRENT_SOURCE_DIR}/src/audio_processing/include
    ${CMAKE_CURRENT_SOURCE_DIR}/src/audio_processing/utility
    ${CMAKE_CURRENT_SOURCE_DIR}/src/rtc_base/experiments
    ${CMAKE_CURRENT_SOURCE_DIR}/src/common_audio
    ${CMAKE_CURRENT_SOURCE_DIR}/src/common_audio/third_party/ooura/fft_size_128
)

set_target_properties(${PROJECT} PROPERTIES LINKER_LANGUAGE CXX)

