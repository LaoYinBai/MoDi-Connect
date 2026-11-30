import { fileIo as fs } from '@kit.CoreFileKit';
import { common } from '@kit.AbilityKit';
import { Logger } from '../util/Logger';

/**
 * 卡片 id 登记表。
 *
 * 为什么不用 preferences：FormExtensionAbility 和主应用可能跑在两个进程里，
 * preferences 是进程内缓存 + 独占文件，跨进程读写不可靠（实测卡片 id 登记丢失，
 * 卡片永远停在"未连接"）。这里用一个纯文本文件，两边都用同步文件 IO，
 * 谁写谁读都立刻可见，代价只有几十字节。
 */
const FILE_NAME: string = 'form_ids.txt';

export class FormRegistry {
  private static filePath(context: common.Context): string {
    return context.filesDir + '/' + FILE_NAME;
  }

  static list(context: common.Context): string[] {
    const path: string = FormRegistry.filePath(context);
    let raw: string = '';
    try {
      raw = fs.readTextSync(path);
    } catch (error) {
      return [];
    }
    if (raw.length === 0) {
      return [];
    }
    const parts: string[] = raw.split('\n');
    const ids: string[] = [];
    for (let i = 0; i < parts.length; i++) {
      const id: string = parts[i].trim();
      if (id.length > 0 && ids.indexOf(id) < 0) {
        ids.push(id);
      }
    }
    return ids;
  }

  static add(context: common.Context, formId: string): void {
    if (formId.length === 0) {
      return;
    }
    const ids: string[] = FormRegistry.list(context);
    if (ids.indexOf(formId) >= 0) {
      return;
    }
    ids.push(formId);
    FormRegistry.write(context, ids);
    Logger.info('form registry add ' + formId + ' -> ' + ids.length);
  }

  static remove(context: common.Context, formId: string): void {
    const ids: string[] = FormRegistry.list(context);
    const kept: string[] = [];
    for (let i = 0; i < ids.length; i++) {
      if (ids[i] !== formId) {
        kept.push(ids[i]);
      }
    }
    FormRegistry.write(context, kept);
    Logger.info('form registry remove ' + formId + ' -> ' + kept.length);
  }

  private static write(context: common.Context, ids: string[]): void {
    const path: string = FormRegistry.filePath(context);
    try {
      const file = fs.openSync(path, fs.OpenMode.READ_WRITE | fs.OpenMode.CREATE | fs.OpenMode.TRUNC);
      fs.writeSync(file.fd, ids.join('\n'));
      fs.closeSync(file);
    } catch (error) {
      Logger.warn('form registry write failed: ' + JSON.stringify(error));
    }
  }
}