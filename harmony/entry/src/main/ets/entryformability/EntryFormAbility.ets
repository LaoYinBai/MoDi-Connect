import { formBindingData, FormExtensionAbility, formInfo, formProvider } from '@kit.FormKit';
import { Want } from '@kit.AbilityKit';
import { FormRegistry } from '../core/settings/FormRegistry';
import { Logger } from '../core/util/Logger';

/**
 * 服务卡片的生命周期入口。
 *
 * 卡片数据由应用本体在推流状态变化时 push 过来（formProvider.updateForm），
 * 这里只负责：第一次添加时给出初始数据并登记 id、系统定时刷新时回读一次、移除时清理登记。
 *
 * 注意：onAddForm 必须是同步返回 FormBindingData（基类签名如此），
 * 所以登记 id 用同步文件 IO 的 FormRegistry，不能用需要 await 的 preferences。
 */
export default class EntryFormAbility extends FormExtensionAbility {
  onAddForm(want: Want): formBindingData.FormBindingData {
    const formId = readFormId(want);
    FormRegistry.add(this.context, formId);
    Logger.info('form added: ' + formId);
    return formBindingData.createFormBindingData(initialData());
  }

  onUpdateForm(formId: string): void {
    const data = formBindingData.createFormBindingData(initialData());
    formProvider.updateForm(formId, data)
      .then(() => {
        Logger.info('form refreshed by system: ' + formId);
      })
      .catch((error: Error) => {
        Logger.warn('form update failed: ' + JSON.stringify(error));
      });
  }

  onFormEvent(formId: string, message: string): void {
    Logger.info('form event: ' + formId + ' ' + message);
  }

  onRemoveForm(formId: string): void {
    FormRegistry.remove(this.context, formId);
  }

  onAcquireFormState(want: Want): formInfo.FormState {
    return formInfo.FormState.READY;
  }
}

/** want.parameters 里拿卡片 id。 */
function readFormId(want: Want): string {
  const params = want.parameters;
  if (params === undefined) {
    return '';
  }
  const raw = params[formInfo.FormParam.IDENTITY_KEY];
  if (raw === undefined || raw === null) {
    return '';
  }
  return raw.toString();
}

/** 卡片初始状态：应用没在跑的时候就是"未连接"。 */
function initialData(): Record<string, Object> {
  const data: Record<string, Object> = {
    'status': '未连接',
    'route': '虚拟麦克风',
    'time': '',
    'live': '0'
  };
  return data;
}