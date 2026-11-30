/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 采集 → 组帧 → 增益 → Opus 编码
 *
 * 三种音源：
 *   MIC   仅麦克风（路线 2 虚拟麦克风）
 *   INNER 仅系统内录（路线 0 电脑扬声器、路线 3 整活通道）
 *   MIX   麦克风 + 内录混音（路线 1 混音监听）
 */

import { Logger } from '../util/Logger';
import { AudioCapture } from './AudioCapture';
import { SystemAudioCapture } from './SystemAudioCapture';
import { OpusEncoder } from './OpusEncoder';
import { PcmFrameAssembler, applyGain, frameRms, mixFrames } from './PcmFrameAssembler';

/** 音源类型 */
export class AudioSource {
  static readonly MIC: number = 0;
  static readonly INNER: number = 1;
  static readonly MIX: number = 2;

  static nameOf(source: number): string {
    if (source === AudioSource.INNER) {
      return '系统声音';
    }
    if (source === AudioSource.MIX) {
      return '麦克风 + 系统声音';
    }
    return '麦克风';
  }
}

/** 路线 → 音源（与 Android 端语义一致） */
export function sourceForRoute(route: number): number {
  if (route === 0 || route === 3) {
    return AudioSource.INNER;
  }
  if (route === 1) {
    return AudioSource.MIX;
  }
  return AudioSource.MIC;
}

export class PipelineStats {
  framesEncoded: number = 0;
  framesDropped: number = 0;
  bytesEncoded: number = 0;
  /** 最近一帧的平滑电平 0..1 */
  level: number = 0;
  /** 最近一帧编码耗时（毫秒） */
  lastEncodeMs: number = 0;
}

export class AudioPipeline {
  private capture: AudioCapture | null = null;
  private inner: SystemAudioCapture | null = null;
  private micAssembler: PcmFrameAssembler = new PcmFrameAssembler();
  private innerAssembler: PcmFrameAssembler = new PcmFrameAssembler();
  private encoder: OpusEncoder = new OpusEncoder();
  private gain: number = 1.0;
  private running: boolean = false;
  private source: number = AudioSource.MIC;
  private micQueue: Uint8Array[] = [];
  private innerQueue: Uint8Array[] = [];
  private lastError: string = '';
  private statsValue: PipelineStats = new PipelineStats();
  private onOpus: (packet: Uint8Array, rms: number) => void;
  private onLevel: (rms: number) => void;

  constructor(onOpus: (packet: Uint8Array, rms: number) => void, onLevel: (rms: number) => void) {
    this.onOpus = onOpus;
    this.onLevel = onLevel;
  }

  isRunning(): boolean {
    return this.running;
  }

  getSource(): number {
    return this.source;
  }

  getLastError(): string {
    return this.lastError;
  }

  setGain(gain: number): void {
    this.gain = gain;
  }

  getStats(): PipelineStats {
    return this.statsValue;
  }

  async start(gain: number, source: number): Promise<boolean> {
    if (this.running) {
      return true;
    }
    this.gain = gain;
    this.source = source;
    this.lastError = '';
    if (!this.encoder.open()) {
      this.lastError = 'encoder';
      return false;
    }
    this.micAssembler.reset();
    this.innerAssembler.reset();
    this.micQueue = [];
    this.innerQueue = [];
    this.statsValue = new PipelineStats();

    // 先置运行态：采集器在 start() 返回前就可能抛出第一块 PCM。
    this.running = true;

    if (source === AudioSource.INNER || source === AudioSource.MIX) {
      this.inner = new SystemAudioCapture((chunk: Uint8Array) => {
        this.handleChunk(chunk, true);
      }, (code: number) => {
        this.running = false;
        this.lastError = 'inner:' + code;
      });
      if (!this.inner.start()) {
        this.lastError = 'inner-permission';
        await this.stop();
        return false;
      }
    }

    if (source === AudioSource.MIC || source === AudioSource.MIX) {
      this.capture = new AudioCapture((chunk: Uint8Array) => {
        this.handleChunk(chunk, false);
      });
      try {
        await this.capture.start();
      } catch (err) {
        Logger.error('pipeline start failed: ' + JSON.stringify(err));
        this.lastError = 'microphone';
        await this.stop();
        return false;
      }
    }
    Logger.info('pipeline started: ' + AudioSource.nameOf(source));
    return true;
  }

  /** 推流中切换音源（路线热切换），保留编码器实例 */
  async restart(gain: number, source: number): Promise<boolean> {
    await this.stop();
    return await this.start(gain, source);
  }

  async stop(): Promise<void> {
    this.running = false;
    const capture: AudioCapture | null = this.capture;
    this.capture = null;
    if (capture !== null) {
      await capture.stop();
    }
    const inner: SystemAudioCapture | null = this.inner;
    this.inner = null;
    if (inner !== null) {
      inner.stop();
    }
    this.encoder.close();
    this.micAssembler.reset();
    this.innerAssembler.reset();
    this.micQueue = [];
    this.innerQueue = [];
    this.statsValue.level = 0;
  }

  private handleChunk(chunk: Uint8Array, isInner: boolean): void {
    if (!this.running) {
      return;
    }
    const assembler: PcmFrameAssembler = isInner ? this.innerAssembler : this.micAssembler;
    const frames: Uint8Array[] = assembler.push(chunk);
    for (let i = 0; i < frames.length; i++) {
      if (this.source === AudioSource.MIX) {
        if (isInner) {
          this.innerQueue.push(frames[i]);
        } else {
          this.micQueue.push(frames[i]);
        }
        this.drainMixed();
      } else if (isInner === (this.source === AudioSource.INNER)) {
        this.encodeFrame(frames[i]);
      }
    }
  }

  /** 两路都有帧才混一帧；任一路积压超过 4 帧就丢最旧，避免延迟越滚越大 */
  private drainMixed(): void {
    while (this.micQueue.length > 0 && this.innerQueue.length > 0) {
      const mic: Uint8Array | undefined = this.micQueue.shift();
      const inner: Uint8Array | undefined = this.innerQueue.shift();
      if (mic === undefined || inner === undefined) {
        return;
      }
      this.encodeFrame(mixFrames(mic, inner));
    }
    while (this.micQueue.length > 4) {
      this.micQueue.shift();
      this.statsValue.framesDropped++;
    }
    while (this.innerQueue.length > 4) {
      this.innerQueue.shift();
      this.statsValue.framesDropped++;
    }
  }

  private encodeFrame(frame: Uint8Array): void {
    const shaped: Uint8Array = applyGain(frame, this.gain);
    const rms: number = frameRms(shaped);
    this.statsValue.level = Math.max(rms, this.statsValue.level * 0.82);
    this.onLevel(this.statsValue.level);

    const started: number = Date.now();
    const packet: Uint8Array | null = this.encoder.encode(shaped);
    this.statsValue.lastEncodeMs = Date.now() - started;
    if (packet === null) {
      this.statsValue.framesDropped++;
      return;
    }
    this.statsValue.framesEncoded++;
    this.statsValue.bytesEncoded += packet.length;
    this.onOpus(packet, rms);
  }
}