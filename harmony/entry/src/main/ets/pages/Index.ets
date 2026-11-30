/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 主界面：链路入口 / 四条声之路 / 设备与推流控制
 */

import { common } from '@kit.AbilityKit';
import { SessionController, SessionSnapshot, SessionState, LinkKind } from '../core/session/SessionController';
import { sessionController } from '../core/session/SessionHub';
import { RouteMode } from '../core/protocol/Messages';
import { AUDIO_PORT } from '../core/protocol/Protocol';
import { scanBarcode, scanCore } from '@kit.ScanKit';
import { BtDevice } from '../core/bluetooth/BtLink';
import { DiscoveredDevice } from '../core/net/Discovery';
import { Logger } from '../core/util/Logger';
import { AppSettings } from '../core/settings/AppSettings';
import { AppInfo } from '../core/util/AppInfo';
import { AppPermissions } from '../core/permissions/AppPermissions';
import { Haptics } from '../core/util/Haptics';
import { AmbientLight } from '../core/sensor/AmbientLight';
import { window } from '@kit.ArkUI';
import {
  Palette,
  Metrics,
  Typography,
  formatBitrate,
  formatClock,
  formatCount,
  lightLevel,
  paperForLight,
  paperTone
} from '../view/Theme';
import { InkBackground } from '../view/InkBackground';
import { PipelineCard } from '../view/PipelineCard';

interface RouteSpec {
  index: number;
  title: string;
  subtitle: string;
  badge: string;
  enabled: boolean;
}

const ROUTE_SPECS: RouteSpec[] = [
  { index: 0, title: '电脑扬声器', subtitle: '手机上的声音，从电脑的喇叭里放出来', badge: '', enabled: true },
  { index: 1, title: '混音监听', subtitle: '声音同时给电脑和手机，边放边听', badge: '', enabled: true },
  { index: 2, title: '虚拟麦克风', subtitle: '电脑把手机当成一支麦克风', badge: '常用', enabled: true },
  { index: 3, title: '整活通道', subtitle: '把声音塞进会议、直播或游戏语音', badge: '', enabled: true }
];

@Entry
@Component
struct Index {
  @State snap: SessionSnapshot = new SessionSnapshot();
  @State showDevices: boolean = false;
  @State showGain: boolean = false;
  @State showAbout: boolean = false;
  @State showBluetooth: boolean = false;
  @State showUsb: boolean = false;
  @State manualIp: string = '';
  /** 是否已读完「是否同意隐私政策」的判断（未读完前不显示弹窗，避免启动闪一下） */
  @State privacyReady: boolean = false;
  /** 用户是否已同意隐私政策；未同意时不允许申请权限、不允许联网 */
  @State privacyAgreed: boolean = true;
  /** 环境光：夜里纸压暗、正午纸透亮 */
  @State lux: number = 120;
  @State kelvin: number = 5000;
  @State tone: number = 1;
  /** 沉浸式布局下状态栏占用的高度（vp），由窗口避让区算出 */
  @State statusBarHeight: number = 0;
  private controller: SessionController | null = null;
  private ambient: AmbientLight = new AmbientLight();

  aboutToAppear(): void {
    const context: common.UIAbilityContext = this.getUIContext().getHostContext() as common.UIAbilityContext;
    const controller: SessionController = sessionController(context);
    controller.bind(() => {
      const previous: SessionState = this.snap.state;
      const next: SessionSnapshot = controller.snapshot();
      this.snap = next;
      if (previous !== next.state) {
        if (next.state === SessionState.STREAMING) {
          Haptics.confirm();
        } else if (previous === SessionState.STREAMING) {
          Haptics.tap();
        }
      }
    });
    this.controller = controller;
    this.snap = controller.snapshot();
    this.measureStatusBar(context);
    this.tone = AppSettings.getTone();
    // 冷启动时 preferences 还没加载完，等它读完再把纸色补上
    void AppSettings.init(context).then(() => {
      this.tone = AppSettings.getTone();
      this.privacyAgreed = AppSettings.isPrivacyAgreed();
      this.privacyReady = true;
    });
    this.ambient.start((lux: number, kelvin: number) => {
      this.lux = lux;
      this.kelvin = kelvin;
    });
    Logger.info('Index ready');
  }

  /** 沉浸式下页面顶到状态栏后面，量一下状态栏多高，正文往下让开 */
  private measureStatusBar(context: common.UIAbilityContext): void {
    try {
      window.getLastWindow(context).then((win: window.Window) => {
        const area: window.AvoidArea = win.getWindowAvoidArea(window.AvoidAreaType.TYPE_SYSTEM);
        const vp: number = this.getUIContext().px2vp(area.topRect.height);
        this.statusBarHeight = vp > 0 ? vp : 32;
      }).catch((error: Object) => {
        this.statusBarHeight = 32;
        Logger.warn('measure status bar failed: ' + JSON.stringify(error));
      });
    } catch (error) {
      this.statusBarHeight = 32;
      Logger.warn('measure status bar threw: ' + JSON.stringify(error));
    }
  }

  aboutToDisappear(): void {
    this.ambient.stop();
    const controller: SessionController | null = this.controller;
    this.controller = null;
    if (controller !== null) {
      // 只解绑，不 dispose：pushUrl 到自检页时推流要继续跑
      controller.unbind();
    }
  }

  build() {
    Stack({ alignContent: Alignment.Bottom }) {
      InkBackground({ paper: paperTone(paperForLight(this.lux, this.kelvin), this.tone), light: lightLevel(this.lux) })

      Column() {
        Scroll() {
          Column() {
            this.Header()
            this.LinkRow()
            this.DeviceCard()
            this.RouteSection()
            this.TechStrip()
            if (this.snap.state === SessionState.STREAMING) {
              this.LivePanel()
            } else {
              this.HintPanel()
            }
            Blank().height(28)
          }
          .width('100%')
          .padding({
            left: Metrics.PAGE_PADDING,
            right: Metrics.PAGE_PADDING,
            top: 16 + this.statusBarHeight
          })
        }
        .scrollBar(BarState.Off)
        .layoutWeight(1)
        .edgeEffect(EdgeEffect.Spring)

        this.BottomBar()
      }
      .width('100%')
      .height('100%')

      // 纸色档位：浅档罩一层薄白，深档罩一层薄墨，整页一起变，才看得出来
      if (this.tone !== 1) {
        Column()
          .width('100%')
          .height('100%')
          .backgroundColor(this.tone === 2 ? '#1A3A2C1C' : '#10FFFFFF')
          .hitTestBehavior(HitTestMode.None)
      }

      if (this.showDevices) {
        this.DeviceSheet()
      }
      if (this.showGain) {
        this.GainSheet()
      }
      if (this.showAbout) {
        this.AboutSheet()
      }
      if (this.showBluetooth) {
        this.BluetoothSheet()
      }
      if (this.showUsb) {
        this.UsbSheet()
      }

      // 未同意隐私政策前不允许使用任何联网/采集功能
      if (this.privacyReady && !this.privacyAgreed) {
        this.PrivacyGate()
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Palette.PAPER)
  }

  // ── 顶部 ──────────────────────────────────────────────

  @Builder
  Header() {
    Row() {
      Row() {
        Text('墨')
          .fontSize(15)
          .fontWeight(FontWeight.Bold)
          .fontColor(Palette.PAPER_LIGHT)
          .textAlign(TextAlign.Center)
          .width(32)
          .height(32)
          .borderRadius(8)
          .backgroundColor(Palette.CINNABAR)

        Column() {
          Text('墨堤互联')
            .fontSize(20)
            .fontWeight(FontWeight.Bold)
            .fontColor(Palette.INK)
          Text('MoDi Connect · HarmonyOS')
            .fontSize(10)
            .letterSpacing(0.4)
            .fontColor(Palette.INK_MUTED)
            .margin({ top: 1 })
        }
        .alignItems(HorizontalAlign.Start)
        .margin({ left: 10 })
      }

      Blank()

      Row() {
        Row()
          .width(7)
          .height(7)
          .borderRadius(4)
          .backgroundColor(this.stateColor())
          .margin({ right: 6 })
        Text(this.snap.stateText)
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.INK_SECOND)
      }
      .padding({ left: 10, right: 10, top: 6, bottom: 6 })
      .borderRadius(14)
      .backgroundColor(Palette.CARD)
      .border({ width: 1, color: Palette.HAIRLINE_SOFT })
    }
    .width('100%')
    .alignItems(VerticalAlign.Center)
    .padding({ top: 8, bottom: 18 })
  }

  // ── 连线方式 ──────────────────────────────────────────

  @Builder
  LinkRow() {
    Row() {
      this.LinkChip('局域网', LinkKind.LAN)
      this.LinkChip('蓝牙', LinkKind.BLUETOOTH)
      this.LinkChip('USB', LinkKind.USB)
      this.LinkChip('扫码', 'scan')
    }
    .width('100%')
    .padding({ bottom: 16 })
  }

  @Builder
  LinkChip(label: string, kind: string) {
    Text(label)
      .fontSize(Typography.LABEL_SIZE)
      .fontColor(this.snap.linkKind === kind ? Palette.PAPER_LIGHT : Palette.INK_MUTED)
      .padding({ left: 14, right: 14, top: 7, bottom: 7 })
      .borderRadius(15)
      .backgroundColor(this.snap.linkKind === kind ? Palette.INK : Palette.CARD)
      .border({ width: 1, color: this.snap.linkKind === kind ? Palette.INK : Palette.HAIRLINE_SOFT })
      .margin({ right: 8 })
      .onClick(() => {
        if (kind === 'scan') {
          this.scanQr();
          return;
        }
        if (kind === LinkKind.BLUETOOTH) {
          this.openBluetooth();
          return;
        }
        if (kind === LinkKind.USB) {
          this.openUsb();
          return;
        }
        if (this.snap.linkKind !== LinkKind.LAN) {
          this.switchToLan();
        }
      })
  }

  // ── 设备卡 ────────────────────────────────────────────

  @Builder
  DeviceCard() {
    Row() {
      Column() {
        Row() {
          Text(this.snap.deviceName.length > 0 ? this.snap.deviceName : '还没有配对电脑')
            .fontSize(Typography.BODY_SIZE + 2)
            .fontWeight(FontWeight.Medium)
            .fontColor(Palette.INK)
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
            .layoutWeight(1)
          if (this.snap.state === SessionState.DISCOVERING) {
            LoadingProgress()
              .width(18)
              .height(18)
              .color(Palette.CINNABAR)
          }
        }
        .width('100%')

        Text(this.deviceCaption())
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.INK_MUTED)
          .maxLines(2)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
          .lineHeight(16)
          .margin({ top: 5 })
          .width('100%')
      }
      .layoutWeight(1)
      .alignItems(HorizontalAlign.Start)

      Text('换一台')
        .fontSize(Typography.CAPTION_SIZE)
        .fontColor(Palette.CINNABAR)
        .padding({ left: 12, right: 12, top: 7, bottom: 7 })
        .borderRadius(14)
        .backgroundColor(Palette.CINNABAR_WASH)
        .margin({ left: 12 })
        .onClick(() => {
          this.showDevices = true;
        })
    }
    .width('100%')
    .padding(14)
    .borderRadius(Metrics.CARD_RADIUS)
    .backgroundColor(Palette.CARD)
    .border({ width: 1, color: Palette.HAIRLINE_SOFT })
    .alignItems(VerticalAlign.Center)
    .margin({ bottom: 20 })
  }

  private deviceCaption(): string {
    if (this.snap.deviceHost.length > 0) {
      return this.snap.deviceHost + ' · ' + this.snap.stateText;
    }
    if (this.snap.devices.length > 0) {
      return '发现 ' + this.snap.devices.length + ' 台电脑，点「换一台」选择';
    }
    return this.snap.detail;
  }

  // ── 四条路线 ──────────────────────────────────────────

  @Builder
  RouteSection() {
    Row() {
      Text('声 之 路')
        .fontSize(Typography.CAPTION_SIZE + 1)
        .fontWeight(FontWeight.Bold)
        .letterSpacing(3)
        .fontColor(Palette.INK_SECOND)
      Divider()
        .color(Palette.HAIRLINE_SOFT)
        .strokeWidth(1)
        .layoutWeight(1)
        .margin({ left: 12, right: 12 })
      Text('选择声音去哪里')
        .fontSize(Typography.CAPTION_SIZE)
        .fontColor(Palette.INK_MUTED)
    }
    .width('100%')
    .alignItems(VerticalAlign.Center)
    .margin({ bottom: 12 })

    Row() {
      PipelineCard({
        index: 0,
        title: ROUTE_SPECS[0].title,
        subtitle: ROUTE_SPECS[0].subtitle,
        badge: ROUTE_SPECS[0].badge,
        active: this.snap.route === RouteMode.SPEAKER,
        level: this.snap.level,
        available: ROUTE_SPECS[0].enabled,
        onPick: (index: number) => {
          this.pickRoute(index);
        }
      })
        .layoutWeight(1)
        .margin({ right: 6 })

      PipelineCard({
        index: 1,
        title: ROUTE_SPECS[1].title,
        subtitle: ROUTE_SPECS[1].subtitle,
        badge: ROUTE_SPECS[1].badge,
        active: this.snap.route === RouteMode.MIX_MONITOR,
        level: this.snap.level,
        available: ROUTE_SPECS[1].enabled,
        onPick: (index: number) => {
          this.pickRoute(index);
        }
      })
        .layoutWeight(1)
        .margin({ left: 6 })
    }
    .width('100%')
    .alignItems(VerticalAlign.Top)
    .margin({ bottom: 12 })

    Row() {
      PipelineCard({
        index: 2,
        title: ROUTE_SPECS[2].title,
        subtitle: ROUTE_SPECS[2].subtitle,
        badge: ROUTE_SPECS[2].badge,
        active: this.snap.route === RouteMode.VIRTUAL_MIC,
        level: this.snap.level,
        available: ROUTE_SPECS[2].enabled,
        onPick: (index: number) => {
          this.pickRoute(index);
        }
      })
        .layoutWeight(1)
        .margin({ right: 6 })

      PipelineCard({
        index: 3,
        title: ROUTE_SPECS[3].title,
        subtitle: ROUTE_SPECS[3].subtitle,
        badge: ROUTE_SPECS[3].badge,
        active: this.snap.route === RouteMode.PLAYGROUND,
        level: this.snap.level,
        available: ROUTE_SPECS[3].enabled,
        onPick: (index: number) => {
          this.pickRoute(index);
        }
      })
        .layoutWeight(1)
        .margin({ left: 6 })
    }
    .width('100%')
    .alignItems(VerticalAlign.Top)
    .margin({ bottom: 20 })
  }

  private applyTone(tone: number): void {
    if (this.tone === tone) return;
    this.tone = tone;
    void AppSettings.setTone(tone);
    Haptics.tap();
  }

  private pickRoute(index: number): void {
    const controller: SessionController | null = this.controller;
    if (controller === null) {
      return;
    }
    controller.setRoute(index);
    Haptics.tap();
    const names: string[] = ['电脑扬声器', '混音监听', '虚拟麦克风', '整活通道'];
    this.getUIContext().getPromptAction().showToast({ message: '路线已切到「' + names[index] + '」', duration: 1500 });
  }

  // ── 技术参数 ──────────────────────────────────────────

  @Builder
  TechStrip() {
    Row() {
      TechItemView({ label: '采样率', value: '48 kHz' })
      this.TechDivider()
      TechItemView({ label: '编码', value: 'Opus' })
      this.TechDivider()
      TechItemView({ label: '帧长', value: '20 ms' })
      this.TechDivider()
      TechItemView({ label: '链路', value: this.snap.linkKind === LinkKind.BLUETOOTH ? '蓝牙 SPP' : 'UDP 局域网' })
    }
    .width('100%')
    .padding({ top: 12, bottom: 12 })
    .borderRadius(Metrics.INNER_RADIUS)
    .backgroundColor(Palette.CARD)
    .border({ width: 1, color: Palette.HAIRLINE_SOFT })
    .margin({ bottom: 16 })
  }


  @Builder
  TechDivider() {
    Divider()
      .vertical(true)
      .height(22)
      .color(Palette.HAIRLINE_SOFT)
      .strokeWidth(1)
  }

  // ── 运行信息 ──────────────────────────────────────────

  @Builder
  LivePanel() {
    Column() {
      Row() {
        Text('实时')
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.LIVE)
          .padding({ left: 8, right: 8, top: 3, bottom: 3 })
          .borderRadius(4)
          .backgroundColor('#E4EDE5')
        Blank()
        Text(formatClock(this.snap.seconds))
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.INK_MUTED)
      }
      .width('100%')

      Row() {
        LiveStatView({ value: formatBitrate(this.snap.kbps), label: '码率' })
        LiveStatView({ value: formatCount(this.snap.packets), label: '已发送' })
        LiveStatView({ value: '' + this.snap.dropped, label: '丢弃' })
        LiveStatView({ value: this.snap.route === RouteMode.VIRTUAL_MIC ? '麦克风' : '扬声器', label: '输出' })
      }
      .width('100%')
      .margin({ top: 10 })

      // 电平条
      Row() {
        Row()
          .width(Math.max(2, Math.min(100, this.snap.level * 120)) + '%')
          .height(4)
          .borderRadius(2)
          .backgroundColor(Palette.CINNABAR_SOFT)
          .animation({ duration: 120, curve: Curve.EaseOut })
      }
      .width('100%')
      .height(4)
      .borderRadius(2)
      .backgroundColor(Palette.HAIRLINE_SOFT)
      .margin({ top: 14 })
    }
    .width('100%')
    .padding(14)
    .borderRadius(Metrics.CARD_RADIUS)
    .backgroundColor(Palette.CARD)
    .border({ width: 1, color: Palette.HAIRLINE_SOFT })
  }

  /** 提示卡文案：按路线说明用的是麦克风还是系统声音 */
  private hintText(): string {
    if (this.snap.route === 0 || this.snap.route === 3) {
      return '这条路线会把手机里正在播放的声音送去电脑；第一次开始时，系统会问你愿不愿意「共享屏幕」，点允许即可。';
    }
    if (this.snap.route === 1) {
      return '混音监听会把麦克风和手机里的声音一起送去电脑，同样需要在开始推流时允许「共享屏幕」。';
    }
    return '虚拟麦克风只用麦克风，不需要共享屏幕的授权。';
  }

  @Builder
  HintPanel() {
    Column() {
      Text(this.snap.detail)
        .fontSize(Typography.CAPTION_SIZE + 1)
        .fontColor(Palette.INK_SECOND)
        .lineHeight(19)
        .width('100%')
      Text(this.hintText())
        .fontSize(Typography.CAPTION_SIZE)
        .fontColor(Palette.INK_MUTED)
        .lineHeight(17)
        .width('100%')
        .margin({ top: 8 })
    }
    .width('100%')
    .padding(14)
    .borderRadius(Metrics.CARD_RADIUS)
    .backgroundColor(Palette.CARD)
    .border({ width: 1, color: Palette.HAIRLINE_SOFT })
  }

  // ── 底部操作条 ────────────────────────────────────────

  @Builder
  BottomBar() {
    Column() {
      Divider().color(Palette.HAIRLINE).strokeWidth(1)
      Row() {
        Column() {
          Text('音效')
            .fontSize(Typography.CAPTION_SIZE + 1)
            .fontColor(Palette.INK_SECOND)
        }
        .width(56)
        .height(50)
        .justifyContent(FlexAlign.Center)
        .onClick(() => {
          this.showGain = true;
        })

        Row() {
          Text(this.primaryLabel())
            .fontSize(Typography.BODY_SIZE + 1)
            .fontWeight(FontWeight.Medium)
            .fontColor(Palette.PAPER_LIGHT)
            .textAlign(TextAlign.Center)
            .width('100%')
        }
        .height(50)
        .layoutWeight(1.5)
        .borderRadius(25)
        .backgroundColor(this.primaryColor())
        .margin({ left: 14, right: 14 })
        .onClick(() => {
          this.toggleStream();
        })

        Column() {
          Text('我的')
            .fontSize(Typography.CAPTION_SIZE + 1)
            .fontColor(Palette.INK_SECOND)
        }
        .width(56)
        .height(50)
        .justifyContent(FlexAlign.Center)
        .onClick(() => {
          this.showAbout = true;
        })
      }
      .width('100%')
      .padding({ left: Metrics.PAGE_PADDING, right: Metrics.PAGE_PADDING, top: 12, bottom: 12 })
      .alignItems(VerticalAlign.Center)
    }
    .width('100%')
    .backgroundColor(Palette.PAPER_LIGHT)
  }

  private primaryLabel(): string {
    if (this.snap.state === SessionState.STREAMING) {
      return '停 止 推 流';
    }
    if (this.snap.state === SessionState.DISCOVERING || this.snap.state === SessionState.HANDSHAKING) {
      return '取 消';
    }
    return '开 始 推 流';
  }

  private primaryColor(): string {
    if (this.snap.state === SessionState.STREAMING) {
      return Palette.CINNABAR;
    }
    if (this.snap.state === SessionState.DISCOVERING || this.snap.state === SessionState.HANDSHAKING) {
      return Palette.INK_SECOND;
    }
    return Palette.INK;
  }

  private toggleStream(): void {
    const controller: SessionController | null = this.controller;
    if (controller === null) {
      return;
    }
    if (this.snap.state === SessionState.STREAMING ||
      this.snap.state === SessionState.DISCOVERING ||
      this.snap.state === SessionState.HANDSHAKING) {
      controller.stop();
      return;
    }
    if (this.snap.state === SessionState.IDLE || this.snap.state === SessionState.ERROR) {
      this.preparePermission(false).then((ok: boolean) => {
        if (ok) {
          controller.start();
        }
      });
    }
  }

  private stateColor(): string {
    if (this.snap.state === SessionState.STREAMING) {
      return Palette.LIVE;
    }
    if (this.snap.state === SessionState.ERROR) {
      return Palette.ERROR;
    }
    if (this.snap.state === SessionState.DISCOVERING || this.snap.state === SessionState.HANDSHAKING) {
      return Palette.WARN;
    }
    return Palette.INK_MUTED;
  }

  // ── 弹出面板 ──────────────────────────────────────────

  @Builder
  SheetShell(title: string, hint: string) {
    Column() {
      Row()
        .width(38)
        .height(4)
        .borderRadius(2)
        .backgroundColor(Palette.HAIRLINE)
        .margin({ top: 8, bottom: 14 })

      Row() {
        Text(title)
          .fontSize(Typography.TITLE_SIZE)
          .fontWeight(FontWeight.Bold)
          .fontColor(Palette.INK)
        Blank()
        Text('关闭')
          .fontSize(Typography.CAPTION_SIZE + 1)
          .fontColor(Palette.INK_MUTED)
          .onClick(() => {
            this.closeSheets();
          })
      }
      .width('100%')

      if (hint.length > 0) {
        Text(hint)
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.INK_MUTED)
          .lineHeight(17)
          .width('100%')
          .margin({ top: 6 })
      }
    }
    .width('100%')
  }

  @Builder
  PrivacyGate() {
    Column() {
      Column() {
        Text('隐私与权限')
          .fontSize(Typography.TITLE_SIZE)
          .fontWeight(FontWeight.Bold)
          .fontColor(Palette.INK)
          .width('100%')

        Text('开始使用前，请阅读并同意《隐私政策》。本应用不收集个人信息，声音只在你自己的手机与电脑之间传输。')
          .fontSize(Typography.LABEL_SIZE)
          .fontColor(Palette.INK_SECOND)
          .lineHeight(20)
          .width('100%')
          .margin({ top: 10 })

        Text('会用到这些系统能力')
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.INK_MUTED)
          .width('100%')
          .margin({ top: 16, bottom: 6 })

        Column() {
          Text('· 麦克风：推流时采集你的声音，停止推流即停止')
            .fontSize(Typography.CAPTION_SIZE)
            .fontColor(Palette.INK_SECOND)
            .width('100%')
          Text('· 蓝牙：选择蓝牙链路时连接你已配对的电脑')
            .fontSize(Typography.CAPTION_SIZE)
            .fontColor(Palette.INK_SECOND)
            .width('100%')
            .margin({ top: 4 })
          Text('· 系统内录：由系统的共享屏幕弹窗单独征求同意，不录屏、不保存')
            .fontSize(Typography.CAPTION_SIZE)
            .fontColor(Palette.INK_SECOND)
            .width('100%')
            .margin({ top: 4 })
        }
        .alignItems(HorizontalAlign.Start)
        .width('100%')
        .padding(12)
        .backgroundColor(Palette.PAPER)
        .borderRadius(Metrics.INNER_RADIUS)

        Text('查看完整《隐私政策》')
          .fontSize(Typography.LABEL_SIZE)
          .fontColor(Palette.CINNABAR)
          .decoration({ type: TextDecorationType.Underline, color: Palette.CINNABAR })
          .margin({ top: 14 })
          .onClick(() => {
            const router = this.getUIContext().getRouter();
            router.pushUrl({ url: 'pages/Privacy' })
              .then(() => Logger.info('privacy pushUrl ok'))
              .catch((e: Error) => Logger.error('privacy pushUrl failed: ' + e.message));
          })

        Row() {
          Column() {
            Text('不同意，退出')
              .fontSize(Typography.LABEL_SIZE)
              .fontColor(Palette.INK_SECOND)
          }
          .layoutWeight(1)
          .height(46)
          .justifyContent(FlexAlign.Center)
          .borderRadius(23)
          .border({ width: 1, color: Palette.HAIRLINE })
          .onClick(() => {
            this.declinePrivacy();
          })

          Column() {
            Text('同意并继续')
              .fontSize(Typography.LABEL_SIZE)
              .fontWeight(FontWeight.Medium)
              .fontColor(Palette.PAPER_LIGHT)
          }
          .layoutWeight(1)
          .height(46)
          .justifyContent(FlexAlign.Center)
          .borderRadius(23)
          .backgroundColor(Palette.INK)
          .margin({ left: 10 })
          .onClick(() => {
            this.agreePrivacy();
          })
        }
        .width('100%')
        .margin({ top: 18 })
      }
      .width('90%')
      .padding(20)
      .backgroundColor(Palette.PAPER_LIGHT)
      .borderRadius(Metrics.CARD_RADIUS)
      .shadow({ radius: 30, color: Palette.SHADOW, offsetY: 8 })
      .alignItems(HorizontalAlign.Start)
    }
    .width('100%')
    .height('100%')
    .backgroundColor('#CC1C1A17')
    .justifyContent(FlexAlign.Center)
    .alignItems(HorizontalAlign.Center)
  }

  private agreePrivacy(): void {
    this.privacyAgreed = true;
    Haptics.confirm();
    void AppSettings.setPrivacyAgreed();
    Logger.info('privacy agreed');
  }

  private declinePrivacy(): void {
    const context = this.getUIContext().getHostContext() as common.UIAbilityContext;
    this.getUIContext().getPromptAction().showToast({ message: '需要同意隐私政策才能使用', duration: 1500 });
    Haptics.tap();
    Logger.info('privacy declined');
    setTimeout(() => {
      context.terminateSelf();
    }, 900);
  }

  /** 推流前统一处理：隐私同意 + 权限申请（用到才申请） */
  private async preparePermission(withBluetooth: boolean): Promise<boolean> {
    if (!this.privacyAgreed) {
      this.getUIContext().getPromptAction().showToast({ message: '请先同意隐私政策', duration: 1500 });
      return false;
    }
    const context = this.getUIContext().getHostContext() as common.UIAbilityContext;
    if (withBluetooth) {
      const btOk: boolean = await AppPermissions.ensureBluetooth(context);
      if (!btOk) {
        this.getUIContext().getPromptAction().showToast({ message: '没有蓝牙权限，无法使用蓝牙链路', duration: 2000 });
        return false;
      }
    }
    const micOk: boolean = await AppPermissions.ensureMicrophone(context);
    if (!micOk) {
      this.getUIContext().getPromptAction().showToast({ message: '没有麦克风权限，无法推流', duration: 2000 });
      return false;
    }
    return true;
  }

  private openBluetooth(): void {
    if (this.controller === null) {
      return;
    }
    this.controller.listBluetoothDevices();
    this.closeSheets();
    this.showBluetooth = true;
  }

  private connectBt(device: BtDevice): void {
    if (this.controller === null) {
      return;
    }
    this.closeSheets();
    this.preparePermission(true).then((ok: boolean) => {
      if (ok && this.controller !== null) {
        this.controller.startBluetooth(device);
      }
    });
  }

  private openUsb(): void {
    this.closeSheets();
    this.showUsb = true;
  }

  private startUsb(): void {
    if (this.controller === null) {
      return;
    }
    this.closeSheets();
    if (this.snap.state === SessionState.STREAMING) {
      return;
    }
    this.controller.start();
  }

  private switchToLan(): void {
    if (this.controller === null) {
      return;
    }
    if (this.snap.state === SessionState.STREAMING ||
      this.snap.state === SessionState.HANDSHAKING ||
      this.snap.state === SessionState.DISCOVERING) {
      this.controller.stop().then(() => {
        if (this.controller !== null) {
          this.controller.start();
        }
      });
      return;
    }
    this.controller.start();
  }

  private async scanQr(): Promise<void> {
    try {
      const context = this.getUIContext().getHostContext() as common.UIAbilityContext;
      const options: scanBarcode.ScanOptions = {
        scanTypes: [scanCore.ScanType.QR_CODE],
        enableMultiMode: false
      };
      const result = await scanBarcode.startScanForResult(context, options);
      this.handleScanned(result.originalValue);
    } catch (err) {
      this.getUIContext().getPromptAction().showToast({
        message: '没有扫到内容',
        duration: 1800
      });
    }
  }

  /** 二维码内容分三种：MoDi 的 Wi-Fi Direct 配对码 / 纯 IP / modi://lan/<ip> */
  private handleScanned(text: string): void {
    const raw: string = text.trim();
    if (raw.length === 0) {
      return;
    }

    // 1) 纯 IP：我们自己生成的局域网地址码
    const ipPattern = /^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$/;
    if (ipPattern.test(raw)) {
      this.connectManualIp(raw);
      return;
    }

    // 2) modi://lan/192.168.1.20
    if (raw.indexOf('modi://lan/') === 0) {
      this.connectManualIp(raw.substring('modi://lan/'.length));
      return;
    }

    // 3) 官方客户端的 Wi-Fi Direct 配对码（内容里带配对 token）
    const lower: string = raw.toLowerCase();
    if (lower.indexOf('token') >= 0 || lower.indexOf('modi') >= 0) {
      this.getUIContext().getPromptAction().showToast({
        message: '这是墨堤电脑端的「扫码直连」配对码（Wi-Fi Direct）。鸿蒙三方应用没有 WLAN P2P 权限，走不了这条路——改用局域网或蓝牙就能连上这台电脑',
        duration: 5000
      });
      return;
    }

    // 4) 内容里夹着 IP（不少配对码会把地址一起写进去），直接拿来连
    const ipInText = /(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})/.exec(raw);
    if (ipInText !== null) {
      this.connectManualIp(ipInText[1]);
      return;
    }

    // 5) 还是认不出来：把原文说出来，别只丢一句"不对"
    const shown: string = raw.length > 42 ? raw.substring(0, 42) + '…' : raw;
    this.getUIContext().getPromptAction().showToast({
      message: '扫到的内容里没有电脑地址：「' + shown + '」',
      duration: 5000
    });
  }

  private connectManualIp(ip: string): void {
    if (this.controller === null) {
      return;
    }
    this.closeSheets();
    this.switchDevice(new DiscoveredDevice(ip, ip, AUDIO_PORT));
  }
  private closeSheets(): void {
    this.showDevices = false;
    this.showGain = false;
    this.showAbout = false;
    this.showBluetooth = false;
    this.showUsb = false;
  }

  @Builder
  SheetBackdrop() {
    Column()
      .width('100%')
      .height('100%')
      .backgroundColor('#331C1A17')
      .onClick(() => {
        this.closeSheets();
      })
  }

  @Builder
  DeviceSheet() {
    Stack({ alignContent: Alignment.Bottom }) {
      this.SheetBackdrop()

      Column() {
        this.SheetShell('换一台电脑', '手机和电脑要连在同一个 Wi-Fi 里，电脑端的防火墙要放行 UDP 12345 与 12347。')

        List({ space: 8 }) {
          ForEach(this.snap.devices, (item: DiscoveredDevice) => {
            ListItem() {
              Row() {
                Column() {
                  Text(item.name)
                    .fontSize(Typography.BODY_SIZE)
                    .fontColor(Palette.INK)
                  Text(item.host + (item.port > 0 ? ':' + item.port : ''))
                    .fontSize(Typography.CAPTION_SIZE)
                    .fontColor(Palette.INK_MUTED)
                    .margin({ top: 2 })
                }
                .alignItems(HorizontalAlign.Start)
                .layoutWeight(1)

                if (item.host === this.snap.deviceHost) {
                  Text('当前')
                    .fontSize(Typography.CAPTION_SIZE - 1)
                    .fontColor(Palette.CINNABAR)
                }
              }
              .width('100%')
              .padding(12)
              .borderRadius(Metrics.INNER_RADIUS)
              .backgroundColor(Palette.PAPER)
              .onClick(() => {
                this.closeSheets();
                this.switchDevice(item);
              })
            }
          }, (item: DiscoveredDevice) => item.name + item.host)
        }
        .height(210)
        .width('100%')
        .margin({ top: 14 })
        .scrollBar(BarState.Off)

        if (this.snap.devices.length === 0) {
          Text('暂时没搜到。确认电脑端已经打开「开始接收」，然后稍等几秒；如果一直搜不到，可以在下面直接填电脑的 IP。')
            .fontSize(Typography.CAPTION_SIZE + 1)
            .fontColor(Palette.INK_MUTED)
            .lineHeight(19)
            .width('100%')
            .margin({ top: 14 })
        }

        Row() {
          TextInput({ placeholder: '电脑 IP，例如 192.168.1.20', text: this.manualIp })
            .fontSize(Typography.BODY_SIZE)
            .fontColor(Palette.INK)
            .placeholderColor(Palette.INK_MUTED)
            .backgroundColor(Palette.PAPER)
            .borderRadius(Metrics.INNER_RADIUS)
            .height(42)
            .layoutWeight(1)
            .onChange((value: string) => {
              this.manualIp = value;
            })

          Text('连接')
            .fontSize(Typography.BODY_SIZE)
            .fontWeight(FontWeight.Medium)
            .fontColor(Palette.PAPER_LIGHT)
            .textAlign(TextAlign.Center)
            .width(76)
            .height(42)
            .borderRadius(21)
            .backgroundColor(Palette.CINNABAR)
            .margin({ left: 10 })
            .onClick(() => {
              this.connectManual();
            })
        }
        .width('100%')
        .margin({ top: 14 })

        Text('重新搜索')
          .fontSize(Typography.BODY_SIZE)
          .fontWeight(FontWeight.Medium)
          .fontColor(Palette.PAPER_LIGHT)
          .textAlign(TextAlign.Center)
          .width('100%')
          .height(46)
          .borderRadius(23)
          .backgroundColor(Palette.INK)
          .margin({ top: 16 })
          .onClick(() => {
            this.restartSession();
          })
      }
      .width('100%')
      .padding({ left: Metrics.PAGE_PADDING, right: Metrics.PAGE_PADDING, bottom: 28 })
      .borderRadius({ topLeft: 24, topRight: 24 })
      .backgroundColor(Palette.PAPER_LIGHT)
      .shadow({ radius: 30, color: Palette.SHADOW, offsetY: -6 })
    }
    .width('100%')
    .height('100%')
  }

  @Builder
  BluetoothSheet() {
    Stack({ alignContent: Alignment.Bottom }) {
      this.SheetBackdrop()

      Column() {
        this.SheetShell('蓝牙', '先在系统设置里把手机和电脑配对，配对一次之后这里就能直接连。')

        if (this.snap.btDevices.length === 0) {
          Column() {
            Text('没有找到已配对的电脑')
              .fontSize(Typography.BODY_SIZE)
              .fontColor(Palette.INK_SECOND)
            Text('打开「设置 → 蓝牙」，找到这台电脑配对；电脑端的墨堤互联要保持运行，蓝牙链路是常驻监听的。')
              .fontSize(Typography.CAPTION_SIZE)
              .fontColor(Palette.INK_MUTED)
              .margin({ top: 8 })
              .lineHeight(17)
          }
          .width('100%')
          .alignItems(HorizontalAlign.Start)
          .padding({ top: 18 })
        } else {
          List({ space: 8 }) {
            ForEach(this.snap.btDevices, (item: BtDevice) => {
              ListItem() {
                Row() {
                  Column() {
                    Text(item.name)
                      .fontSize(Typography.BODY_SIZE)
                      .fontColor(Palette.INK)
                      .maxLines(1)
                      .textOverflow({ overflow: TextOverflow.Ellipsis })
                    Text(item.isComputer ? '电脑 · ' + item.address : item.address)
                      .fontSize(Typography.CAPTION_SIZE)
                      .fontColor(Palette.INK_MUTED)
                      .margin({ top: 3 })
                  }
                  .alignItems(HorizontalAlign.Start)
                  .layoutWeight(1)

                  Text(item.isComputer ? '连接' : '试连')
                    .fontSize(Typography.CAPTION_SIZE)
                    .fontColor(Palette.CINNABAR)
                }
                .width('100%')
                .padding(12)
                .borderRadius(Metrics.INNER_RADIUS)
                .backgroundColor(Palette.CARD)
                .border({ width: 1, color: Palette.HAIRLINE_SOFT })
                .onClick(() => {
                  this.connectBt(item);
                })
              }
            }, (item: BtDevice) => item.address)
          }
          .width('100%')
          .height(210)
          .margin({ top: 14 })
        }

        Text('刷新配对列表')
          .fontSize(Typography.BODY_SIZE)
          .fontWeight(FontWeight.Medium)
          .fontColor(Palette.PAPER_LIGHT)
          .textAlign(TextAlign.Center)
          .width('100%')
          .height(46)
          .borderRadius(23)
          .backgroundColor(Palette.INK)
          .margin({ top: 16 })
          .onClick(() => {
            this.openBluetooth();
          })
      }
      .width('100%')
      .padding({ left: Metrics.PAGE_PADDING, right: Metrics.PAGE_PADDING, bottom: 28 })
      .borderRadius({ topLeft: 24, topRight: 24 })
      .backgroundColor(Palette.PAPER_LIGHT)
      .shadow({ radius: 30, color: Palette.SHADOW, offsetY: -6 })
    }
    .width('100%')
    .height('100%')
  }

  @Builder
  UsbSheet() {
    Stack({ alignContent: Alignment.Bottom }) {
      this.SheetBackdrop()

      Column() {
        this.SheetShell('USB', '数据线连上以后，把手机的网络共享给电脑，之后就等同局域网连接。')

        this.UsbStep('一', '用数据线把手机连到电脑')
        this.UsbStep('二', '手机「设置 → 移动网络 → 个人热点」里打开「USB 共享网络」')
        this.UsbStep('三', '电脑会多出一块网卡，点下面开始连接')

        Text('为什么不是 adb 通道')
          .fontSize(Typography.CAPTION_SIZE + 1)
          .fontColor(Palette.INK_SECOND)
          .margin({ top: 18 })
        Text('官方 Windows 端用 adb forward 建 USB 隧道，而鸿蒙设备只有 hdc、没有 adb，所以那条隧道在鸿蒙上不可用。共享网络走的是同一根线，效果一样，而且不依赖电脑装 adb。')
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.INK_MUTED)
          .lineHeight(17)
          .margin({ top: 6 })

        Text('开始连接')
          .fontSize(Typography.BODY_SIZE)
          .fontWeight(FontWeight.Medium)
          .fontColor(Palette.PAPER_LIGHT)
          .textAlign(TextAlign.Center)
          .width('100%')
          .height(46)
          .borderRadius(23)
          .backgroundColor(Palette.INK)
          .margin({ top: 18 })
          .onClick(() => {
            this.startUsb();
          })
      }
      .width('100%')
      .padding({ left: Metrics.PAGE_PADDING, right: Metrics.PAGE_PADDING, bottom: 28 })
      .borderRadius({ topLeft: 24, topRight: 24 })
      .backgroundColor(Palette.PAPER_LIGHT)
      .shadow({ radius: 30, color: Palette.SHADOW, offsetY: -6 })
    }
    .width('100%')
    .height('100%')
  }

  @Builder
  UsbStep(index: string, text: string) {
    Row() {
      Text(index)
        .fontSize(Typography.CAPTION_SIZE)
        .fontColor(Palette.CINNABAR)
        .width(22)
      Text(text)
        .fontSize(Typography.BODY_SIZE - 1)
        .fontColor(Palette.INK_SECOND)
        .layoutWeight(1)
    }
    .width('100%')
    .margin({ top: 12 })
  }
  @Builder
  GainSheet() {
    Stack({ alignContent: Alignment.Bottom }) {
      this.SheetBackdrop()

      Column() {
        this.SheetShell('音效', '只改手机这边的输入增益，不动电脑的系统音量。')

        Row() {
          Text('输入增益')
            .fontSize(Typography.CAPTION_SIZE + 1)
            .fontColor(Palette.INK_SECOND)
          Blank()
          Text(Math.round(this.snap.gain * 100) + '%')
            .fontSize(Typography.BODY_SIZE)
            .fontWeight(FontWeight.Medium)
            .fontColor(Palette.CINNABAR)
        }
        .width('100%')
        .margin({ top: 18 })

        Slider({
          value: this.snap.gain * 100,
          min: 20,
          max: 300,
          step: 5,
          style: SliderStyle.OutSet
        })
          .width('100%')
          .selectedColor(Palette.CINNABAR)
          .trackColor(Palette.HAIRLINE_SOFT)
          .onChange((value: number, mode: SliderChangeMode) => {
            const controller: SessionController | null = this.controller;
            if (controller !== null) {
              controller.setGain(value / 100);
            }
          })

        Row() {
          Text('轻微')
            .fontSize(Typography.CAPTION_SIZE - 1)
            .fontColor(Palette.INK_MUTED)
          Blank()
          Text('正常')
            .fontSize(Typography.CAPTION_SIZE - 1)
            .fontColor(Palette.INK_MUTED)
          Blank()
          Text('加强')
            .fontSize(Typography.CAPTION_SIZE - 1)
            .fontColor(Palette.INK_MUTED)
        }
        .width('100%')

        Text('增益超过 150% 时底噪会一起放大；嘈杂环境建议 80% 左右。')
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.INK_MUTED)
          .lineHeight(17)
          .width('100%')
          .margin({ top: 16 })
      }
      .width('100%')
      .padding({ left: Metrics.PAGE_PADDING, right: Metrics.PAGE_PADDING, bottom: 34 })
      .borderRadius({ topLeft: 24, topRight: 24 })
      .backgroundColor(Palette.PAPER_LIGHT)
      .shadow({ radius: 30, color: Palette.SHADOW, offsetY: -6 })
    }
    .width('100%')
    .height('100%')
  }

  @Builder
  AboutSheet() {
    Stack({ alignContent: Alignment.Bottom }) {
      this.SheetBackdrop()

      Column() {
        this.SheetShell('关于', '')

        Column() {
          Row() {
            Text('墨堤互联 鸿蒙版')
              .fontSize(Typography.BODY_SIZE)
              .fontColor(Palette.INK)
            Blank()
            Text('1.0.0 (协议 0.1.1)')
              .fontSize(Typography.CAPTION_SIZE)
              .fontColor(Palette.INK_MUTED)
          }
          .width('100%')

          Row() {
            Text('环境光')
              .fontSize(Typography.CAPTION_SIZE)
              .fontColor(Palette.INK_MUTED)
            Blank()
            Text(Math.round(this.lux) + ' lx · ' + Math.round(this.kelvin) + ' K')
              .fontSize(Typography.CAPTION_SIZE)
              .fontColor(Palette.INK_MUTED)
          }
          .width('100%')
          .margin({ top: 4 })
        }
        .alignItems(HorizontalAlign.Start)
        .width('100%')
        .margin({ top: 12 })

        Divider().color(Palette.HAIRLINE_SOFT).strokeWidth(1).margin({ top: 12, bottom: 12 })

        Row() {
          Text('纸色')
            .fontSize(Typography.BODY_SIZE)
            .fontColor(Palette.INK)
          Blank()
          Text('浅')
            .fontSize(Typography.CAPTION_SIZE)
            .fontColor(this.tone === 0 ? Palette.PAPER_LIGHT : Palette.INK_SECOND)
            .backgroundColor(this.tone === 0 ? Palette.INK : Palette.PAPER_LIGHT)
            .borderRadius(Metrics.INNER_RADIUS)
            .padding({ left: 14, right: 14, top: 6, bottom: 6 })
            .onClick(() => {
              this.applyTone(0);
            })
          Text('中')
            .fontSize(Typography.CAPTION_SIZE)
            .fontColor(this.tone === 1 ? Palette.PAPER_LIGHT : Palette.INK_SECOND)
            .backgroundColor(this.tone === 1 ? Palette.INK : Palette.PAPER_LIGHT)
            .borderRadius(Metrics.INNER_RADIUS)
            .padding({ left: 14, right: 14, top: 6, bottom: 6 })
            .margin({ left: 8 })
            .onClick(() => {
              this.applyTone(1);
            })
          Text('深')
            .fontSize(Typography.CAPTION_SIZE)
            .fontColor(this.tone === 2 ? Palette.PAPER_LIGHT : Palette.INK_SECOND)
            .backgroundColor(this.tone === 2 ? Palette.INK : Palette.PAPER_LIGHT)
            .borderRadius(Metrics.INNER_RADIUS)
            .padding({ left: 14, right: 14, top: 6, bottom: 6 })
            .margin({ left: 8 })
            .onClick(() => {
              this.applyTone(2);
            })
        }
        .width('100%')
        .padding({ top: 12, bottom: 12 })

        Divider().color(Palette.HAIRLINE_SOFT).strokeWidth(1).margin({ top: 0, bottom: 12 })

        Row() {
          Text('探测协议')
            .fontSize(Typography.BODY_SIZE)
            .fontColor(Palette.INK)
          Blank()
          Text('›')
            .fontSize(Typography.BODY_SIZE + 2)
            .fontColor(Palette.INK_MUTED)
        }
        .width('100%')
        .padding({ top: 12, bottom: 12 })
        .onClick(() => {
          this.closeSheets();
          this.getUIContext().getRouter().pushUrl({ url: 'pages/SelfTest' });
        })

        Row() {
          Text('打开日志')
            .fontSize(Typography.BODY_SIZE)
            .fontColor(Palette.INK)
          Blank()
          Text('›')
            .fontSize(Typography.BODY_SIZE + 2)
            .fontColor(Palette.INK_MUTED)
        }
        .width('100%')
        .padding({ top: 12, bottom: 12 })
        .onClick(() => {
          const lines: string[] = Logger.recent(1);
          const text: string = lines.length > 0 ? lines[0] : '暂无日志';
          this.getUIContext().getPromptAction().showToast({ message: text, duration: 3000 });
        })

        Row() {
          Text('隐私政策')
            .fontSize(Typography.LABEL_SIZE)
            .fontColor(Palette.INK)
          Blank()
          Text('›')
            .fontSize(Typography.LABEL_SIZE)
            .fontColor(Palette.INK_MUTED)
        }
        .width('100%')
        .padding({ top: 12, bottom: 12 })
        .onClick(() => {
          this.getUIContext().getRouter().pushUrl({ url: 'pages/Privacy' });
        })

        Row() {
          Text('联系邮箱')
            .fontSize(Typography.LABEL_SIZE)
            .fontColor(Palette.INK)
          Blank()
          Text(AppInfo.CONTACT_EMAIL)
            .fontSize(Typography.CAPTION_SIZE)
            .fontColor(Palette.INK_MUTED)
        }
        .width('100%')
        .padding({ top: 0, bottom: 12 })

        Text('本应用遵循 GPL-3.0，基于墨堤互联（MoDi Connect）的协议实现，鸿蒙端适配已获原作者授权。')
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.INK_MUTED)
          .lineHeight(17)
          .width('100%')
          .margin({ top: 16 })

        Text('github.com/LaoYinBai/MoDi-Connect')
          .fontSize(Typography.CAPTION_SIZE)
          .fontColor(Palette.CINNABAR)
          .width('100%')
          .margin({ top: 8 })
      }
      .width('100%')
      .padding({ left: Metrics.PAGE_PADDING, right: Metrics.PAGE_PADDING, bottom: 30 })
      .borderRadius({ topLeft: 24, topRight: 24 })
      .backgroundColor(Palette.PAPER_LIGHT)
      .shadow({ radius: 30, color: Palette.SHADOW, offsetY: -6 })
    }
    .width('100%')
    .height('100%')
  }

  private switchDevice(device: DiscoveredDevice): void {
    const controller: SessionController | null = this.controller;
    if (controller === null) {
      return;
    }
    this.preparePermission(false).then((ok: boolean) => {
      if (ok) {
        controller.stop().then(() => {
          controller.startWith(device);
        });
      }
    });
  }

  private connectManual(): void {
    const ip: string = this.manualIp.trim();
    if (!/^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$/.test(ip)) {
      this.getUIContext().getPromptAction().showToast({ message: '请填写电脑的 IPv4 地址，例如 192.168.1.20' });
      return;
    }
    this.closeSheets();
    this.switchDevice(new DiscoveredDevice(ip, ip, AUDIO_PORT));
  }

  private restartSession(): void {
    const controller: SessionController | null = this.controller;
    if (controller === null) {
      return;
    }
    this.closeSheets();
    controller.stop().then(() => {
      controller.start();
    });
  }
}
/** 运行信息里的一格指标：用 @Component 而不是带参 @Builder，参数变化才能触发刷新 */
@Component
struct LiveStatView {
  @Prop value: string = '';
  @Prop label: string = '';

  build() {
    Column() {
      Text(this.value)
        .fontSize(Typography.BODY_SIZE)
        .fontWeight(FontWeight.Medium)
        .fontColor(Palette.INK)
        .maxLines(1)
      Text(this.label)
        .fontSize(Typography.CAPTION_SIZE - 1)
        .fontColor(Palette.INK_MUTED)
        .margin({ top: 2 })
    }
    .layoutWeight(1)
    .alignItems(HorizontalAlign.Start)
  }
}
@Component
struct TechItemView {
  @Prop label: string = '';
  @Prop value: string = '';

  build() {
    Column() {
      Text(this.value)
        .fontSize(Typography.LABEL_SIZE)
        .fontWeight(FontWeight.Medium)
        .fontColor(Palette.INK)
      Text(this.label)
        .fontSize(Typography.CAPTION_SIZE - 1)
        .fontColor(Palette.INK_MUTED)
        .margin({ top: 2 })
    }
    .layoutWeight(1)
    .alignItems(HorizontalAlign.Center)
  }
}