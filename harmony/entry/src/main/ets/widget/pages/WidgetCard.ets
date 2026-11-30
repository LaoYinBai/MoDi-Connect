/**
 * 桌面服务卡片（2×2）。
 *
 * 它没法自己推流——推流要麦克风、要长时任务，只能由应用本体来做。
 * 所以卡片只做三件事：显示现在的状态、显示当前路线和时长、点一下把应用拉起来。
 */
const storageUpdateByMsg: LocalStorage = new LocalStorage();

@Entry(storageUpdateByMsg)
@Component
struct WidgetCard {
  @LocalStorageProp('status') status: string = '未连接';
  @LocalStorageProp('route') route: string = '虚拟麦克风';
  @LocalStorageProp('time') time: string = '';
  @LocalStorageProp('live') live: string = '0';

  @Builder
  TinyLabel(text: string) {
    Text(text)
      .fontSize(9)
      .fontColor('#93887A')
      .letterSpacing(2)
  }

  build() {
    Column() {
      Row() {
        Text('墨')
          .width(20)
          .height(20)
          .fontSize(13)
          .fontColor('#F7F0E3')
          .textAlign(TextAlign.Center)
          .backgroundColor('#9C2B1D')
          .borderRadius(4)
        Text('墨堤互联')
          .fontSize(13)
          .fontColor('#1C1A17')
          .fontWeight(FontWeight.Medium)
          .margin({ left: 6 })
        Blank()
        Row()
          .width(6)
          .height(6)
          .borderRadius(3)
          .backgroundColor(this.live === '1' ? '#3F7A52' : '#93887A')
      }
      .width('100%')

      Blank()

      Text(this.status)
        .fontSize(22)
        .fontColor('#1C1A17')
        .fontWeight(FontWeight.Medium)
        .width('100%')

      Text(this.time.length > 0 ? (this.route + ' · ' + this.time) : this.route)
        .fontSize(11)
        .fontColor('#57503F')
        .width('100%')
        .margin({ top: 4 })
        .maxLines(1)
        .textOverflow({ overflow: TextOverflow.Ellipsis })

      Blank()

      Row() {
        this.TinyLabel(this.live === '1' ? '正在推流' : '点一下打开')
        Blank()
        Text('打开')
          .fontSize(12)
          .fontColor('#9C2B1D')
          .padding({ left: 10, right: 10, top: 4, bottom: 4 })
          .borderRadius(10)
          .borderWidth(1)
          .borderColor('#D9CBB2')
          .onClick(() => {
            postCardAction(this, {
              action: 'call',
              bundleName: 'com.modi.connect.harmony',
              moduleName: 'entry',
              abilityName: 'EntryAbility',
              params: {
                from: 'widget'
              }
            });
          })
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .padding(14)
    .backgroundColor('#F6EFE2')
    .borderRadius(16)
  }
}