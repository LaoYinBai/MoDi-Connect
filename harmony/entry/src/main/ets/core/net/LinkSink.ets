/*
 * 墨堤互联 · 鸿蒙端
 * 链路汇聚点：局域网(UDP) 与 蓝牙(RFCOMM) 都实现同一套向下接口。
 *
 * SessionController 只依赖 LinkSink，不关心底层是 UDP 还是蓝牙流。
 */

export interface LinkStats {
  packetsSent: number;
  bytesSent: number;
  packetsDropped: number;
}

export interface LinkSink {
  // 已建立可推流的数据通道
  isOpen(): boolean;

  // 一个 Opus 包（不含 15 字节包头），内部负责封包与发送
  sendAudio(opus: Uint8Array): void;

  // 推流中热切路线
  sendRoute(route: number): void;

  // 主动断开（发 DISCONNECT_REQUEST 并等 ACK）
  disconnect(reason: number): Promise<void>;

  // 立即关闭，不做礼貌道别（异常路径用）
  close(): void;

  getStats(): LinkStats;
}