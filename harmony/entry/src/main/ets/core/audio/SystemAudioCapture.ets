/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 系统内录：AVScreenCapture（native）→ S16LE 交织 PCM → 单声道
 *
 * 只取「设备正在播放的声音」，不录屏（native 侧视频宽高置 0）。
 * 首次启动会弹系统录屏授权，用户拒绝时 onError 回调收到错误码。
 */

import capturer from 'libmodiaudiocap.so';
import { Logger } from '../util/Logger';
import { downmixStereoToMono, SAMPLE_RATE } from './PcmFrameAssembler';

export class SystemAudioCapture {
  /** 单声道 PCM（48kHz / 16bit），长度不固定 */
  private onPcm: (chunk: Uint8Array) => void;
  private onError: (code: number) => void;
  private running: boolean = false;
  private channels: number = 2;

  constructor(onPcm: (chunk: Uint8Array) => void, onError: (code: number) => void) {
    this.onPcm = onPcm;
    this.onError = onError;
  }

  isRunning(): boolean {
    return this.running;
  }

  /** 申请并开始内录，返回是否成功（失败原因见 onError） */
  start(): boolean {
    if (this.running) {
      return true;
    }
    capturer.onAudioData((data: ArrayBuffer, sourceType: number) => {
      if (!this.running) {
        return;
      }
      // 1 = OH_SCREEN_CAPTURE_BUFFERTYPE_AUDIO_INNER（系统正在播放的声音）；麦克风已关，其余丢弃。
      if (sourceType !== 1) {
        return;
      }
      const raw: Uint8Array = new Uint8Array(data);
      if (raw.length < 4) {
        return;
      }
      const mono: Uint8Array = this.channels === 2 ? downmixStereoToMono(raw) : raw;
      this.onPcm(mono);
    });
    capturer.onError((code: number) => {
      this.running = false;
      Logger.error('system audio capture error: ' + code);
      this.onError(code);
    });

    // 先置运行态：回调可能在 startCapture 返回前就到。
    this.running = true;
    const rc: number = capturer.startCapture(SAMPLE_RATE, this.channels);
    if (rc !== 0) {
      this.running = false;
      Logger.error('system audio capture start failed: ' + rc);
      return false;
    }
    Logger.info('system audio capture started');
    return true;
  }

  stop(): void {
    if (!this.running) {
      return;
    }
    this.running = false;
    capturer.stopCapture();
    Logger.info('system audio capture stopped');
  }
}