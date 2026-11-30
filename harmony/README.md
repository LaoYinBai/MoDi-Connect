# 墨堤互联 · 鸿蒙版（MoDi Connect for HarmonyOS）

把手机的声音，变成电脑的声音。

这是 [MoDi Connect](https://github.com/LaoYinBai/MoDi-Connect)（墨堤互联）的 HarmonyOS NEXT 适配：
手机端负责采集与编码，电脑端（原项目的 Windows 应用）负责接收与播放。协议、端口、握手时序与原
Android 端逐字节对齐，因此**不需要改动电脑端任何代码**，直接连原版 Windows 应用即可。

```
┌──────────────┐   PCM 48kHz/16bit/mono   ┌──────────────┐   Opus 128kbps   ┌────────────────┐
│  手机麦克风   │ ───────────────────────▶ │  ArkTS 编码   │ ───────────────▶ │ Windows 端 MoDi │
└──────────────┘        20ms / 帧          └──────────────┘   UDP 12345      └────────────────┘
                                                   ▲
                                        UDP 12347 握手（HELLO / ACK / ROUTE）
```

## 怎么装（先看这个）

**鸿蒙没有「下载一个包点开就装」这回事。** 安装包必须用**你自己的**证书、绑定**你自己设备**的
调试 Profile 签名，所以本仓库分发的是**源码**：用 DevEco Studio 的「自动签名」一键完成，全程图形界面。

👉 完整步骤见 **[docs/install-from-source.md](docs/install-from-source.md)**（含 11 条常见报错对照表）。

三条边界：

- 别人签名的 HAP 装不进你的手机（`9568257`）；未签名的更不行（`9568320`）。
- 工程必须放在**纯英文路径**，否则 hvigor 报 `00306003`。
- 需要 **DevEco Studio**（约 3 GB）和一个华为账号（个人可，免费）。

## 这一版能做什么

- **局域网直连**：自动用 mDNS（`_modi._udp`）发现同一 Wi-Fi 下的电脑，也可以用上次连过的地址直连。
- **握手与推流**：HELLO（3 次重发）→ 校验 ACK → 20ms 一帧 Opus 编码 → UDP 推流，发送队列 64 帧满则丢最旧。
- **四条路线热切换**：推流中途点另一张卡会发 ROUTE 包，电脑端 150ms 防抖后切换，不用断开重连。
- **断开握手**：停止时发 DISCONNECT_REQUEST 并等 ACK，电脑端能立刻收尾，不用等超时。
- **后台常驻**：推流时申请 `audioRecording` 长时任务并挂通知，锁屏/切后台不断流。
- **协议自检页**：内置官方二进制生成的黄金向量，手机上直接跑，逐条显示 PASS/FAIL。
- **手动填 IP**：路由器屏蔽了 mDNS 组播时，在「换一台」里直接输入电脑 IP 也能连（IP 会记住）。
- **自带模拟接收端**：`tools/fake-receiver.py` 在电脑上扮演 Windows 端（含 mDNS 应答），没有原版
  应用、或者只想验证「手机→电脑」这段链路时用它，跑 `--selftest` 可先自检协议实现没写歪。
- **蓝牙链路**：扫已配对设备、连电脑的 RFCOMM 服务（UUID `6D6F4469-…-0001`）、自己按 15 字节头分帧，
  握手用 token `MODI`，推流/热切/断开与局域网一致。已用官方 Windows 端实测跑通（≈140 kbps）。
- **USB 链路（数据线）**：打开手机「USB 共享网络」后，走局域网协议推流，适合没有 Wi-Fi 的场景。
- **扫码**：系统扫码页扫二维码；纯 IP 或 `modi://lan/<ip>` 的码直接填地址并连接。
- **实况窗 / 桌面卡片**：推流时锁屏与胶囊常驻「墨堤 · 推流中 128 kbps」；桌面 2×2 卡片显示状态并可一键回到应用。
  实况窗需要先在 AGC 申请「实况窗」权益。实测本机 `isLiveViewEnabled()` 返回 true，但 `startLiveView()` 返回 **401**（未授权），因此当前会静默跳过、不影响推流；拿到权益后无需改代码。
- **鸿蒙特有**：沉浸式全屏（宣纸铺到状态栏底下）、环境光感自适应（夜里纸暗、白天透亮、暖光偏黄）、
  触感反馈（开始/停止/切路线）。详见 `docs/harmony-specific.md`，里面也列了实况窗、桌面卡片等还没做的。
- **系统内录**：路线 0（电脑扬声器）、1（混音监听）、3（整活通道）改走 `AVScreenCapture` 的原始 PCM
  回调（native 桥 `libmodiaudiocap.so`，不录屏、只取声音），第一次开始推流时系统会问是否允许共享屏幕；
  路线 2（虚拟麦克风）仍然只采麦克风。混音监听由 ArkTS 侧把两路 20ms 帧对齐后相加。

## 这一版**不**做什么（说在前面）

| 能力 | 状态 | 说明 |
| --- | --- | --- |
| 系统内录（手机里播放的声音） | 已实现，真机实测通过（2026-11-30） | 走 native `OH_AVScreenCapture`（`OH_ORIGINAL_STREAM` + `OH_ALL_PLAYBACK`，视频宽高置 0 不录屏）。需用户在系统弹窗里同意「共享屏幕」；拒绝时界面会提示。 |
| 蓝牙链路 | 已实现 | 需手机与电脑先系统级配对；电脑端必须正在监听（日志里要有 `RFCOMM server listening`，没有就重启电脑端）。已真机实测。 |
| USB 链路 | 引导式 | 不是 Android 那种 adb 隧道：鸿蒙没有 adb，官方 Windows 端又只会用 `adb forward` 找设备，真隧道暂不可行。这里走「数据线 + USB 共享网络」，链路层仍是局域网 UDP。 |
| Wi-Fi Direct（扫码配对） | 不支持 | 鸿蒙三方应用拿不到 `ohos.permission.MANAGE_WIFI_CONNECTION`（system_basic），无法建 P2P 组网；扫到 MoDi 配对码会提示改用局域网或蓝牙。 |
| 手机端播放（混音监听里的"手机也出声"） | 部分 | 当前只有电脑端出声，手机端不出声。 |

四条链路在 UI 上都能点：局域网 / 蓝牙可直接连，USB 给出三步引导，扫码对 IP 码直接连、对 P2P 码说明原因。

## 环境要求

- **DevEco Studio 26.x**（已在 **26.0.1 Beta1 / Build 26.0.1.290** 上实测构建通过），SDK 用 IDE 自带的
  **HarmonyOS 26.0.1 (API 26)**；工程已按新格式配置好（`hvigor-config.json5` 的 `modelVersion` 为 `6.0.0`，
  `build-profile.json5` 里 `compileSdkVersion` / `targetSdkVersion` 写 26.0.1、`compatibleSdkVersion` 写 26.0.0）
- 想用 5.x / API 12？把 `build-profile.json5` 里两个 SDK 版本号换回 `"5.0.0(12)"`、
  `hvigor/hvigor-config.json5` 恢复 `hvigorVersion` 写法即可，源码不用动
- 真机：HarmonyOS 7（API 26）；`deviceTypes` 已配 phone / tablet / 2in1
- 电脑端：原版 [MoDi Connect Windows 版](https://github.com/LaoYinBai/MoDi-Connect)，启动后点「开始接收」
- 手机与电脑在**同一个 Wi-Fi**，且电脑防火墙放行 **UDP 12345 / 12347**

> **工程路径必须是纯英文**（字母、数字、`_`、`-`、`.`、括号、空格、`@`）。hvigor 6.x 遇到中文路径会直接
> 报 `00306003 Invalid project path`。所以请把工程放在 `D:\modi-harmony` 这类路径下，**不要**放在
> `D:\工作1\...` 里构建（源码放在中文目录里没事，构建时会被拒）。

## 构建与运行

三种方式，任选其一：

1. **DevEco Studio 里 Run**（推荐，能自动签名）：打开工程 → `File → Project Structure → Signing Configs`
   勾选自动签名（需登录华为账号）→ 选中已连接的手机 → Run。
   > 自动签名是**真机安装的唯一通路**。实测：用 SDK 自带的 OpenHarmony 测试根证书自签出来的 HAP
   > 可以签名成功，但装到商用 HarmonyOS 设备上会被拒（`code:9568257 fail to verify pkcs7 file`），
   > 因为设备只信任华为根证书。所以别在自签上浪费时间，直接登录华为账号让它生成证书与 p7b。
2. **命令行构建**（不用打开 IDE，产物未签名）：
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\build-cli.ps1
   ```
   产物：`entry\build\default\outputs\default\entry-default-unsigned.hap`。
   脚本会绕开 IDE 的 hvigor 包装器（它会去 npmjs 找 `@ohos/hvigor-ohos-plugin`，那个包只在华为源上），
   直接把 IDE 自带的 hvigor 放进工程 `node_modules` 再构建。首次约 40 秒，之后十几秒。
3. 手工等价命令：
   ```bash
   set DEVECO_SDK_HOME=C:\Program Files\Huawei\DevEco Studio\sdk
   set PATH=C:\Program Files\Huawei\DevEco Studio\tools\node;%PATH%
   node node_modules\@ohos\hvigor\bin\hvigor.js --mode module -p product=default assembleHap
   ```

首次运行会请求**麦克风权限**；点「开始推流」后再授权后台长时任务。签名配置未包含在仓库里，
请在 DevEco 的 `Project Structure → Signing Configs` 里用你自己的证书（自动签名会绑定设备 UDID）。

更细的上机步骤见 [docs/build-on-device.md](docs/build-on-device.md)；若你想改用 IDE 新建工程的骨架，
见 [docs/merge-into-new-project.md](docs/merge-into-new-project.md)。

## 目录结构

```
entry/src/main/ets/
├─ entryability/EntryAbility.ets      应用入口、窗口底色、麦克风权限申请
├─ pages/
│  ├─ Index.ets                       主界面（链路入口 / 四条声之路 / 设备 / 底部操作）
│  └─ SelfTest.ets                    协议黄金向量自检
├─ view/                              设计令牌、宣纸背景、管线卡
├─ core/
│  ├─ protocol/                       线格式、握手/断连报文、黄金向量
│  ├─ net/                            mDNS 发现、UDP 双通道（12347 / 12345）
│  ├─ audio/                          采集、分帧、增益、Opus 封装、管线统计
│  ├─ session/                        状态机、后台长时任务、设备选择与重连
│  ├─ settings/                       preferences 持久化（路线 / 增益 / 上次设备）
│  └─ util/Logger.ets                 hilog + 内存环形日志
entry/src/main/cpp/                   NAPI 桥 + vendored libopus 1.5.2
tools/fake-receiver.py                电脑端模拟接收器（mDNS + 握手 + 音频统计）
docs/                                 协议、架构、路线图、验证与第三方说明
```

## 上架准备（应用市场）

工程已按应用商店审核口径改造：

- 首启隐私政策弹窗（不同意则退出），未同意前不申请任何权限、不联网；
- 麦克风 / 蓝牙全部改为「用到才申请」，启动时不再打扰用户；
- 应用内可随时打开隐私政策（我的 → 关于 → 隐私政策），并展示联系邮箱；
- 系统内录由系统「共享屏幕」弹窗单独征求同意，不录屏、不保存。

具体操作步骤、AGC 填写顺序、可直接粘贴的应用介绍 / 权限说明 / 审核备注，见
**[docs/release-checklist.md](docs/release-checklist.md)**。

> 提审前记得把 `entry/src/main/ets/core/util/AppInfo.ets` 里的 `CONTACT_EMAIL` 换成真实邮箱。

## 常见问题

**搜不到电脑。** 先确认电脑端已经点「开始接收」；再确认两边在同一网段（手机走蜂窝时 mDNS 不会通）。
仍不行就点「换一台 → 重新搜索」，或在电脑上检查防火墙是否放行 UDP 12347（发现/握手）与 12345（音频）。

**连上了但没声音。** 电脑端需要选对输出设备（虚拟麦克风路线要装电脑端的虚拟声卡驱动，这一步在原项目
的安装向导里）。手机上没有电平跳动时，检查是不是别的应用占着麦克风。

**推流几秒后自己断了。** UDP 被路由器或防火墙拦截时会出现这种情况；把手机和电脑都接到同一个 5GHz AP
上，或临时关闭 Windows Defender 防火墙的「公用网络」限制试试。

**想确认协议实现没跑偏。** 打开「我的 → 探测协议」，全部条目应为「通过」。这些字节是官方
`modi-protocol-jvm-0.1.1.jar` 的真实输出，逐字节比对。

**没有原版电脑端，能先验一半吗。** 可以：
```powershell
py tools\fake-receiver.py            # mDNS + 握手 + 音频统计
py tools\fake-receiver.py --selftest # 先让它自己检查一遍（12 项）
py tools\fake-receiver.py --no-mdns  # 组播不通时，改在手机上手动填 IP
```
手机连上后，电脑这边每秒打印 `audio 50.0 pkt/s 128.0 kbps`，就说明采集、编码、封包、发送全通了。
注意它**不出声**，只做统计——声音要听效果还是得用原版 Windows 应用。

**hdc 显示 Unauthorized。** 手机上要允许「USB 调试」；还是不行就 `hdc kill -r` 重启服务再 `hdc list targets`。

## 许可与致谢

- 本工程：**GPL-3.0**（与原项目一致），见 `LICENSE`。
- MoDi 协议由 **Silvite** 以**专有许可**发布（允许二进制再分发与链接，不含源码授权）。本工程**不含、也不分发**
  原协议的任何代码或资源，线格式由本工程独立实现（仅用于与官方客户端互通）。**鸿蒙端适配已获原作者授权。**
- Opus 编解码器：Xiph.Org，BSD-3-Clause，见 `docs/THIRD-PARTY.md`。
- 视觉语言（宣纸、浓墨、朱红印章）沿用原项目的水墨设计体系；原项目 Android 端使用的五套字体**未随包分发**，
  本版统一使用系统 HarmonyOS Sans。