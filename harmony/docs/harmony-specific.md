# 鸿蒙特有能力：已经用上的，和可以接着做的

这份清单不是"能做就做"，而是按**对这条产品线的实际价值**排序。每条都标了状态，
免得把"想过"写成"做过"。

图例：✅ 已实现并编译通过 ｜ 🟡 已实现、等真机验收 ｜ ⏳ 可行但没做 ｜ ❌ 已确认做不了

---

## 一、已经落地的三件

### 1. 沉浸式布局 ✅

`EntryAbility.applyImmersive()`：`setWindowLayoutFullScreen(true)` + 状态栏/导航条全透明、
图标用墨色（`#1C1A17`）。宣纸背景因此铺到屏幕最顶端，没有那条灰色状态栏的"断层"。

状态栏高度不是写死的：`pages/Index.measureStatusBar()` 用
`window.getWindowAvoidArea(AvoidAreaType.TYPE_SYSTEM).topRect.height` 量出来，
再 `px2vp` 换算，正文按这个值下移。换机型、换字体大小都不会压字。

### 2. 环境光感（跟着房间的亮度走）✅

`core/sensor/AmbientLight.ets` 订阅 `sensor.SensorId.AMBIENT_LIGHT`（0.5 秒一次，免费权限），
把**光照强度**和**色温**同时交给 `Theme.paperForLight()`：

- 夜里（<10 lux）：纸色压到 `#D9CCB4`，四角压角加重 —— 关灯看手机不刺眼；
- 白天（>400 lux）：纸色提到 `#F9F2E6`，左上角那团"天光"光晕变明显；
- 暖黄灯（<4500K）纸面偏暖，冷白灯（>5500K）偏冷，偏移量控制在 ±8 色阶，不会变成滤镜。

`InkBackground` 用 `@Prop @Watch` 接住这两个值重绘，纹理种子固定，所以纸纹不会跳。

没有光感传感器的设备（部分平板 / PC 形态）会静默降级成默认纸色，不报错、不空白。

### 3. 触感反馈 ✅

`core/util/Haptics.ets`，只在"状态真的变了"时震：

- 开始推流成功 → 30ms（`usage: physicalFeedback`）
- 停止推流 → 12ms（`usage: touch`）
- 切换路线 → 12ms

没有马达的设备 `startVibration` 会 reject，已 catch，不影响任何功能。

---

## 二、鸿蒙能力清单（前两项已实现，其余按建议顺序）

| 能力 | 价值 | 成本 | 风险 |
| --- | --- | --- | --- |
| **实况窗** ✅ 已实现 | 推流时锁屏与胶囊常驻：主卡片 `墨堤互联 / 推流中 · 128 kbps`，胶囊 `00:12`，点一下回到应用 | 已做：`core/live/LiveViewBridge.ets`（start / update / stop + 5 秒节流 + 异常全部吞掉回退普通通知） | **仍需在 AGC 申请"实况窗"权益**。没权益时 `isLiveViewEnabled()` 返回 false，桥接层直接跳过，推流不受影响 |
| **桌面服务卡片** ✅ 已实现 | 桌面 2×2 卡片显示"未连接 / 推流中 · 虚拟麦克风 · 01:23"，右下角点"打开"拉起应用 | 已做：`EntryFormAbility` + `widget/pages/WidgetCard.ets` + `form_config.json`，应用侧 `formProvider.updateForm` 推送状态 | 低。纯公开 API 不需要权益。**卡片不能自己推流**（要麦克风与长时任务），只能显示状态并拉起应用 |
| **低时延采集（Fast 模式）** | 中。`AudioCapturer` 的 `capturerInfo.capturerFlags = 1` 走低时延通路，端到端能再省十几毫秒 | 低（改一个字段 + 加一个"低延迟优先"开关） | 中。低时延模式对缓冲区更敏感，可能更容易欠载；需要真机 A/B 对比听感，不能盲开 |
| **音振协同（AudioHaptic）** | 中。"整活通道"路线可以把低频转成振动，手机放在桌上跟着震 | 低–中（`@kit.AudioKit` 的 audioHaptic：`createAudioHapticManager` → `startAudioHaptic`） | 低，但**只有这条路线有意义**，其他路线做出来是噱头 |
| **一多布局（折叠屏 / 平板）** | 中。展开态把四条路线排成一行、实时数据放右侧栏 | 中（`GridRow/GridCol` + 断点监听 `windowSizeChange`） | 低。纯 ArkUI 布局，风险最小，但收益取决于用户是否在平板上用 |
| **语音指令（Core Speech Kit）** | 低–中。"开始推流""停下"这类一句话操作 | 中–高（端侧 ASR + 唤醒词 + 与音频采集抢麦克风） | 高。**和推流抢麦克风**是硬冲突：推流时麦克风被 AudioCapturer 占着，语音识别要再开一路，得做互斥或前后台切换 |
| **碰一碰 / 靠近发现（NearbyKit）** | 低。手机碰一下电脑就连上，省掉扫码 | 高 | **电脑端没有对应实现**，官方 Windows 端只认 mDNS / 蓝牙 SPP / adb / Wi-Fi Direct 四条链路，加新链路等于改 Windows 端（GPL 源码可改，但要重新发版） |
| **分布式音频路由** | 低。把声音投到同账号的平板/智慧屏 | 高 | 需要分布式设备管理与用户授权，且**接收端仍是 Windows 应用**，跨不过去 |
| **深色"夜墨"主题** | 中。夜间整体反色：墨底、米字 | 中（`Palette` 是静态常量，要改成按 `colorMode` 取值的主题对象，牵动所有组件） | 低，但改动面大，容易漏。**建议和内录验收一起做**，一次性把真机回归跑完 |
| **Wi-Fi Direct 扫码配对** | — | — | ❌ 三方应用拿不到 `ohos.permission.MANAGE_WIFI_CONNECTION`（system_basic），建不了 P2P 组 |
| **USB 真隧道（adb 式）** | — | — | ❌ 鸿蒙只有 hdc，官方 Windows 端只走 `adb forward`。除非改 Windows 端换成 `hdc rport` |

---

## 三、实况窗与桌面卡片的实现细节

### 实况窗

`core/live/LiveViewBridge.ets`，一次推流对应一个 `id = 20261130` 的实况窗：

| 时机 | 调用 | 内容 |
| --- | --- | --- |
| 进入推流中 | `startLiveView` | 主卡片「墨堤互联 / 推流中 · 虚拟麦克风」，胶囊「推流中」 |
| 每 5 秒 | `updateLiveView` | 主卡片「推流中 · 128 kbps」，胶囊「00:12」 |
| 停止 / 出错 | `stopLiveView` | 「已结束」 |

三个取舍：

1. **sequence 必须递增**，否则系统会拒掉更新；这里每次 update 自增。
2. **5 秒节流**：系统对实况窗更新有频率限制，tick 是 500ms，不节流会被限流甚至封禁。
3. **失败一律吞掉**：`isLiveViewEnabled()` 为假时后续调用根本不发；推流通知仍由长时任务通知兜底。
   AGC 权益没下来之前，这就是正常状态，不是 bug。

### 桌面卡片

- 数据流：应用内状态变化 → `SessionController.pushForms()` → `formProvider.updateForm` → 卡片 `@LocalStorageProp` 刷新。
- 卡片 id 由系统在 `onAddForm` 时通过 `want.parameters[formInfo.FormParam.IDENTITY_KEY]` 给出；
  应用无法枚举"我有哪些卡片"，所以 `AppSettings.addFormId / removeFormId` 把它持久化下来，`onRemoveForm` 清掉。
- 卡片只有状态和「打开」按钮：推流需要的麦克风权限、长时任务、前台页面都在应用本体里，
  在卡片里硬塞一个「开始」只会得到一个静默失败的按钮。
- 支持 `2*2` 与 `2*4`，`updateEnabled: true` 让系统也会定时拉一次（`onUpdateForm`）。

### 还值得做的

1. **低时延采集开关**（`capturerFlags = 1`，一个开关 + 真机 A/B）
2. **夜墨主题**（`Palette` 要改成按 `colorMode` 取值的主题对象，牵动所有组件）与一多布局（折叠屏 / 平板）
3. 音振协同（只对「整活通道」有意义）、语音指令（与推流抢麦克风，要先解决互斥）

Android 版只有一条普通前台服务通知，没有锁屏实况窗，也没有桌面卡片——这两项是鸿蒙版真正拉开差距的地方。

### 纸色手动档位（浅 / 中 / 深）

环境光的纸色变化在室内太细，看不清。所以在「我的 → 关于 → 纸色」加了三档手动覆盖：

- 档位存 `AppSettings`（key `tone`），冷启动后 preferences 读完再回填，避免首帧闪回默认档。
- 档位作用在两层：`paperTone()` 把画布纸色往白/墨各推 30%/34%，再在整页之上罩一层极淡的白/墨（`#10FFFFFF` / `#1A3A2C1C`），连卡片一起变，才一眼看得出来。
- 实测纸色：#F3EDE3（浅）/ #EFE5D3（中）/ #CCC4B7（深）；重启后档位保留。
