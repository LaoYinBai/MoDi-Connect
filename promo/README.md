# MoDi Connect · 墨堤首支产品宣传片工程

**「连接，不应有界。」** —— 45 秒、1920×1080、30 fps 的产品宣传片，完全以代码生成。

交付物（`output/`）：

| 文件 | 规格 | 大小 | SHA-256 |
| --- | --- | --- | --- |
| `modi-promo.mp4` | 1920×1080 / 30 fps / 1350 帧 / 45.000 s / H.264 yuv420p / AAC 48 kHz 立体声 192 kbps / faststart | 15,697,199 B | `68d393d0cdedd5d96e02d6859fc37c9ab377839ce2c6de5a0390382c4b4e58c6` |
| `modi-preview.mp4` | 1280×720 / 30 fps / 1350 帧 / 45.013 s / CRF 27 / AAC 128 kbps | 2,705,103 B | `ee5632b7c13625ec44ceda7da86370afadf3d6b1152bfc6bee1e52e01b90af0a` |
| `motion-proof.mp4` | 1280×720 / 10 s 代表性动态片段（第三幕，含真实界面镜头） | — | — |
| `contact-sheet.png` | 15 帧全片取样，用于主观复核 | — | — |

本工程独立于客户端构建，**不修改**应用功能、版本、签名、协议或发布逻辑。`package.json` 里的工程版本不是墨堤产品版本。

分镜、屏上文案与事实边界见 [`storyboard.md`](storyboard.md)；机器校验结果见 `output/verification.json`。

## 环境

| 依赖 | 本机实际值 |
| --- | --- |
| Node.js | `C:\Program Files\nodejs\node.exe` v24.18.0 |
| Remotion / @remotion/* | 固定 4.0.536（见 `package-lock.json`） |
| React / TypeScript | 19.2.3 / 5.9.3 |
| 渲染浏览器 | Microsoft Edge 155.0.4283.45，`C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe` |
| FFmpeg / FFprobe | 8.1.2（winget Gyan 构建，当前 PATH 可见） |

可覆盖的环境变量：

- `MODI_PROMO_BROWSER` —— Chromium 内核浏览器可执行文件绝对路径。本机没有 Edge 时必须设置，不要把本机固定路径当作通用安装方式。
- `FFMPEG` / `FFPROBE` —— 指向本机 ffmpeg/ffprobe。

## 安装与渲染

```powershell
cd D:\MoDi-Repos\modi-community\promo
npm.cmd ci
npm.cmd run check          # tsc --noEmit
npm.cmd run lint           # eslint + tsc
npm.cmd run dev -- --no-open --port=3107   # Studio，逐幕预览/调参
```

```powershell
npm.cmd run render:proof   # 10 秒代表性动态片段（2/3 分辨率），先验证风险镜头
npm.cmd run frames         # 只出关键帧 PNG，不编码视频（改完视觉系统后最快的复核方式）
npm.cmd run render:full    # 合成配乐 → 渲染 1350 帧 → 混音 → 正式版 → 预览版
npm.cmd run verify         # 全量机器校验，并生成 contact-sheet.png
```

中文**不依赖**渲染机器是否装有相同字体：`InkTitle`（阿里妈妈东方大楷）与 `MoDiBody`（思源宋体）通过 `@remotion/fonts` 在渲染进程内加载。

### 渲染流水线（`scripts/render.mjs`）

1. 先跑 `scripts/audio.mjs` 现场合成 45 秒配乐 → `public/audio/modi-original-score.wav`（每次渲染重新生成，音画不可能不同步）。
2. Remotion 导出无声母版 → `.render/promo-silent.mp4`（CRF 18，并行 4）。
3. FFmpeg 混音：**静态增益**（实测 −24.09 LUFS → +6.09 dB，落到 −18 LUFS 目标）＋ `alimiter`（`level=false`，只削过冲不改电平），输出 `output/modi-promo.mp4`。
4. 从正式版转 1280×720 / CRF 27 → `output/modi-preview.mp4`。

> **为什么不用动态 `loudnorm`**：单遍 loudnorm 会随时间改变增益，把本片「安静开场 → 宏大收束」的 13.5 dB 弧线压平——实测第一幕会被推到全片最响。改用静态增益后，`verify` 会逐幕断言这个弧线仍然成立。

## 源码结构

| 路径 | 作用 |
| --- | --- |
| `src/Promo.tsx` | 六幕时间轴，按 30 fps 精确对齐；`Sequence` 边界即分镜边界 |
| `src/scenes/Islands.tsx` | 第一幕 孤岛 |
| `src/scenes/Breakthrough.tsx` | 第二幕 破界 |
| `src/scenes/AudioJourney.tsx` | 第三幕 声音自由流动（含真实 Windows 界面镜头） |
| `src/scenes/Information.tsx` | 第四幕 信息无缝抵达（标注为未来概念） |
| `src/scenes/Connections.tsx` | 第五幕 多种连接方式（含成熟度分级） |
| `src/scenes/Brand.tsx` | 第六幕 品牌收束 |
| `src/visual.tsx` | 视觉系统：墨云、墨刷、数据流、地面透视、氛围层、界面板、字体加载、确定性噪声 |
| `src/Root.tsx` | Composition 注册（成片 + 逐幕独立预览） |
| `scripts/audio.mjs` | 原创配乐与音效合成 |
| `scripts/render.mjs` | Remotion 导出 + FFmpeg 混音/压制 |
| `scripts/verify.mjs` | 机器校验 + 联系表生成 |

### 确定性

全部动画由帧号驱动。随机性来自固定种子的哈希/正弦噪声（`seed` / `vnoise` / `fbm`），**没有 `Math.random`、没有墙钟时间、没有 CSS 动画**。`verify` 会独立渲染同一帧两次并比较 SHA-256 来证明这一点。

## 素材来源与使用范围

| 素材 | 原位置 | 许可 / 说明 |
| --- | --- | --- |
| 墨堤图标 | `../assets/app-icon-1024.png` | 项目自有品牌资产，只用于墨堤宣传；成片中以灰度呈现 |
| Windows 端真实界面 | `../assets/screenshots/win-real-ui.png` | 项目自带真实截图。未重绘、未改字、未伪造连接状态（画面中的「未连接」保持原样） |
| Android 端真实界面 | `../assets/screenshots/android-main.png` | 同上。原文件为非标准 PNG 容器，经 FFmpeg 无损转码为 `public/ui-android.png` 后按四张管线卡区域裁切显示 |
| 标题字库 阿里妈妈东方大楷 | `../assets/fonts/android-res/font/modi_title_alimama_dongfang_dakai.ttf` | 原字库未改；条款随 `public/licenses/alimama-dongfang-dakai.txt` |
| 正文字库 思源宋体 | `../assets/fonts/android-res/font/modi_default_source_han_serif.otf` | SIL OFL；条款随 `public/licenses/source-han-serif-OFL.txt` |
| 设备轮廓、墨云、墨刷、卡片、节点、粒子 | 本工程 SVG/React 原创 | 程序化几何视觉；**不是**产品 UI 重建，也**不是**伪造截图 |
| 配乐与音效 | `scripts/audio.mjs` 现场合成 | 无第三方采样、无商业曲目、无曲库素材 |

没有任何外部库存照片、AI 生成视频、明星/真人配音或未经核对的角色语音。`output/`、`.render/`、`public/audio/`、`node_modules/` 已在 `.gitignore` 中（配乐由脚本重建，不需要进版本库）。

## 本次实际验收（`npm run verify`，0 项失败）

- 两版容器/编码/分辨率/帧率/帧数/时长全部达标，`moov` 位于 `mdat` 之前，两版全片解码错误为 0。
- 无异常中间黑场：仅片头 0–0.267 s 与片尾 44.833 s 后收黑，符合设计。
- 每秒取样共 45 帧，45 帧**互不相同**（不存在冻结或丢帧）。
- 音频真峰 **−1.8 dB**（留有余量），全片均值 −20.5 dB。
- 各幕相对电平：第一幕 −32.1 dB → 第二幕 −24.1 dB → 第三幕 −23.7 dB → 第四幕 −21.0 dB → **第五幕 −18.6 dB（最响）** → 第六幕 −22.1 dB，共 13.5 dB 起伏，与分镜要求一致。
- 中文字形检查：逐幕对字幕带做高频边缘能量检测，六幕分别为 19.55 / 17.13 / 12.91 / 15.17 / 18.52 / 16.95，而同期空白右边距为 0.00–3.70，确认字形已正确渲染、无缺字方框。
- 确定性：同一帧两次独立渲染 SHA-256 一致。
- 已生成 `output/contact-sheet.png`（15 帧）与 `output/decoded-stills/`（逐幕取样帧）供人工复核。

**未验证 / 已知不足**：没有在真实移动设备播放器上做过播放测试；没有做 loudness 的广播级第三方复核；主观观感（是否「高级」、是否打动人）必须由负责人判断，机器校验不能代替审美验收。

## 事实与已知限制

- 真实音频方向是 **Android → Windows 单向**，片中没有表现反向已交付。
- 跨设备剪贴板**没有任何已交付实现**（Windows 只有本地 UI 剪贴板写入服务，Android 无生产剪贴板代码，跨端部分是未接线的 Channel 描述符）。第四幕因此以虚线概念框＋眉题＋页脚三重标注为「未来方向 · 概念演示」。
- 四条链路是**可选替代**，当前**单活跃链路**；切换是「先断开旧链路再连接」，不是无缝自动切换。片中以成熟度标签（推荐 / 可用 / 持续优化 / 需系统设置）区分，不统一打勾。
- 片中**没有**任何延迟毫秒数：仓库与公开文档中不存在端到端实测延迟数据，文档明确要求不编造。
- 不展示多设备、双向、插件生态等 Next Core 规划内容；1.0.8 是修复与加固版本，不是功能版。
- 主片为原创配乐＋音效，**无旁白**。本机没有可核验公开宣传授权的中文 TTS 音色，因此没有生成旁白轨；如需旁白，请提供授权明确的独立 WAV，用 FFmpeg 叠加后再重跑响度与音画同步验收。
- 视觉是矢量化水墨／数字流意象，不是流体模拟或三维产品摄影；所有参数都能在源文件里调整。

Remotion 自身的许可依其官方条款，请按实际使用者／团队规模核对；本工程不把它当作无条件免费工具。
