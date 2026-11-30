/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 触感反馈：鸿蒙的 X 轴线性马达
 *
 * 原则：只在"状态真的变了"的地方震，不做装饰性震动。
 * 没有马达的设备（平板、PC 形态）会静默失败，不影响功能。
 */

import { vibrator } from '@kit.SensorServiceKit';
import { Logger } from '../util/Logger';

export class Haptics {
  /** 轻点：切换路线、开关面板 */
  static tap(): void {
    try {
      vibrator.startVibration(
        { type: 'time', duration: 12 },
        { usage: 'touch' }
      ).catch(() => {
        // 设备无马达，忽略
      });
    } catch (error) {
      Logger.warn('haptics tap failed: ' + JSON.stringify(error));
    }
  }

  /** 确认：推流真的起来了 / 断开了 */
  static confirm(): void {
    try {
      vibrator.startVibration(
        { type: 'time', duration: 30 },
        { usage: 'physicalFeedback' }
      ).catch(() => {
      });
    } catch (error) {
      Logger.warn('haptics confirm failed: ' + JSON.stringify(error));
    }
  }
}