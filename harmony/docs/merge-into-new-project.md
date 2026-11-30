# 把源码并入一个「新版本 IDE 生成的新工程」

> 适用场景：你的 DevEco Studio 比本工程的基线（DevEco 5.0 / API 12 / hvigor 5.0.0）新很多，
> 打开工程后 Sync 报 `SDK not found: 5.0.0(12)`、`hvigor version is not supported`、
> `modelVersion 5.0.0 is invalid` 之类的错。
>
> 这种情况**不要**去逐个文件改版本号——工程骨架（hvigor 版本、modelVersion、
> compileSdkVersion、ArkTS 编译选项）各版本之间互相关联，改一个错三个。
> 正确做法是：让 IDE 自己生成一套正确的骨架，再把本工程的**源码**覆盖进去。

这套流程不挑 IDE 版本，以后 DevEco 再升级也照样能用。

---

## 第 1 步：用 IDE 新建一个空工程

菜单「文件 → 新建 → 新建项目」，参数照下面填：

| 项 | 填什么 |
| --- | --- |
| 模板 | `Empty Ability`（空模板，不是 Empty Page） |
| 工程名 | `modi-harmony` |
| 包名 / Bundle name | `com.modi.connect.harmony`（必须一致，否则 `SessionController` 里的后台任务会失败） |
| 保存位置 | 任意空目录，例如 `D:\工作1\modi-harmony-new` |
| 兼容 SDK / Compile SDK | 用 IDE 默认值，不要手动降 |
| 模块名 | `entry` |
| 语言 | `ArkTS`；**如果向导里让选 ArkTS 版本，一定选 `1.1`**（本工程是 1.1 写法，1.2 静态模式编不过） |

生成后先让它 Sync 一遍，确认这个空工程本身能编译通过——这一步通过，后面才不会把
环境问题和代码问题混在一起。

## 第 2 步：把源码复制过去

只复制下面这些，**不要**复制 `build-profile.json5`、`hvigorfile.ts`、`oh-package.json5`、
`hvigor/hvigor-config.json5`、`AppScope/app.json5`（这些是骨架，用新工程自带的）。

| 源（本工程） | 目标（新工程） | 动作 |
| --- | --- | --- |
| `entry/src/main/ets/` | `entry/src/main/ets/` | 整体覆盖（含 `entryability`、`pages`、`core`、`view`） |
| `entry/src/main/cpp/` | `entry/src/main/cpp/` | 新增（CMakeLists + `modi_opus.cpp` + `types/` + `third_party/opus/`，约 3.4 MB） |
| `entry/src/main/resources/base/media/app_icon.png`<br>`entry/src/main/resources/base/media/startIcon.png` | 同名位置 | 覆盖 |
| `entry/src/main/resources/base/element/color.json` | 同名位置 | 用本工程的（含 `start_window_background`） |
| `entry/src/main/resources/base/element/string.json`<br>`entry/src/main/resources/{zh_CN,en_US}/element/string.json` | 同名位置 | 用本工程的（含 `reason_microphone` 等条目） |
| `entry/src/main/resources/base/profile/main_pages.json` | 同名位置 | 覆盖（要登记 `pages/Index` 与 `pages/SelfTest`） |
| `AppScope/resources/base/media/app_icon.png` | 同名位置 | 覆盖 |
| `AppScope/resources/base/element/string.json` | 同名位置 | 覆盖（`app_name` = 墨堤互联） |

> 复制 `ets/` 时，新工程自带的 `EntryAbility.ets` 和 `pages/Index.ets` 会被覆盖，这是预期行为。

## 第 3 步：给新工程的 `entry/src/main/module.json5` 打补丁

用编辑器打开新工程的 `entry/src/main/module.json5`，找到 `"module": { ... }` 这一层，加三处：

**3.1 设备类型**（在 `"type": "entry",` 附近）

```json5
"deviceTypes": ["phone", "tablet", "2in1"],
```

**3.2 后台运行模式**（在 `"abilities"` 里 `EntryAbility` 对象内，`"exported": true,` 后面）

```json5
"backgroundModes": ["audioRecording"],
```

**3.3 权限**（在 `"module": { ... }` 内，与 `"abilities"` 同级，逗号别写错）

```json5
"requestPermissions": [
  { "name": "ohos.permission.INTERNET" },
  { "name": "ohos.permission.GET_NETWORK_INFO" },
  { "name": "ohos.permission.KEEP_BACKGROUND_RUNNING" },
  {
    "name": "ohos.permission.MICROPHONE",
    "reason": "$string:reason_microphone",
    "usedScene": { "abilities": ["EntryAbility"], "when": "inuse" }
  }
],
```

**3.4 起始窗口背景色**：`EntryAbility` 里应有 `"startWindowBackground": "$color:start_window_background",`
（新模板可能写成 `$color:start_window_background` 但没有这个色值 —— 第 2 步覆盖 `color.json` 后就齐了）。

## 第 4 步：让新工程编译 native（Opus）

**4.1** 打开 `entry/build-profile.json5`，在 `"apiType": "stageMode",` 后面加：

```json5
"buildOption": {
  "externalNativeOptions": {
    "path": "./src/main/cpp/CMakeLists.txt",
    "arguments": "",
    "cppFlags": "-std=c++17"
  }
},
```

**4.2** 打开 `entry/oh-package.json5`，在顶层加（若已有 `"dependencies": {}` 就只加里面那一行）：

```json5
"dependencies": {
  "libmodiopus.so": "file:./src/main/cpp/types/libmodiopus"
},
```

然后「文件 → 同步」（或点右上角出现的 Sync 提示）。同步过程会跑 CMake 编 `libmodiopus.so`，
第一次 2–5 分钟，日志在「构建」窗口里能看到 `modiopus` 字样。

## 第 5 步：签名与运行

1. 右上角登录华为账号（未登录时「项目结构 → 签名配置」是灰的）。
2. 「文件 → 项目结构 → 签名配置」→ 勾选「自动生成签名」→ 应用。IDE 会读手机 UDID 并注册调试设备。
3. 手机：设置 → 关于本机 → 连点「软件版本」7 次 → 设置 → 系统 → 开发人员选项 → 打开「USB 调试」，
   插线后选「传输文件」，手机上允许调试。
4. 点工具栏 ▶ 运行 `entry`。

## 第 6 步：先看自检页

应用起来后：底部「我 的」→「探测协议」，9 条应全绿（这一页不需要电脑）。
红了就把条目名和两串 hex 发出来——说明 ArkTS 的字节处理和参考实现有偏差，属于必须修的问题。

---

## 报错对照

| 现象 | 原因 | 处理 |
| --- | --- | --- |
| `SDK not found: 5.0.0(12)` | 还在用本工程自带的 `build-profile.json5` | 说明没按第 1 步新建工程；新建后不要复制骨架文件 |
| `hvigor version 5.0.0 is not supported` | 同上 | 同上 |
| `modelVersion ... is invalid` | 同上 | 同上 |
| `Cannot find module 'libmodiopus.so'` | 第 4 步没做完 | 检查 `entry/oh-package.json5` 依赖路径、`externalNativeOptions.path` |
| `CMake Error ... third_party/opus` | `cpp/` 没复制全（只复制了 `modi_opus.cpp`） | `third_party/opus/` 341 个文件都要在 |
| `$string:reason_microphone` 找不到 | 第 2 步的 `string.json` 没覆盖 | 覆盖 `base/element/string.json` |
| 编译报 `arkts` 静态检查/`1.2` 相关错误 | 工程被建成了 ArkTS 1.2 | 新建工程时选 1.1；已建错的只能重建 |
| `startWindowIcon` 相关资源缺失 | 图标没复制 | 覆盖 `media/startIcon.png` |
| 运行起来黑屏/闪退 | 见 `docs/build-on-device.md` 故障表 | 抓 `hdc shell hilog \| Select-String MoDiConnect` |

## 为什么不能只改版本号

本工程骨架里的 `hvigorVersion`、`@ohos/hvigor-ohos-plugin`、`modelVersion`、`compileSdkVersion`
四者需要成套匹配，且不同大版本之间 ArkTS 编译器的严格程度、`module.json5` 的合法字段都在变。
硬改的结果通常是「改完 hvigor 又报 modelVersion，改完 modelVersion 又报 SDK」。
让 IDE 生成骨架、只搬源码，是唯一稳定的路径。