/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 局域网链路：UDP 握手（12347）+ UDP 音频推流（12345）
 *
 * 与 Android 端 LanLink 行为对齐：
 *   - HELLO 最多 3 次，单次等待 ACK 600ms，间隔 200ms
 *   - 音频包按 seq 递增，发送队列容量 64，满则丢最旧
 *   - 发送串行执行，保证 UDP 包顺序
 */

import { socket } from '@kit.NetworkKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { Logger } from '../util/Logger';
import { LinkSink, LinkStats } from './LinkSink';
import {
  Packet,
  PacketType,
  LinkType,
  AUDIO_PORT,
  HANDSHAKE_PORT,
  encodePacket,
  tryDecodePacket
} from '../protocol/Protocol';
import {
  encodeHelloPayload,
  matchesHelloAck,
  encodeRoutePayload,
  SessionControlMessage
} from '../protocol/Messages';

const QUEUE_LIMIT: number = 64;
const HELLO_ATTEMPTS: number = 3;
const HELLO_ACK_WINDOW_MS: number = 600;
const HELLO_RETRY_GAP_MS: number = 200;

export class TransportStats {
  packetsSent: number = 0;
  bytesSent: number = 0;
  packetsDropped: number = 0;
}


function sleep(ms: number): Promise<void> {
  return new Promise<void>((resolve: () => void) => {
    setTimeout(() => {
      resolve();
    }, ms);
  });
}

export class LanTransport implements LinkSink {
  private handshake: socket.UDPSocket | null = null;
  private audio: socket.UDPSocket | null = null;
  private host: string = '';
  private sessionId: Uint8Array = new Uint8Array(0);
  private route: number = 0;
  private linkType: number = LinkType.WIFI_LAN;
  private sequence: number = 0;
  private queue: Uint8Array[] = [];
  private pumping: boolean = false;
  private closed: boolean = true;
  private stats: TransportStats = new TransportStats();
  private ackWaiter: ((ok: boolean) => void) | null = null;
  private ackTimer: number = -1;
  private onControl: (message: SessionControlMessage) => void;

  constructor(onControl: (message: SessionControlMessage) => void) {
    this.onControl = onControl;
  }

  getStats(): LinkStats {
    return this.stats;
  }

  isOpen(): boolean {
    return !this.closed && this.audio !== null;
  }

  /**
   * 握手并建立音频通道。返回 false 表示对端没有回应（未启动 / 密码不符 / 不在同一网段）。
   */
  async connect(host: string, route: number, sessionId: Uint8Array): Promise<boolean> {
    await this.closeAsync();
    this.host = host;
    this.route = route;
    this.sessionId = sessionId;
    this.stats = new TransportStats();
    this.sequence = 0;
    this.queue = [];

    try {
      this.handshake = await this.createSocket((value: socket.SocketMessageInfo) => {
        this.handleHandshakeMessage(value);
      });
    } catch (err) {
      Logger.error('handshake socket failed: ' + JSON.stringify(err));
      return false;
    }

    const hello: Packet = new Packet(PacketType.HELLO, this.linkType, 0,
      encodeHelloPayload(route, sessionId, null));
    for (let attempt = 0; attempt < HELLO_ATTEMPTS; attempt++) {
      const ackPromise: Promise<boolean> = this.waitAck(HELLO_ACK_WINDOW_MS);
      try {
        await this.sendHandshake(hello);
      } catch (err) {
        // 发不出去通常是「这个地址现在没有路由」（例如记着的还是上个网络的 IP），
        // 立刻失败让上层回到搜索状态，不要白等 3 轮 × 4 秒。
        Logger.warn('HELLO send failed: ' + JSON.stringify(err));
        this.ackWaiter = null;
        Logger.warn('handshake aborted: cannot reach ' + host);
        return false;
      }
      const accepted: boolean = await ackPromise;
      if (accepted) {
        Logger.info('handshake accepted by ' + host + ' (attempt ' + (attempt + 1) + ')');
        return this.openAudio();
      }
      Logger.warn('HELLO attempt ' + (attempt + 1) + ' got no ACK');
      if (attempt < HELLO_ATTEMPTS - 1) {
        await sleep(HELLO_RETRY_GAP_MS);
      }
    }
    Logger.error('handshake failed: ' + host + ' did not answer HELLO');
    return false;
  }

  /** 推送一帧已编码好的 Opus 包（非阻塞，进入发送队列） */
  sendAudio(opus: Uint8Array): void {
    if (this.closed || this.audio === null) {
      return;
    }
    if (this.queue.length >= QUEUE_LIMIT) {
      this.queue.shift();
      this.stats.packetsDropped++;
    }
    this.queue.push(encodePacket(new Packet(PacketType.AUDIO, this.linkType, this.sequence, opus)));
    this.sequence = (this.sequence + 1) >>> 0;
    this.pump();
  }

  /** 推流中热切路线 */
  async sendRoute(route: number): Promise<void> {
    this.route = route;
    if (this.closed) {
      return;
    }
    try {
      await this.sendHandshake(new Packet(PacketType.ROUTE, this.linkType, 0, encodeRoutePayload(route)));
      Logger.info('ROUTE sent: ' + route);
    } catch (err) {
      Logger.warn('ROUTE send failed: ' + JSON.stringify(err));
    }
  }

  /** 主动断开：发 DISCONNECT_REQUEST，最多等 800ms 的 ACK */
  async disconnect(reason: number): Promise<void> {
    if (this.closed) {
      return;
    }
    const request: SessionControlMessage = SessionControlMessage.disconnectRequest(
      this.sessionId, this.linkType, LinkType.WIFI_LAN, reason);
    const ackPromise: Promise<boolean> = this.waitAck(800);
    try {
      await this.sendHandshake(request.toPacket());
    } catch (err) {
      Logger.warn('DISCONNECT send failed: ' + JSON.stringify(err));
    }
    await ackPromise;
    await this.closeAsync();
  }

  /** 同步关闭（LinkSink 契约）；内部异步清理不阻塞调用方 */
  close(): void {
    this.closeAsync().catch((err: BusinessError) => {
      Logger.warn('lan close failed: ' + err.message);
    });
  }

  private async closeAsync(): Promise<void> {
    this.closed = true;
    this.queue = [];
    this.pumping = false;
    if (this.ackWaiter !== null) {
      const waiter: (ok: boolean) => void = this.ackWaiter;
      this.ackWaiter = null;
      if (this.ackTimer >= 0) {
        clearTimeout(this.ackTimer);
        this.ackTimer = -1;
      }
      waiter(false);
    }
    const handshake: socket.UDPSocket | null = this.handshake;
    const audio: socket.UDPSocket | null = this.audio;
    this.handshake = null;
    this.audio = null;
    await LanTransport.closeSocket(handshake);
    await LanTransport.closeSocket(audio);
  }

  // ── 内部 ──────────────────────────────────────────────

  private static async closeSocket(udp: socket.UDPSocket | null): Promise<void> {
    if (udp === null) {
      return;
    }
    try {
      await udp.close();
    } catch (err) {
      Logger.warn('udp close failed: ' + JSON.stringify(err));
    }
  }

  private async openAudio(): Promise<boolean> {
    try {
      this.audio = await this.createSocket((value: socket.SocketMessageInfo) => {
        // 接收端一般只回控制包，音频方向不需要处理
        this.handleHandshakeMessage(value);
      });
      this.closed = false;
      Logger.info('audio channel ready -> ' + this.host + ':' + AUDIO_PORT);
      return true;
    } catch (err) {
      Logger.error('audio socket failed: ' + JSON.stringify(err));
      return false;
    }
  }

  private async createSocket(handler: (value: socket.SocketMessageInfo) => void): Promise<socket.UDPSocket> {
    let lastError: string = 'unknown';
    for (let attempt = 0; attempt < 5; attempt++) {
      const udp: socket.UDPSocket = socket.constructUDPSocketInstance();
      const port: number = attempt === 0 ? 0 : 20000 + Math.floor(Math.random() * 30000);
      try {
        const address: socket.NetAddress = { address: '0.0.0.0', port: port, family: 1 };
        await udp.bind(address);
        udp.on('message', handler);
        udp.on('error', (err: BusinessError) => {
          Logger.warn('udp error: ' + err.code + ' ' + err.message);
        });
        return udp;
      } catch (err) {
        lastError = JSON.stringify(err);
        Logger.warn('udp bind port=' + port + ' failed: ' + lastError);
      }
    }
    throw new Error('cannot bind UDP socket: ' + lastError);
  }

  private async sendHandshake(packet: Packet): Promise<void> {
    const udp: socket.UDPSocket | null = this.handshake;
    if (udp === null) {
      throw new Error('handshake socket is closed');
    }
    const bytes: Uint8Array = encodePacket(packet);
    const options: socket.UDPSendOptions = {
      data: bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength),
      address: { address: this.host, port: HANDSHAKE_PORT, family: 1 }
    };
    await udp.send(options);
  }

  private handleHandshakeMessage(value: socket.SocketMessageInfo): void {
    const packet: Packet | null = tryDecodePacket(new Uint8Array(value.message));
    if (packet === null) {
      return;
    }
    if (packet.type === PacketType.HELLO_ACK) {
      if (matchesHelloAck(packet.payload, this.sessionId)) {
        this.completeAck(true);
      } else {
        Logger.warn('HELLO_ACK session mismatch, ignored');
      }
      return;
    }
    if (packet.type === PacketType.HELLO_NACK) {
      this.completeAck(false);
      return;
    }
    if (packet.type === PacketType.DATA) {
      const control: SessionControlMessage | null = SessionControlMessage.decode(packet.payload);
      if (control !== null) {
        if (control.action === 2) {
          this.completeAck(true);
        } else {
          this.onControl(control);
        }
      }
    }
  }

  private waitAck(timeoutMs: number): Promise<boolean> {
    return new Promise<boolean>((resolve: (ok: boolean) => void) => {
      if (this.ackTimer >= 0) {
        clearTimeout(this.ackTimer);
        this.ackTimer = -1;
      }
      this.ackWaiter = (ok: boolean) => {
        this.ackWaiter = null;
        if (this.ackTimer >= 0) {
          clearTimeout(this.ackTimer);
          this.ackTimer = -1;
        }
        resolve(ok);
      };
      this.ackTimer = setTimeout(() => {
        const waiter: ((ok: boolean) => void) | null = this.ackWaiter;
        this.ackWaiter = null;
        this.ackTimer = -1;
        if (waiter !== null) {
          waiter(false);
        }
      }, timeoutMs);
    });
  }

  private completeAck(ok: boolean): void {
    const waiter: ((ok: boolean) => void) | null = this.ackWaiter;
    if (waiter !== null) {
      waiter(ok);
    }
  }

  private pump(): void {
    if (this.pumping || this.closed) {
      return;
    }
    this.pumping = true;
    this.drain();
  }

  private async drain(): Promise<void> {
    try {
      while (!this.closed && this.queue.length > 0) {
        const bytes: Uint8Array | undefined = this.queue.shift();
        if (bytes === undefined) {
          break;
        }
        const udp: socket.UDPSocket | null = this.audio;
        if (udp === null) {
          break;
        }
        try {
          const options: socket.UDPSendOptions = {
            data: bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength),
            address: { address: this.host, port: AUDIO_PORT, family: 1 }
          };
          await udp.send(options);
          this.stats.packetsSent++;
          this.stats.bytesSent += bytes.length;
        } catch (err) {
          this.stats.packetsDropped++;
        }
      }
    } finally {
      this.pumping = false;
    }
  }
}