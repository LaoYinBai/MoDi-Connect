/*
 * MoDi Connect for HarmonyOS
 * Copyright (C) 2026 MoDi Connect HarmonyOS port contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

/**
 * MoDi 二进制线格式（0.1.1）—— 与 third_party/modi-protocol 的
 * com.modi.protocol.PacketHeader / PacketHeaderCodec 字节级一致。
 *
 * 包结构（大端）：
 *   offset 0  int32  magic       = 1279345218 (0x4C414242)
 *   offset 4  int8   version     = 2
 *   offset 5  int8   type        PacketType
 *   offset 6  int8   linkType    LinkType
 *   offset 7  int32  sequence
 *   offset 11 int32  payloadLen
 *   offset 15 byte[] payload
 *
 * 协议为专有许可（PROPRIETARY-PROTOCOL-LICENSE-1.0），此处仅为本机互操作
 * 所做的独立重实现，未包含原始二进制；分发前请与协议作者确认授权。
 */

export const MODI_MAGIC: number = 0x4c414242;
export const PROTOCOL_VERSION: number = 2;
export const HEADER_SIZE: number = 15;

/** Windows 端接收音频的 UDP 端口 */
export const AUDIO_PORT: number = 12345;
/** Windows 端握手/控制 UDP 端口 */
export const HANDSHAKE_PORT: number = 12347;
/** Windows 端通过 mDNS 发布的服务类型 */
export const MDNS_SERVICE_TYPE: string = '_modi._udp';

/**
 * 包类型码。用带静态只读字段的类而不是 enum：
 * 线格式需要的是 number，可在任何位置直接参与运算与比较。
 */
export class PacketType {
  static readonly HELLO: number = 1;
  static readonly HELLO_ACK: number = 2;
  static readonly HELLO_NACK: number = 3;
  static readonly ROUTE: number = 4;
  static readonly ROUTE_ACK: number = 5;
  static readonly AUDIO: number = 6;
  static readonly DATA: number = 7;
}

/** 链路类型码 */
export class LinkType {
  static readonly WIFI_LAN: number = 1;
  static readonly WIFI_DIRECT: number = 2;
  static readonly BLUETOOTH: number = 3;
  static readonly USB: number = 4;
}

export class Packet {
  type: number;
  linkType: number;
  sequence: number;
  payload: Uint8Array;

  constructor(type: number, linkType: number, sequence: number, payload: Uint8Array) {
    this.type = type;
    this.linkType = linkType;
    this.sequence = sequence;
    this.payload = payload;
  }
}

export function encodePacket(packet: Packet): Uint8Array {
  const payloadLen: number = packet.payload.length;
  const out: Uint8Array = new Uint8Array(HEADER_SIZE + payloadLen);
  const view: DataView = new DataView(out.buffer, out.byteOffset, out.byteLength);
  view.setUint32(0, MODI_MAGIC, false);
  view.setUint8(4, PROTOCOL_VERSION);
  view.setUint8(5, packet.type & 0xff);
  view.setUint8(6, packet.linkType & 0xff);
  view.setUint32(7, packet.sequence >>> 0, false);
  view.setUint32(11, payloadLen, false);
  out.set(packet.payload, HEADER_SIZE);
  return out;
}

/**
 * 解码并校验一个完整包；任何一项校验失败都返回 null（与参考实现丢弃策略一致）。
 */
export function tryDecodePacket(data: Uint8Array): Packet | null {
  if (data.length < HEADER_SIZE) {
    return null;
  }
  const view: DataView = new DataView(data.buffer, data.byteOffset, data.byteLength);
  const magic: number = view.getUint32(0, false) >>> 0;
  if (magic !== MODI_MAGIC) {
    return null;
  }
  if (view.getUint8(4) !== PROTOCOL_VERSION) {
    return null;
  }
  const typeCode: number = view.getUint8(5);
  if (!isKnownPacketType(typeCode)) {
    return null;
  }
  const linkType: number = view.getUint8(6);
  const sequence: number = view.getUint32(7, false) >>> 0;
  const payloadLen: number = view.getUint32(11, false) >>> 0;
  if (payloadLen !== data.length - HEADER_SIZE) {
    return null;
  }
  return new Packet(typeCode, linkType, sequence, data.slice(HEADER_SIZE));
}

export function isKnownPacketType(code: number): boolean {
  return code >= PacketType.HELLO && code <= PacketType.DATA;
}

export function isLinkType(linkType: number): boolean {
  return linkType >= LinkType.WIFI_LAN && linkType <= LinkType.USB;
}

export function packetTypeName(code: number): string {
  switch (code) {
    case PacketType.HELLO:
      return 'HELLO';
    case PacketType.HELLO_ACK:
      return 'HELLO_ACK';
    case PacketType.HELLO_NACK:
      return 'HELLO_NACK';
    case PacketType.ROUTE:
      return 'ROUTE';
    case PacketType.ROUTE_ACK:
      return 'ROUTE_ACK';
    case PacketType.AUDIO:
      return 'AUDIO';
    case PacketType.DATA:
      return 'DATA';
    default:
      return 'UNKNOWN(' + code + ')';
  }
}

// ── 字节工具 ─────────────────────────────────────────────

const HEX_DIGITS: string = '0123456789abcdef';

export function bytesToHex(bytes: Uint8Array): string {
  let out: string = '';
  for (let i = 0; i < bytes.length; i++) {
    const b: number = bytes[i] & 0xff;
    out += HEX_DIGITS.charAt(b >> 4) + HEX_DIGITS.charAt(b & 0x0f);
  }
  return out;
}

export function hexToBytes(hex: string): Uint8Array {
  const clean: string = hex.trim();
  const len: number = clean.length >> 1;
  const out: Uint8Array = new Uint8Array(len);
  for (let i = 0; i < len; i++) {
    out[i] = parseInt(clean.substring(i * 2, i * 2 + 2), 16);
  }
  return out;
}

export function concatBytes(head: Uint8Array, tail: Uint8Array): Uint8Array {
  const out: Uint8Array = new Uint8Array(head.length + tail.length);
  out.set(head, 0);
  out.set(tail, head.length);
  return out;
}

export function bytesEqual(a: Uint8Array, b: Uint8Array): boolean {
  if (a.length !== b.length) {
    return false;
  }
  for (let i = 0; i < a.length; i++) {
    if (a[i] !== b[i]) {
      return false;
    }
  }
  return true;
}