/*
 * 墨堤互联 · 鸿蒙端 —— 系统内录采集（AVScreenCapture native 桥）
 * Copyright (C) 2026
 *
 * 本文件是 GPL-3.0 衍生作品的一部分，见项目根目录 LICENSE。
 *
 * 职责：把 OH_AVScreenCapture 的「内录音频」原始 PCM 流通过线程安全函数
 *      （napi_threadsafe_function）回抛给 ArkTS 层。视频参数置 0，
 *      即只要声音、不录屏。
 */

#include <cstdlib>
#include <cstring>
#include <atomic>
#include <mutex>

#include "napi/native_api.h"
#include "hilog/log.h"

#include <multimedia/player_framework/native_avscreen_capture.h>
#include <multimedia/player_framework/native_avbuffer.h>
#include <multimedia/player_framework/native_avcodec_base.h>

#undef LOG_DOMAIN
#undef LOG_TAG
#define LOG_DOMAIN 0x4D4F
#define LOG_TAG "ModiAudioCap"

namespace {

constexpr int32_t kDefaultSampleRate = 48000;
constexpr int32_t kDefaultChannels = 2;
constexpr size_t kMaxQueue = 64;

struct AudioBlock {
    uint8_t *data;
    int32_t size;
    int32_t source;
};

struct ErrorBlock {
    int32_t code;
};

std::mutex g_mutex;
std::atomic<OH_AVScreenCapture *> g_capture{nullptr};
napi_threadsafe_function g_dataTsfn = nullptr;
napi_threadsafe_function g_errorTsfn = nullptr;
std::atomic<bool> g_running{false};
int32_t g_sampleRate = kDefaultSampleRate;
int32_t g_channels = kDefaultChannels;

void FreeBlock(AudioBlock *block)
{
    if (block == nullptr) {
        return;
    }
    free(block->data);
    delete block;
}

void CallJsData(napi_env env, napi_value jsCb, void *context, void *data)
{
    AudioBlock *block = static_cast<AudioBlock *>(data);
    if (block == nullptr) {
        return;
    }
    if (env == nullptr || jsCb == nullptr) {
        FreeBlock(block);
        return;
    }
    napi_value arrayBuffer = nullptr;
    void *out = nullptr;
    if (napi_create_arraybuffer(env, static_cast<size_t>(block->size), &out, &arrayBuffer) != napi_ok ||
        out == nullptr) {
        FreeBlock(block);
        return;
    }
    memcpy(out, block->data, static_cast<size_t>(block->size));
    napi_value args[2] = {arrayBuffer, nullptr};
    napi_create_int32(env, block->source, &args[1]);
    napi_value undefined = nullptr;
    napi_get_undefined(env, &undefined);
    napi_call_function(env, undefined, jsCb, 2, args, nullptr);
    FreeBlock(block);
}

void CallJsError(napi_env env, napi_value jsCb, void *context, void *data)
{
    ErrorBlock *block = static_cast<ErrorBlock *>(data);
    if (block == nullptr) {
        return;
    }
    if (env == nullptr || jsCb == nullptr) {
        delete block;
        return;
    }
    napi_value args[1] = {nullptr};
    napi_create_int32(env, block->code, &args[0]);
    napi_value undefined = nullptr;
    napi_get_undefined(env, &undefined);
    napi_call_function(env, undefined, jsCb, 1, args, nullptr);
    delete block;
}

void OnBufferAvailable(OH_AVScreenCapture *capture, OH_AVBuffer *buffer,
    OH_AVScreenCaptureBufferType bufferType, int64_t timestamp, void *userData)
{
    (void)capture;
    (void)timestamp;
    (void)userData;
    static std::atomic<int> g_cbCount{0};
    static std::atomic<int> g_failCount{0};
    int seq = g_cbCount.fetch_add(1) + 1;
    if (seq <= 3 || seq % 100 == 0) {
        OH_LOG_INFO(LOG_APP, "buffer cb #%{public}d type=%{public}d", seq, static_cast<int>(bufferType));
    }
    if (bufferType != OH_SCREEN_CAPTURE_BUFFERTYPE_AUDIO_INNER) {
        return;
    }
    if (!g_running.load() || buffer == nullptr || g_dataTsfn == nullptr) {
        return;
    }
    OH_AVCodecBufferAttr attr;
    memset(&attr, 0, sizeof(attr));
    if (OH_AVBuffer_GetBufferAttr(buffer, &attr) != AV_ERR_OK || attr.size <= 0) {
        int failed = g_failCount.fetch_add(1) + 1;
        if (failed <= 5 || failed % 50 == 0) {
            OH_LOG_WARN(LOG_APP, "buffer attr failed #%{public}d size=%{public}d", failed, attr.size);
        }
        return;
    }
    uint8_t *addr = OH_AVBuffer_GetAddr(buffer);
    if (addr == nullptr) {
        return;
    }
    AudioBlock *block = new (std::nothrow) AudioBlock();
    if (block == nullptr) {
        return;
    }
    block->size = attr.size;
    block->source = static_cast<int32_t>(bufferType);
    block->data = static_cast<uint8_t *>(malloc(static_cast<size_t>(attr.size)));
    if (block->data == nullptr) {
        delete block;
        return;
    }
    memcpy(block->data, addr, static_cast<size_t>(attr.size));

    napi_status status = napi_call_threadsafe_function(g_dataTsfn, block, napi_tsfn_nonblocking);
    if (status != napi_ok) {
        FreeBlock(block);
    }
}

void OnCaptureError(OH_AVScreenCapture *capture, int32_t errorCode, void *userData)
{
    (void)capture;
    (void)userData;
    OH_LOG_ERROR(LOG_APP, "capture error code=%{public}d", errorCode);
    g_running.store(false);
    napi_threadsafe_function tsfn = g_errorTsfn;
    if (tsfn == nullptr) {
        return;
    }
    ErrorBlock *block = new (std::nothrow) ErrorBlock();
    if (block == nullptr) {
        return;
    }
    block->code = errorCode;
    if (napi_call_threadsafe_function(tsfn, block, napi_tsfn_nonblocking) != napi_ok) {
        delete block;
    }
}

napi_threadsafe_function CreateTsfn(napi_env env, napi_value cb, const char *name,
    napi_threadsafe_function_call_js callJs, napi_threadsafe_function oldTsfn)
{
    if (oldTsfn != nullptr) {
        napi_release_threadsafe_function(oldTsfn, napi_tsfn_release);
    }
    napi_value resourceName = nullptr;
    napi_create_string_utf8(env, name, NAPI_AUTO_LENGTH, &resourceName);
    napi_threadsafe_function tsfn = nullptr;
    napi_status status = napi_create_threadsafe_function(env, cb, nullptr, resourceName, kMaxQueue, 1,
        nullptr, nullptr, nullptr, callJs, &tsfn);
    if (status != napi_ok) {
        OH_LOG_ERROR(LOG_APP, "create tsfn failed: %{public}d", static_cast<int>(status));
        return nullptr;
    }
    return tsfn;
}

napi_value ThrowJs(napi_env env, const char *message)
{
    napi_throw_error(env, nullptr, message);
    return nullptr;
}

napi_value SetAudioCallback(napi_env env, napi_callback_info info)
{
    size_t argc = 1;
    napi_value args[1] = {nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    napi_valuetype type = napi_undefined;
    if (argc < 1 || napi_typeof(env, args[0], &type) != napi_ok || type != napi_function) {
        return ThrowJs(env, "onAudioData expects a function");
    }
    std::lock_guard<std::mutex> lock(g_mutex);
    g_dataTsfn = CreateTsfn(env, args[0], "ModiAudioData", CallJsData, g_dataTsfn);
    return nullptr;
}

napi_value SetErrorCallback(napi_env env, napi_callback_info info)
{
    size_t argc = 1;
    napi_value args[1] = {nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    napi_valuetype type = napi_undefined;
    if (argc < 1 || napi_typeof(env, args[0], &type) != napi_ok || type != napi_function) {
        return ThrowJs(env, "onError expects a function");
    }
    std::lock_guard<std::mutex> lock(g_mutex);
    g_errorTsfn = CreateTsfn(env, args[0], "ModiAudioError", CallJsError, g_errorTsfn);
    return nullptr;
}

napi_value StartCapture(napi_env env, napi_callback_info info)
{
    size_t argc = 2;
    napi_value args[2] = {nullptr, nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);

    int32_t sampleRate = kDefaultSampleRate;
    int32_t channels = kDefaultChannels;
    if (argc >= 1) {
        napi_get_value_int32(env, args[0], &sampleRate);
    }
    if (argc >= 2) {
        napi_get_value_int32(env, args[1], &channels);
    }
    if (sampleRate <= 0) {
        sampleRate = kDefaultSampleRate;
    }
    if (channels <= 0 || channels > 2) {
        channels = kDefaultChannels;
    }

    // 先停旧的（不持锁：Stop/Release 可能等待回调线程，持锁会死锁）
    g_running.store(false);
    OH_AVScreenCapture *previous = g_capture.exchange(nullptr);
    if (previous != nullptr) {
        OH_AVScreenCapture_StopScreenCapture(previous);
        OH_AVScreenCapture_Release(previous);
    }

    OH_AVScreenCapture *capture = OH_AVScreenCapture_Create();
    if (capture == nullptr) {
        OH_LOG_ERROR(LOG_APP, "create failed");
        napi_value code = nullptr;
        napi_create_int32(env, -1001, &code);
        return code;
    }
    OH_AVSCREEN_CAPTURE_ErrCode ret = AV_SCREEN_CAPTURE_ERR_OK;

    OH_AVScreenCaptureConfig config;
    memset(&config, 0, sizeof(config));
    config.captureMode = OH_CAPTURE_HOME_SCREEN;
    config.dataType = OH_ORIGINAL_STREAM;

    // 麦克风仍然沿用 ArkTS 侧的 AudioCapturer；这里把麦克风通道配成合法值再显式关掉，
    // 否则部分设备的内录配置校验不通过、回调一次都不来（实测：invalid 源会静默无数据）。
    config.audioInfo.micCapInfo.audioSampleRate = sampleRate;
    config.audioInfo.micCapInfo.audioChannels = 1;
    config.audioInfo.micCapInfo.audioSource = OH_MIC;

    // 只收系统正在播放的声音（其它应用、视频、音乐）。
    config.audioInfo.innerCapInfo.audioSampleRate = sampleRate;
    config.audioInfo.innerCapInfo.audioChannels = channels;
    config.audioInfo.innerCapInfo.audioSource = OH_ALL_PLAYBACK;
    config.audioInfo.audioEncInfo.audioCodecformat = OH_AAC_LC;

    // 宽高都为 0：不录屏，只要声音。
    config.videoInfo.videoCapInfo.videoFrameWidth = 0;
    config.videoInfo.videoCapInfo.videoFrameHeight = 0;
    config.videoInfo.videoCapInfo.videoSource = OH_VIDEO_SOURCE_SURFACE_RGBA;

    ret = OH_AVScreenCapture_Init(capture, config);
    if (ret != AV_SCREEN_CAPTURE_ERR_OK) {
        OH_LOG_ERROR(LOG_APP, "init failed: %{public}d", static_cast<int>(ret));
        OH_AVScreenCapture_Release(capture);
        napi_value code = nullptr;
        napi_create_int32(env, -1002, &code);
        return code;
    }

    // API 12+ 的推荐路径：数据回调直接给 OH_AVBuffer，不再 Acquire。
    // 旧的 SetCallback/AcquireAudioBuffer 在 API 26 设备上会返回 INVALID_VAL（实测 ret=3）。
    ret = OH_AVScreenCapture_SetErrorCallback(capture, OnCaptureError, nullptr);
    if (ret != AV_SCREEN_CAPTURE_ERR_OK) {
        OH_LOG_ERROR(LOG_APP, "set error callback failed: %{public}d", static_cast<int>(ret));
        OH_AVScreenCapture_Release(capture);
        napi_value code = nullptr;
        napi_create_int32(env, -1003, &code);
        return code;
    }
    ret = OH_AVScreenCapture_SetDataCallback(capture, OnBufferAvailable, nullptr);
    if (ret != AV_SCREEN_CAPTURE_ERR_OK) {
        OH_LOG_ERROR(LOG_APP, "set data callback failed: %{public}d", static_cast<int>(ret));
        OH_AVScreenCapture_Release(capture);
        napi_value code = nullptr;
        napi_create_int32(env, -1005, &code);
        return code;
    }

    // 麦克风交给 ArkTS 的 AudioCapturer，内录实例里关掉麦克风，避免两路抢麦。
    OH_AVScreenCapture_SetMicrophoneEnabled(capture, false);

    ret = OH_AVScreenCapture_StartScreenCapture(capture);
    if (ret != AV_SCREEN_CAPTURE_ERR_OK) {
        OH_LOG_ERROR(LOG_APP, "start failed: %{public}d", static_cast<int>(ret));
        OH_AVScreenCapture_Release(capture);
        napi_value code = nullptr;
        napi_create_int32(env, -1004, &code);
        return code;
    }

    g_capture.store(capture);
    g_sampleRate = sampleRate;
    g_channels = channels;
    g_running.store(true);
    OH_LOG_INFO(LOG_APP, "capture started %{public}d Hz x %{public}d", sampleRate, channels);

    napi_value code = nullptr;
    napi_create_int32(env, 0, &code);
    return code;
}

napi_value StopCapture(napi_env env, napi_callback_info info)
{
    g_running.store(false);
    OH_AVScreenCapture *capture = g_capture.exchange(nullptr);
    if (capture != nullptr) {
        OH_AVScreenCapture_StopScreenCapture(capture);
        OH_AVScreenCapture_Release(capture);
        OH_LOG_INFO(LOG_APP, "capture stopped");
    }
    return nullptr;
}

napi_value IsCapturing(napi_env env, napi_callback_info info)
{
    napi_value result = nullptr;
    napi_get_boolean(env, g_running.load(), &result);
    return result;
}

napi_value GetFormat(napi_env env, napi_callback_info info)
{
    napi_value object = nullptr;
    napi_create_object(env, &object);
    napi_value rate = nullptr;
    napi_value channels = nullptr;
    napi_create_int32(env, g_sampleRate, &rate);
    napi_create_int32(env, g_channels, &channels);
    napi_set_named_property(env, object, "sampleRate", rate);
    napi_set_named_property(env, object, "channels", channels);
    return object;
}

napi_value Init(napi_env env, napi_value exports)
{
    napi_property_descriptor desc[] = {
        {"onAudioData", nullptr, SetAudioCallback, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"onError", nullptr, SetErrorCallback, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"startCapture", nullptr, StartCapture, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"stopCapture", nullptr, StopCapture, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"isCapturing", nullptr, IsCapturing, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"getFormat", nullptr, GetFormat, nullptr, nullptr, nullptr, napi_default, nullptr},
    };
    napi_define_properties(env, exports, sizeof(desc) / sizeof(desc[0]), desc);
    return exports;
}

} // namespace

static napi_module g_modiAudioCapModule = {
    1,
    0,
    nullptr,
    Init,
    "modiaudiocap",
    nullptr,
    {0},
};

extern "C" __attribute__((constructor)) void ModicapModuleRegister(void)
{
    napi_module_register(&g_modiAudioCapModule);
}