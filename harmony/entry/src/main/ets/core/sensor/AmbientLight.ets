/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 环境光：让界面跟着房间的亮度走（鸿蒙端独有体验）
 *
 * 只读光照强度与色温，不涉及任何权限申请。
 * 传感器可能不存在（例如某些平板/PC 形态），失败时静默降级，界面沿用默认纸色。
 */

import { sensor } from '@kit.SensorServiceKit';
import { Logger } from '../util/Logger';

/** 推荐的光照采样间隔：0.5 秒，足够跟上开灯关灯，又不至于耗电 */
const SAMPLE_INTERVAL_NS: number = 500000000;

export class AmbientLight {
  private running: boolean = false;
  private handler: ((lux: number, kelvin: number) => void) | null = null;
  private samples: number = 0;

  start(onChange: (lux: number, kelvin: number) => void): void {
    if (this.running) {
      return;
    }
    this.handler = onChange;
    try {
      sensor.on(sensor.SensorId.AMBIENT_LIGHT, (data: sensor.LightResponse) => {
        const target: ((lux: number, kelvin: number) => void) | null = this.handler;
        if (target === null) {
          return;
        }
        // 色温为可选字段，部分机型不报，按 5000K（中性）处理
        const kelvin: number = data.colorTemperature !== undefined ? data.colorTemperature : 5000;
        this.samples = this.samples + 1;
        if (this.samples % 20 === 1) {
          Logger.info('ambient lux=' + Math.round(data.intensity) + ' k=' + Math.round(kelvin));
        }
        target(data.intensity, kelvin);
      }, { interval: SAMPLE_INTERVAL_NS });
      this.running = true;
      Logger.info('ambient light sensor started');
    } catch (error) {
      Logger.warn('ambient light unavailable: ' + JSON.stringify(error));
      this.running = false;
      this.handler = null;
    }
  }

  stop(): void {
    if (!this.running) {
      return;
    }
    this.running = false;
    this.handler = null;
    try {
      sensor.off(sensor.SensorId.AMBIENT_LIGHT);
    } catch (error) {
      Logger.warn('ambient light stop failed: ' + JSON.stringify(error));
    }
  }

  isRunning(): boolean {
    return this.running;
  }
}