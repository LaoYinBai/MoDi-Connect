/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 应用元信息：上架材料、隐私政策、关于页共用同一份常量，避免多处改漏。
 */

export class AppInfo {
  /** 应用展示名，需与 AGC 后台、软著登记名一致 */
  static readonly APP_NAME: string = '墨堤互联';
  /** 版本号，需与 AppScope/app.json5 的 versionName 一致 */
  static readonly VERSION_NAME: string = '1.0.0';
  /** 只读的协议版本，仅用于展示 */
  static readonly PROTOCOL_VERSION: string = '0.1.1';
  /**
   * 联系我们。上架审核会核对这个地址能否送达，
   * 已替换为开发者真实邮箱（审核会核对可达性）。
   */
  static readonly CONTACT_EMAIL: string = '13066641941@139.com';
  /** 开源仓库地址（GPL-3.0 要求提供源码获取途径） */
  static readonly SOURCE_URL: string = 'github.com/LaoYinBai/MoDi-Connect';
  /** 隐私政策生效日期 */
  static readonly PRIVACY_UPDATED: string = '2026-11-30';

  static versionLine(): string {
    return AppInfo.VERSION_NAME + '（协议 ' + AppInfo.PROTOCOL_VERSION + '）';
  }
}