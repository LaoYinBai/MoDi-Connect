# MoDi Connect · 墨堤宣传片工程

目标交付：`output/modi-promo.mp4`（1080p正式版）、`output/modi-preview.mp4`（720p低码率预览），45秒、30fps、H.264/yuv420p、AAC立体声48kHz，faststart方便常规播放器播放。影片源码、时间轴和原创音乐均可复用。

此项目完全独立于客户端构建，不改应用功能、版本、签名、协议或发布逻辑。`package.json`的工程版本不是墨堤产品版本。Next Core继续等待负责人审核。

## 环境与实际路径

- Node.js：`C:\Program Files\nodejs\node.exe`，v24.18.0。
- Remotion及@remotion包：固定4.0.536；React19.2.3，TypeScript5.9.3；精确依赖见package-lock.json。
- 浏览器：`C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe`。可通过`MODI_PROMO_BROWSER`覆盖为有效Chromium可执行文件路径；不关闭系统安全软件。
- FFmpeg/FFprobe：8.1.2，本机目录`C:\Users\wxb27\AppData\Local\Microsoft\WinGet\Packages\Gyan.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-8.1.2-full_build\bin`，当前PATH可用。跨机器可将`FFMPEG`设置为ffmpeg绝对路径，并使ffprobe可访问。
- Studio：`http://localhost:3107/MoDiPromo`；Codex内嵌浏览器打开工具在本次环境不可用，已用本机Playwright访问并截图实际Studio，不依赖Web代码修改。该Playwright仅用于本机验收，不是工程运行依赖。
- 可选旁白源：用户指定`D:\GPT-SoVITS-TangTang-Voice`，本版未使用。不要把模型权重或参考语音复制进此仓库。

## 安装与运行

```powershell
cd D:\MoDi-Repos\modi-community\promo
npm.cmd ci
npm.cmd run check
npm.cmd run dev -- --no-open --port=3107
```

本地字体通过@remotion/fonts完成加载后才截帧。中文不是依靠另一台机器是否安装相同字体。

```powershell
# 先验证10秒代表性动态镜头
npm.cmd run render:proof
# 全量渲染、原创配乐生成、AAC混音、预览版压缩
npm.cmd run render:full
# 检查两个MP4编码、全片解码、黑场、采样帧、音频峰值和SHA
npm.cmd run verify
```

渲染脚本运行时生成`public/audio/modi-original-score.wav`，先导出`.render/promo-silent.mp4`，再用FFmpeg混入原创配乐并写正式版；最后从正式版转出1280×720/CRF27预览。中间产物、音频、输出视频与node_modules已gitignore，不进应用源码历史，但留在本地交付目录。

如机器没有当前Windows Edge，先设置`MODI_PROMO_BROWSER`，不要把本机固定路径当作通用浏览器安装器。Remotion工具本身的许可依其官方条款，需按实际使用者/团队规模核对；本工程不将其误称为无条件免费。

## 源码结构

- `src/Promo.tsx`：六幕独立JSX时间轴，按30fps精确对齐；不依赖CSS动画。
- `src/scenes/`：六个可独立预览/编辑的场景；Root中显式注册相同组件。
- `src/visual.tsx`：本地字体、抽象设备、波形、墨云、流线、确定性种子。
- `scripts/audio.mjs`：无第三方采样的原始电子音乐/提示音合成。
- `scripts/render.mjs`：实际Remotion导出与FFmpeg混音/压缩。
- `storyboard.md`：最终镜头、字幕、事实边界与审计来源。

## 素材来源与使用范围

| 素材                         | 原位置                                                                   | 许可/说明                                                                         |
| ---------------------------- | ------------------------------------------------------------------------ | --------------------------------------------------------------------------------- |
| 墨堤图标                     | `../assets/app-icon-1024.png`                                            | 用户项目现有品牌资产，只用于墨堤宣传；结尾灰度显示                                |
| 阿里妈妈东方大楷             | `../assets/fonts/android-res/font/modi_title_alimama_dongfang_dakai.ttf` | 原字库未改；商业/非商业使用条款随`public/licenses/alimama-dongfang-dakai.txt`保留 |
| 思源宋体项目字体             | `../assets/fonts/android-res/font/modi_default_source_han_serif.otf`     | SIL OFL；保留`public/licenses/source-han-serif-OFL.txt`                           |
| 设备、节点、卡片、墨云、粒子 | 本工程SVG/React                                                          | 原创几何/程序化视觉，不是伪造产品UI                                               |
| 音乐与声效                   | `scripts/audio.mjs`现场合成                                              | 无第三方采样或商业曲目；生成WAV供本宣传片使用                                     |

没有外部库存照片、AI伪造UI、明星/真人配音或未经核对的角色语音。中文品牌字库与英文字体的渲染环境保持在上述构建环境；跨系统复用时应检查英文fallback差异。

## 本次实际验收

- 正式版：1920×1080、45.000秒、1350帧、H.264/yuv420p、AAC立体声48kHz，10,176,419B。
- 预览版：1280×720、视频1350帧、容器45.013秒（AAC尾部填充），2,140,207B。
- 两版全片解码错误为0，moov位于mdat之前；中间异常黑场为0。片头0～0.267秒、片尾44.733秒后收黑符合设计。
- 每秒采样45帧均不同；代表镜头同一帧两次独立渲染PNG的SHA-256完全一致：`95de7600d57d45424e0075d2a33eabc5480ae5f262a874ac2e381cbc1d89ce0c`。
- 音频mean volume −18.6dB、peak −2dB；没有旁白口型同步要求，音乐提示按6/13/23/31/38秒对齐时间轴。
- 实际Edge HTML5播放器成功读取1920×1080/45秒，跳转27秒后持续播放至28.376秒，media error为空；保存`output/playback-check.png`。
- 已查看六幕渲染关键帧及成片解码画面，中文标题/事实边界标记无明显乱码或裁切；没有做真实移动设备播放器测试。完整主观观感和宣传效果仍交负责人验收，不能用技术报告代替审美验收。

## 事实与已知限制

- 当前真实音频方向为Android→Windows，不展示反向已实现。
- 剪贴板属于未来概念，影片始终标注未正式发布。
- 四链路不是四条同时活跃：LAN首选、蓝牙次选、P2P稳定性持续优化、USB覆盖；不宣传无缝自动切链。
- 没有延迟毫秒数、已支持多设备/双向/动态插件等未经验证的指标或功能。
- 主片为原创配乐+声效版，无人声。不是录屏教学，不说明完整安装/授权/驱动步骤。
- 视觉是矢量化水墨/数字流意象，不是物理流体模拟或真实三维产品摄影；全部参数可由源文件调整。

最终媒体校验、关键帧和SHA-256见`output/verification.json`（实际导出后生成）。如需旁白，应先确认音色和素材可用于公开产品宣传，再提供独立WAV，以FFmpeg叠加并重新做响度/音画同步验收。
