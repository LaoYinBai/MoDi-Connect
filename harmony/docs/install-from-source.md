# 自己签名安装（源码方式）

> 一句话：**鸿蒙没有「下载一个包点开就装」这回事。** 每个用户的包都必须用**他自己的**证书、
> 绑定**他自己设备**的调试 Profile 重新签名。所以这里分发的是**源码**，你用 DevEco Studio
> 的「自动签名」一键完成剩下的事（全程图形界面，不用碰命令行）。

## 为什么不直接发 HAP

HarmonyOS NEXT（5.0 及以上）在系统层面就没有安卓那种「允许安装未知来源应用」开关：

| 想做的事 | 系统怎么回应 |
| --- | --- |
| 把 `.hap` 发给别人、点开安装 | 装不上；微信/QQ 会把它当普通文件，浏览器甚至跳淘宝 |
| 用 `hdc install` 装别人的签名包 | `code:9568257 error: fail to verify pkcs7 file`（签名里的 Profile 没登记你的设备） |
| 拿未签名的 HAP 去装 | `code:9568320 error: no signature file` |

调试签名的 Profile（`.p7b`）里写死了允许安装的 **设备 UDID 列表**（本人的那份只有 1 台，
有效期 14 天）。别人的设备不在列表里，系统一律拒绝。这是签名机制，不是靠改设置能绕过的。

所以正确做法是：**你用自己的华为账号给「你自己的设备」签一次**，DevEco 会自动完成
「申请调试证书 → 生成含你 UDID 的 Profile → 签名 → 安装」这一整套。

## 需要准备什么

- **DevEco Studio 26.x**（API 26，约 3 GB；5.x/API 12 也能编，改 `build-profile.json5` 里的版本号即可）
- 一个**华为账号**（个人即可，免费；自动签名要登录）
- 一台 HarmonyOS 5 / 6 / 7 手机 + 数据线
- 工程放在**纯英文路径**（如 `D:\modi-harmony`）——hvigor 6 会拒绝中文路径（`00306003`）

## 步骤

### 1. 拿到源码

```bash
git clone <本仓库地址> modi-harmony
```

也可以下载 ZIP 解压。**不要**解压到带中文的路径。

### 2. 用 DevEco 打开

`File → Open` 选中工程目录（含 `build-profile.json5` 的那一层），等右下角同步结束。
首次打开会自动下载 `ohpm` 依赖，需要联网。

### 3. 手机进入开发者模式

1. 设置 → 关于本机 → 连续点击「版本号」7 次，提示「已进入开发者模式」
2. 设置 → 系统和更新 → 开发人员选项 → 打开 **USB 调试**
3. 数据线连电脑，手机上弹「允许 USB 调试吗」，点**允许**

验证：命令行执行 `hdc list targets`，应输出设备序列号（不是 `Unauthorized`、不是 `[Empty]`）。
`hdc` 在 `DevEco Studio\sdk\default\openharmony\toolchains\hdc.exe`。

> 如果 Windows 设备管理器里出现红色的「HDC Interface」错误设备，拔插一次数据线、
> 手机上重新点允许即可恢复。

### 4. 自动签名（关键一步）

1. `File → Project Structure` → 左侧 **Signing Configs** → 选 `default`
2. 勾选 **Automatically generate signature**（自动生成签名）
3. 按提示**登录华为账号**，等待生成完成（会写 `~/.ohos/config/` 下的 `.p12 / .cer / .p7b`）
4. 点 **Apply / OK**

签名材料会被 DevEco 写进本地的 `build-profile.json5`（或 `.sign/sign-config.json5`）。
**本仓库这两处都没有你的证书，是正常的**——你自己点完自动签名就有了。

### 5. 运行

工具栏选好设备 → 点 **Run**（或 `Shift+F10`）。首次构建要编 native（Opus），约 2–5 分钟。

装好后首次打开会依次申请：**麦克风**、**蓝牙**、**振动** —— 都点允许。

### 6. 连上电脑

电脑端打开原版 **墨堤互联（Windows 版）**，手机与电脑连同一 Wi-Fi（或开「USB 共享网络」），
手机端点「开始推流」。电脑端左下角变成「● 已连接」就通了。

---

## 常见问题

| 现象 | 原因 | 怎么办 |
| --- | --- | --- |
| `00306003 Invalid project path` | 工程路径含中文/空格/特殊字符 | 挪到纯英文路径 |
| 同步失败 `00302013 The root node is not yet available for build` | 工程里混进了 `node_modules\@ohos\*` 副本 | 删掉工程内 `node_modules` 再同步 |
| `Schema validate failed, at file: hvigor-config.json5` | 用了 hvigor 5.x 的写法（`hvigorVersion`） | 本仓库已是 `modelVersion: "6.0.0"`，别改回去 |
| `00303313 compileSdkVersion is incompatible...` | 版本号写成 `"26.0.1(26)"` 带括号形式 | 改成裸版本号 `"26.0.1"` |
| `code:9568257 error: fail to verify pkcs7 file` | 用别人的签名包 / OpenHarmony 测试根自签 | 必须走第 4 步自动签名 |
| `hdc list targets` 是 `Unauthorized` | 手机没点允许 | 拔插数据线、重新点「允许 USB 调试」；或 `hdc kill -r` |
| `hdc list targets` 是 `[Empty]` | USB 模式停在「仅充电」/ 线只供电 | 换成「传输文件」模式，换一根数据线 |
| 装上了但蓝牙连不上 | 电脑端 RFCOMM 监听没起来 | 看电脑端日志里有没有 `RFCOMM server listening`，没有就重启桌面端 |

## 进阶 A：命令行构建（不点 IDE）

```powershell
$env:DEVECO_SDK_HOME = "C:\Program Files\Huawei\DevEco Studio\sdk"
powershell -ExecutionPolicy Bypass -File .\scripts\build-cli.ps1
```

产物在 `entry\build\default\outputs\default\`。脚本用的是 IDE 自带的 hvigor，
不需要 `npm i`，也不要在工程里放 `node_modules`。

## 进阶 B：我手上已经有一个 HAP，只想装到自己的手机

理论上可以重签：用你自己的 `.p12 / .cer` 和**含你设备 UDID** 的 `.p7b`，执行

```bash
java -jar hap-sign-tool.jar sign-app \
  -keyAlias <别名> -signAlg SHA256withECDSA -mode localSign \
  -appCertFile <你的证书链.cer> -profileFile <你的.p7b> \
  -inFile app-unsigned.hap -keystoreFile <你的.p12> \
  -keystorePwd <口令> -keyPwd <口令> -outFile app-signed.hap
```

但既然 Profile 还得去 AGC 申请、UDID 还得登记，**直接用第 4 步更省事**，
所以本仓库不提供预签名包。

## 进阶 C：蓝牙链路的前置条件

1. 手机与电脑在**系统设置里先配对**（不是连接，是配对）
2. 电脑端墨堤互联必须是**运行中**，且日志里有 `RFCOMM server listening (uuid=6d6f4469-…)`
3. 没连上时先怀疑电脑端这个监听线程挂了 —— 关掉桌面端重开一次再试

## 许可

本工程为 GPL-3.0；MoDi 协议由原作者 Silvite 以专有许可发布，鸿蒙端适配**已获原作者授权**。
详见 [`THIRD-PARTY.md`](THIRD-PARTY.md)。