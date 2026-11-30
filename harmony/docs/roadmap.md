# 路线图

## v1.0（本仓库当前状态）

- [x] 协议 0.1.1 线格式的 ArkTS 重实现（HELLO / HELLO_ACK / ROUTE / AUDIO / DATA）
- [x] 与官方 jar 的黄金向量逐字节对齐（7 条编码 + 6 条解码断言）
- [x] mDNS 发现 `_modi._udp`、解析 IP、去重、按上次地址直连
- [x] UDP 握手（3 次重发）、音频推流（Opus 128kbps / 20ms）、发送队列背压
- [x] 路线热切换、DISCONNECT 请求/ACK
- [x] 麦克风采集 + 增益 + 电平统计
- [x] 后台长时任务（`audioRecording`）
- [x] preferences 记住路线 / 增益 / 上次设备
- [x] 水墨风主界面 + 协议自检页
- [x] **真机编译与联调**（DevEco 26.0.1 + SGT-AL10 实测，见 verification.md）
- [x] 蓝牙链路（RFCOMM/SPP）：已配对设备直连 + token 握手 + 分帧推流（2.3 节）
- [x] USB 引导式链路（数据线 + USB 共享网络，2.4 节）
- [x] 扫码（ScanKit）：IP / `modi://lan/<ip>` 直接连，P2P 配对码给出明确说明（2.5 节）

## v1.1 — 三条链路的补完

- [x] 蓝牙：已实现（见 verification.md 2.3）
- [x] USB：引导式（见 2.4）—— 真正的 adb 式数据隧道需要**改 Windows 端**：把
      `PrivateAdbRuntime` 的 `adb devices` / `adb forward` 换成 `hdc list targets` / `hdc rport`。
      这是本项目的原创改造方向，不在 v1.0 范围内。
- [x] 扫码：IP 码已可用；Wi-Fi Direct 组网因缺少 `ohos.permission.MANAGE_WIFI_CONNECTION`
      在鸿蒙三方应用里不可实现（若将来拿到系统签名可以再做）。
- [ ] 蓝牙链路的重连（当前断线需手动再点一次）

## v1.2 — 系统内录（已实现，待真机验收）

目标：手机里播放的音乐/视频/游戏声音能送到电脑，而不只是麦克风。

1. **native 音频通道**：`AVScreenCapture` 的 C API（`OH_AVScreenCapture_SetCallback` →
   `OnAudioBufferAvailable`）能拿到实时 PCM；Java/ArkTS 侧只能落盘，这是必须走 native 的原因。
2. **权限与授权**：`ohos.permission.CAPTURE_SCREEN` 属受限权限，需要用户每次在系统弹窗里同意；
   推流开始时弹一次，停止后释放。文档要写清"为什么一个音频应用要屏幕录制权限"。
3. **采集合流**：麦克风 + 内录两路 PCM 按路由合并（route 1 混音 = 两路相加，route 0/3 = 仅内录）。
4. **回退策略**：授权被拒时自动退回麦克风模式，界面给出明确提示，不静默降级。

## v1.3 — 手机端回放

route 1「混音监听」的语义是"电脑和手机同时出声"。需要 `AudioRenderer` 把同一路 PCM 播出来，
并处理回声（免提场景下麦克风会收到手机自己的声音）。

## v2.0 — 其余三条链路

| 链路 | 方案要点 | 主要风险 |
| --- | --- | --- |
| 蓝牙 | HarmonyOS `@ohos.bluetooth.socket` 的 SPP；电脑端已有串口桥 | 配对/授权流程与 Android 差异大；带宽不够推 128kbps Opus，需要降码率到 64kbps 单声道 |
| USB | 鸿蒙无 adb，改用 `hdc fport` 反向端口转发，或走 USB 网卡模式 | 需要用户在电脑上装 hdc；`hdc` 的端口转发在部分 ROM 上被禁用 |
| Wi-Fi Direct | P2P 组网 + 二维码携带 `{ssid, psk, token, ip}` | 组网成功率高但耗电；二维码需要相机权限与扫码组件 |

## v2.1 — 体验

- 首页波形/频谱（现在是电平条）
- 多电脑记忆与一键切换
- 断线自动重连（指数退避，`DisconnectReason.REPAIR` 已预留）
- 深色模式（水墨夜版：墨底、米字、朱红不变）
- 平板/2in1 的双栏布局（右侧常驻设备与日志）

## 明确不做

- 不做接收端（鸿蒙手机当电脑的音箱）——协议里手机是纯发送方，反向要改电脑端。
- 不做跨公网中转——原项目的定位是"同一屋檐下"，引入服务器会改变隐私模型。
- 不内置虚拟声卡驱动——那是电脑端安装向导的职责。
## 鸿蒙特有能力（2026-11-30 补）

- [x] 沉浸式全屏 + 安全区自适应
- [x] 环境光感（lux + 色温驱动纸色，免权限）
- [x] 触感反馈（开始 / 停止 / 切路线）
- [x] 实况窗（锁屏与胶囊常驻推流状态与时长；需 AGC 权益，缺权益时静默降级）
- [x] 桌面服务卡片 2×2 / 2×4（显示状态、一键回到应用）
- [ ] 低时延采集开关（待真机 A/B）
- [ ] 夜墨主题、一多布局（折叠屏 / 平板）
- [ ] 音振协同、语音指令（优先级低，语音指令与推流抢麦克风）