/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 会话状态机：发现 → 握手 → 推流 → 断开
 *
 * 界面不直接持有 transport / capture 对象，只读快照，避免 ArkUI 状态同步问题。
 * 链路有三种进入方式：
 *   LAN  —— mDNS 发现或手填 IP（UDP）
 *   BT   —— 已配对电脑的 RFCOMM（SPP）
 *   USB  —— 线缆 + 系统「USB 共享网络」，底层仍是 LAN（UDP）
 */

import { common, wantAgent, Want } from '@kit.AbilityKit';
import { backgroundTaskManager } from '@kit.BackgroundTasksKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { Logger } from '../util/Logger';
import { AppSettings } from '../settings/AppSettings';
import { FormRegistry } from '../settings/FormRegistry';
import { Discovery, DiscoveredDevice } from '../net/Discovery';
import { LanTransport, TransportStats } from '../net/LanTransport';
import { LinkSink, LinkStats } from '../net/LinkSink';
import { BtDevice, BtLink } from '../bluetooth/BtLink';
import { AudioPipeline, PipelineStats, sourceForRoute } from '../audio/AudioPipeline';
import { SessionControlMessage, DisconnectReason, newSessionId, RouteMode } from '../protocol/Messages';
import { formBindingData, formProvider } from '@kit.FormKit';
import { LiveViewBridge } from '../live/LiveViewBridge';

export class SessionState {
  static readonly IDLE: number = 0;
  static readonly DISCOVERING: number = 1;
  static readonly HANDSHAKING: number = 2;
  static readonly STREAMING: number = 3;
  static readonly ERROR: number = 4;
  static readonly STOPPING: number = 5;
}

/** 链路类别（界面高亮与文案用） */
export class LinkKind {
  static readonly LAN: string = 'lan';
  static readonly BLUETOOTH: string = 'bt';
  static readonly USB: string = 'usb';
}

export class SessionSnapshot {
  state: number = SessionState.IDLE;
  stateText: string = '未连接';
  detail: string = '打开电脑端墨堤互联，手机与电脑连接同一 Wi-Fi';
  deviceName: string = '';
  deviceHost: string = '';
  devices: DiscoveredDevice[] = [];
  btDevices: BtDevice[] = [];
  linkKind: string = LinkKind.LAN;
  level: number = 0;
  kbps: number = 0;
  packets: number = 0;
  dropped: number = 0;
  seconds: number = 0;
  route: number = RouteMode.VIRTUAL_MIC;
  gain: number = 1;
}

const TICK_MS: number = 500;

export class SessionController {
  private context: common.Context;
  private discovery: Discovery;
  private lan: LanTransport;
  private bt: BtLink | null = null;
  private link: LinkSink | null = null;
  private audio: AudioPipeline;
  private snap: SessionSnapshot = new SessionSnapshot();
  private listener: () => void = () => {};
  private tickTimer: number = -1;
  private liveView: LiveViewBridge = new LiveViewBridge();
  private formPushedAt: number = 0;
  private connecting: boolean = false;
  private lastBytes: number = 0;
  private lastPackets: number = 0;
  private backgroundRunning: boolean = false;
  private disposed: boolean = false;

  constructor(context: common.Context) {
    this.context = context;
    this.snap.route = AppSettings.getRoute();
    this.snap.gain = AppSettings.getGain();
    this.discovery = new Discovery(context, (devices: DiscoveredDevice[]) => {
      this.snap.devices = devices;
      if (this.snap.state === SessionState.DISCOVERING && devices.length > 0 &&
        this.snap.linkKind !== LinkKind.BLUETOOTH) {
        this.pickDevice(devices);
      }
      this.notify();
    });
    this.lan = new LanTransport((message: SessionControlMessage) => {
      this.handleControl(message);
    });
    this.audio = new AudioPipeline(
      (packet: Uint8Array) => {
        if (this.link !== null) {
          this.link.sendAudio(packet);
        }
      },
      (level: number) => {
        this.snap.level = level;
      }
    );
    this.snap.route = AppSettings.getRoute();
  }

  bind(listener: () => void): void {
    this.listener = listener;
  }

  /** 页面隐藏时解绑，避免往已销毁的页面上推状态 */
  unbind(): void {
    this.listener = () => {};
  }

  snapshot(): SessionSnapshot {
    // 每次返回新对象，ArkUI 的 @State 才能感知到变化
    const copy: SessionSnapshot = new SessionSnapshot();
    copy.state = this.snap.state;
    copy.stateText = this.snap.stateText;
    copy.detail = this.snap.detail;
    copy.deviceName = this.snap.deviceName;
    copy.deviceHost = this.snap.deviceHost;
    copy.devices = this.snap.devices.slice(0);
    copy.btDevices = this.snap.btDevices.slice(0);
    copy.linkKind = this.snap.linkKind;
    copy.level = this.snap.level;
    copy.kbps = this.snap.kbps;
    copy.packets = this.snap.packets;
    copy.dropped = this.snap.dropped;
    copy.seconds = this.snap.seconds;
    copy.route = this.snap.route;
    copy.gain = this.snap.gain;
    return copy;
  }

  // ── 局域网 / USB 共享网络 ──────────────────────────────

  async start(): Promise<void> {
    if (this.snap.state !== SessionState.IDLE && this.snap.state !== SessionState.ERROR) {
      return;
    }
    await this.prepare();
    this.snap.linkKind = LinkKind.LAN;
    this.setState(SessionState.DISCOVERING, '正在搜索局域网内的电脑…');
    await this.beginDiscovering();

    const lastHost: string = AppSettings.getLastHost();
    if (lastHost.length > 0) {
      const remembered: DiscoveredDevice = new DiscoveredDevice(
        AppSettings.getLastDevice(), lastHost, 0);
      const ok: boolean = await this.connectLan(remembered);
      if (ok) {
        return;
      }
    }
    // 没有历史地址或直连失败：退回搜索态，等 mDNS 发现后自动接管
    if (this.snap.devices.length > 0) {
      this.pickDevice(this.snap.devices);
      return;
    }
    this.setState(SessionState.DISCOVERING, '没找到上次的电脑，正在重新搜索…');
  }

  /** 用户在设备列表里手动选了一台：先起发现/后台，再直连这台 */
  async startWith(device: DiscoveredDevice): Promise<void> {
    if (this.snap.state !== SessionState.IDLE && this.snap.state !== SessionState.ERROR) {
      return;
    }
    await this.prepare();
    this.snap.linkKind = LinkKind.LAN;
    this.setState(SessionState.DISCOVERING, '正在准备与 ' + device.name + ' 的连接…');
    await this.beginDiscovering();
    await this.connectLan(device);
  }

  // ── 蓝牙 ──────────────────────────────────────────────

  /** 已配对的设备，电脑类排在前面 */
  listBluetoothDevices(): BtDevice[] {
    const devices: BtDevice[] = BtLink.listPairedDevices();
    this.snap.btDevices = devices;
    this.notify();
    return devices;
  }

  /**
   * 走蓝牙链路。需要先在系统设置里把手机与电脑配对。
   * Windows 端蓝牙链路是常驻监听的，手机主动连即可。
   */
  async startBluetooth(device: BtDevice): Promise<void> {
    if (this.snap.state !== SessionState.IDLE && this.snap.state !== SessionState.ERROR) {
      return;
    }
    if (this.connecting) {
      return;
    }
    this.connecting = true;
    await this.prepare();
    this.snap.linkKind = LinkKind.BLUETOOTH;
    this.snap.deviceName = device.name;
    this.snap.deviceHost = device.address;
    this.setState(SessionState.HANDSHAKING, '正在与「' + device.name + '」建立蓝牙连接…');
    await this.requestBackground();
    this.startTicker();

    let ok: boolean = false;
    try {
      const bt: BtLink = new BtLink();
      bt.onControl((message: SessionControlMessage) => {
        this.handleControl(message);
      });
      this.bt = bt;
      const sessionId: Uint8Array = newSessionId();
      ok = await bt.connect(device.address, this.snap.route, sessionId);
    } catch (err) {
      Logger.error('bluetooth connect threw: ' + JSON.stringify(err));
      ok = false;
    }

    if (!ok) {
      this.closeBluetooth();
      this.connecting = false;
      this.setState(SessionState.ERROR,
        '蓝牙连接失败。确认电脑端墨堤互联在运行、手机已与这台电脑配对，并且电脑蓝牙可见');
      return;
    }

    this.link = this.bt;
    const started: boolean = await this.audio.start(this.snap.gain, sourceForRoute(this.snap.route));
    this.connecting = false;
    if (!started) {
      this.closeBluetooth();
      this.setState(SessionState.ERROR, this.captureFailureText());
      return;
    }
    AppSettings.setLastPeer(device.name, device.address);
    this.resetCounters();
    this.setState(SessionState.STREAMING, '正在通过蓝牙推流到 ' + device.name);
  }

  private closeBluetooth(): void {
    const bt: BtLink | null = this.bt;
    this.bt = null;
    if (this.link === bt) {
      this.link = null;
    }
    if (bt !== null) {
      bt.close();
    }
  }

  // ── 公共控制 ──────────────────────────────────────────

  async stop(): Promise<void> {
    if (this.snap.state === SessionState.IDLE || this.snap.state === SessionState.STOPPING) {
      return;
    }
    this.setState(SessionState.STOPPING, '正在断开…');
    this.discovery.stop();
    const link: LinkSink | null = this.link;
    if (link !== null) {
      try {
        await link.disconnect(DisconnectReason.USER_STOP);
      } catch (err) {
        Logger.warn('disconnect failed: ' + JSON.stringify(err));
      }
    }
    this.closeBluetooth();
    this.link = null;
    await this.audio.stop();
    if (this.tickTimer >= 0) {
      clearInterval(this.tickTimer);
      this.tickTimer = -1;
    }
    await this.releaseBackground();
    this.snap.level = 0;
    this.snap.kbps = 0;
    this.setState(SessionState.IDLE, '已断开');
  }

  async setRoute(route: number): Promise<void> {
    if (route === this.snap.route) {
      return;
    }
    const previousSource: number = this.audio.getSource();
    this.snap.route = route;
    AppSettings.setRoute(route);
    if (this.snap.state === SessionState.STREAMING && this.link !== null) {
      this.link.sendRoute(route);
      const nextSource: number = sourceForRoute(route);
      if (this.audio.isRunning() && nextSource !== previousSource) {
        const ok: boolean = await this.audio.restart(this.snap.gain, nextSource);
        if (!ok) {
          this.setState(SessionState.ERROR, this.captureFailureText());
          return;
        }
      }
    }
    this.notify();
  }

  /** 采集失败时给出能指导用户的一句话 */
  private captureFailureText(): string {
    const why: string = this.audio.getLastError();
    if (why === 'inner-permission') {
      return '没有拿到系统内录授权。这条路线需要「录屏」权限，请重新开始并在弹窗里点允许';
    }
    if (why.indexOf('inner') === 0) {
      return '系统内录启动失败（' + why + '），可以先用「虚拟麦克风」路线';
    }
    return '麦克风打开失败，请检查录音权限';
  }

  setGain(gain: number): void {
    this.snap.gain = gain;
    AppSettings.setGain(gain);
    this.audio.setGain(gain);
    this.notify();
  }

  async dispose(): Promise<void> {
    if (this.disposed) {
      return;
    }
    this.disposed = true;
    await this.stop();
    this.discovery.stop();
  }

  // ── 内部 ──────────────────────────────────────────────

  private async prepare(): Promise<void> {
    await AppSettings.init(this.context);
    this.snap.route = AppSettings.getRoute();
    this.snap.gain = AppSettings.getGain();
    this.audio.setGain(this.snap.gain);
    // 蓝牙链路不会走 beginDiscovering，这里也探一次，避免实况窗被静默跳过。
    this.liveView.probe();
  }

  private async beginDiscovering(): Promise<void> {
    await this.requestBackground();
    this.liveView.probe();
    this.pushForms();
    this.discovery.start();
    this.startTicker();
  }

  private startTicker(): void {
    if (this.tickTimer >= 0) {
      return;
    }
    this.tickTimer = setInterval(() => {
      this.tick();
    }, TICK_MS);
  }

  private resetCounters(): void {
    this.lastBytes = 0;
    this.lastPackets = 0;
    this.snap.seconds = 0;
  }

  private pickDevice(devices: DiscoveredDevice[]): void {
    let target: DiscoveredDevice = devices[0];
    const lastHost: string = AppSettings.getLastHost();
    for (let i = 0; i < devices.length; i++) {
      if (devices[i].host === lastHost) {
        target = devices[i];
        break;
      }
    }
    this.connectLan(target);
  }

  private async connectLan(device: DiscoveredDevice): Promise<boolean> {
    if (this.connecting) {
      return false;
    }
    this.connecting = true;
    this.snap.linkKind = LinkKind.LAN;
    this.setState(SessionState.HANDSHAKING, '正在与 ' + device.name + ' 握手…');
    this.snap.deviceName = device.name;
    this.snap.deviceHost = device.host;
    this.notify();

    let ok: boolean = false;
    try {
      const sessionId: Uint8Array = newSessionId();
      ok = await this.lan.connect(device.host, this.snap.route, sessionId);
    } catch (err) {
      Logger.error('connect threw: ' + JSON.stringify(err));
      ok = false;
    }

    if (!ok) {
      this.connecting = false;
      this.setState(SessionState.ERROR,
        '没能连上电脑。确认电脑端墨堤互联在运行，并且防火墙放行 UDP 12345 / 12347');
      return false;
    }

    this.link = this.lan;
    const started: boolean = await this.audio.start(this.snap.gain, sourceForRoute(this.snap.route));
    this.connecting = false;
    if (!started) {
      this.link = null;
      this.lan.close();
      this.setState(SessionState.ERROR, this.captureFailureText());
      return false;
    }
    AppSettings.setLastPeer(device.name, device.host);
    this.resetCounters();
    this.setState(SessionState.STREAMING, '正在推流到 ' + device.name);
    return true;
  }

  private handleControl(message: SessionControlMessage): void {
    Logger.info('control message: action=' + message.action + ' reason=' + message.reason);
    if (message.action === 1) {
      this.stop();
    }
  }

  private tick(): void {
    const link: LinkSink | null = this.link;
    const audioStats: PipelineStats = this.audio.getStats();
    if (link === null) {
      this.snap.level = audioStats.level * 0.9;
      this.notify();
      return;
    }
    const linkStats: LinkStats = link.getStats();
    const bytesDelta: number = linkStats.bytesSent - this.lastBytes;
    const packetDelta: number = linkStats.packetsSent - this.lastPackets;
    this.lastBytes = linkStats.bytesSent;
    this.lastPackets = linkStats.packetsSent;

    const windowSeconds: number = TICK_MS / 1000;
    this.snap.kbps = Math.round((bytesDelta * 8) / 1000 / windowSeconds);
    this.snap.packets = linkStats.packetsSent;
    this.snap.dropped = linkStats.packetsDropped + audioStats.framesDropped;
    this.snap.level = Math.max(audioStats.level * 0.9, 0);
    if (packetDelta === 0 && this.snap.state === SessionState.STREAMING) {
      this.snap.level = 0;
    }
    if (this.snap.state === SessionState.STREAMING) {
      this.snap.seconds += windowSeconds;
      this.liveView.update(this.snap.seconds, this.snap.kbps, RouteMode.label(this.snap.route));
      if (Date.now() - this.formPushedAt > 5000) {
        this.pushForms();
      }
      if (!link.isOpen()) {
        this.audio.stop();
        this.setState(SessionState.ERROR, '与电脑的连接中断了，请重新开始推流');
      }
    }
    this.notify();
  }

  private setState(state: number, detail: string): void {
    const previous: number = this.snap.state;
    this.snap.state = state;
    this.snap.stateText = SessionController.stateText(state);
    this.snap.detail = detail;
    this.notify();
    this.onStateChanged(previous, state);
  }

  /** 状态真的变了才动实况窗与桌面卡片，避免每 500ms 一次 IPC。 */
  private onStateChanged(previous: number, next: number): void {
    if (previous === next) {
      return;
    }
    if (next === SessionState.STREAMING) {
      this.liveView.start(RouteMode.label(this.snap.route));
    } else if (previous === SessionState.STREAMING) {
      this.liveView.stop();
    }
    this.pushForms();
  }

  /** 把状态推给桌面卡片（没加过卡片就直接返回）。 */
  private pushForms(): void {
    const ids: string[] = FormRegistry.list(this.context);
    if (ids.length === 0) {
      return;
    }
    Logger.info('push form x' + ids.length + ' ' + this.snap.stateText);
    const live: boolean = this.snap.state === SessionState.STREAMING;
    const data: Record<string, Object> = {
      'status': live ? '推流中' : this.snap.stateText,
      'route': RouteMode.label(this.snap.route),
      'time': live ? SessionController.clockText(this.snap.seconds) : '',
      'live': live ? '1' : '0'
    };
    const binding = formBindingData.createFormBindingData(data);
    for (let i = 0; i < ids.length; i++) {
      formProvider.updateForm(ids[i], binding).catch(() => {
        Logger.warn('form push failed: ' + ids[i]);
      });
    }
    this.formPushedAt = Date.now();
  }

  private static clockText(seconds: number): string {
    const total: number = Math.max(0, Math.floor(seconds));
    const mm: number = Math.floor(total / 60);
    const ss: number = total % 60;
    const mmText: string = mm < 10 ? '0' + mm.toString() : mm.toString();
    const ssText: string = ss < 10 ? '0' + ss.toString() : ss.toString();
    return mmText + ':' + ssText;
  }

  private static stateText(state: number): string {
    if (state === SessionState.DISCOVERING) {
      return '搜索中';
    }
    if (state === SessionState.HANDSHAKING) {
      return '握手中';
    }
    if (state === SessionState.STREAMING) {
      return '推流中';
    }
    if (state === SessionState.ERROR) {
      return '连接失败';
    }
    if (state === SessionState.STOPPING) {
      return '正在停止';
    }
    return '未连接';
  }

  private async requestBackground(): Promise<void> {
    if (this.backgroundRunning) {
      return;
    }
    try {
      const target: Want = {
        bundleName: 'com.modi.connect.harmony',
        abilityName: 'EntryAbility'
      };
      const info: wantAgent.WantAgentInfo = {
        wants: [target],
        actionType: wantAgent.OperationType.START_ABILITY,
        requestCode: 0,
        actionFlags: [wantAgent.WantAgentFlags.UPDATE_PRESENT_FLAG]
      };
      const agent = await wantAgent.getWantAgent(info);
      await backgroundTaskManager.startBackgroundRunning(this.context,
        backgroundTaskManager.BackgroundMode.AUDIO_RECORDING, agent);
      this.backgroundRunning = true;
      Logger.info('background task started');
    } catch (err) {
      const error = err as BusinessError;
      Logger.warn('background task unavailable: ' + error.code);
    }
  }

  private async releaseBackground(): Promise<void> {
    if (!this.backgroundRunning) {
      return;
    }
    this.backgroundRunning = false;
    try {
      await backgroundTaskManager.stopBackgroundRunning(this.context);
      Logger.info('background task stopped');
    } catch (err) {
      Logger.warn('background task stop failed: ' + JSON.stringify(err));
    }
  }

  private notify(): void {
    this.listener();
  }
}