<#
  MoDi Connect for HarmonyOS —— 命令行构建脚本

  用 DevEco Studio 自带的 hvigor 包装器（tools\hvigor\bin\hvigorw.js）构建，
  与 IDE 内点「构建」走的是同一条链路，因此产物与 IDE 一致。

  重要：不要在工程里放 node_modules\@ohos\{hvigor,hvigor-ohos-plugin}。
  包装器会优先加载工程内的副本；那份副本缺少 IDE 侧的同级依赖，导致
  「00302013 The root node is not yet available for build」，
  而且会让 IDE 的「同步」也一起失败。本脚本因此完全不写工程目录。

  用法（在工程根目录）：
      powershell -ExecutionPolicy Bypass -File .\scripts\build-cli.ps1
      powershell -ExecutionPolicy Bypass -File .\scripts\build-cli.ps1 -BuildMode release

  产物：entry\build\default\outputs\default\entry-default-unsigned.hap
  签名：在 IDE 里 File → Project Structure → Signing Configs 勾自动签名即可，
        本脚本不做签名。
#>
[CmdletBinding()]
param(
  [string]$DevEcoHome = 'C:\Program Files\Huawei\DevEco Studio',
  [ValidateSet('debug', 'release')]
  [string]$BuildMode = 'debug'
)

$ErrorActionPreference = 'Stop'

$project = Split-Path -Parent $PSScriptRoot
Write-Host "工程目录：$project"

# hvigor 6.x 对工程路径有硬性限制：只允许字母、数字、连字符、下划线、点、括号、空格和 @
if ($project -notmatch '^[\x20-\x7E]+$') {
  throw "工程路径含非 ASCII 字符，hvigor 6.x 会直接报 00306003：`n  $project`n请把工程移动到纯英文路径下再构建（例如 D:\modi-harmony）。"
}

$node      = Join-Path $DevEcoHome 'tools\node\node.exe'
$hvigorw   = Join-Path $DevEcoHome 'tools\hvigor\bin\hvigorw.js'
$sdkHome   = Join-Path $DevEcoHome 'sdk'
$toolchain = Join-Path $sdkHome 'default\openharmony\toolchains'

foreach ($p in @($node, $hvigorw, $sdkHome)) {
  if (-not (Test-Path $p)) {
    throw "找不到 $p。请用 -DevEcoHome 指定 DevEco Studio 安装目录。"
  }
}

# 环境变量：与 IDE 内部设置一致
$env:DEVECO_SDK_HOME = $sdkHome
$env:PATH = (Join-Path $DevEcoHome 'tools\node') + ';' +
            (Join-Path $DevEcoHome 'tools\ohpm\bin') + ';' +
            $toolchain + ';' + $env:PATH

Write-Host "开始构建（$BuildMode）..."
Push-Location $project
try {
  & $node $hvigorw --mode module -p product=default -p "buildMode=$BuildMode" assembleHap
  $code = $LASTEXITCODE
} finally {
  Pop-Location
}

$hap = Join-Path $project 'entry\build\default\outputs\default\entry-default-unsigned.hap'
if ($code -eq 0 -and (Test-Path $hap)) {
  $size = [math]::Round((Get-Item $hap).Length / 1MB, 2)
  Write-Host ""
  Write-Host "构建成功：$hap（$size MB）" -ForegroundColor Green
  exit 0
} else {
  Write-Host "构建失败，退出码 $code。请把上面的报错贴出来。" -ForegroundColor Red
  exit $code
}