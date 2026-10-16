# MoDi Connect · 墨堤首支产品宣传片

**「连接，不应有界。」** —— 45 秒、1920×1080、30 fps，完全由代码生成。

| 交付物（`output/`） | 规格 | 大小 | SHA-256 |
| --- | --- | --- | --- |
| `modi-promo.mp4` | 1920×1080 · 30 fps · 1350 帧 · 45.000 s · H.264 yuv420p · AAC 48 kHz 立体声 192 kbps · faststart | 6,307,128 B | `a09efbda6a41cd722c8492fef467458c316babc8236b3282fae9e533a17e1c4d` |
| `modi-preview.mp4` | 1280×720 · 30 fps · 1350 帧 · 45.000 s 视频 · CRF 27 · AAC 128 kbps | 1,615,298 B | `9770ce7a43cd8f31db21417c67632cb977196870a437175af5449994ac054428` |
| `motion-proof.mp4` | 1280×720 · 10 s 代表性动态片段（第三幕，含真实界面镜头） | 945,580 B | — |
| `contact-sheet.png` | 全片 15 帧取样，用于主观复核 | — | — |

`output/verification.json` 是 `npm run verify` 的完整输出。

本工程独立于客户端构建，**不修改**应用功能、版本、签名、协议或发布逻辑。`package.json` 里的工程版本不是墨堤产品版本。

---

## 一、设计主张：冷白仪器

这一版刻意选择「测量仪器」而不是「发布会舞台」作为视觉语汇：

- **画布**：纯黑 `#000000`。画面上的一切都是发丝级线条——冷白 `#f2f6f8`、钢灰 `#c6d2d9`、灰 `#7b8b95`、铁灰 `#39464f`，以及**唯一一根冰蓝** `#8ed0ee` 用于「活跃」状态。没有发光、没有霓虹、没有第二品牌色。
- **画框**：`1920×1080` 画布内嵌 **2.39:1 宽银幕舞台**（`y 138–942`）。舞台外永远是黑，因此整片有电影的横幅比例和大量留白。
- **仪表铬**：每一幕常驻一条仪表栏——章节名 `ACT I · 孤岛`、时间码 `3.33 / 45.00`、帧号 `F0100`，以及舞台下方的 `墨堤互联 · 跨设备音频互联` 与 `1920×1080 · 30P · 2.39:1`。用**等宽拉丁小字**作为连接性文字的声部。
- **中文字**：标题用项目的阿里妈妈东方大楷（毛笔字标），正文用思源宋体。中文只用大字、少量。
- **水墨**：不是墨团，而是**墨丝**——在固定无散度旋度场里积分的单线流线（`system.tsx` 的 `knotPoints`）。它是一条线，不是一抹晕；笔画沿场推进时像墨在纸上走。
- **运动**：以横向、有刻度的运动为主（标尺扫过、刻度沿轨道行进、裂纹张开），不是漂浮的尘埃。

## 二、环境

| 依赖 | 本机实际值 |
| --- | --- |
| Node.js | `C:\Program Files\nodejs\node.exe` v24.18.0 |
| Remotion / @remotion/* | 4.0.536（见 `package-lock.json`） |
| React / TypeScript | 19.2.3 / 5.9.3 |
| 渲染浏览器 | Microsoft Edge 155.0.4283.45 |
| FFmpeg / FFprobe | 8.1.2 |

可覆盖的环境变量：`MODI_PROMO_BROWSER`（Chromium 内核浏览器绝对路径）、`FFMPEG`、`FFPROBE`。

## 三、安装与渲染

```powershell
cd D:\MoDi-Repos\modi-community\promo
npm.cmd ci
npm.cmd run check          # tsc --noEmit
npm.cmd run dev -- --no-open --port=3107   # Studio，逐幕预览
```

```powershell
npm.cmd run score               # 只合成配乐 → public/audio/modi-cold-score.wav
npm.cmd run frames 90 300 900   # 只出指定帧 PNG，改完视觉最快的复核方式
npm.cmd run render:proof        # 第三幕 10 秒动态验证（2/3 分辨率）
npm.cmd run render:full         # 合成配乐 → 渲染 1350 帧 → 混音 → 正式版 → 预览版
npm.cmd run verify              # 全量机器校验 + 生成 contact-sheet.png
```

中文**不依赖**渲染机器是否装有相同字体：`InkTitle`（阿里妈妈东方大楷）与 `MoDiBody`（思源宋体）通过 `@remotion/fonts` 在渲染进程内加载。

### 流水线

1. `scripts/score.mjs` 现场合成 45 秒配乐 → `public/audio/modi-cold-score.wav`（每次渲染重新生成，音画不可能不同步）。
2. Remotion 导出无声母版 → `.render/silent.mp4`（CRF 18，并行 4）。
3. FFmpeg 混音：**静态增益**（实测 −28.13 LUFS → +10.13 dB，落到 −18 LUFS 目标）＋ `alimiter=level=false`（只削过冲，不改电平）→ `output/modi-promo.mp4`。
4. 转 1280×720 / CRF 27 → `output/modi-preview.mp4`。

> **为什么不用动态 `loudnorm`**：单遍 loudnorm 随时间改变增益，会把本片「安静起手 → 第五幕最宽 → 克制收束」的 11.2 dB 弧线压平。改用静态增益后，`verify` 逐幕断言这个形状仍然成立。

## 四、源码结构

| 路径 | 作用 |
| --- | --- |
| `src/Timeline.tsx` | 六幕时间轴；`CUTS = [0,6,13,23,31,38,45]`，`Sequence` 边界即分镜边界 |
| `src/system.tsx` | 设计系统：色板、2.39:1 舞台、仪表铬、标尺、平行线束、刻度流、墨丝旋度场、仪器化设备、真实界面板、字体加载、确定性哈希 |
| `src/scenes/ActOne.tsx` | 第一幕 孤岛 |
| `src/scenes/ActTwo.tsx` | 第二幕 破界 |
| `src/scenes/ActThree.tsx` | 第三幕 声音自由流动（含真实 Windows 界面） |
| `src/scenes/ActFour.tsx` | 第四幕 信息无缝抵达（未来概念，全程标注） |
| `src/scenes/ActFive.tsx` | 第五幕 多种连接方式（含成熟度分级） |
| `src/scenes/ActSix.tsx` | 第六幕 品牌收束 |
| `src/Root.tsx` | Composition 注册（成片 + 逐幕独立预览） |
| `scripts/score.mjs` | 原创配乐与音效合成 |
| `scripts/make.mjs` | Remotion 导出 + FFmpeg 混音/压制 |
| `scripts/check.mjs` | 机器校验 + 联系表 |

### 确定性

全部动画由帧号驱动；随机性来自固定种子的哈希（`hash`）。**没有 `Math.random`、没有墙钟时间、没有 CSS 动画。** `verify` 会独立渲染同一帧两次并比对 SHA-256 来证明。

### 两个必须记住的坑

1. **各幕不做淡入淡出。** 淡入从 0 起、淡出到 0 止，会在每个剪辑点留下**恰好一帧全黑**——成片里是可见的闪黑。`system.tsx` 的 `Act` 因此只是 `AbsoluteFill`，整片只在首尾淡入淡出。
2. **每一幕的第一帧都要有已存在的静态内容**（标尺、概念框、墨结、舞台框），否则剪辑点会读作「陷黑」。`verify` 会测量十个剪辑点的平均亮度来守住这一点（当前最低 0.89）。

## 五、素材来源

| 素材 | 来源 | 许可 / 说明 |
| --- | --- | --- |
| 墨堤图标 | `../assets/app-icon-1024.png` | 项目自有品牌资产，只用于墨堤宣传；成片中以灰度呈现 |
| Windows 端真实界面 | `../assets/screenshots/win-real-ui.png` | 项目自带真实截图。未重绘、未改字、未伪造连接状态（画面中的「未连接」保持原样） |
| Android 端真实界面 | `../assets/screenshots/android-main.png` → `public/ui-android-cards.png` | 同上；原文件为非标准 PNG 容器，经 FFmpeg 无损转码后**预先裁切**出四张管线卡区域，渲染时不依赖嵌套 SVG 裁切 |
| 标题字库 阿里妈妈东方大楷 | `../assets/fonts/android-res/font/modi_title_alimama_dongfang_dakai.ttf` | 原字库未改；条款随 `public/licenses/alimama-dongfang-dakai.txt` |
| 正文字库 思源宋体 | `../assets/fonts/android-res/font/modi_default_source_han_serif.otf` | SIL OFL；条款随 `public/licenses/source-han-serif-OFL.txt` |
| 设备轮廓、墨丝、标尺、卡片、节点、刻度 | 本工程 SVG/React 原创 | 程序化几何视觉；**不是**产品 UI 重建，也**不是**伪造截图 |
| 配乐与音效 | `scripts/score.mjs` 现场合成 | 无第三方采样、无商业曲目、无曲库素材 |

没有任何外部库存照片、AI 生成视频、明星/真人配音或未经核对的角色语音。

## 六、本次实际验收（`npm run verify`，0 项失败）

- 两版容器/编码/分辨率/帧率/帧数/时长全部达标；`moov` 位于 `mdat` 之前；两版全片解码错误为 0。
- **无异常中间黑场**。仅片头 0–0.467 s 与片尾 44.2 s 后收黑，符合设计。
- 十个剪辑点（帧 179/180、389/390、689/690、929/930、1139/1140）最低平均亮度 **0.89**，确认没有一幕从空帧开始。
- 每秒取样共 45 帧，45 帧**互不相同**。
- 音频真峰 **−2.0 dB**。各幕相对电平：第一幕 −31.1 → 第二幕 −25.6 → 第三幕 −21.9 → 第四幕 −21.9 → **第五幕 −19.9（最宽）** → 第六幕 −21.3 dB，共 11.2 dB 起伏。
- 中文字形检查：逐幕对字幕带做高频边缘能量检测，六幕为 19.4 / 9.6 / 21.2 / 11.6 / 22.5 / 33.1，同期空白右边距 0.0–1.6，确认字形已正确渲染、无缺字方框。
- 确定性：同一帧两次独立渲染 SHA-256 一致。
- 已生成 `output/contact-sheet.png` 与 `output/decoded/`（逐幕取样帧、剪辑点帧）供人工复核。

**未验证 / 已知不足**：没有在真实移动设备播放器上做过播放测试；没有做广播级第三方响度复核；主观观感（是否「高级」、是否打动人）必须由负责人判断——机器校验不能代替审美验收。

## 七、事实与已知限制

片中每一句屏上文案都对照已发布版本 **1.0.8（build 26）** 的源码、私有进度文档与发布证据核对过：

- 真实音频方向是 **Android → Windows 单向**（Android 是纯发送端，Windows 是纯接收端），片中未表现反向已交付。
- **跨设备剪贴板没有任何已交付实现**：Windows 只有把文本写入本地系统剪贴板的 UI 服务，Android 无生产剪贴板代码，跨端部分只是未被生产代码实例化的 Channel 描述符。第四幕因此从第一帧到最后一帧都以虚线概念框、`CONCEPT · NOT RELEASED` 眉题与固定页脚标注为概念，且只演示文本。
- 四条链路是**可选替代**，当前**单活跃链路**；切换是「先断开旧链路再连接」。片中同一时刻只有一条链路有刻度在流动，并以成熟度标签区分：LAN「推荐」、Bluetooth「可用」、Wi-Fi Direct「持续优化」（琥珀色）、USB「需系统设置」。
- 片中**没有**任何延迟毫秒数：仓库与公开文档中不存在端到端实测延迟数据，文档明确要求不编造。
- 不展示多设备、双向音频、插件生态等 Next Core 规划内容；1.0.8 是修复与加固版本，不是功能版。
- 主片为原创配乐＋音效，**无旁白**。本机没有可核验公开宣传授权的中文 TTS 音色，因此没有生成旁白轨；如需旁白，请提供授权明确的独立 WAV，用 FFmpeg 叠加后重跑响度与音画同步验收。

Remotion 自身的许可依其官方条款，请按实际使用者／团队规模核对；本工程不把它当作无条件免费工具。

## 八、重建说明

`.rebuild-superseded/` 保存的是本片**之前**的一版实现（深蓝灰底 + 粒子尘 + 墨水晕）。它是被完全取代的旧稿，不在任何构建路径上，仅供追溯差异；可以随时整体删除。
