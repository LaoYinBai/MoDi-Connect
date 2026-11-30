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
 * 黄金向量：由官方 modi-protocol-jvm-0.1.1.jar（PacketHeaderCodec）生成的真实字节，
 * 用于在没有 Windows 对端的场合验证 ArkTS 协议层。见 docs/verification.md。
 */

import {
  Packet,
  PacketType,
  LinkType,
  encodePacket,
  tryDecodePacket,
  bytesToHex,
  hexToBytes,
  bytesEqual
} from './Protocol';

import {
  encodeHelloPayload,
  encodeRoutePayload,
  matchesHelloAck,
  SessionControlMessage,
  DisconnectReason,
  SESSION_ID_LENGTH
} from './Messages';

/** 自检固定使用的 sessionId：00112233-4455-6677-8899-aabbccddeeff */
export const GOLDEN_SESSION_ID_HEX: string = '00112233445566778899aabbccddeeff';

export const GOLDEN_HELLO_LAN: string =
  '4c41424202010100000000000000110000112233445566778899aabbccddeeff';
export const GOLDEN_HELLO_ACK: string =
  '4c41424202020100000000000000110000112233445566778899aabbccddeeff';
export const GOLDEN_ROUTE_2: string =
  '4c414242020401000000000000000102';
export const GOLDEN_ROUTE_ACK: string =
  '4c4142420205010000000000000000';
export const GOLDEN_AUDIO_SEQ960: string =
  '4c414242020601000003c000000010a0a1a2a3a4a5a6a7a8a9aaabacadaeaf';
export const GOLDEN_DATA_DISCONNECT: string =
  '4c41424202070100000000000000180f01010100112233445566778899aabbccddeeff01020100';
export const GOLDEN_HEADER_HELLO_SEQ7: string =
  '4c41424202010100000007000000110000112233445566778899aabbccddeeff';

export class GoldenResult {
  name: string;
  expected: string;
  actual: string;
  passed: boolean;
  detail: string;

  constructor(name: string, expected: string, actual: string, passed: boolean, detail: string) {
    this.name = name;
    this.expected = expected;
    this.actual = actual;
    this.passed = passed;
    this.detail = detail;
  }
}

function sid(): Uint8Array {
  return hexToBytes(GOLDEN_SESSION_ID_HEX);
}

function audioPayload(): Uint8Array {
  const payload: Uint8Array = new Uint8Array(16);
  for (let i = 0; i < payload.length; i++) {
    payload[i] = 0xa0 + i;
  }
  return payload;
}

function expectEncode(name: string, expectedHex: string, packet: Packet): GoldenResult {
  const actual: string = bytesToHex(encodePacket(packet));
  return new GoldenResult(name, expectedHex, actual, actual === expectedHex, 'encode');
}

function expectTrue(name: string, passed: boolean, detail: string): GoldenResult {
  return new GoldenResult(name, 'true', passed ? 'true' : 'false', passed, detail);
}

/**
 * 运行全部协议自检：6 条编码向量 + 4 条解码/往返断言。
 */
export function runProtocolSelfTest(): GoldenResult[] {
  const results: GoldenResult[] = [];
  const session: Uint8Array = sid();

  const helloPayload: Uint8Array = encodeHelloPayload(0, session, null);
  results.push(expectEncode('HELLO_LAN', GOLDEN_HELLO_LAN,
    new Packet(PacketType.HELLO, LinkType.WIFI_LAN, 0, helloPayload)));

  results.push(expectEncode('HELLO_ACK', GOLDEN_HELLO_ACK,
    new Packet(PacketType.HELLO_ACK, LinkType.WIFI_LAN, 0, helloPayload)));

  results.push(expectEncode('ROUTE_2', GOLDEN_ROUTE_2,
    new Packet(PacketType.ROUTE, LinkType.WIFI_LAN, 0, encodeRoutePayload(2))));

  results.push(expectEncode('ROUTE_ACK', GOLDEN_ROUTE_ACK,
    new Packet(PacketType.ROUTE_ACK, LinkType.WIFI_LAN, 0, new Uint8Array(0))));

  results.push(expectEncode('AUDIO_SEQ960', GOLDEN_AUDIO_SEQ960,
    new Packet(PacketType.AUDIO, LinkType.WIFI_LAN, 960, audioPayload())));

  const disconnect: SessionControlMessage = SessionControlMessage.disconnectRequest(
    session, LinkType.WIFI_LAN, LinkType.WIFI_DIRECT, DisconnectReason.USER_SWITCH);
  results.push(expectEncode('DATA_DISCONNECT', GOLDEN_DATA_DISCONNECT, disconnect.toPacket()));

  results.push(expectEncode('HEADER_HELLO_SEQ7', GOLDEN_HEADER_HELLO_SEQ7,
    new Packet(PacketType.HELLO, LinkType.WIFI_LAN, 7, helloPayload)));

  // ── 解码与往返 ──
  const decodedHello: Packet | null = tryDecodePacket(hexToBytes(GOLDEN_HELLO_LAN));
  let helloOk: boolean = false;
  if (decodedHello !== null) {
    helloOk = decodedHello.type === PacketType.HELLO &&
      decodedHello.linkType === LinkType.WIFI_LAN &&
      decodedHello.sequence === 0 &&
      decodedHello.payload.length === 1 + SESSION_ID_LENGTH &&
      bytesEqual(decodedHello.payload.slice(1), session);
  }
  results.push(expectTrue('DECODE_HELLO_LAN', helloOk, 'type/link/seq/payload 全字段一致'));

  const decodedAck: Packet | null = tryDecodePacket(hexToBytes(GOLDEN_HELLO_ACK));
  const ackOk: boolean = decodedAck !== null && matchesHelloAck(decodedAck.payload, session);
  results.push(expectTrue('DECODE_HELLO_ACK_MATCH', ackOk, 'HELLO_ACK 的 sessionId 与请求一致'));

  const otherSession: Uint8Array = new Uint8Array(SESSION_ID_LENGTH);
  const ackMismatch: boolean = decodedAck !== null && !matchesHelloAck(decodedAck.payload, otherSession);
  results.push(expectTrue('HELLO_ACK_REJECT_OTHER_SESSION', ackMismatch, '不同 sessionId 必须拒绝'));

  const truncated: Packet | null = tryDecodePacket(hexToBytes(GOLDEN_HELLO_LAN).slice(0, 20));
  results.push(expectTrue('REJECT_TRUNCATED', truncated === null, '长度不足/长度字段不符必须丢弃'));

  const corrupted: Uint8Array = hexToBytes(GOLDEN_HELLO_LAN);
  corrupted[0] = 0x00;
  results.push(expectTrue('REJECT_BAD_MAGIC', tryDecodePacket(corrupted) === null, 'magic 不符必须丢弃'));

  const roundTrip: Uint8Array = encodePacket(new Packet(PacketType.AUDIO, LinkType.WIFI_LAN, 42,
    hexToBytes(GOLDEN_AUDIO_SEQ960).slice(15)));
  const roundTripDecoded: Packet | null = tryDecodePacket(roundTrip);
  results.push(expectTrue('ROUND_TRIP_AUDIO',
    roundTripDecoded !== null && roundTripDecoded.sequence === 42 &&
      bytesEqual(roundTripDecoded.payload, audioPayload()),
    'AUDIO 编码→解码 往返一致'));

  return results;
}