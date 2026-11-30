/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 *
 * 上架合规要点：
 * 1. 启动时不申请任何敏感权限（麦克风/蓝牙都在用户点「开始推流」「连接蓝牙」时才申请），
 *    这是应用商店审核的高频驳回点；
 * 2. 也不在启动时联网，mDNS 搜索只在用户操作后开始；
 * 3. 隐私政策首启弹窗在 Index 页面里，未同意前不进入任何采集/联网流程。
 */

import { AbilityConstant, UIAbility, Want } from '@kit.AbilityKit';
import { window } from '@kit.ArkUI';
import { BusinessError } from '@kit.BasicServicesKit';
import { Logger } from '../core/util/Logger';
import { disposeSession } from '../core/session/SessionHub';
import { AppSettings } from '../core/settings/AppSettings';

export default class EntryAbility extends UIAbility {
  onCreate(want: Want, launchParam: AbilityConstant.LaunchParam): void {
    Logger.info('EntryAbility onCreate');
    // 只读本机偏好设置（不联网、不动权限），界面首帧就能显示上次的路线与增益。
    AppSettings.init(this.context);
  }

  onDestroy(): void {
    disposeSession();
    Logger.info('EntryAbility onDestroy');
  }

  onWindowStageCreate(windowStage: window.WindowStage): void {
    windowStage.loadContent('pages/Index', (err: BusinessError) => {
      if (err.code) {
        Logger.error('loadContent failed: ' + err.code);
        return;
      }
      try {
        const mainWindow: window.Window = windowStage.getMainWindowSync();
        mainWindow.setWindowBackgroundColor('#EFE5D3');
        this.applyImmersive(mainWindow);
      } catch (error) {
        Logger.warn('set window background failed');
      }
    });
  }

  onWindowStageDestroy(): void {
    Logger.info('EntryAbility onWindowStageDestroy');
  }

  onForeground(): void {
  }

  onBackground(): void {
  }

  /**
   * 沉浸式：内容铺到状态栏与导航条底下，两条栏本身透明、图标用墨色。
   * 页面自己按避让区下移正文，所以这里只负责"不留灰边"。
   */
  private applyImmersive(mainWindow: window.Window): void {
    mainWindow.setWindowLayoutFullScreen(true).then(() => {
      const bars: window.SystemBarProperties = {
        statusBarColor: '#00000000',
        navigationBarColor: '#00000000',
        statusBarContentColor: '#1C1A17',
        navigationBarContentColor: '#1C1A17'
      };
      mainWindow.setWindowSystemBarProperties(bars).catch((error: BusinessError) => {
        Logger.warn('set system bar properties failed: ' + error.code);
      });
      Logger.info('immersive layout applied');
    }).catch((error: BusinessError) => {
      Logger.warn('setWindowLayoutFullScreen failed: ' + error.code);
    });
  }
}