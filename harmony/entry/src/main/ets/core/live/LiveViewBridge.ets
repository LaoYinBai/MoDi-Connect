import { liveViewManager } from '@kit.LiveViewKit';
import { Logger } from '../util/Logger';

/**
 * 实况窗（Live View Kit）桥接层。
 *
 * 为什么要包一层：
 *   实况窗需要先在 AGC 为应用申请「实况窗」权益，没申请时 isLiveViewEnabled()
 *   直接返回 false，startLiveView 也会被拒。这里把所有失败都吞掉，只记日志，
 *   绝不让它影响推流本身——推流通知还有普通长时任务通知兜底。
 *
 * 呈现的内容：
 *   主卡片：墨堤互联 / 推流中 · 128 kbps
 *   胶囊：  墨堤 · 00:12
 */
export class LiveViewBridge {
  private static readonly LIVE_VIEW_ID: number = 20261130;

  private started: boolean = false;
  private enabled: boolean = false;
  private probed: boolean = false;
  private sequence: number = 0;
  private lastPush: number = 0;

  /** 只探一次，避免每次推流都多一次 IPC。 */
  async probe(): Promise<boolean> {
    try {
      this.enabled = await liveViewManager.isLiveViewEnabled();
    } catch (error) {
      this.enabled = false;
      Logger.warn('live view probe failed: ' + JSON.stringify(error));
    }
    this.probed = true;
    Logger.info('live view enabled: ' + this.enabled);
    return this.enabled;
  }

  private build(title: string, content: string, capsuleText: string): liveViewManager.LiveView {
    const capsule: liveViewManager.TextCapsule = {
      type: liveViewManager.CapsuleType.CAPSULE_TYPE_TEXT,
      status: 1,
      title: title,
      content: capsuleText
    };
    const data: liveViewManager.LiveViewData = {
      primary: {
        title: title,
        content: [{ text: content }]
      },
      capsule: capsule
    };
    const liveView: liveViewManager.LiveView = {
      id: LiveViewBridge.LIVE_VIEW_ID,
      event: 'TIMER',
      isMute: true,
      sequence: this.sequence,
      liveViewData: data
    };
    return liveView;
  }

  async start(routeLabel: string): Promise<void> {
    if (!this.probed) {
      await this.probe();
    }
    if (!this.enabled) {
      return;
    }
    this.sequence = 1;
    this.lastPush = Date.now();
    try {
      await liveViewManager.startLiveView(this.build('墨堤互联', '推流中 · ' + routeLabel, '推流中'));
      this.started = true;
      Logger.info('live view started');
    } catch (error) {
      this.started = false;
      Logger.warn('live view start failed: ' + JSON.stringify(error));
    }
  }

  /** 5 秒一推，太频繁会被系统限流。 */
  async update(seconds: number, kbps: number, routeLabel: string): Promise<void> {
    if (!this.enabled || !this.started) {
      return;
    }
    const now = Date.now();
    if (now - this.lastPush < 5000) {
      return;
    }
    this.lastPush = now;
    this.sequence += 1;
    try {
      await liveViewManager.updateLiveView(
        this.build('墨堤互联', '推流中 · ' + formatKbps(kbps), clock(seconds))
      );
    } catch (error) {
      Logger.warn('live view update failed: ' + JSON.stringify(error));
    }
  }

  async stop(): Promise<void> {
    if (!this.enabled || !this.started) {
      return;
    }
    this.started = false;
    this.sequence += 1;
    try {
      await liveViewManager.stopLiveView(this.build('墨堤互联', '已结束', '已结束'));
      Logger.info('live view stopped');
    } catch (error) {
      Logger.warn('live view stop failed: ' + JSON.stringify(error));
    }
  }
}

function formatKbps(kbps: number): string {
  if (kbps <= 0) {
    return '— kbps';
  }
  return Math.round(kbps).toString() + ' kbps';
}

function clock(seconds: number): string {
  const total = Math.max(0, Math.floor(seconds));
  const mm = Math.floor(total / 60);
  const ss = total % 60;
  return (mm < 10 ? '0' + mm.toString() : mm.toString()) + ':' +
    (ss < 10 ? '0' + ss.toString() : ss.toString());
}