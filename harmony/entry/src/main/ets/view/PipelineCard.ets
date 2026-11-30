/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 管线卡：四条路线（扬声器 / 混音 / 虚拟麦克风 / 整活）
 *
 * 版式说明：徽标（如「常用」）放在最下面那一行、电平条右侧，不占标题行的宽度，
 * 否则「虚拟麦克风」这种五字标题会被挤成「虚拟麦…」。
 */

import { Palette, Metrics, Typography } from './Theme';

@Component
export struct PipelineCard {
  @Prop index: number = 0;
  @Prop title: string = '';
  @Prop subtitle: string = '';
  @Prop badge: string = '';
  @Prop active: boolean = false;
  @Prop level: number = 0;
  @Prop available: boolean = true;
  onPick: (index: number) => void = () => {};

  build() {
    Column() {
      Row() {
        Text(this.index.toString().padStart(2, '0'))
          .fontSize(Typography.CAPTION_SIZE)
          .fontWeight(FontWeight.Bold)
          .fontColor(this.active ? Palette.PAPER_LIGHT : Palette.INK_SECOND)
          .textAlign(TextAlign.Center)
          .width(26)
          .height(26)
          .borderRadius(7)
          .backgroundColor(this.active ? Palette.CINNABAR : Palette.PAPER_DEEP)
          .margin({ right: 10 })

        Text(this.title)
          .fontSize(Typography.BODY_SIZE + 1)
          .fontWeight(this.active ? FontWeight.Bold : FontWeight.Medium)
          .fontColor(this.available ? Palette.INK : Palette.INK_MUTED)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
          .layoutWeight(1)
      }
      .width('100%')
      .alignItems(VerticalAlign.Center)

      Text(this.subtitle)
        .fontSize(Typography.CAPTION_SIZE)
        .fontColor(this.available ? Palette.INK_MUTED : Palette.HAIRLINE)
        .maxLines(2)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
        .lineHeight(16)
        .margin({ top: 8 })
        .width('100%')

      Blank()

      // 电平条 + 徽标
      Row() {
        Row() {
          Row()
            .width(this.active ? Math.max(4, Math.min(100, this.level * 130)) + '%' : '0%')
            .height(3)
            .borderRadius(2)
            .backgroundColor(this.active ? Palette.CINNABAR_SOFT : Palette.HAIRLINE_SOFT)
            .animation({ duration: 180, curve: Curve.EaseOut })
        }
        .layoutWeight(1)
        .height(3)
        .borderRadius(2)
        .backgroundColor(Palette.HAIRLINE_SOFT)

        if (this.badge.length > 0) {
          Text(this.badge)
            .fontSize(Typography.CAPTION_SIZE - 2)
            .fontColor(Palette.CINNABAR)
            .margin({ left: 8 })
        }
      }
      .width('100%')
      .alignItems(VerticalAlign.Center)
      .margin({ top: 10 })
    }
    .width('100%')
    .height(112)
    .padding(14)
    .alignItems(HorizontalAlign.Start)
    .borderRadius(Metrics.CARD_RADIUS)
    .backgroundColor(this.active ? Palette.CARD_ACTIVE : Palette.CARD)
    .border({
      width: this.active ? 1.5 : 1,
      color: this.active ? Palette.CINNABAR : Palette.HAIRLINE_SOFT
    })
    .opacity(this.available ? 1 : 0.55)
    .shadow({
      radius: this.active ? 18 : 8,
      color: Palette.SHADOW,
      offsetX: 0,
      offsetY: this.active ? 6 : 3
    })
    .onClick(() => {
      if (this.available) {
        this.onPick(this.index);
      }
    })
  }
}