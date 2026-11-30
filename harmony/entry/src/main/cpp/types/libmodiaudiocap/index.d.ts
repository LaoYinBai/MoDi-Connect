/**
 * libmodiaudiocap.so —— 系统内录采集 NAPI 绑定（见 entry/src/main/cpp/modi_audiocap.cpp）
 *
 * 通过 OH_AVScreenCapture 采集「设备正在播放的声音」，以原始 PCM 回调给 ArkTS。
 * 不录屏：视频宽高置 0。首次启动时系统会弹出录屏授权，用户拒绝会走 onError。
 */

/** 音频数据回调：ArrayBuffer 为 S16LE 交织 PCM；sourceType 2=内录 1=麦克风 */
export const onAudioData: (callback: (data: ArrayBuffer, sourceType: number) => void) => void;

/** 错误回调：errorCode 为系统错误码（<0 为本模块自定义码） */
export const onError: (callback: (errorCode: number) => void) => void;

/**
 * 开始采集系统声音。
 * @param sampleRate 采样率，建议 48000
 * @param channels 声道数，1 或 2，建议 2（单声道设备可能被系统改回双声道）
 * @returns 0 成功；-1001 创建失败；-1002 初始化失败；-1003 注册回调失败；-1004 启动失败
 */
export const startCapture: (sampleRate: number, channels: number) => number;

/** 停止采集并释放实例，可重复调用 */
export const stopCapture: () => void;

/** 是否正在采集 */
export const isCapturing: () => boolean;

/** 实际生效的采集格式 { sampleRate, channels } */
export const getFormat: () => Record<string, number>;