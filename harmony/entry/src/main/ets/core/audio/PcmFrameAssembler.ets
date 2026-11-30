/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * PCM → 定长帧：48 kHz / 16 bit / 单声道 / 20 ms = 960 样本 = 1920 字节
 */

/** 每帧样本数（20ms @ 48kHz） */
export const FRAME_SAMPLES: number = 960;
/** 每帧字节数（16bit 单声道） */
export const FRAME_BYTES: number = FRAME_SAMPLES * 2;
/** 采样率 */
export const SAMPLE_RATE: number = 48000;
/** 声道数 */
export const CHANNELS: number = 1;

/**
 * AudioCapturer 的 readData 块长度不固定，这里累积成严格 1920 字节的帧。
 * 每次返回的都是新分配的副本，调用方可安全地异步持有。
 */
export class PcmFrameAssembler {
  private buffer: Uint8Array = new Uint8Array(FRAME_BYTES);
  private filled: number = 0;

  push(chunk: Uint8Array): Uint8Array[] {
    const frames: Uint8Array[] = [];
    let offset: number = 0;
    while (offset < chunk.length) {
      const room: number = FRAME_BYTES - this.filled;
      const take: number = Math.min(room, chunk.length - offset);
      this.buffer.set(chunk.subarray(offset, offset + take), this.filled);
      this.filled += take;
      offset += take;
      if (this.filled === FRAME_BYTES) {
        const frame: Uint8Array = new Uint8Array(FRAME_BYTES);
        frame.set(this.buffer, 0);
        frames.push(frame);
        this.filled = 0;
      }
    }
    return frames;
  }

  reset(): void {
    this.filled = 0;
  }

  pendingBytes(): number {
    return this.filled;
  }
}

/** 对一帧 int16le 施加线性增益，返回新数组（增益为 1 时原样返回） */
export function applyGain(frame: Uint8Array, gain: number): Uint8Array {
  if (Math.abs(gain - 1.0) < 0.001) {
    return frame;
  }
  const out: Uint8Array = new Uint8Array(frame.length);
  const src: DataView = new DataView(frame.buffer, frame.byteOffset, frame.byteLength);
  const dst: DataView = new DataView(out.buffer, out.byteOffset, out.byteLength);
  const count: number = frame.length >> 1;
  for (let i = 0; i < count; i++) {
    let value: number = src.getInt16(i * 2, true) * gain;
    if (value > 32767) {
      value = 32767;
    } else if (value < -32768) {
      value = -32768;
    }
    dst.setInt16(i * 2, Math.round(value), true);
  }
  return out;
}

/** 计算一帧的 RMS 电平（0..1） */
export function frameRms(frame: Uint8Array): number {
  const view: DataView = new DataView(frame.buffer, frame.byteOffset, frame.byteLength);
  const count: number = frame.length >> 1;
  if (count === 0) {
    return 0;
  }
  let sum: number = 0;
  for (let i = 0; i < count; i++) {
    const sample: number = view.getInt16(i * 2, true) / 32768.0;
    sum += sample * sample;
  }
  return Math.sqrt(sum / count);
}

/**
 * 双声道 int16le 交织 → 单声道 int16le（左右取平均）。
 * 系统内录通常给 48kHz 双声道，本应用整条链路是单声道，先下混再组帧。
 */
export function downmixStereoToMono(chunk: Uint8Array): Uint8Array {
  const pairs: number = chunk.length >> 2;
  const out: Uint8Array = new Uint8Array(pairs * 2);
  const src: DataView = new DataView(chunk.buffer, chunk.byteOffset, chunk.byteLength);
  const dst: DataView = new DataView(out.buffer, out.byteOffset, out.byteLength);
  for (let i = 0; i < pairs; i++) {
    const left: number = src.getInt16(i * 4, true);
    const right: number = src.getInt16(i * 4 + 2, true);
    let mixed: number = (left + right) / 2;
    if (mixed > 32767) {
      mixed = 32767;
    } else if (mixed < -32768) {
      mixed = -32768;
    }
    dst.setInt16(i * 2, Math.round(mixed), true);
  }
  return out;
}

/** 两帧同长度 int16le 相加（各占一半，避免削波），返回新数组 */
export function mixFrames(a: Uint8Array, b: Uint8Array): Uint8Array {
  const count: number = Math.min(a.length, b.length) >> 1;
  const out: Uint8Array = new Uint8Array(count * 2);
  const va: DataView = new DataView(a.buffer, a.byteOffset, a.byteLength);
  const vb: DataView = new DataView(b.buffer, b.byteOffset, b.byteLength);
  const vo: DataView = new DataView(out.buffer, out.byteOffset, out.byteLength);
  for (let i = 0; i < count; i++) {
    let value: number = (va.getInt16(i * 2, true) + vb.getInt16(i * 2, true)) / 2;
    if (value > 32767) {
      value = 32767;
    } else if (value < -32768) {
      value = -32768;
    }
    vo.setInt16(i * 2, Math.round(value), true);
  }
  return out;
}