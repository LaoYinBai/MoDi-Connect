/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 麦克风采集：AudioCapturer(readData) → 原始 PCM 回调
 */

import { audio } from '@kit.AudioKit';
import { Logger } from '../util/Logger';
import { SAMPLE_RATE, CHANNELS } from './PcmFrameAssembler';

export class AudioCapture {
  private capturer: audio.AudioCapturer | null = null;
  private running: boolean = false;
  private onPcm: (chunk: Uint8Array) => void;

  constructor(onPcm: (chunk: Uint8Array) => void) {
    this.onPcm = onPcm;
  }

  isRunning(): boolean {
    return this.running;
  }

  async start(): Promise<void> {
    if (this.running) {
      return;
    }
    const streamInfo: audio.AudioStreamInfo = {
      samplingRate: audio.AudioSamplingRate.SAMPLE_RATE_48000,
      channels: audio.AudioChannel.CHANNEL_1,
      sampleFormat: audio.AudioSampleFormat.SAMPLE_FORMAT_S16LE,
      encodingType: audio.AudioEncodingType.ENCODING_TYPE_RAW
    };
    const capturerInfo: audio.AudioCapturerInfo = {
      source: audio.SourceType.SOURCE_TYPE_MIC,
      capturerFlags: 0
    };
    const options: audio.AudioCapturerOptions = {
      streamInfo: streamInfo,
      capturerInfo: capturerInfo
    };

    const capturer: audio.AudioCapturer = await audio.createAudioCapturer(options);
    capturer.on('readData', (buffer: ArrayBuffer) => {
      // 注意：readData 回调内不得再调用 AudioCapturer 接口，只做数据搬运。
      if (this.running && buffer.byteLength > 0) {
        this.onPcm(new Uint8Array(buffer));
      }
    });
    capturer.on('audioInterrupt', (event: audio.InterruptEvent) => {
      Logger.warn('capturer interrupt: hintType=' + event.hintType + ' forceType=' + event.forceType);
    });
    

    // 先置运行态再 start：readData 可能在 start 返回后立刻到达，
    // 若此刻 running 仍为 false，头几帧会被误丢。
    this.capturer = capturer;
    this.running = true;
    try {
      await capturer.start();
    } catch (err) {
      this.running = false;
      this.capturer = null;
      try {
        await capturer.release();
      } catch (releaseError) {
        Logger.warn('capturer release after start failure: ' + JSON.stringify(releaseError));
      }
      Logger.error('audio capture start failed: ' + JSON.stringify(err));
      throw new Error('audio capture start failed');
    }
    Logger.info('audio capture started: ' + SAMPLE_RATE + 'Hz/' + CHANNELS + 'ch/S16LE');
  }

  async stop(): Promise<void> {
    this.running = false;
    const capturer: audio.AudioCapturer | null = this.capturer;
    this.capturer = null;
    if (capturer === null) {
      return;
    }
    try {
      await capturer.stop();
    } catch (err) {
      Logger.warn('capturer stop failed: ' + JSON.stringify(err));
    }
    try {
      await capturer.release();
    } catch (err) {
      Logger.warn('capturer release failed: ' + JSON.stringify(err));
    }
    Logger.info('audio capture stopped');
  }
}