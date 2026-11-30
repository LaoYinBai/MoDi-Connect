/*
 * 墨堤互联 · 鸿蒙端
 * 蓝牙链路（RFCOMM / SPP）：鸿蒙手机作为发起方，Windows 端常驻监听。
 *
 * 与 Android 端完全对齐：
 *   - 服务 UUID 6D6F4469-0001-4000-8000-000000000001
 *   - insecure RFCOMM（依赖系统已配对，不弹配对框）
 *   - HELLO 带 8 字节 token 槽位（"MODI"），linkType = BLUETOOTH(3)
 *   - 握手 3 次 × 10 秒；之后整包写入，包头自带长度，无需额外分帧
 */

import { connection, socket, constant } from '@kit.ConnectivityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { LinkSink, LinkStats } from '../net/LinkSink';
import {
  Packet,
  PacketType,
  LinkType,
  MODI_MAGIC,
  PROTOCOL_VERSION,
  HEADER_SIZE,
  encodePacket,
  tryDecodePacket
} from '../protocol/Protocol';
import {
  encodeHelloPayload,
  matchesHelloAck,
  encodeRoutePayload,
  SessionControlMessage,
  DisconnectReason
} from '../protocol/Messages';
import { Logger } from '../util/Logger';

/** 与 Android / Windows 两端一致的 SPP 服务 UUID */
export const BT_SERVICE_UUID: string = '6D6F4469-0001-4000-8000-000000000001';
/** 蓝牙链路的固定 token（Windows 侧按 8 字节槽位校验） */
export const BT_TOKEN: string = 'MODI';

const HELLO_ATTEMPTS: number = 3;
const HELLO_TIMEOUT_MS: number = 10000;
const SEND_QUEUE_CAPACITY: number = 64;

/** 已配对的蓝牙设备（界面展示用） */
export class BtDevice {
  address: string = '';
  name: string = '';
  isComputer: boolean = false;

  constructor(address: string, name: string, isComputer: boolean) {
    this.address = address;
    this.name = name;
    this.isComputer = isComputer;
  }
}

/**
 * 蓝牙帧解码器：RFCOMM 是字节流，一包可能被拆成多次回调，也可能多包粘在一起。
 * 按 15 字节包头里的 payloadLen 切分。
 */
class BtFramer {
  private pending: Uint8Array = new Uint8Array(0);

  /** 与官方 StreamFrameDecoder.MAX_PAYLOAD_SIZE 对齐，超出的包直接判定为错位。 */
  private static readonly MAX_PAYLOAD_BYTES: number = 65536;

  push(chunk: Uint8Array): Packet[] {
    const merged = new Uint8Array(this.pending.length + chunk.length);
    merged.set(this.pending, 0);
    merged.set(chunk, this.pending.length);
    this.pending = merged;

    const out: Packet[] = [];
    let offset = 0;
    while (this.pending.length - offset >= HEADER_SIZE) {
      const view = new DataView(
        this.pending.buffer,
        this.pending.byteOffset + offset,
        this.pending.length - offset
      );
      const magic = view.getUint32(0, false);
      const version = view.getUint8(4);
      const payloadLen = view.getUint32(11, false);
      if (magic !== MODI_MAGIC || version !== PROTOCOL_VERSION || payloadLen > BtFramer.MAX_PAYLOAD_BYTES) {
        // 流已错位，丢掉一个字节重新找同步
        offset += 1;
        continue;
      }
      const total = HEADER_SIZE + payloadLen;
      if (this.pending.length - offset < total) {
        break;
      }
      const slice = this.pending.subarray(offset, offset + total);
      const packet = tryDecodePacket(slice);
      if (packet !== null) {
        out.push(packet);
      }
      offset += total;
    }

    this.pending = this.pending.slice(offset);
    return out;
  }

  reset(): void {
    this.pending = new Uint8Array(0);
  }
}

/** 蓝牙链路的传输实现（实现 LinkSink） */
export class BtLink implements LinkSink {
  private clientSocket: number = -1;
  private opened: boolean = false;
  private closing: boolean = false;

  private sequence: number = 0;
  private sessionId: Uint8Array = new Uint8Array(0);
  private framer: BtFramer = new BtFramer();

  private sendQueue: Uint8Array[] = [];
  private pumping: boolean = false;

  private helloWaiter: ((ok: boolean) => void) | null = null;
  private controlHandler: ((message: SessionControlMessage) => void) | null = null;

  private statsValue: LinkStats = { packetsSent: 0, bytesSent: 0, packetsDropped: 0 };

  static listPairedDevices(): BtDevice[] {
    const result: BtDevice[] = [];
    try {
      const addresses: string[] = connection.getPairedDevices();
      for (let i = 0; i < addresses.length; i++) {
        const address = addresses[i];
        let name = address;
        let isComputer = false;
        try {
          name = connection.getRemoteDeviceName(address);
        } catch (error) {
          Logger.warn('BT name lookup failed: ' + address);
        }
        try {
          const deviceClass = connection.getRemoteDeviceClass(address);
          isComputer = deviceClass.majorClass === constant.MajorClass.MAJOR_COMPUTER;
        } catch (error) {
          isComputer = false;
        }
        result.push(new BtDevice(address, name, isComputer));
      }
    } catch (error) {
      const err = error as BusinessError;
      Logger.warn('getPairedDevices failed: ' + err.code + ' ' + err.message);
    }
    // 电脑排前面，其余按名字排
    result.sort((left: BtDevice, right: BtDevice): number => {
      if (left.isComputer !== right.isComputer) {
        return left.isComputer ? -1 : 1;
      }
      return left.name.localeCompare(right.name);
    });
    return result;
  }

  onControl(handler: (message: SessionControlMessage) => void): void {
    this.controlHandler = handler;
  }

  isOpen(): boolean {
    return this.opened;
  }

  async connect(address: string, route: number, sessionId: Uint8Array): Promise<boolean> {
    this.sessionId = sessionId;
    await this.openSocket(address);
    const ok = await this.handshake(route);
    if (!ok) {
      this.close();
      return false;
    }
    this.opened = true;
    Logger.info('BT link ready: ' + address);
    return true;
  }

  private openSocket(address: string): Promise<void> {
    // 先用 insecure（与 Android 端一致：依赖系统已配对，不弹配对框），
    // 若对端只接受加密链路再退到 secure 试一次。
    return this.openSocketWith(address, false).catch((): Promise<void> => {
      Logger.warn('insecure SPP failed, retrying with secure channel');
      return this.openSocketWith(address, true);
    });
  }

  private openSocketWith(address: string, secure: boolean): Promise<void> {
    return new Promise<void>((resolve: () => void, reject: (reason: Error) => void) => {
      const options: socket.SppOptions = {
        uuid: BT_SERVICE_UUID,
        secure: secure,
        type: socket.SppType.SPP_RFCOMM
      };
      socket.sppConnect(address, options, (err: BusinessError, number: number) => {
        if (err) {
          Logger.warn('sppConnect(secure=' + secure + ') failed: ' + err.code + ' ' + err.message);
          reject(new Error('sppConnect failed: ' + err.code));
          return;
        }
        this.clientSocket = number;
        socket.on('sppRead', this.clientSocket, (data: ArrayBuffer) => {
          this.handleBytes(new Uint8Array(data));
        });
        Logger.info('sppConnect ok: socket=' + number + ' secure=' + secure);
        resolve();
      });
    });
  }

  private handleBytes(bytes: Uint8Array): void {
    const packets = this.framer.push(bytes);
    for (let i = 0; i < packets.length; i++) {
      this.handlePacket(packets[i]);
    }
  }

  private handlePacket(packet: Packet): void {
    if (packet.type === PacketType.HELLO_ACK) {
      if (matchesHelloAck(packet.payload, this.sessionId)) {
        this.completeHello(true);
      }
      return;
    }
    if (packet.type === PacketType.HELLO_NACK) {
      this.completeHello(false);
      return;
    }
    if (packet.type === PacketType.DATA) {
      const control = SessionControlMessage.decode(packet.payload);
      if (control === null) {
        return;
      }
      if (control.action === 2) {
        this.completeHello(true);
        return;
      }
      if (this.controlHandler !== null) {
        this.controlHandler(control);
      }
    }
  }

  private completeHello(ok: boolean): void {
    const waiter = this.helloWaiter;
    this.helloWaiter = null;
    if (waiter !== null) {
      waiter(ok);
    }
  }

  private handshake(route: number): Promise<boolean> {
    return new Promise<boolean>((resolve: (ok: boolean) => void) => {
      let attempt = 0;

      const tryOnce = (): void => {
        attempt += 1;
        const payload = encodeHelloPayload(route, this.sessionId, BT_TOKEN);
        const hello = new Packet(PacketType.HELLO, LinkType.BLUETOOTH, 0, payload);
        this.write(encodePacket(hello));

        let settled = false;
        const timer = setTimeout(() => {
          if (settled) {
            return;
          }
          settled = true;
          this.helloWaiter = null;
          if (attempt >= HELLO_ATTEMPTS) {
            resolve(false);
            return;
          }
          tryOnce();
        }, HELLO_TIMEOUT_MS);

        this.helloWaiter = (ok: boolean) => {
          if (settled) {
            return;
          }
          settled = true;
          clearTimeout(timer);
          resolve(ok);
        };
      };

      tryOnce();
    });
  }

  private write(bytes: Uint8Array): void {
    if (this.clientSocket < 0) {
      return;
    }
    const copy = new Uint8Array(bytes.length);
    copy.set(bytes, 0);
    try {
      socket.sppWrite(this.clientSocket, copy.buffer as ArrayBuffer);
    } catch (error) {
      const err = error as BusinessError;
      Logger.warn('sppWrite failed: ' + err.code + ' ' + err.message);
    }
  }

  sendAudio(opus: Uint8Array): void {
    if (!this.opened) {
      return;
    }
    if (this.sendQueue.length >= SEND_QUEUE_CAPACITY) {
      this.sendQueue.shift();
      this.statsValue.packetsDropped += 1;
    }
    const packet = new Packet(PacketType.AUDIO, LinkType.BLUETOOTH, this.sequence, opus);
    this.sequence = (this.sequence + 1) >>> 0;
    this.sendQueue.push(encodePacket(packet));
    this.drain();
  }

  private drain(): void {
    if (this.pumping || this.clientSocket < 0) {
      return;
    }
    this.pumping = true;
    this.pump();
  }

  private pump(): void {
    if (this.sendQueue.length === 0 || this.clientSocket < 0) {
      this.pumping = false;
      return;
    }
    const frame = this.sendQueue.shift() as Uint8Array;
    const buffer = new Uint8Array(frame.length);
    buffer.set(frame, 0);
    socket.sppWriteAsync(this.clientSocket, buffer.buffer as ArrayBuffer).then(() => {
      this.statsValue.packetsSent += 1;
      this.statsValue.bytesSent += frame.length;
      this.pump();
    }).catch((error: BusinessError) => {
      this.statsValue.packetsDropped += 1;
      Logger.warn('sppWriteAsync failed: ' + error.code + ' ' + error.message);
      this.pumping = false;
      this.opened = false;
    });
  }

  sendRoute(route: number): void {
    if (!this.opened) {
      return;
    }
    const packet = new Packet(PacketType.ROUTE, LinkType.BLUETOOTH, 0, encodeRoutePayload(route));
    this.write(encodePacket(packet));
  }

  async disconnect(reason: number): Promise<void> {
    if (this.clientSocket < 0) {
      return;
    }
    const message = SessionControlMessage.disconnectRequest(
      this.sessionId,
      LinkType.BLUETOOTH,
      LinkType.BLUETOOTH,
      reason
    );
    this.write(encodePacket(message.toPacket()));
    await new Promise<void>((resolve: () => void) => {
      setTimeout(() => {
        resolve();
      }, 400);
    });
    this.close();
  }

  close(): void {
    if (this.closing) {
      return;
    }
    this.closing = true;
    this.opened = false;
    this.sendQueue = [];
    this.pumping = false;
    this.helloWaiter = null;
    const id = this.clientSocket;
    this.clientSocket = -1;
    if (id >= 0) {
      try {
        socket.off('sppRead', id);
        socket.sppCloseClientSocket(id);
      } catch (error) {
        const err = error as BusinessError;
        Logger.warn('sppCloseClientSocket failed: ' + err.code + ' ' + err.message);
      }
    }
    this.closing = false;
  }

  getStats(): LinkStats {
    return this.statsValue;
  }
}