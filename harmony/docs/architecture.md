# 架构说明

## 1. 分层

```
┌──────────────────────────────────────────────────────────┐
│ pages/Index.ets          ArkUI 声明式界面（只读快照）      │
│ pages/SelfTest.ets       协议自检                          │
├──────────────────────────────────────────────────────────┤
│ core/session/SessionController.ets   状态机 / 业务编排      │
├───────────────┬──────────────────────┬───────────────────┤
│ core/net      │ core/audio           │ core/settings     │
│ Discovery     │ AudioCapture         │ AppSettings       │
│ LanTransport  │ PcmFrameAssembler    │ （preferences）    │
│               │ OpusEncoder          │                   │
│               │ AudioPipeline        │                   │
├───────────────┴──────────────────────┴───────────────────┤
│ core/protocol   Protocol / Messages / GoldenVectors       │
├──────────────────────────────────────────────────────────┤
│ cpp/  modi_opus.cpp  ← NAPI →  libopus 1.5.2（vendored）   │
└──────────────────────────────────────────────────────────┘
```

依赖是单向的：`pages → session → {net, audio, settings} → protocol`。协议层不依赖任何鸿蒙能力
（除了 `newSessionId` 用 `cryptoFramework`），因此可以脱离设备做单元测试与影子实现比对。

## 2. 数据流（推流中）

```
AudioCapturer 'readData'(ArrayBuffer)
        │  ~10ms 一块，大小不定
        ▼
PcmFrameAssembler.push()         累积成 1920B = 960 samples = 20ms
        ▼
applyGain(frame, gain)           int16 逐样本乘增益并夹取
        ▼
frameRms(frame)                  算电平（给界面电平条与静音检测）
        ▼
OpusEncoder.encode(frame)        NAPI 调用，返回 ~320B 的 Opus 包
        ▼
LanTransport.sendAudio(opus)     包头 + payload，入队（容量 64）
        ▼
drain()                          串行 await udp.send，保证包序
        ▼
UDP 12345 → 电脑端
```

**为什么发送串行而不是 fire-and-forget**：鸿蒙的 `UDPSocket.send` 是异步 promise，并发发送时
到达顺序不保证；音频包一旦乱序，电脑端的抖动缓冲会把迟到的帧直接丢掉。串行 await 的代价是每包
一次微任务切换，20ms 一帧的量级完全够用。

**背压策略**：队列 64 帧（≈1.28s）。网络卡住时丢最旧帧，绝不让采集回调阻塞——采集回调被阻塞会
导致系统音频框架丢弃后续 buffer，听起来是"卡顿"而不是"欠载"。

## 3. 状态机

```
IDLE ──start()──▶ DISCOVERING ──mDNS 命中 / 上次地址──▶ HANDSHAKING ──ACK──▶ STREAMING
  ▲                    │                                   │                    │
  │                    │ 用户取消                           │ 超时/拒绝           │ 连接断开
  │                    ▼                                   ▼                    ▼
  └────stop()──── STOPPING ◀──────────────────────────── ERROR ◀──────────────┘
```

- 状态与文案由 `SessionController.stateText()/setState()` 统一产出，界面只渲染。
- `STREAMING` 下每 500ms tick 一次：算码率（字节增量）、刷新电平、累计时长；`transport.isOpen()`
  为 false 时自动转 `ERROR` 并停掉采集。
- 路线切换不改变状态：`setRoute()` 在 `STREAMING` 时只发 ROUTE 包。

## 4. 并发与生命周期

ArkTS 是单线程事件循环，没有真正的锁；需要小心的只有"回调里再触发异步"的顺序问题。

- `SessionController.connectTo()` 用 `connecting` 布尔量防重入（用户连点开始按钮、mDNS 连续回调）。
- `LanTransport.waitAck()` 是**单槽**等待器：同一时刻只可能有一个握手或断连在等 ACK，复用无冲突。
  超时器与完成回调都会清空槽位，避免 late ACK 唤醒错误的等待者。
- `drain()` 用 `pumping` 布尔量保证同一时刻只有一个发送循环。
- 页面 `aboutToDisappear()` 调 `controller.dispose()`；`stop()` 里逆序释放：断开 → 停采集 → 停发现 →
  退后台 → 清定时器。
- 后台长时任务失败**不阻塞推流**：只在日志里记一条 warn。部分设备/低电量模式下系统会拒绝启动，
  那时应用仍可前台推流。

## 5. 关键文件职责

| 文件 | 职责 | 不做什么 |
| --- | --- | --- |
| `core/protocol/Protocol.ets` | 包头编解码、常量、字节工具 | 不碰 socket、不碰音频 |
| `core/protocol/Messages.ets` | HELLO/ROUTE/DATA 语义与校验 | 不做重发与超时 |
| `core/protocol/GoldenVectors.ets` | 官方字节向量 + 自检逻辑 | 不依赖运行时状态 |
| `core/net/Discovery.ets` | mDNS 生命周期、去重、解析 | 不做选择策略（交给 session） |
| `core/net/LanTransport.ets` | 双 UDP 通道、握手、队列、包序 | 不关心 Opus 内容 |
| `core/audio/AudioCapture.ets` | AudioCapturer 生命周期、中断处理 | 不做分帧与增益 |
| `core/audio/PcmFrameAssembler.ets` | 任意块 → 1920B 定长帧 | 不做编码 |
| `core/audio/AudioPipeline.ets` | 串联采集→分帧→增益→编码→回调 | 不发送 |
| `core/session/SessionController.ets` | 状态机、设备选择、后台任务、统计 | 不直接操作字节 |
| `cpp/modi_opus.cpp` | NAPI 句柄表 + opus_encoder_* | 不解析协议 |

## 6. native 边界

- ArkTS 侧只看到三个整数/字节操作：`createEncoder(...) -> id`、`encode(id, pcm) -> ArrayBuffer`、
  `destroyEncoder(id)`。指针在 C++ 的 `unordered_map` 里，永不跨语言暴露。
- 每次 `encode` 传入 `frame.buffer.slice(...)`（新 ArrayBuffer），避免 GC 期间原 buffer 被移动。
- 失败用 `napi_throw_error`，ArkTS 侧 catch 后按"丢帧"处理，不中断推流。

## 7. 扩展点

想加一条新链路（蓝牙 / USB / P2P），需要实现的最小面：

1. `core/net/` 下新增 `XxxTransport`，对外暴露与 `LanTransport` 相同的四个方法：
   `connect()/sendAudio()/sendRoute()/disconnect()/close()`。
2. `SessionController` 里按链路类型选择 transport（目前硬编码 `LanTransport`，只需加一个工厂）。
3. 协议层不用改：包头里的 `linkType` 填入新链路的枚举值即可。

系统内录已按这个思路实现：`core/audio/SystemAudioCapture.ets` 通过 `libmodiaudiocap.so`
（`cpp/modi_audiocap.cpp`，`OH_AVScreenCapture` + `OH_ALL_PLAYBACK` + 原始流回调）拿到 PCM，
在 ArkTS 侧下混成单声道后交给 `PcmFrameAssembler`；`AudioPipeline` 按路线选择 MIC / INNER / MIX，
MIX 时两路各自组帧后按最长队列 4 帧对齐相加（丢最旧，防止延迟越滚越大）。