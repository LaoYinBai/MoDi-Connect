# MoDi 协议 0.1.1 — 线格式（互操作实现说明）

本文件记录鸿蒙端实现所依据的线上格式。格式取自官方 `modi-protocol-jvm-0.1.1.jar` 的字节码，
并用该 jar 的实际输出做了逐字节比对（见 `verification.md`）。协议本身由 Silvite 以专有许可发布，
这里只描述**互操作所必需**的字段布局，不包含原实现的源码。

## 1. 数据报结构

每个 UDP 数据报 = **15 字节包头 + payload**，全部**大端**（network byte order）。

| 偏移 | 长度 | 字段 | 取值 / 说明 |
| --- | --- | --- | --- |
| 0 | 4 | magic | `0x4C414242`（十进制 1279345218），即 ASCII `"LABB"` |
| 4 | 1 | version | 固定 `2` |
| 5 | 1 | type | 包类型，见下表 |
| 6 | 1 | linkType | 链路类型，见下表 |
| 7 | 4 | sequence | 无符号 32 位，音频包递增；控制包填 0 |
| 11 | 4 | payloadLength | payload 字节数 |
| 15 | N | payload | 由包类型决定 |

接收端校验：长度 ≥ 15、magic 相符、version == 2、`payloadLength == 总长度 - 15`、type 合法；
任一不符直接丢弃（不回 NACK）。**没有 CRC，没有加密，没有会话密钥**。

### 包类型

| type | 名称 | 方向 | payload |
| --- | --- | --- | --- |
| 1 | HELLO | 手机 → 电脑 | 17B（局域网）或 25B（P2P 带 token） |
| 2 | HELLO_ACK | 电脑 → 手机 | 17B |
| 3 | HELLO_NACK | 电脑 → 手机 | 0B |
| 4 | ROUTE | 手机 → 电脑 | 1B |
| 5 | ROUTE_ACK | 电脑 → 手机 | 0B |
| 6 | AUDIO | 手机 → 电脑 | Opus 包 |
| 7 | DATA | 双向 | 24B 会话控制 |

### 链路类型

| linkType | 名称 |
| --- | --- |
| 1 | 局域网 Wi-Fi LAN |
| 2 | Wi-Fi Direct（P2P） |
| 3 | 蓝牙 |
| 4 | USB |

## 2. 握手（UDP 12347）

手机是发起方，电脑被动等待。

```
手机                                         电脑
 │  HELLO(type=1, link=1, seq=0, [route|uuid]) │
 │ ──────────────────────────────────────────▶ │
 │                                             │  校验 payload 长度/route
 │        HELLO_ACK(type=2, link, seq=0, [route|uuid])
 │ ◀────────────────────────────────────────── │  或 HELLO_NACK(type=3, 空)
```

- **HELLO payload（17B，局域网）**：`[0] = route(0..3)`，`[1..16] = sessionId`（UUID 按标准
  大端字节序写入：先 most-significant 8 字节，再 least-significant 8 字节）。
- **P2P 版本（25B）**：`[0] = route`，`[1..8] = 8 字节 ASCII token`（不足补 `0x00`），
  `[9..24] = sessionId`。token 必须由调用方与电脑端一致。
- **HELLO_ACK payload（17B）**：`[0] = route`（原样回显），`[1..16] = sessionId`。
  手机必须校验 sessionId 与自己发出的一致，否则视为未握手。
- **HELLO_NACK**：空 payload，表示电脑拒绝（路由不可用或 token 不符）。
- 重发策略（Android 端语义，本端一致）：最多 3 次，单次等 600ms，间隔 200ms；局域网总预算约 2.2s。

## 3. 音频（UDP 12345）

- 编码：**Opus**，`OPUS_APPLICATION_AUDIO`，48 kHz，单声道，20 ms/帧（960 samples，1920 字节 PCM），
  目标码率 128 kbps，`complexity=10`，`signal=MUSIC`，CVBR 约束，`INBAND_FEC=1`，丢包预期 15%。
- 每帧编码结果作为一个 AUDIO 包：`type=6`，`linkType=1`，`sequence` 从 0 递增（`uint32` 回绕），
  payload 即 Opus 数据。
- 发送端队列容量 64 帧，满则丢最旧帧（宁可丢帧也不阻塞采集）。
- 接收端按 `sequence` 做抖动缓冲迟到过久的帧丢弃；两端都不做重传。

## 4. 路线热切换（UDP 12347）

推流过程中切换路线，发 ROUTE：

- payload：`[0] = newRoute(0..3)`，`sequence = 0`。
- 电脑端收到后做 **150ms 防抖**（快速连点只生效最后一次），回 ROUTE_ACK（空 payload）。
- 手机不需要等 ACK，但实现里会保留一个 800ms 的等待窗口用于日志。

路线语义：

| route | 名称 | 电脑端行为 |
| --- | --- | --- |
| 0 | 电脑扬声器 | 解码后直接送到默认输出设备 |
| 1 | 混音监听 | 同时进输出设备与虚拟设备（手机端也出声需手机自己播放） |
| 2 | 虚拟麦克风 | 写入虚拟麦克风，会议/直播软件可当麦克风选 |
| 3 | 整活通道 | 走虚拟设备的第二条通道，配合电脑端的变声/混音 |

## 5. 会话控制（DATA，UDP 12347）

24 字节定长 payload：

| 偏移 | 字段 | 说明 |
| --- | --- | --- |
| 0 | domain | 固定 `0x0F` |
| 1 | messageType | 固定 `0x01` |
| 2 | version | 固定 `0x01` |
| 3 | action | `1` = DISCONNECT_REQUEST，`2` = DISCONNECT_ACK |
| 4..19 | sessionId | 16 字节 UUID |
| 20 | oldLink | 当前链路（1..4） |
| 21 | targetLink | 目标链路（1..4） |
| 22 | reason | `1` 用户切换，`2` 修复重连，`3` 用户停止 |
| 23 | result | `0` NONE，`1` ACCEPTED，`2` IGNORED |

约束：REQUEST 的 `result` 必须为 0；ACK 的 `result` 不能为 0；`oldLink/targetLink` 必须是合法链路值。
DATA 包的包头 `linkType` 填 `oldLink`。

## 6. mDNS 发现

- 服务类型：**`_modi._udp`**
- 服务端口：音频端口（12345）
- 电脑端用 Makaretu mDNS 发布；手机端只做发现与解析，不发布服务。
- 鸿蒙端流程：`createDiscoveryService(context, '_modi._udp')` → `on('serviceFound')` →
  `resolveLocalService()` 拿 IP/端口 → 去重后交给界面。

## 7. 黄金向量

以下字节由官方 jar 实际编码得出（固定 `sessionId = 00112233-4455-6677-8899-aabbccddeeff`），
`SelfTest.ets` 会在手机上复算并比对：

| 用例 | 十六进制 |
| --- | --- |
| HELLO（route=0, link=1） | `4c41424202010100000000000000110000112233445566778899aabbccddeeff` |
| HELLO_ACK | `4c41424202020100000000000000110000112233445566778899aabbccddeeff` |
| ROUTE（route=2） | `4c414242020401000000000000000102` |
| ROUTE_ACK | `4c4142420205010000000000000000` |
| AUDIO（seq=960, 16B 测试载荷） | `4c414242020601000003c000000010a0a1a2a3a4a5a6a7a8a9aaabacadaeaf` |
| DATA DISCONNECT（1→2, 用户切换） | `4c41424202070100000000000000180f01010100112233445566778899aabbccddeeff01020100` |

第 5 条的载荷是 `0xA0 0xA1 … 0xAF`，用于验证"载荷长度 + 原样透传"，不是真实 Opus 数据。

## 8. 与原实现的差异

| 项 | Android 端 | 鸿蒙端 | 影响 |
| --- | --- | --- | --- |
| 协议库 | 链接 `modi-protocol-jvm` jar | ArkTS 重新实现 | 已用黄金向量逐字节对齐 |
| 音频编码 | JNI + libopus 1.5 | NDK + libopus 1.5.2（vendored） | 码流参数相同，可互解 |
| 发现 | Android NsdManager | 鸿蒙 `@ohos.net.mdns` | 行为一致，回调模型不同 |
| 采集 | AudioRecord / AudioPlaybackCapture | AudioCapturer（仅麦克风） | 系统内录待接入 |
| 链路 | LAN / P2P / BT / USB | 目前仅 LAN | 见 roadmap |

## 9. 参考

- 原项目：<https://github.com/LaoYinBai/MoDi-Connect>
- 协议产物：`third_party/modi-protocol/`（jar 与 nupkg，专有许可）
- 本端实现：`entry/src/main/ets/core/protocol/`