/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 协议自检：用官方 0.1.1 二进制生成的黄金向量，逐条比对本机实现
 */

import { GoldenResult, runProtocolSelfTest } from '../core/protocol/GoldenVectors';
import { Palette, Metrics, Typography } from '../view/Theme';
import { InkBackground } from '../view/InkBackground';

@Entry
@Component
struct SelfTest {
  @State results: GoldenResult[] = [];
  @State passed: number = 0;
  @State total: number = 0;
  @State running: boolean = false;

  aboutToAppear(): void {
    this.run();
  }

  private run(): void {
    this.running = true;
    const list: GoldenResult[] = runProtocolSelfTest();
    let ok: number = 0;
    for (let i = 0; i < list.length; i++) {
      if (list[i].passed) {
        ok++;
      }
    }
    this.results = list;
    this.passed = ok;
    this.total = list.length;
    this.running = false;
  }

  build() {
    Stack({ alignContent: Alignment.TopStart }) {
      InkBackground()

      Column() {
        Row() {
          Text('‹')
            .fontSize(26)
            .fontColor(Palette.INK)
            .width(36)
            .onClick(() => {
              this.getUIContext().getRouter().back();
            })
          Column() {
            Text('协议自检')
              .fontSize(Typography.TITLE_SIZE)
              .fontWeight(FontWeight.Bold)
              .fontColor(Palette.INK)
            Text('MoDi Protocol 0.1.1 · 黄金向量')
              .fontSize(Typography.CAPTION_SIZE)
              .fontColor(Palette.INK_MUTED)
              .margin({ top: 2 })
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          .margin({ left: 6 })

          Text(this.passed + ' / ' + this.total)
            .fontSize(Typography.BODY_SIZE)
            .fontWeight(FontWeight.Medium)
            .fontColor(this.passed === this.total && this.total > 0 ? Palette.LIVE : Palette.ERROR)
        }
        .width('100%')
        .padding({ top: 12, bottom: 12 })
        .alignItems(VerticalAlign.Center)

        Text('这些字节来自官方 modi-protocol-jvm-0.1.1.jar 的真实输出。全部通过，说明鸿蒙端的包头、握手与断连报文与电脑端逐字节一致。')
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.INK_MUTED)
          .lineHeight(18)
          .width('100%')
          .margin({ bottom: 12 })

        List({ space: 8 }) {
          ForEach(this.results, (item: GoldenResult) => {
            ListItem() {
              Column() {
                Row() {
                  Text(item.passed ? '通过' : '失败')
                    .fontSize(Typography.CAPTION_SIZE - 1)
                    .fontColor(item.passed ? Palette.LIVE : Palette.ERROR)
                    .padding({ left: 6, right: 6, top: 2, bottom: 2 })
                    .borderRadius(4)
                    .backgroundColor(item.passed ? '#E4EDE5' : Palette.CINNABAR_WASH)
                    .margin({ right: 8 })
                  Text(item.name)
                    .fontSize(Typography.LABEL_SIZE)
                    .fontWeight(FontWeight.Medium)
                    .fontColor(Palette.INK)
                    .layoutWeight(1)
                    .maxLines(1)
                    .textOverflow({ overflow: TextOverflow.Ellipsis })
                }
                .width('100%')
                .alignItems(VerticalAlign.Center)

                Text('期望 ' + item.expected)
                  .fontSize(9)
                  .fontColor(Palette.INK_MUTED)
                  .maxLines(1)
                  .textOverflow({ overflow: TextOverflow.Ellipsis })
                  .margin({ top: 6 })
                  .width('100%')
                Text('实际 ' + item.actual)
                  .fontSize(9)
                  .fontColor(item.passed ? Palette.INK_MUTED : Palette.ERROR)
                  .maxLines(2)
                  .textOverflow({ overflow: TextOverflow.Ellipsis })
                  .margin({ top: 2 })
                  .width('100%')

                if (item.detail.length > 0) {
                  Text(item.detail)
                    .fontSize(Typography.CAPTION_SIZE - 1)
                    .fontColor(Palette.INK_MUTED)
                    .margin({ top: 4 })
                    .width('100%')
                }
              }
              .width('100%')
              .padding(12)
              .borderRadius(Metrics.INNER_RADIUS)
              .backgroundColor(Palette.CARD)
              .border({ width: 1, color: Palette.HAIRLINE_SOFT })
            }
          }, (item: GoldenResult) => item.name)
        }
        .layoutWeight(1)
        .scrollBar(BarState.Off)

        Row() {
          Text('再跑一次')
            .fontSize(Typography.BODY_SIZE)
            .fontWeight(FontWeight.Medium)
            .fontColor(Palette.PAPER_LIGHT)
            .textAlign(TextAlign.Center)
            .width('100%')
        }
        .height(48)
        .borderRadius(24)
        .backgroundColor(Palette.INK)
        .margin({ top: 12, bottom: 18 })
        .onClick(() => {
          this.run();
        })
      }
      .width('100%')
      .height('100%')
      .padding({ left: Metrics.PAGE_PADDING, right: Metrics.PAGE_PADDING })
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Palette.PAPER)
  }
}