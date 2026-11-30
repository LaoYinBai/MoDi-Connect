/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 隐私政策：应用内可随时查看，上架审核会检查"能否在应用内打开"。
 */

import { router } from '@kit.ArkUI';
import { AppInfo } from '../core/util/AppInfo';
import { Logger } from '../core/util/Logger';
import { Metrics, Palette, Typography } from '../view/Theme';
import { InkBackground } from '../view/InkBackground';

interface PolicySection {
  title: string;
  body: string[];
}

const SECTIONS: PolicySection[] = [
  {
    title: '一、我们不收集你的个人信息',
    body: [
      '本应用不需要注册或登录，不收集姓名、手机号、邮箱、身份证号、位置、通讯录、相册等任何个人信息。',
      '应用没有账号体系，也不含统计、广告、推送或崩溃上报 SDK；不会把任何数据上传到我们或第三方的服务器。'
    ]
  },
  {
    title: '二、我们申请的权限及用途',
    body: [
      '麦克风（ohos.permission.MICROPHONE）：仅在你主动点「开始推流」后申请，用于采集你的语音并发送给你自己的电脑。松开推流即停止采集。',
      '蓝牙（ohos.permission.ACCESS_BLUETOOTH）：仅在你主动选择「蓝牙」链路时申请，用于与已配对的电脑建立点对点音频通道。',
      '振动（ohos.permission.VIBRATE）：用于按钮反馈与推流状态提示，属系统级权限，不涉及数据。',
      '系统内录（屏幕与系统音频）：由系统的「共享屏幕」授权弹窗单独征求同意，只有你选择「电脑扬声器」「混音监听」「整活通道」这类需要系统声音的路线时才会触发；本应用不录制、不保存、不上传屏幕画面。'
    ]
  },
  {
    title: '三、网络与连接',
    body: [
      '局域网链路：通过 mDNS 在本地网络发现你电脑上的墨堤接收端，并与其建立 UDP 连接。数据只在你的手机与电脑之间传输，不经过任何中转服务器。',
      '蓝牙链路：通过蓝牙串口协议与已配对的电脑点对点传输。',
      '本应用不访问互联网网站，不上传音频、日志或设备信息。'
    ]
  },
  {
    title: '四、本机存储',
    body: [
      '应用在本机保存少量偏好设置（上次选择的路线、音量增益、纸色档位、上次连接的电脑地址、桌面卡片标识），仅用于下次打开时恢复界面状态。',
      '这些数据只存在你的设备上，卸载应用即随之删除；我们不提供云端同步，也无法获取。'
    ]
  },
  {
    title: '五、第三方组件',
    body: [
      '音频编码使用 Opus 1.5.2（BSD-3-Clause 许可），以 C 源码形式随应用编译，不包含任何数据采集逻辑。',
      '其余功能均基于 HarmonyOS 系统接口实现。'
    ]
  },
  {
    title: '六、未成年人',
    body: [
      '本应用为音频互联工具，不面向未成年人提供专门服务，也不收集任何年龄信息。'
    ]
  },
  {
    title: '七、你的权利',
    body: [
      '你可以随时在「设置 → 应用 → 墨堤互联 → 权限」中关闭麦克风或蓝牙权限，关闭后对应功能即不可用；',
      '你可以随时停止推流，停止后不再采集任何声音；',
      '卸载应用即可删除全部本机数据。'
    ]
  },
  {
    title: '八、联系我们',
    body: [
      '如对隐私政策有疑问，可发邮件至：' + AppInfo.CONTACT_EMAIL,
      '我们会在收到邮件后尽快回复。'
    ]
  }
];

@Entry
@Component
struct Privacy {
  aboutToAppear(): void {
    Logger.info('privacy page opened');
  }

  build() {
    Stack({ alignContent: Alignment.Top }) {
      InkBackground({ paper: Palette.PAPER, light: 0.6 })

      Column() {
        Row() {
          Text('‹')
            .fontSize(26)
            .fontColor(Palette.INK)
            .width(36)
            .onClick(() => {
              this.getUIContext().getRouter().back();
            })
          Text('隐私政策')
            .fontSize(Typography.TITLE_SIZE)
            .fontWeight(FontWeight.Bold)
            .fontColor(Palette.INK)
          Blank()
        }
        .width('100%')
        .padding({ top: 12, bottom: 12 })

        Scroll() {
          Column() {
            Text(AppInfo.APP_NAME + '（HarmonyOS 版）')
              .fontSize(Typography.BODY_SIZE)
              .fontWeight(FontWeight.Medium)
              .fontColor(Palette.INK)
              .width('100%')
            Text('更新日期：' + AppInfo.PRIVACY_UPDATED)
              .fontSize(Typography.CAPTION_SIZE)
              .fontColor(Palette.INK_MUTED)
              .width('100%')
              .margin({ top: 4, bottom: 6 })
            Text('这份政策说明本应用会用到哪些系统能力、数据去了哪里。一句话概况：声音只在你和你的电脑之间流动，我们不收集、不上传、不保存。')
              .fontSize(Typography.LABEL_SIZE)
              .fontColor(Palette.INK_SECOND)
              .lineHeight(21)
              .width('100%')
              .margin({ bottom: 14 })

            ForEach(SECTIONS, (section: PolicySection) => {
              Column() {
                Text(section.title)
                  .fontSize(Typography.BODY_SIZE)
                  .fontWeight(FontWeight.Medium)
                  .fontColor(Palette.INK)
                  .width('100%')
                  .margin({ bottom: 6 })
                ForEach(section.body, (paragraph: string) => {
                  Text(paragraph)
                    .fontSize(Typography.LABEL_SIZE)
                    .fontColor(Palette.INK_SECOND)
                    .lineHeight(21)
                    .width('100%')
                    .margin({ bottom: 8 })
                }, (paragraph: string, index: number) => index + '_' + paragraph.length)
              }
              .alignItems(HorizontalAlign.Start)
              .width('100%')
              .padding(14)
              .backgroundColor(Palette.CARD)
              .borderRadius(Metrics.INNER_RADIUS)
              .border({ width: 1, color: Palette.HAIRLINE_SOFT })
              .margin({ bottom: 10 })
            }, (section: PolicySection) => section.title)

            Text('本政策自 ' + AppInfo.PRIVACY_UPDATED + ' 起生效。如内容更新，会在应用内同步更新日期。')
              .fontSize(Typography.CAPTION_SIZE)
              .fontColor(Palette.INK_MUTED)
              .lineHeight(17)
              .width('100%')
              .margin({ top: 4, bottom: 30 })
          }
          .width('100%')
        }
        .layoutWeight(1)
        .scrollBar(BarState.Off)
        .edgeEffect(EdgeEffect.Spring)
      }
      .width('100%')
      .height('100%')
      .padding({ left: Metrics.PAGE_PADDING, right: Metrics.PAGE_PADDING, top: 8 })
    }
    .width('100%')
    .height('100%')
  }
}