# 验证记录

**当前状态**：本工程已在 **DevEco Studio 26.0.1 Beta1（hvigor 6.26.20 / HarmonyOS SDK 26.0.1 / API 26）**
上**完成真实编译**，产出 `entry-default-unsigned.hap`（2.32 MB），其中包含为 `arm64-v8a` 编译的
`libmodiopus.so`。**真机已就位**（HUAWEI SGT-AL10 / OpenHarmony-7.0.0.111 / API 26 / arm64-v8a，
`hdc` 可连），但**安装卡在签名**：商用设备不信任 OpenHarmony 测试根证书，必须用华为账号的自动签名
（详见 `docs/build-on-device.md` 第 3.1 节）。因此「手机与电脑对流」这一环还没跑过。

这份文件把「已经证明的」和「只能等真机的」分开写清楚。

## 一、已经证明的

### 1. 协议字节与官方实现逐字节一致（强证据）

方法：用 JDK 21 + 官方 `modi-protocol-jvm-0.1.1.jar` + `kotlin-stdlib`，反射调用 `Packet` 的合成
构造器，让**官方代码**编码出 HELLO / HELLO_ACK / ROUTE / ROUTE_ACK / AUDIO / DATA 样本；再用一份
Python 影子实现（`struct.pack('>IBBBII', ...)`）独立复算，两边 hex 完全相同。

结论：包头字段顺序、大端序、payload 布局、UUID 字节序、24 字节控制报文的域/类型/版本/结果位全部正确。
7 条编码向量已固化进 `core/protocol/GoldenVectors.ets`，可在手机上复跑（「我的 → 探测协议」）。

### 2. 用**真实 ArkTS 源码**跑过黄金向量（最强的一条）

不是"同构转写"，是把上线的两个文件直接编译执行：用 IDE 自带的 TypeScript 编译器
（`plugins\codelinter\node_modules\typescript\lib\tsc.js`）把 `Protocol.ets` / `Messages.ets`
编译成 JS（仅把 `@kit.CryptoArchitectureKit` 换成一个基于 `node:crypto` 的 10 行 shim），
再用 IDE 自带 node 执行：

```
PASS HELLO_LAN      PASS HELLO_ACK       PASS ROUTE_2        PASS ROUTE_ACK
PASS AUDIO_SEQ960   PASS DATA_DISCONNECT PASS HEADER_HELLO_SEQ7
PASS DECODE_HELLO   PASS HELLO_ACK_MATCH
RESULT: ENCODE VECTORS ALL PASS
```

即**上线代码产出的字节与官方 0.1.1 jar 逐字节一致**；`newSessionId()` 长度为 16 字节。

同样的方法验证了 `PcmFrameAssembler.ets`（13 项全 PASS）：逐字节累积、混合块长（1/13/127/512/
1000/3/1919/2000 字节）切帧后字节完整性一致、正好 1920 字节不产生空帧、`applyGain` 恒等/加倍/
上下溢出夹取、`frameRms` 静音为 0、满幅为 1。

### 2.1 解码侧失败路径

6 条断言（ACK 匹配、他人 session 拒绝、截断拒绝、magic 错误拒绝、round-trip）覆盖主要拒绝条件，
均已随上面的 tsc 测试一起跑过。

### 3. 真实编译通过（2026-11-29 实测）

| 检查项 | 结果 |
| --- | --- |
| `hvigor.js --mode module -p product=default assembleHap` | **BUILD SUCCESSFUL**，34 个任务全执行 |
| native 编译 | `libs/arm64-v8a/libmodiopus.so` + `libc++_shared.so` 打进 HAP |
| ArkTS 编译 | 0 error；20 条警告 → 修掉弃用 API 后 **15 条**，均为设备能力提示或 napi 校验提示 |
| HAP | `entry-default-unsigned.hap`，2.32 MB；含 `module.json`、`ets/modules.abc`、`resources.index` |
| 构建耗时 | 首次（含 opus 编译）约 40 秒；增量约 10 秒 |

编译过程中修掉的真实缺陷（都是只有编译器能发现的）：

1. `AudioCapturer.on('error')` —— 该版本 SDK 的 `on` 只接受 `'readData'` / `'audioInterrupt'`；
2. `wantAgent.WantAgent` / `abilityAccessCtrl.PermissionRequestResult` —— 这两个类型名在 API 26 的
   d.ts 里不存在，改为让 `await` / `.then()` 自行推断；
3. `@Prop enabled` —— `enabled` 是 `CustomComponent` 的内置属性，子组件同名会类型冲突，改名 `available`；
4. `promptAction.showToast` / `router.pushUrl` / `router.back` —— API 26 已弃用，换成
   `this.getUIContext().getPromptAction()` / `getRouter()`。

### 4. vendored libopus 可编译

`entry/src/main/cpp/third_party/opus`（opus 1.5.2，413 文件 / 4.17 MB，按 FullName 排序的清单
SHA256 `FD10EFC992DB7048C81D9DC1F10F5F1D169F1C2B63415E255EB37A619B6BF72A`）在 OHOS NDK clang 下
一次编译通过，`modi_opus.cpp` 的四个 napi 导出均被链接进 `libmodiopus.so`。

### 5. 静态复核

- 所有 `.ets` 逐文件复读：无 `any`、无 `for...in`、无函数型 `@Builder` 参数、集合只用数组。
- 所有 `.json5` 去注释后与 JSON 等价，且已被 hvigor 实际解析。
- `module.json5` 的 `srcEntry`、`main_pages.json` 的页面路径、`oh-package.json5` 的
  `file:./src/main/cpp/types/libmodiopus` 三处路径与实际文件一一对应。

### 6. 模拟接收端自检 12/12

`tools/fake-receiver.py --selftest`（纯标准库、自带 TCP/UDP 客户端）用回环网卡跑完整流程，结果：

```
PASS HELLO_ACK type          PASS HELLO_ACK session echo
PASS ROUTE_ACK type          PASS route applied
PASS DATA ACK type           PASS DATA ACK action/result
PASS audio packets counted   PASS audio bytes counted
PASS no sequence gaps
PASS mDNS answers present    PASS mDNS carries service name  PASS mDNS carries port
12/12 checks passed
```

它验证的是**接收端语义**（PC 侧该回什么包、mDNS 应答该长什么样、序号该怎么数），所以手机一旦装上，
两边能立刻对上话——这也说明本工程的协议实现不是"只能自说自话"。

## 二、真机端到端（2026-11-29 实测通过）

设备 `SGT-AL10` / `OpenHarmony-7.0.0.111`（API 26，arm64-v8a），华为账号自动签名安装，
手机与电脑经「USB 共享网络」同处 `192.168.11.0/24`（电脑 `192.168.11.4`），电脑侧跑
`tools/fake-receiver.py` 作为接收端。手机端点「开始推流」后，接收端日志：

```
[192.168.11.1] HELLO link=LAN route=2 -> HELLO_ACK
first AUDIO packet: 124 bytes payload, link=LAN
  audio   50.1 pkt/s    126.7 kbps  total=1392 pkt  gaps=0  missing=0
  audio   49.8 pkt/s    125.4 kbps  total=1493 pkt  gaps=0  missing=0
```

| 验证点 | 结果 | 证据 |
| --- | --- | --- |
| 麦克风采集 48 kHz / 单声道 / S16 | ✅ | 稳定 **50.0 包/秒**（20 ms 一帧，无抖动） |
| HELLO 握手与路由携带 | ✅ | `HELLO link=LAN route=2 -> HELLO_ACK`（route=2 与界面选中的「虚拟麦克风」一致） |
| Opus 编码 + 协议封装 | ✅ | 首包 payload 124 字节；稳态 ~312 字节/包 |
| UDP 发送 / 防火墙 | ✅ | 加了一条 `UDP 12345,12347,5353` 入站规则（Public 配置文件）后通 |
| 序号连续、无丢包 | ✅ | 2047 包 `gaps=0 missing=0`（约 41 秒） |
| 协议自检页（App 内） | ✅ | 13/13 全通过，字节与官方 jar 逐字一致 |

仍未覆盖、需要后续单独验的：

| 验证点 | 状态 | 怎么验 |
| --- | --- | --- |
| mDNS 自动发现 | ⚠️ 第一次是用手填 IP 连上的，自动发现未单独确认 | 手机在同一网段时打开 App，「换一台」列表应出现电脑名 |
| 后台常驻是否被杀 | ⏳ | 熄屏 5 分钟回来看码率是否还在走 |

（「推流中热切路线」已在 2.2 里实测通过，从本表移出。）

### 2.1 对端换成官方 Windows 客户端（v1.0.8，2026-11-29 通过）

接收端从自写的 `fake-receiver.py` 换成**官方客户端**（`MoDi-Windows-x64-1.0.8.exe`，
SHA256 `8b3fa7b9b7fce566990ddd439b804e17d90409a5555875f1c039005a8faf2efb`，
与官方 `.sha256` 一致；安装到 `C:\Program Files\墨堤\MoDi.Desktop.exe`）。

- 客户端启动后即监听 `UDP 0.0.0.0:12345` / `12347`，并在本机广播 `_modi._udp`（用 mDNS
  查询实测收到应答）；它**没有「开始接收」按钮**——协议是 Windows 被动接收、链路由手机端选。
- 手机端选 `00 电脑扬声器`（route=0）后点开始推流，客户端左下角由「● 未连接 / 当前链路 无」
  变为「● 已连接 / 当前链路 LAN · 当前输出 系统默认扬声器」，中间的桥从灰白线条变为**青绿
  色流动效果**，右侧小人也点亮。
- 量化证据：`Get-NetAdapterStatistics` 在 RNDIS 网卡上测到**入站 153 kbps**（≈ 125 kbps 音频
  + 协议头 + 系统开销），说明不是「显示已连接但没数据」。
- 用户确认**电脑喇叭能听到手机的声音**（route=0 免驱动，不需要装虚拟声卡）。
- 结论：鸿蒙端 + 官方 Windows 端的**跨端互通成立**，协议实现与官方接收方完全兼容。

### 2.2 虚拟麦克风路线（route=2）+ 推流中热切（2026-11-29 通过）

route=2 是这条工具链最实用的用法：手机声音变成电脑上的一个「麦克风」，微信 / 飞书 / OBS
都能直接选它当输入。验收分三步，全部通过：

| 环节 | 结果 | 证据 |
| --- | --- | --- |
| 手机推流中点「02 虚拟麦克风」 | ✅ 不断流 | 热切走 ROUTE 报文（UDP 12347），客户端仍显示「已连接」 |
| 客户端把声音改道进虚拟声卡 | ✅ | 界面「当前输出」变为 `CABLE Input（虚拟麦克风）`；WASAPI 端点电平：`CABLE In 16 Ch` peak **0.0962**、`扬声器 (VB-Audio Virtual Cable)` **0.0254**，系统默认扬声器 peak 归 **0.0000** |
| 普通程序能从 `CABLE Output` 录到声音 | ✅ | 自写 WASAPI 采集探针开一个真实采集流，4.0 秒收到 **382,080 个采样**（48000 × 2ch × 4s = 384,000，覆盖率 99.5%），**RMS 0.0236（−32.5 dBFS）、峰值 0.3806** |

- 虚拟声卡是官方安装包里自带的 VB-Audio Virtual Cable（`Install-VbCable.ps1` 会校验 SHA256
  `b950e39f01af1d04ea623c8f6d8eb9b6ea5c477c637295fabf20631c85116bfb` 与发布者
  `CN=BUREL VINCENT`，再静默安装），本机已经装好，不需要另外下载。
- 用法：微信「设置 → 音视频通话 → 麦克风」里选 **CABLE Output (VB-Audio Virtual Cable)**；
  OBS 添加「音频输入采集 → 设备 = CABLE Output」；会议软件同理。要监听自己说话可以开
  Windows「声音 → 录制 → CABLE Output → 属性 → 侦听 → 播放到此设备」。
- 已知限制：这条路线在推流期间会**独占** `CABLE Output` 之外的默认输出（route=2 不再走扬声器），
  想同时自己听就按上面的「侦听」办法。

### 2.3 系统内录（AVScreenCapture，2026-11-30 真机实测通过）

代码路径：`core/audio/SystemAudioCapture.ets` → `libmodiaudiocap.so`（`cpp/modi_audiocap.cpp`）
→ `OH_AVScreenCapture`（`OH_ORIGINAL_STREAM`、`innerCapInfo.audioSource = OH_ALL_PLAYBACK`、
视频宽高 0 不录屏）→ `onAudioBufferAvailable` 里 `AcquireAudioBuffer` 拷贝后立刻
`ReleaseAudioBuffer`，再经 `napi_threadsafe_function` 抛回 ArkTS。

已完成的离线验证：

| 项 | 结果 |
| --- | --- |
| native 模块编译（arm64-v8a，链接 `libnative_avscreen_capture.so`） | ✅ `BUILD SUCCESSFUL`，产物 `libmodiaudiocap.so` 已进 HAP |
| 签名 HAP 体积 | 2.48 MB（未签名）/ 2.58 MB（签名），未因新增 so 明显膨胀 |
| 路线 → 音源映射 | `sourceForRoute`：0/3 → INNER、1 → MIX、2 → MIC |
| 混音对齐 | 两路各自 `PcmFrameAssembler` 组 20ms 帧，按队列配对相加，任一路积压 > 4 帧丢最旧 |

**尚未验证（必须真机）**：授权弹窗文案与是否被允许、`OH_ALL_PLAYBACK` 是否真的能收到
其它应用的声音、双声道下混后的主观音量、混音监听两路的同步听感、后台/锁屏时内录是否持续。
验收步骤：连上电脑 → 切到「电脑扬声器」→ 开始推流 → 允许共享屏幕 → 手机上放一首歌 →
电脑端应有电平与声音；再看 `hilog -T ModiAudioCap` 与 `-T MoDiConnect`。
实测证据（2026-11-30，SGT-AL10 / OpenHarmony-7.0.0.111）：

| 步骤 | 现象 |
| --- | --- |
| 点「00 电脑扬声器」 | 弹系统授权「允许"墨堤互联"使用你的屏幕？」（勾选屏幕隐私保护），点允许后 `ReportAVScreenCaptureUserChoice … isInnerAudioBoxSelected:1 … start success` |
| native 回调 | `hilog -T ModiAudioCap`：`capture started 48000 Hz x 2` → `buffer cb #1.. type=1`，稳定 **50 次/秒** |
| 手机界面 | 实时卡 `129 kbps / 602 已发送 / 0 丢弃 / 输出 扬声器`，电平条接近满格；此时系统状态栏显示音乐正在播放 |
| Windows 端 | `[Diag] recv=385 … prefilled=True`、`JitterBuffer: Push ok: seq=499` |
| 电脑输出 | 默认扬声器 `IAudioMeterInformation::GetPeakValue` 采样 4 秒 **峰值 1.0**（确实在出声） |

技术要点（踩坑记录）：旧接口 `OH_AVScreenCapture_SetCallback` + `AcquireAudioBuffer` 在本机固件上恒返回
`ret=3`（`AV_SCREEN_CAPTURE_ERR_INVALID_VAL`）——设备侧实现只接受 `bufferType` 0/1，传 `OH_ALL_PLAYBACK(2)`
直接拒绝。改用 API 12+ 的 `OH_AVScreenCapture_SetDataCallback` + `OH_AVScreenCapture_SetErrorCallback`，
回调里用 `OH_AVBuffer_GetBufferAttr` / `OH_AVBuffer_GetAddr` 取数据（这两个符号在 `libnative_media_core.so`），
只处理 `OH_SCREEN_CAPTURE_BUFFERTYPE_AUDIO_INNER`。另需把 `micCapInfo` 从「占位零值」改成合法值并用
`OH_AVScreenCapture_SetMicrophoneEnabled(capture, false)` 关麦，否则配置校验不过。

仍未覆盖：内录与麦克风混音（路线 1）的听感、切后台长时间内录、被其它录屏打断后的恢复。（可参考下面的路线 1 待验项。）

### 2.4 蓝牙链路（RFCOMM/SPP，2026-11-29 通过）

链路从「没有 Wi-Fi」的角度补了一条：手机和电脑只靠系统配对 + 蓝牙就能推流。

| 环节 | 结果 | 证据 |
| --- | --- | --- |
| 手机发现已配对电脑 | ✅ | 蓝牙面板列出 `MSI`（`36:1A:31:DF:5E:71`，Major Class = COMPUTER，排在最前） |
| SPP 连接 + 服务发现 | ✅ | `socket.sppConnect(…, {secure:false, type: SPP_RFCOMM}) ok: socket=0`；电脑日志 `Android connected: (78:F0:9B:F0:15:93)` |
| HELLO(token) 握手 | ✅ | 手机 `BT link ready`；电脑 `BtHandshake: HELLO verified, ACK sent (route=2, session=…)` |
| 持续推流 | ✅ | 手机实时卡 **134–140 kbps / 已发送 385 / 丢弃 0**；电脑每 5 秒 `recv` +250 帧（≈50 fps） |
| 推流中热切路线 | ✅ | 电脑端输出同步切换到 `CABLE Input（虚拟麦克风）`，连接未断 |

- 鸿蒙侧要点：RFCOMM 是**字节流**，不能假设两次 `sppRead` 正好是一包；本工程自带 15 字节头切帧器，
  magic/version 不符时逐字节滑动重新同步，丢包或粘包都不会把后续包一起带偏。
- 踩过的坑：第一次连一直 `2900099 Operation failed`，根因不在手机——电脑端墨堤互联的
  RFCOMM 监听线程已经死了（日志里只有 `Bluetooth link started`，没有 `RFCOMM server listening`）。
  **排查口诀：先看电脑日志有没有 `RFCOMM server listening`，没有就重启电脑客户端。**
- 已知限制：只能连「已配对」的设备（鸿蒙 `sppConnect` 不做配对流程）；电脑蓝牙同时连着耳机时
  偶尔要断开耳机再试。

### 2.4 USB 链路（数据线 + USB 共享网络）

鸿蒙没有 adb，而官方 Windows 端只会用 `adb devices` + `adb forward` 找设备，所以**真正的 USB 数据隧道
在现有 Windows 实现下无法打通**（除非改 Windows 端，见 `docs/roadmap.md`）。本工程把「USB」做成引导式：

1. 数据线连电脑 → 2. 手机「设置 → 移动网络 → 个人热点 → USB 共享网络」打开 → 3. 点 UI 的「开始连接」。

打开后电脑会多出一块网卡（本机实测 `192.168.11.4/24`，手机网关 `192.168.11.1`），链路层仍是局域网
UDP/mDNS，所以推流表现与 Wi-Fi 完全一致。

> 注意：开 USB 共享网络后 `hdc` 会断开（USB 口切成 RNDIS），调试和联调不能同时进行；关掉即恢复。

### 2.5 扫码

用系统 ScanKit 扫码页。分两种码：
- **IP / `modi://lan/<ip>`**：扫完直接填进地址并连接（等价于「手动填 IP」，但不用打字）。
- **MoDi 的 Wi-Fi Direct 配对码**：能识别，但会明确提示「鸿蒙三方应用没有 WLAN P2P 权限」，建议改用局域网或蓝牙。

### 2.6 桌面卡片与环境光（2026-11-30 真机通过）

| 项 | 结论 |
| --- | --- |
| 卡片渲染 | 桌面 2×2 卡片显示「墨 / 墨堤互联 / 状态 / 路线 · 计时 / 打开」，与设计一致 |
| 卡片联动 | 推流中卡片变为 **「推流中 / 电脑扬声器 · 00:42」** 且右上角圆点转绿；停止后回到「未连接」 |
| 卡片 id 登记 | 已修：`FormExtensionAbility` 与主应用可能不同进程，`preferences` 的进程内缓存导致 id 丢失 → 改用同步文件 `form_ids.txt`（`core/settings/FormRegistry.ets`） |
| 环境光传感器 | `ambient lux=228 k=5120`（每 10 秒一条日志），「我的 → 关于」显示实时 `228 lx · 5120 K` |
| 纸色档位 | 「我的 → 关于 → 纸色」浅/中/深三档实测纸色 `#F3EDE3` / `#EFE5D3` / `#CCC4B7`，重启后保持 |
| 纸色联动 | `paperForLight()`：夜里 `#C6B395`（暖暗）→ 室内 `#EFE5D3` → 强光 `#FDF8EE`；`InkBackground` 另有一处随亮度增强的天光光晕 |

说明：纸色变化幅度在 100–400 lx 区间很小（本来室内亮度就稳定），要肉眼确认可以**用手盖住屏幕顶部 2–3 秒**（环境光传感器在听筒附近），纸色会明显变深。

## 三、已知不足

- 链路：**局域网与蓝牙已实现并真机验证**；USB 是「数据线 + USB 共享网络」的引导式方案；
  Wi-Fi Direct 受系统权限限制**不支持**（原因见 2.5）。采集仍只有**麦克风**，系统内录未实现。
- 没有单元测试工程（`ohosTest`）；协议正确性用自检页 + 黄金向量 + tsc 实测覆盖。
- 安装必须走华为账号自动签名（已实测：自签会被 `9568257` 拒绝）。
- 联调时用过「USB 共享网络」，这会让 `hdc` 断开（手机侧 USB 功能切到 RNDIS）；联调结束关掉即可恢复。

## 4. 上架合规改造（2026-11-30）

按应用商店审核口径改造，已编译通过（HAP 2.79 MB），真机待复验。

| 项 | 改造前 | 改造后 |
|---|---|---|
| 隐私政策 | 无 | `pages/Privacy` 八节，应用内可打开 |
| 首启同意 | 无 | `PrivacyGate` 弹窗，未同意不进入采集/联网，点「不同意」退出 |
| 权限时机 | App 启动即申请麦克风+蓝牙 | 启动不申请；点「开始推流」申请麦克风，点蓝牙「连接」申请蓝牙 |
| 联系方式 | 无 | 关于页展示 `AppInfo.CONTACT_EMAIL`（占位，提审前须改） |
| release 签名 | 无 | `build-profile.json5` 留 `releaseConfig` 骨架 + 注释 |

配套文档：`docs/release-checklist.md`（AGC 操作顺序、可粘贴文案、审核备注、自检清单）。

## 五、上架合规改造（2026-11-30 真机验证通过）

| 验收项 | 现象 | 结论 |
| --- | --- | --- |
| 首启隐私弹窗 | 卸载重装后启动即出现「隐私与权限」遮罩卡片，三条能力说明 + 「查看完整《隐私政策》」+ 两个按钮 | ✅ |
| 隐私政策页 | 点链接进入 `pages/Privacy`，八节政策完整渲染，顶部更新日期与联系邮箱正确 | ✅ |
| 同意持久化 | 点「同意并继续」后 `privacy agreed` 落盘；强杀重启不再弹窗 | ✅ |
| 不同意退出 | 点「不同意，退出」→ toast → 900 ms 后 `terminateSelf()` | ✅（代码路径，未逐帧录像） |
| 权限用到才申请 | 冷启动 hilog **无任何权限申请**；点「开始推流」才弹系统麦克风授权框（截图见 `gate.jpeg`／系统弹窗），允许后 `permission granted` → `mDNS discovery started` | ✅ |
| 关于页入口 | 「我的 → 关于」有「隐私政策」「联系邮箱」两行，邮箱为 13066641941@139.com | ✅ |

> 调试提示：自动化点按请用 `uitest dumpLayout` 取到的精确 bounds，不要按截图目测——弹窗卡片高度受字体加载影响，目测坐标有 60–150 px 偏差。
