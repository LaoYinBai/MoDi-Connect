# 上机指南：从零到在手机上跑起来

> 这份文档按 **DevEco Studio 26.0.1 Beta1 / hvigor 6.26.20 / HarmonyOS 26.0.1 (API 26)** 写，
> 并且这套配置已经在本机**用命令行完整构建通过**（产物 `entry-default-unsigned.hap`，2.32 MB，
> 内含 `libs/arm64-v8a/libmodiopus.so`）。你只需要补最后一步：签名 + 安装。

## 0. 先确认三件事

| 项目 | 要求 | 怎么确认 |
| --- | --- | --- |
| 工程路径 | **纯英文**（字母/数字/`_`/`-`/`.`/括号/空格/`@`） | 路径里出现中文，hvigor 6.x 直接报 `00306003 Invalid project path` |
| DevEco | 26.x（或 5.0.5+ 并改回 API 12 配置） | `Help → About` |
| 手机 | HarmonyOS 7 / API 26，开启开发者模式 + USB 调试 | 见第 2 步 |

工程目录建议放在 `D:\modi-harmony`（本机已经有一份可以直接打开）。**不要**放在 `D:\工作1\...` 下构建。

## 1. 打开工程

DevEco → `File → Open` → 选工程根目录（有 `build-profile.json5` 的那一层）→ 等待右下角 Sync 结束。

首次 Sync 会编译 vendored 的 libopus（`entry/src/main/cpp/third_party/opus`，413 个文件 / 4.2 MB），
本机实测约 20 秒；之后再改 ArkTS 只需 10 秒左右。

如果 Sync 报 hvigor / SDK 不匹配，先看第 6 节的报错对照表，而不是乱改版本号。

## 2. 连手机

1. 手机：`设置 → 关于本机` 连点「版本号」7 次 → 回上一级进 `开发者选项` → 打开 **USB 调试**。
2. 数据线连电脑，手机会弹「是否允许 USB 调试」→ 勾选「始终允许」→ 确定。
   > 本机当前检测到的设备是 `5XM0226324001012`，状态 `Unauthorized` —— 就是卡在这个弹窗上，
   > 在手机上点一下允许即可。
3. 电脑端确认：
   ```powershell
   & "C:\Program Files\Huawei\DevEco Studio\sdk\default\openharmony\toolchains\hdc.exe" list targets
   ```
   出现 `5XM0226324001012` 且**不带** `Unauthorized` 才算通了。

## 3. 配置签名（一次性）

`File → Project Structure → Signing Configs` → 勾选 **Automatically generate signature**（需登录华为账号）。

自动签名会：
- 生成调试证书与 profile（按当前连接设备的 UDID 绑定）；
- 回头改写 `build-profile.json5` 的 `signingConfigs`（这就是为什么仓库里不预置签名材料）。

换手机要重新点一次自动签名，否则装不上（报 `install failed due to grant request permissions failed` 之类）。

> **踩过的坑：对话框报「无法找到API version的SDK，请重新安装DevEco Studio后重试。」**
> 不是 SDK 没装，而是 `build-profile.json5` 里缺 `compileSdkVersion`——自动签名对话框靠这个字段定位内置 SDK。
> 工程已补上 `"compileSdkVersion": "26.0.1"`（与 IDE 内置 SDK 版本一致）。改完如果对话框还停在错误态，
> 关掉它，`File → Sync and Refresh Project`，再重新打开一次。

### 3.1 为什么不能自己签（实测过了，别再试）

SDK 里其实带着一整套 OpenHarmony 测试签名材料：

```
sdk\default\openharmony\toolchains\lib\
├─ hap-sign-tool.jar                    签名工具
├─ OpenHarmony.p12                      测试密钥库（口令 123456）
├─ OpenHarmonyProfileDebug.pem          profile 签名证书
└─ UnsgnedDebugProfileTemplate.json     调试 profile 模板
```

用它按「模板改包名 + 写设备 UDID → 签 profile → 签 HAP」的流程能一路成功：

```
sign-profile success
Sign Hap success!                       ← 产物 2,501,297 字节，看着完美
```

但装到手机上必然失败：

```
[hdc] install failed: code:9568257 error: fail to verify pkcs7 file
```

原因：`OpenHarmony.p12` 里的根证书是 **OpenHarmony Application Root CA**，商用 HarmonyOS
设备只信任**华为**根证书，所以链验不过。这不是参数写错，换算法、换证书顺序都没用。

结论：**真机安装只有「登录华为账号 → 自动签名」一条路**。自签只在 OpenHarmony 开发板/模拟器上有意义。

顺带记两个签名工具的坑（万一你要手工签）：
- `-appCertFile` 必须是**证书链文件**，只给一张 leaf 会报 `{-appCertFile} should input a cert chain file`；
  `keytool -exportcert -rfc` 只导出 leaf，要整条链得用 Java 读 `KeyStore.getCertificateChain(alias)`。
- 未签名的 HAP 直接 `hdc install` 会报 `code:9568320 error: no signature file`。

## 4. 运行

工具栏设备下拉框选 `5XM0226324001012` → 点绿色 ▶ Run。

首次启动会做三件事：
1. 申请**麦克风**权限（`ohos.permission.MICROPHONE`）；
2. mDNS 开始搜 `_modi._udp`；
3. 点「开始推流」时申请**后台长时任务**（通知栏会出现一条常驻通知）。

## 5. 电脑端

1. 打开原版 MoDi Connect（Windows 版），点「开始接收」。
2. 防火墙放行 **UDP 12345**（音频）和 **UDP 12347**（握手）；Windows 第一次会弹窗，选「允许」。
3. 手机和电脑必须在同一个 Wi-Fi、同一个网段；路由器开了「AP 隔离」的话会搜不到。

### 5.1 没装原版应用时的替代方案

仓库里带了一个模拟接收端，只用 Python 标准库，在电脑上扮演 Windows 端：

```powershell
py tools\fake-receiver.py             # 广告 _modi._udp + 应答握手 + 每秒打印码率
py tools\fake-receiver.py --selftest  # 先自检（12 项，应全 PASS）
py tools\fake-receiver.py --no-mdns   # 组播不通时改用手机手动填 IP
```

它**不出声**，但能证明「采集 → 编码 → 封包 → 发送」这段链路完全正确：

```
  [192.168.1.7] HELLO link=LAN route=2 -> HELLO_ACK
  first AUDIO packet: 320 bytes payload, link=LAN
  audio   50.0 pkt/s    128.0 kbps  total=350 pkt  gaps=0  missing=0
```

`50 pkt/s`（20ms 一帧）、`~128 kbps`、`gaps=0` 三个数字对上，手机侧就没问题，剩下的只是电脑端播放。

## 6. 成功判据

| 现象 | 说明 |
| --- | --- |
| 手机上出现设备名（电脑主机名） | mDNS 发现了接收端 |
| 点「开始推流」后状态变「推流中」，码率 100–130 kbps | HELLO 握手 + Opus 编码 + UDP 发送都通了 |
| 电脑端出现波形，音箱出声 | 端到端打通 |
| 「我的 → 探测协议」9 条全绿 | 协议层自检通过（7 条编码向量 + 6 条解码断言） |

## 7. 命令行构建（不打开 IDE）

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build-cli.ps1
```

脚本做的事：检查路径是否纯英文 → 设 `DEVECO_SDK_HOME` → 用内置 node 调 IDE 自带的
`tools\hvigor\bin\hvigorw.js --mode module -p product=default assembleHap`。**不写工程目录、不联网**。

> **不要在工程里放 `node_modules\@ohos\{hvigor,hvigor-ohos-plugin}`。**
> 那是最早为了绕开 npmjs 404 用过的办法：包装器会优先加载工程内副本，而这份副本脱离了 IDE 的
> 依赖树，插件初始化会失败并报 `00302013 The root node is not yet available for build`，
> 连 **IDE 的「同步」都会一起失败**。现在脚本改用 IDE 自带包装器 + `DEVECO_SDK_HOME`，
> 不需要这份副本；工程里若又出现 `node_modules`，直接删掉。

产物是**未签名** HAP。签名之后（IDE 里点一次自动签名，`build-profile.json5` 会多出
`signingConfigs`），命令行也会产出已签名的包，位置同样是
`entry\build\default\outputs\default\`，文件名不带 `-unsigned`。此时可以直接装：

```powershell
& "C:\Program Files\Huawei\DevEco Studio\sdk\default\openharmony\toolchains\hdc.exe" install -r .\entry\build\default\outputs\default\entry-default-signed.hap
```

## 8. 报错对照表

| 报错 | 原因 | 处理 |
| --- | --- | --- |
| `00306003 Invalid project path` | 工程路径含中文/特殊字符 | 把工程挪到纯英文路径 |
| `00303313 compileSdkVersion is incompatible... configured version: 26` | 版本号写成了 `"26.0.1(26)"` 这种带括号的形式 | 改成裸版本号 `"26.0.1"`；字段本身要保留（签名对话框靠它定位 SDK） |
| `00303137` + `E404 @ohos/hvigor-ohos-plugin` | IDE 的 hvigorw 找不到插件且无华为源 | 设 `DEVECO_SDK_HOME` 后重跑 `scripts/build-cli.ps1` |
| `00302013 The root node is not yet available for build` | 工程里有 `node_modules\@ohos\*` 副本，被包装器优先加载 | 删掉工程内 `node_modules`（本工程已移走） |
| `00302013` 之后又报 `hvigor ERROR: The error information does not match.`（BUILD FAILED in 1x ms） | 上一次同步的 hvigor **守护进程**还在跑，缓存与本工程当前状态不一致 | 删掉 `%USERPROFILE%\.hvigor\daemon` 后重开工程点重试（或命令行跑一次 `hvigorw.js --sync ... --daemon --stacktrace` 让守护进程重建） |
| `Schema validate failed, at file: hvigor-config.json5` | 配置格式是 hvigor 5.x 的（写了 `hvigorVersion`） | 用 `modelVersion: "6.0.0"`、去掉 `hvigorVersion` |
| `Invalid project path` 之外的 `00303038` | `modelVersion` 与 API 不匹配 | API 26 要求 `modelVersion >= 6.0.0` |
| CMake: `configure.ac cannot be read` / `opus.pc.in does not exist` | vendored opus 被裁剪过头 | 保留 `configure.ac`、`opus.pc.in`（本工程已含） |
| `No signingConfig found for product default` | 只是警告，未签名构建本来就没有 | 忽略；装机器前配签名 |
| `code:9568320 error: no signature file` | 拿未签名 HAP 去装 | 先配自动签名 |
| `code:9568257 error: fail to verify pkcs7 file` | 用 OpenHarmony 测试根自签，设备不信任 | 别自签，走华为账号自动签名（见 3.1） |
| 手机搜不到电脑 | 不同网段 / AP 隔离 / 防火墙 | 见第 5 步；紧急情况在「换一台」里手填 IP |
| 状态一直「正在搜索」 | mDNS 被路由器拦（部分企业网络禁 5353） | 「换一台」里手填电脑 IP，或换手机热点验证 |

## 9. 日志

```powershell
& "C:\Program Files\Huawei\DevEco Studio\sdk\default\openharmony\toolchains\hdc.exe" hilog | Select-String "MoDiConnect"
```

App 的日志域是 `0x4D4F`，TAG `MoDiConnect`；App 内也保留了最近 200 条（「我的 → 打开日志」）。

## 10. 卡住时给我这三样

1. `scripts\build-cli.ps1` 输出的最后 30 行，或 IDE 里 Build 面板第一条红字；
2. 手机型号 + `Help → About` 里的 DevEco 版本；
3. `hdc hilog | Select-String "MoDiConnect"` 的输出（连不上时最关键）。