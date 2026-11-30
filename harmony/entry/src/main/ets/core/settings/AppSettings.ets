/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 本地设置：路线、增益、上次设备（preferences 持久化）
 */

import { preferences } from '@kit.ArkData';
import { common } from '@kit.AbilityKit';
import { Logger } from '../util/Logger';
import { RouteMode } from '../protocol/Messages';

const STORE_NAME: string = 'modi_settings';
const KEY_ROUTE: string = 'route';
const KEY_GAIN: string = 'gain';
const KEY_TONE: string = 'tone';
const KEY_LAST_DEVICE: string = 'last_device';
const KEY_LAST_HOST: string = 'last_host';
const KEY_FORM_IDS: string = 'form_ids';
const KEY_PRIVACY: string = 'privacy_agreed';

export class AppSettings {
  private static store: preferences.Preferences | null = null;
  private static route: number = RouteMode.VIRTUAL_MIC;
  private static gain: number = 1.0;
  private static tone: number = 1;
  private static lastDevice: string = '';
  private static lastHost: string = '';
  private static formIds: string = '';
  private static privacyAgreed: boolean = false;
  private static initialized: boolean = false;
  private static initializing: Promise<void> | null = null;

  static async init(context: common.Context): Promise<void> {
    if (AppSettings.initialized) {
      return;
    }
    if (AppSettings.initializing !== null) {
      await AppSettings.initializing;
      return;
    }
    AppSettings.initializing = AppSettings.load(context);
    await AppSettings.initializing;
    AppSettings.initializing = null;
  }

  private static async load(context: common.Context): Promise<void> {
    try {
      const store: preferences.Preferences = await preferences.getPreferences(context, STORE_NAME);
      AppSettings.store = store;
      AppSettings.route = store.getSync(KEY_ROUTE, RouteMode.VIRTUAL_MIC) as number;
      AppSettings.gain = store.getSync(KEY_GAIN, 1.0) as number;
      AppSettings.tone = store.getSync(KEY_TONE, 1) as number;
      AppSettings.lastDevice = store.getSync(KEY_LAST_DEVICE, '') as string;
      AppSettings.lastHost = store.getSync(KEY_LAST_HOST, '') as string;
      AppSettings.formIds = store.getSync(KEY_FORM_IDS, '') as string;
      AppSettings.privacyAgreed = store.getSync(KEY_PRIVACY, false) as boolean;
      if (!RouteMode.isValid(AppSettings.route)) {
        AppSettings.route = RouteMode.VIRTUAL_MIC;
      }
      if (AppSettings.gain < 0.2 || AppSettings.gain > 3.0) {
        AppSettings.gain = 1.0;
      }
      Logger.info('settings loaded: route=' + AppSettings.route + ' gain=' + AppSettings.gain);
    } catch (err) {
      Logger.error('settings init failed: ' + JSON.stringify(err));
    }
    AppSettings.initialized = true;
  }

  static getRoute(): number {
    return AppSettings.route;
  }

  static getGain(): number {
    return AppSettings.gain;
  }

  /** 是否已同意隐私政策；未同意时不允许申请任何权限、不允许联网 */
  static isPrivacyAgreed(): boolean {
    return AppSettings.privacyAgreed;
  }

  static async setPrivacyAgreed(): Promise<void> {
    AppSettings.privacyAgreed = true;
    await AppSettings.put(KEY_PRIVACY, true);
  }
  static getTone(): number {
    return AppSettings.tone;
  }

  static async setTone(tone: number): Promise<void> {
    AppSettings.tone = tone;
    await AppSettings.put(KEY_TONE, tone);
  }

  static getLastDevice(): string {
    return AppSettings.lastDevice;
  }

  static getLastHost(): string {
    return AppSettings.lastHost;
  }

  static async setRoute(route: number): Promise<void> {
    AppSettings.route = route;
    await AppSettings.put(KEY_ROUTE, route);
  }

  static async setGain(gain: number): Promise<void> {
    AppSettings.gain = gain;
    await AppSettings.put(KEY_GAIN, gain);
  }

  static async setLastPeer(name: string, host: string): Promise<void> {
    AppSettings.lastDevice = name;
    AppSettings.lastHost = host;
    await AppSettings.put(KEY_LAST_DEVICE, name);
    await AppSettings.put(KEY_LAST_HOST, host);
  }

  /** 桌面卡片 id 列表（逗号分隔），应用侧推送状态时要用。 */
  static getFormIds(): string[] {
    const out: string[] = [];
    if (AppSettings.formIds.length === 0) {
      return out;
    }
    const parts: string[] = AppSettings.formIds.split(',');
    for (let i = 0; i < parts.length; i++) {
      const one: string = parts[i].trim();
      if (one.length > 0) {
        out.push(one);
      }
    }
    return out;
  }

  static addFormId(formId: string): void {
    const ids: string[] = AppSettings.getFormIds();
    if (ids.indexOf(formId) >= 0) {
      return;
    }
    ids.push(formId);
    AppSettings.formIds = ids.join(',');
    AppSettings.put(KEY_FORM_IDS, AppSettings.formIds);
  }

  static removeFormId(formId: string): void {
    const ids: string[] = AppSettings.getFormIds();
    const index: number = ids.indexOf(formId);
    if (index < 0) {
      return;
    }
    ids.splice(index, 1);
    AppSettings.formIds = ids.join(',');
    AppSettings.put(KEY_FORM_IDS, AppSettings.formIds);
  }

  private static async put(key: string, value: preferences.ValueType): Promise<void> {
    const store: preferences.Preferences | null = AppSettings.store;
    if (store === null) {
      return;
    }
    try {
      await store.put(key, value);
      await store.flush();
    } catch (err) {
      Logger.error('settings put ' + key + ' failed: ' + JSON.stringify(err));
    }
  }
}