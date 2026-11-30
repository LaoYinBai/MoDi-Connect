/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * Opus 编码器封装（参数对齐 Android 参考实现）
 */

import modiopus from 'libmodiopus.so';
import { Logger } from '../util/Logger';
import { FRAME_SAMPLES, SAMPLE_RATE, CHANNELS } from './PcmFrameAssembler';

const BITRATE: number = 128000;
const COMPLEXITY: number = 10;
/** 参考实现按 15% 丢包配置 FEC */
const EXPECTED_LOSS: number = 15;

export class OpusEncoder {
  private handle: number = 0;

  isOpen(): boolean {
    return this.handle > 0;
  }

  open(): boolean {
    if (this.handle > 0) {
      return true;
    }
    try {
      this.handle = modiopus.createEncoder(SAMPLE_RATE, CHANNELS, BITRATE, COMPLEXITY, true, EXPECTED_LOSS);
      Logger.info('opus encoder ready: ' + modiopus.version() + ' handle=' + this.handle);
      return this.handle > 0;
    } catch (err) {
      Logger.error('opus encoder create failed: ' + JSON.stringify(err));
      this.handle = 0;
      return false;
    }
  }

  /** 输入必须正好一帧（1920 字节），返回 Opus 包 */
  encode(frame: Uint8Array): Uint8Array | null {
    if (this.handle <= 0) {
      return null;
    }
    const expected: number = FRAME_SAMPLES * CHANNELS * 2;
    if (frame.length !== expected) {
      Logger.error('opus encode: frame length ' + frame.length + ' != ' + expected);
      return null;
    }
    try {
      const copy: ArrayBuffer = frame.buffer.slice(frame.byteOffset, frame.byteOffset + frame.byteLength);
      const packet: ArrayBuffer = modiopus.encode(this.handle, copy);
      if (packet.byteLength === 0) {
        return null;
      }
      return new Uint8Array(packet);
    } catch (err) {
      Logger.error('opus encode failed: ' + JSON.stringify(err));
      return null;
    }
  }

  close(): void {
    if (this.handle <= 0) {
      return;
    }
    try {
      modiopus.destroyEncoder(this.handle);
    } catch (err) {
      Logger.warn('opus destroy failed: ' + JSON.stringify(err));
    }
    this.handle = 0;
  }
}