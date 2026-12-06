# 从独立 SDK 构建插件（本地候选）

这些是 NextCore SDK 消费样例，不是已经发布的插件系统。当前发行的墨堤不因此获得第三方安装页面。
所有命令在拿到获准的候选源码或本地 SDK 后执行；远端 main、包源和稳定 SDK 尚未发布这套候选。
需要 .NET 10、JDK17+、PowerShell7；Android DEX 还需要 Android SDK / D8。下文路径均由使用者提供。

## 1. 生成本地 SDK

在候选应用源码根目录：

```powershell
$version = ([xml](Get-Content plugin-api.props -Raw)).Project.PropertyGroup.MoDiPluginApiVersion
dotnet pack windows/MoDi.App.Contracts/MoDi.App.Contracts.csproj -c Release -o ./artifacts/sdk/nuget
# 配置自己的 JAVA_HOME 后，用现有 Gradle wrapper；不发布到远端或用户 MavenLocal。
./android/gradlew.bat --project-dir ./android :core-contracts:publishPluginSdkPublicationToCandidateRepository
```

SDK API/package 独立于 App Version/Build（当前版本轴：应用 `version.json` 为 `1.0.8` / Build `26`；公开插件 SDK `plugin-api.props` 为 `0.1.29` / ABI `1`；默认发行协议为 `0.1.1`，本地隔离候选协议为 `0.2.0-alpha.1` / wire `2.0` / API `1` / ABI `1`）。Windows 包 `MoDi.Plugin.Sdk` 保持程序集身份 `MoDi.App.Contracts`（`1.0.0.0`），既有 `0.1.26` / `0.1.27` / `0.1.28` ABI `1` 编译产物无需重编即可装载；
Android 包 `com.modi.connect:modi-plugin-sdk`。不要将宿主 SDK DLL/JAR 或 Kotlin/协程运行时重复塞进插件。
许可证沿用源码仓库 LICENSE，SDK 包内有副本；候选不是对任意框架/原生库/资源包兼容性的承诺。

## 2. 空目录构建 Windows

将 `examples/plugins/windows` 复制到自己新建的目录，后续不需要 ProjectReference 或内部 Runtime 源码：

```powershell
dotnet build ./PluginSamples.csproj -c Release "-p:MoDiSdkVersion=$version" --source <本地NuGet目录>
```

产物 `bin/Release/net10.0/MoDi.Sample.Plugins.dll`。样例不分发 SDK DLL，没有 Socket、ADB、具体 LAN/P2P 或 UI 依赖。
如先从别处拿到 SDK，`$version` 应取该包的实际版本，不要用应用版本猜测；本模板有意要求显式传入依赖版本。

## 3. 空目录构建 Android

复制 `examples/plugins/android` 到自己的新目录。使用候选仓库现有 wrapper 或自己可用的 Gradle8.11.1：

```powershell
<gradlew> --project-dir <样例目录> dexPlugin "-PmodiSdkVersion=$version" `
  "-PmodiSdkRepository=<本地SDK Maven仓库>" `
  "-Pd8Jar=<Android SDK中build-tools/37.0.0/lib/d8.jar>" `
  "-PandroidJar=<Android SDK中platforms/android-36/android.jar>"
```

PowerShell 中请给 `-P...` 整个参数加引号，避免小数形式被 shell 拆开。JVM17、Kotlin2.1.0、minAPI29；
`build/libs/plugin-jvm.jar` 是编译中间物，真正放入 payload 的是 `build/payload/plugin.jar`（内含 DEX）。
仅引用编译期 SDK，D8 classpath 使用 SDK/协程/Kotlin 依赖；不将它们打进 DEX。
需要检查优化构建时用同样参数运行 `r8Plugin`，输出 `build/r8-payload/plugin.jar`；
保留清单入口与实际反射契约，示例 `proguard-rules.pro` 仅保留自身样例类，不禁止宿主优化。
一个 keep 规则组合通过不代表任意 R8 配置或框架都兼容。

## 4. 清单与离线打包

`local.json`：无需 Peer 的本地业务；`provider.json`：按声明提供同步控制服务；`peer.json`：多端业务样例（声明提供 `sample.peer` `0.1.0`、依赖 `channel.factory` `^0.1.0` 及远端需求 `sample.peer` `^0.1.0`）。
`core-service` 是服务角色，**不能**让社区包变成受保护官方核心；保护权仅来自宿主产品组成。

```powershell
./scripts/plugins/New-PluginPackage.ps1 -ManifestPath <local.json> `
  -PayloadDirectory <DLL或DEX所在目录> -OutputPath <新的local.zip>
```

packer 根据 `files[].path` 捕获原字节，补 size/SHA256，ZIP 根为 `plugin.json` 与准确载荷；
只处理扁平 DLL/JAR/JSON，拒绝脚本、SDK副本、穿越/链接、重复路径和覆盖已有包。不下载、不执行安装脚本。
ZIP hash 只能证明完整性，不证明发布者身份或代码安全。Runtime 仍需独立的来源、兼容、权限及风险准入。

用 provider/local/peer 清单分别生成三个包；同一 DLL/DEX 可以有不同入口清单，三个库存仍独立。
在开发探针中保持 sample.* 身份用于复现，开发自己的正式插件时改成自己的唯一 ID/发布者/版本。

## 5. 实际安装、运行和调试口径

Windows 自编样例测试宿主（仅执行明确的自编样例，不是任意网络插件安装器）：

```powershell
dotnet run --project windows/PluginFixtures/ManagedProbeHost/ManagedProbeHost.csproj -c Release -- `
  --exercise-template-packages <包含provider.zip/local.zip/peer.zip的目录>
```

必须看到退出0及 JSON：installed=3、localIndependent/providerConsumed/peerProtocolBlocked/cleaned=true。
它经过真实库存、元数据审查、准入、Runtime、服务 lease、两个业务实例和卸载，不把类直接编进宿主。

Android 的同一合同由 `TemplatePackageTest` 实际 ART 消费。先构建 `:plugin-hosting:assembleDebugAndroidTest`、
将自己的三包推到专用测试目录，再安装独立测试 APK；不要覆盖或清除产品数据。对自己获准的设备显式选择序列号后：

```powershell
adb -s <获准设备> shell am instrument -w -r -e templatePackagesPath <三包的设备目录> `
  -e class com.modi.connect.pluginhosting.TemplatePackageTest `
  com.modi.connect.pluginhosting.test/androidx.test.runner.AndroidJUnitRunner
```

以 instrumentation 的 OK、失败/跳过数量为准，不能只看 adb 退出0。系统安装/USB权限提示由用户正常允许。
缺少 templatePackagesPath 时此独立样例验收明确跳过，不算兼容通过。loader 错误应先核对载荷 hash、平台、唯一 SDK、
entry type、API范围和声明的服务依赖；StopFailed 不得继续 Start 或热替换。

## 6. 当前支持边界

- 本地业务可以不联网、不创建假的 Peer；每个实例通过自己的 `IResourceScope` 管理工作，Stop 等实际完成，只释放自己的资源。
- 受控服务接口受 lease/owner 检查：Windows 支持同步方法、`Task`/`Task<T>`、`ValueTask`/`ValueTask<T>` 与冷流 `IAsyncEnumerable<T>`；Kotlin 支持同步方法、`suspend` 方法与冷流 `Flow<T>`（详见 `PluginSdk.README.md` §"Scoped asynchronous services"）。宿主拒绝无法受守卫的嵌套异步流、原始 `Job`/`Deferred` 或夹带宿主作用域的签名；插件内部后台工作仍使用自身 `IResourceScope`。
- `peer` 样例通过 `channel.factory`（`IChannelFactory`，含可选 `allowedProviders` 受限链路策略）在已认证并完成能力协商的 `0.2.0` Session 上打开 `sample/primary`（`Duplex`）交换有界消息与通道属性并安全停止；在缺少已认证 `0.2.0` Session 或通道绑定时 **Start 必定明确失败**（`peerProtocolBlocked=true`），绝不私自连接、配对或增加应用私有报文封装。
- 第三方开放安装不等于无需准入；所有插件保持独立安装/数据/资源/生命周期。元数据审查不是杀毒完整扫描；ALC/Dex 不是恶意代码安全沙箱。
- Windows .NET10 托管与 Android API31 ART 是已有候选证据；其他版本/ABI/混淆/原生资源组合未验就不承诺。
- 稳定公共 API、实际公开获取与零背景使用者验收还需后续正式门禁；本文不会把本地离线演练宣传为社区已可下载。
