/*
 * MoDi Connect for HarmonyOS
 * Copyright (C) 2026 MoDi Connect HarmonyOS port contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

/**
 * modiopus —— Opus 编码器的 NAPI 绑定。
 *
 * ArkTS 侧拿到的只是一个 int32 句柄，真正的 OpusEncoder* 只存在于本文件的
 * 句柄表里；句柄被销毁后再次使用会安全地返回错误，而不是野指针。
 *
 * 编码参数与 Android 参考实现一致：
 *   48 kHz / 单声道 / 20 ms / 128 kbps / complexity 10 /
 *   in-band FEC 开 / 预期丢包 15% / CVBR / OPUS_SIGNAL_MUSIC
 */

#include <cstdint>
#include <cstring>
#include <mutex>
#include <unordered_map>
#include <vector>

#include <opus.h>

#include "hilog/log.h"
#include "napi/native_api.h"

#undef LOG_DOMAIN
#undef LOG_TAG
#define LOG_DOMAIN 0x4d4f
#define LOG_TAG "ModiOpus"

namespace {

constexpr int32_t kMaxPacketBytes = 4000;

struct EncoderSlot {
  OpusEncoder *encoder;
  int32_t channels;
  int32_t frameSamples;
  int32_t frameBytes;
};

std::mutex g_mutex;
std::unordered_map<int32_t, EncoderSlot> g_encoders;
int32_t g_nextId = 1;

int32_t ReadInt32(napi_env env, napi_value value, int32_t fallback) {
  napi_valuetype type = napi_undefined;
  if (napi_typeof(env, value, &type) != napi_ok || type != napi_number) {
    return fallback;
  }
  int32_t out = fallback;
  if (napi_get_value_int32(env, value, &out) != napi_ok) {
    return fallback;
  }
  return out;
}

bool ReadBool(napi_env env, napi_value value, bool fallback) {
  napi_valuetype type = napi_undefined;
  if (napi_typeof(env, value, &type) != napi_ok || type != napi_boolean) {
    return fallback;
  }
  bool out = fallback;
  if (napi_get_value_bool(env, value, &out) != napi_ok) {
    return fallback;
  }
  return out;
}

void Throw(napi_env env, const char *code, const char *message) {
  napi_throw_error(env, code, message);
}

// createEncoder(sampleRate, channels, bitrate, complexity, fec, packetLossPercent) -> handle
napi_value CreateEncoder(napi_env env, napi_callback_info info) {
  size_t argc = 6;
  napi_value args[6] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);

  int32_t sampleRate = argc > 0 ? ReadInt32(env, args[0], 48000) : 48000;
  int32_t channels = argc > 1 ? ReadInt32(env, args[1], 1) : 1;
  int32_t bitrate = argc > 2 ? ReadInt32(env, args[2], 128000) : 128000;
  int32_t complexity = argc > 3 ? ReadInt32(env, args[3], 10) : 10;
  bool fec = argc > 4 ? ReadBool(env, args[4], true) : true;
  int32_t lossPercent = argc > 5 ? ReadInt32(env, args[5], 15) : 15;

  if (sampleRate != 48000 || (channels != 1 && channels != 2)) {
    OH_LOG_ERROR(LOG_APP, "unsupported format: %{public}d Hz / %{public}d ch", sampleRate, channels);
    Throw(env, "E_FORMAT", "only 48 kHz mono/stereo is supported");
    return nullptr;
  }

  int error = OPUS_OK;
  OpusEncoder *encoder = opus_encoder_create(sampleRate, channels, OPUS_APPLICATION_AUDIO, &error);
  if (encoder == nullptr || error != OPUS_OK) {
    OH_LOG_ERROR(LOG_APP, "opus_encoder_create failed: %{public}d", error);
    Throw(env, "E_OPUS", "opus_encoder_create failed");
    return nullptr;
  }

  opus_encoder_ctl(encoder, OPUS_SET_BITRATE(bitrate));
  opus_encoder_ctl(encoder, OPUS_SET_COMPLEXITY(complexity));
  opus_encoder_ctl(encoder, OPUS_SET_SIGNAL(OPUS_SIGNAL_MUSIC));
  opus_encoder_ctl(encoder, OPUS_SET_VBR(1));
  opus_encoder_ctl(encoder, OPUS_SET_VBR_CONSTRAINT(1));
  opus_encoder_ctl(encoder, OPUS_SET_INBAND_FEC(fec ? 1 : 0));
  opus_encoder_ctl(encoder, OPUS_SET_PACKET_LOSS_PERC(lossPercent));

  const int32_t frameSamples = sampleRate / 50;  // 20 ms
  EncoderSlot slot{encoder, channels, frameSamples, frameSamples * channels * 2};

  int32_t id = 0;
  {
    std::lock_guard<std::mutex> lock(g_mutex);
    id = g_nextId++;
    g_encoders.emplace(id, slot);
  }
  OH_LOG_INFO(LOG_APP, "encoder created id=%{public}d %{public}dkbps", id, bitrate / 1000);

  napi_value result = nullptr;
  napi_create_int32(env, id, &result);
  return result;
}

// encode(handle, pcm: ArrayBuffer) -> ArrayBuffer | null
napi_value Encode(napi_env env, napi_callback_info info) {
  size_t argc = 2;
  napi_value args[2] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  if (argc < 2) {
    Throw(env, "E_ARG", "encode(handle, pcm) expects 2 arguments");
    return nullptr;
  }

  const int32_t id = ReadInt32(env, args[0], 0);
  void *pcm = nullptr;
  size_t pcmBytes = 0;
  if (napi_get_arraybuffer_info(env, args[1], &pcm, &pcmBytes) != napi_ok || pcm == nullptr) {
    Throw(env, "E_ARG", "pcm must be an ArrayBuffer");
    return nullptr;
  }

  std::vector<unsigned char> packet(kMaxPacketBytes);
  int32_t encoded = 0;
  {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto it = g_encoders.find(id);
    if (it == g_encoders.end()) {
      Throw(env, "E_HANDLE", "encoder handle is invalid or already destroyed");
      return nullptr;
    }
    const EncoderSlot &slot = it->second;
    if (pcmBytes != static_cast<size_t>(slot.frameBytes)) {
      OH_LOG_ERROR(LOG_APP, "frame size mismatch: got %{public}zu want %{public}d", pcmBytes, slot.frameBytes);
      Throw(env, "E_SIZE", "pcm frame size must be exactly 960 samples * channels * 2 bytes");
      return nullptr;
    }
    encoded = opus_encode(slot.encoder, static_cast<const opus_int16 *>(pcm), slot.frameSamples,
                          packet.data(), kMaxPacketBytes);
  }

  if (encoded < 0) {
    OH_LOG_ERROR(LOG_APP, "opus_encode failed: %{public}d", encoded);
    Throw(env, "E_OPUS", "opus_encode failed");
    return nullptr;
  }

  napi_value result = nullptr;
  void *out = nullptr;
  if (napi_create_arraybuffer(env, static_cast<size_t>(encoded), &out, &result) != napi_ok) {
    Throw(env, "E_NAPI", "napi_create_arraybuffer failed");
    return nullptr;
  }
  std::memcpy(out, packet.data(), static_cast<size_t>(encoded));
  return result;
}

// destroyEncoder(handle) -> void
napi_value DestroyEncoder(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  const int32_t id = argc > 0 ? ReadInt32(env, args[0], 0) : 0;

  {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto it = g_encoders.find(id);
    if (it != g_encoders.end()) {
      opus_encoder_destroy(it->second.encoder);
      g_encoders.erase(it);
    }
  }
  napi_value undefined = nullptr;
  napi_get_undefined(env, &undefined);
  return undefined;
}

// version() -> string
napi_value Version(napi_env env, napi_callback_info info) {
  napi_value result = nullptr;
  napi_create_string_utf8(env, opus_get_version_string(), NAPI_AUTO_LENGTH, &result);
  return result;
}

napi_value Init(napi_env env, napi_value exports) {
  napi_property_descriptor desc[] = {
    {"createEncoder", nullptr, CreateEncoder, nullptr, nullptr, nullptr, napi_default, nullptr},
    {"encode", nullptr, Encode, nullptr, nullptr, nullptr, napi_default, nullptr},
    {"destroyEncoder", nullptr, DestroyEncoder, nullptr, nullptr, nullptr, napi_default, nullptr},
    {"version", nullptr, Version, nullptr, nullptr, nullptr, napi_default, nullptr},
  };
  napi_define_properties(env, exports, sizeof(desc) / sizeof(desc[0]), desc);
  OH_LOG_INFO(LOG_APP, "modiopus native module loaded (%{public}s)", opus_get_version_string());
  return exports;
}

}  // namespace

static napi_module g_modiOpusModule = {
  1,                    // nm_version
  0,                    // nm_flags
  nullptr,              // nm_filename
  Init,                 // nm_register_func
  "modiopus",           // nm_modname
  nullptr,              // nm_priv
  {0},                  // reserved
};

extern "C" __attribute__((constructor)) void RegisterModiOpusModule() {
  napi_module_register(&g_modiOpusModule);
}