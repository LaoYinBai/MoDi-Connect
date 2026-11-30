# 第三方组件与许可

本工程自身以 **GPL-3.0** 发布（见根目录 `LICENSE`），因为它是 MoDi-Connect（GPL-3.0）的衍生适配层。

## 1. libopus 1.5.2（BSD-3-Clause，源码随包）

- 来源：<https://github.com/xiph/opus>，tag `v1.5.2`
- 位置：`entry/src/main/cpp/third_party/opus/`
- 保留的上游文件：`COPYING`、`AUTHORS`、`LICENSE_PLEASE_READ.txt`、`README`（未修改）
- 裁剪：删除 `dnn/`、`doc/`、`tests/`、`m4/`、`.github/`、`*.m4`、`configure.ac` 等与编译无关的内容；
  保留 `celt/`、`silk/`、`src/`、`include/`、`cmake/`、`CMakeLists.txt`。
- 裁剪依据：opus 的 `CMakeLists.txt` 在 `OPUS_DEEP_PLC`、`OPUS_DRED`、`OPUS_OSCE` 三者全为 OFF（默认）
  时把内部变量 `OPUS_DNN` 置为 FALSE，不会编译 `dnn/` 下的源码（对应上游第 399–404 行）。
  `cmake_minimum_required(VERSION 3.16)`，与 HarmonyOS NDK 自带的 CMake 兼容。
- 可复现性：本仓库裁剪后共 **341 个文件 / 3,351,181 字节**；把每个文件的
  `sha256  相对路径`（按完整路径排序、LF 换行）拼成清单后，清单的 SHA-256 为
  `FD10EFC992DB7048C81D9DC1F10F5F1D169F1C2B63415E255EB37A619B6BF72A`。
  重新拉取源码时请以该清单校验，而不是只看版本号。
- 重新获取：

  ```bash
  curl -L -o opus.tar.gz https://codeload.github.com/xiph/opus/tar.gz/refs/tags/v1.5.2
  tar xzf opus.tar.gz
  ```

  注意：`downloads.xiph.org` 上的官方 1.5.2 压缩包建议一并下载并核对上游公布的 SHA-256；
  本仓库搬运时未保留该值，故以上面的清单哈希为准。

## 2. MoDi-Connect 协议 0.1.1（专有许可，未随包分发）

- 上游以二进制形式发布（JVM jar / NuGet 包），附带
  `PROPRIETARY-PROTOCOL-LICENSE-1.0`、`BINARY-REDISTRIBUTION-GRANT-1.0`、
  `MODI-PROTOCOL-BINARY-LINKING-EXCEPTION-1.0`。
- 本工程**不包含**任何上游二进制，而是按线格式在 ArkTS 中重新实现编码/解码，用于与电脑端互操作。
- 这意味着：

  1. 协议的著作权仍属原作者 Silvite；
  2. 本鸿蒙端适配**已获原作者授权**，可按 GPL-3.0 分发（应用市场、安装包、源码公开）；
  3. 不要删除源码里标注协议来源的注释（`core/protocol/*.ets` 文件头）。

## 3. 字体（未随包分发）

Android 端内置五套字体（朱雀仿宋、霞鹜文楷、思源宋体、源云明朝、阿里妈妈东方大楷）。
本工程**没有**打包这些字体，而是使用系统字体 `HarmonyOS Sans SC`（鸿蒙自带，可商用）。
若要复刻多字体的"水墨排印"效果，请自行确认每套字体的授权后放入
`entry/src/main/resources/rawfile/fonts/`，再用 `font.registerFont()` 注册。

## 4. 图标

`AppScope/resources/base/media/app_icon.png`、`entry/src/main/resources/base/media/startIcon.png`
为本项目自绘（Pillow 脚本生成：宣纸底 + 纤维噪点 + 双线边框 + 浓墨「墨」+ 朱红「音」印），
随 GPL-3.0 一并授权。

## 5. 未使用的上游资产

`windows/`、`android/`、`assets/fonts/` 等源码未复制进本仓库；协议常量、端口号、
编码参数取自公开可读的应用代码，用于保证互通。