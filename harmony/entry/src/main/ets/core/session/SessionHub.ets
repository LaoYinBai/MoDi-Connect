/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 会话单例：主界面与自检页共享同一个 SessionController
 *
 * 为什么需要它：ArkUI 的页面在 pushUrl 之后会触发 aboutToDisappear，
 * 若在那里 dispose 控制器，去「我的 → 探测协议」看一眼就会把正在跑的推流掐断。
 */

import { common } from '@kit.AbilityKit';
import { SessionController } from './SessionController';

let shared: SessionController | null = null;

export function sessionController(context: common.Context): SessionController {
  if (shared === null) {
    shared = new SessionController(context);
  }
  return shared;
}

export function currentSession(): SessionController | null {
  return shared;
}

export function disposeSession(): void {
  if (shared !== null) {
    shared.dispose();
    shared = null;
  }
}