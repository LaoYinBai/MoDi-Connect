/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 日志：hilog + 内存环形缓冲（供界面显示最近事件）
 */

import { hilog } from '@kit.PerformanceAnalysisKit';

const DOMAIN: number = 0x4d4f;
const TAG: string = 'MoDiConnect';
const RING_SIZE: number = 200;

export class Logger {
  private static ring: string[] = [];

  private static stamp(): string {
    const d: Date = new Date();
    const hh: string = d.getHours() < 10 ? '0' + d.getHours() : '' + d.getHours();
    const mm: string = d.getMinutes() < 10 ? '0' + d.getMinutes() : '' + d.getMinutes();
    const ss: string = d.getSeconds() < 10 ? '0' + d.getSeconds() : '' + d.getSeconds();
    return hh + ':' + mm + ':' + ss;
  }

  private static remember(level: string, message: string): void {
    const line: string = Logger.stamp() + ' ' + level + ' ' + message;
    Logger.ring.push(line);
    while (Logger.ring.length > RING_SIZE) {
      Logger.ring.shift();
    }
  }

  static info(message: string): void {
    Logger.remember('I', message);
    hilog.info(DOMAIN, TAG, '%{public}s', message);
  }

  static warn(message: string): void {
    Logger.remember('W', message);
    hilog.warn(DOMAIN, TAG, '%{public}s', message);
  }

  static error(message: string): void {
    Logger.remember('E', message);
    hilog.error(DOMAIN, TAG, '%{public}s', message);
  }

  static recent(count: number): string[] {
    const start: number = Math.max(0, Logger.ring.length - count);
    return Logger.ring.slice(start);
  }

  static clear(): void {
    Logger.ring = [];
  }
}