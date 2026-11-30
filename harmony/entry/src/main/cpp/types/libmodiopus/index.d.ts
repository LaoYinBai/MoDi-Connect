/**
 * libmodiopus.so —— Opus 编码器 NAPI 绑定（见 entry/src/main/cpp/modi_opus.cpp）
 *
 * 句柄由 native 侧维护；销毁后再次 encode 会抛出 E_HANDLE 错误。
 */

/**
 * 创建编码器。
 * @param sampleRate 采样率，仅支持 48000
 * @param channels 声道数，1 或 2
 * @param bitrate 目标码率（bps），默认 128000
 * @param complexity 复杂度 0..10，默认 10
 * @param fec 是否开启带内前向纠错
 * @param packetLossPercent 预期丢包率 0..100
 * @returns 编码器句柄，>0 有效；失败抛异常
 */
export const createEncoder: (sampleRate: number, channels: number, bitrate: number,
  complexity: number, fec: boolean, packetLossPercent: number) => number;

/**
 * 编码一帧 PCM。输入必须正好是 20ms 的 S16LE 数据（48kHz 单声道 = 1920 字节）。
 * @returns 编码后的 Opus 包；异常时抛出具体错误码
 */
export const encode: (handle: number, pcm: ArrayBuffer) => ArrayBuffer;

/** 销毁编码器句柄，可重复调用 */
export const destroyEncoder: (handle: number) => void;

/** libopus 版本字符串 */
export const version: () => string;