/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 权限申请：全部改成"用到才申请"，且必须由用户操作触发。
 * 审核规则：未同意隐私政策前不得申请任何权限；启动即申请是高频驳回点。
 */

import { abilityAccessCtrl, common, Permissions } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { Logger } from '../util/Logger';

export class AppPermissions {
  /** 申请一组权限，全部授予才返回 true */
  static async ensure(context: common.UIAbilityContext, wanted: Permissions[]): Promise<boolean> {
    try {
      const manager: abilityAccessCtrl.AtManager = abilityAccessCtrl.createAtManager();
      // PermissionRequestResult 是 @kit.AbilityKit 的顶层类型，不在 abilityAccessCtrl 命名空间里
      const result = await manager.requestPermissionsFromUser(context, wanted);
      const codes: number[] = result.authResults;
      for (let i = 0; i < codes.length; i++) {
        if (codes[i] !== 0) {
          Logger.warn('permission denied: ' + wanted[i] + ' code=' + codes[i]);
          return false;
        }
      }
      Logger.info('permission granted: ' + wanted.join(','));
      return true;
    } catch (error) {
      const err = error as BusinessError;
      Logger.error('requestPermissions failed: ' + err.code + ' ' + err.message);
      return false;
    }
  }

  /** 推流必需：麦克风 */
  static ensureMicrophone(context: common.UIAbilityContext): Promise<boolean> {
    return AppPermissions.ensure(context, ['ohos.permission.MICROPHONE']);
  }

  /** 蓝牙链路必需：蓝牙（振动权限为 system_grant，装机即授予，不需弹窗） */
  static ensureBluetooth(context: common.UIAbilityContext): Promise<boolean> {
    return AppPermissions.ensure(context, ['ohos.permission.ACCESS_BLUETOOTH']);
  }
}