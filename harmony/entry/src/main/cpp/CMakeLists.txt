# MoDi Connect for HarmonyOS — native Opus encoder
# 构建：hvigor 调用 OHOS NDK 的 CMake；opus 以源码方式编译为静态库。

cmake_minimum_required(VERSION 3.16)
project(modiopus LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# ── opus 配置：只要编码器核心，关掉 DNN / 测试 / 程序，减小体积 ──
set(OPUS_BUILD_PROGRAMS      OFF CACHE BOOL "" FORCE)
set(OPUS_BUILD_TESTING       OFF CACHE BOOL "" FORCE)
set(OPUS_BUILD_SHARED_LIBRARY OFF CACHE BOOL "" FORCE)
set(OPUS_DRED                OFF CACHE BOOL "" FORCE)
set(OPUS_OSCE                OFF CACHE BOOL "" FORCE)
set(OPUS_DEEP_PLC            OFF CACHE BOOL "" FORCE)
set(OPUS_CUSTOM_MODES        OFF CACHE BOOL "" FORCE)

add_subdirectory(third_party/opus)

add_library(modiopus SHARED modi_opus.cpp)

target_include_directories(modiopus PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/third_party/opus/include)

target_link_libraries(modiopus PUBLIC
    opus
    libace_napi.z.so
    libhilog_ndk.z.so)

target_compile_options(modiopus PRIVATE -Wall -Wextra -Wno-unused-parameter)

# ── 系统内录（AVScreenCapture native 桥）──
add_library(modiaudiocap SHARED modi_audiocap.cpp)

target_link_libraries(modiaudiocap PUBLIC
    libnative_avscreen_capture.so libnative_media_core.so
    libace_napi.z.so
    libhilog_ndk.z.so)

target_compile_options(modiaudiocap PRIVATE -Wall -Wextra -Wno-unused-parameter)