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
 * 控制面消息：HELLO / ROUTE / DATA(SessionControl)。
 * 对应参考实现 com.modi.connect.session.HelloSessionPayload 与 SessionControlMessage。
 */

import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { Packet, PacketType, isLinkType, bytesEqual } from './Protocol';

/** HELLO payload 中 token 的固定长度 */
const TOKEN_LENGTH: number = 8;
/** sessionId 长度 */
export const SESSION_ID_LENGTH: number = 16;

/** 路线（采集/输出模式）编码 */
export class RouteMode {
  /** 0：系统声音 → 电脑扬声器（整机播放） */
  static readonly SPEAKER: number = 0;
  /** 1：混音监听（手机外放 + 电脑接收） */
  static readonly MIX_MONITOR: number = 1;
  /** 2：虚拟麦克风（电脑把手机声音当成麦克风） */
  static readonly VIRTUAL_MIC: number = 2;
  /** 3：整活通道（自定义玩法） */
  static readonly PLAYGROUND: number = 3;

  static isValid(route: number): boolean {
    return route >= 0 && route <= 3;
  }

  static label(route: number): string {
    switch (route) {
      case RouteMode.SPEAKER:
        return '电脑扬声器';
      case RouteMode.MIX_MONITOR:
        return '混音监听';
      case RouteMode.VIRTUAL_MIC:
        return '虚拟麦克风';
      default:
        return '整活通道';
    }
  }
}

export class SessionControlAction {
  static readonly DISCONNECT_REQUEST: number = 1;
  static readonly DISCONNECT_ACK: number = 2;
}

export class DisconnectReason {
  static readonly USER_SWITCH: number = 1;
  static readonly REPAIR: number = 2;
  static readonly USER_STOP: number = 3;
}

export class DisconnectResult {
  static readonly NONE: number = 0;
  static readonly ACCEPTED: number = 1;
  static readonly IGNORED: number = 2;
}

export class HelloIdentity {
  route: number;
  token: string | null;
  sessionId: Uint8Array;

  constructor(route: number, token: string | null, sessionId: Uint8Array) {
    this.route = route;
    this.token = token;
    this.sessionId = sessionId;
  }
}

/** 生成 16 字节随机会话标识 */
export function newSessionId(): Uint8Array {
  const random: cryptoFramework.Random = cryptoFramework.createRandom();
  const blob: cryptoFramework.DataBlob = random.generateRandomSync(SESSION_ID_LENGTH);
  return blob.data;
}

/**
 * HELLO payload：
 *   LAN      — 17 字节：route(1) + sessionId(16)
 *   Wi-Fi 直连 — 25 字节：route(1) + token(8, ASCII, 不足补 0) + sessionId(16)
 */
export function encodeHelloPayload(route: number, sessionId: Uint8Array, token: string | null): Uint8Array {
  if (!RouteMode.isValid(route)) {
    throw new Error('route must be 0..3');
  }
  if (sessionId.length !== SESSION_ID_LENGTH) {
    throw new Error('sessionId must be 16 bytes');
  }
  if (token === null) {
    const payload: Uint8Array = new Uint8Array(1 + SESSION_ID_LENGTH);
    payload[0] = route;
    payload.set(sessionId, 1);
    return payload;
  }
  if (token.length < 1 || token.length > TOKEN_LENGTH) {
    throw new Error('token must be 1..8 ASCII bytes');
  }
  const payload: Uint8Array = new Uint8Array(1 + TOKEN_LENGTH + SESSION_ID_LENGTH);
  payload[0] = route;
  for (let i = 0; i < token.length; i++) {
    const code: number = token.charCodeAt(i);
    if (code < 0x20 || code > 0x7e) {
      throw new Error('token must be printable ASCII');
    }
    payload[1 + i] = code;
  }
  payload.set(sessionId, 1 + TOKEN_LENGTH);
  return payload;
}

/** 解码 HELLO/HELLO_ACK payload */
export function decodeHelloPayload(payload: Uint8Array, tokenRequired: boolean): HelloIdentity | null {
  const sessionOffset: number = tokenRequired ? 1 + TOKEN_LENGTH : 1;
  if (payload.length !== sessionOffset + SESSION_ID_LENGTH) {
    return null;
  }
  const route: number = payload[0];
  if (!RouteMode.isValid(route)) {
    return null;
  }
  let token: string | null = null;
  if (tokenRequired) {
    let tokenEnd: number = sessionOffset;
    for (let i = 1; i < sessionOffset; i++) {
      if (payload[i] === 0) {
        tokenEnd = i;
        break;
      }
    }
    for (let i = tokenEnd; i < sessionOffset; i++) {
      if (payload[i] !== 0) {
        return null;
      }
    }
    if (tokenEnd === 1) {
      return null;
    }
    let decoded: string = '';
    for (let i = 1; i < tokenEnd; i++) {
      const code: number = payload[i];
      if (code < 0x20 || code > 0x7e) {
        return null;
      }
      decoded += String.fromCharCode(code);
    }
    token = decoded;
  }
  return new HelloIdentity(route, token, payload.slice(sessionOffset));
}

/** HELLO_ACK 是否确认了我们发出的 sessionId */
export function matchesHelloAck(payload: Uint8Array, expectedSessionId: Uint8Array): boolean {
  const identity: HelloIdentity | null = decodeHelloPayload(payload, false);
  if (identity === null) {
    return false;
  }
  return bytesEqual(identity.sessionId, expectedSessionId);
}

/** ROUTE payload：1 字节新路线 */
export function encodeRoutePayload(route: number): Uint8Array {
  if (!RouteMode.isValid(route)) {
    throw new Error('route must be 0..3');
  }
  const payload: Uint8Array = new Uint8Array(1);
  payload[0] = route;
  return payload;
}

// ── DATA / SessionControl（24 字节） ──────────────────────

const CONTROL_LENGTH: number = 24;
const CONTROL_DOMAIN: number = 0x0f;
const CONTROL_TYPE: number = 0x01;
const CONTROL_VERSION: number = 0x01;

export class SessionControlMessage {
  action: number;
  sessionId: Uint8Array;
  oldLink: number;
  targetLink: number;
  reason: number;
  result: number;

  constructor(action: number, sessionId: Uint8Array, oldLink: number, targetLink: number,
    reason: number, result: number) {
    this.action = action;
    this.sessionId = sessionId;
    this.oldLink = oldLink;
    this.targetLink = targetLink;
    this.reason = reason;
    this.result = result;
  }

  encode(): Uint8Array {
    const payload: Uint8Array = new Uint8Array(CONTROL_LENGTH);
    payload[0] = CONTROL_DOMAIN;
    payload[1] = CONTROL_TYPE;
    payload[2] = CONTROL_VERSION;
    payload[3] = this.action;
    payload.set(this.sessionId, 4);
    payload[20] = this.oldLink;
    payload[21] = this.targetLink;
    payload[22] = this.reason;
    payload[23] = this.result;
    return payload;
  }

  /** DATA 包的 linkType 取旧链路（参考实现 SessionControlMessage.toPacket） */
  toPacket(): Packet {
    return new Packet(PacketType.DATA, this.oldLink, 0, this.encode());
  }

  static disconnectRequest(sessionId: Uint8Array, oldLink: number, targetLink: number,
    reason: number): SessionControlMessage {
    if (!isLinkType(oldLink) || !isLinkType(targetLink)) {
      throw new Error('unsupported link type');
    }
    return new SessionControlMessage(SessionControlAction.DISCONNECT_REQUEST, sessionId,
      oldLink, targetLink, reason, DisconnectResult.NONE);
  }

  static decode(payload: Uint8Array): SessionControlMessage | null {
    if (payload.length !== CONTROL_LENGTH) {
      return null;
    }
    if (payload[0] !== CONTROL_DOMAIN || payload[1] !== CONTROL_TYPE || payload[2] !== CONTROL_VERSION) {
      return null;
    }
    const action: number = payload[3];
    if (action !== SessionControlAction.DISCONNECT_REQUEST && action !== SessionControlAction.DISCONNECT_ACK) {
      return null;
    }
    const oldLink: number = payload[20];
    const targetLink: number = payload[21];
    if (!isLinkType(oldLink) || !isLinkType(targetLink)) {
      return null;
    }
    const reason: number = payload[22];
    if (reason < DisconnectReason.USER_SWITCH || reason > DisconnectReason.USER_STOP) {
      return null;
    }
    const result: number = payload[23];
    if (result !== DisconnectResult.NONE && result !== DisconnectResult.ACCEPTED &&
      result !== DisconnectResult.IGNORED) {
      return null;
    }
    if (action === SessionControlAction.DISCONNECT_REQUEST && result !== DisconnectResult.NONE) {
      return null;
    }
    if (action === SessionControlAction.DISCONNECT_ACK && result === DisconnectResult.NONE) {
      return null;
    }
    return new SessionControlMessage(action, payload.slice(4, 20), oldLink, targetLink, reason, result);
  }
}

/** 生成「我收到了你的断连请求」的 ACK */
export function ackFor(request: SessionControlMessage, result: number): SessionControlMessage {
  return new SessionControlMessage(SessionControlAction.DISCONNECT_ACK, request.sessionId,
    request.oldLink, request.targetLink, request.reason, result);
}