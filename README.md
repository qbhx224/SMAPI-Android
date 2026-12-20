# SMAPI-Android

面向 [ReSDW Launcher](https://github.com/qbhx224/ReSDW-Launcher) 维护的《星露谷物语》[Stardew Modding API](https://smapi.io) 社区 Android 移植版，基于 [Pathoschild/SMAPI](https://github.com/Pathoschild/SMAPI) `develop @ 79f9bbbe`（LGPL-3.0）构建。

> 玩家请通过 [ReSDW Launcher](https://github.com/qbhx224/ReSDW-Launcher) 的 SMAPI 页面安装或更新。Android 端适配、闪退和启动器集成问题请提交到 [ReSDW-Launcher Issues](https://github.com/qbhx224/ReSDW-Launcher/issues)。

## 项目状态

- 上游 API 基线：SMAPI 4.5.2
- Android 构建版本：以 [`src/SMAPI/Constants.cs`](src/SMAPI/Constants.cs) 中的 `RawApiVersionForAndroid` 和 `FileVersion` 为准
- Android 目标框架：`.NET 9` / `net9.0-android35.0`
- 当前项目适配的游戏程序集：Android 版《星露谷物语》`1.6.15.3+`

## 主要能力

- SMAPI 4.5.2 的模组加载、事件管线、内容、存档、翻译和控制台能力
- Android 运行时适配，包括生命周期、游戏线程、固定步长循环和前后台恢复
- 分帧模组启动、内容加载和读档调度，降低 Android 首次启动和读档卡顿
- PC → Android IL 兼容重写、方法重定向和磁盘重写缓存
- OGG 音频解码、PCM 缓存和多声道下混处理
- 面向 [SDWModFixes](https://github.com/qbhx224/SDWModFixes) 的 `IMobileFixPlugin` v2 插件宿主
- `src/PackSMAPIZip/` 打包工具，可生成 Android SMAPI zip 包

## 目录概览

```text
src/SMAPI/          Android SMAPI 核心
src/PackSMAPIZip/   Android 分发包打包工具
src/DependenciesDll/本地游戏和运行时依赖，不完整提交到仓库
build/              上游构建脚本和版本配置
docs/               项目文档
```

## 本地构建

### 环境要求

- .NET SDK `9.0.312` 或兼容的 `9.0.x` 版本，版本约束见 [`global.json`](global.json)
- Android workload

```bash
dotnet workload install android
```

- 从自己合法安装的 Android 版《星露谷物语》中提取程序集，放入 `src/DependenciesDll/`。至少需要以下文件：

```text
BmFont.dll
Lidgren.Network.dll
MonoGame.Framework.dll
MonoMod.Backports.dll
MonoMod.Core.dll
MonoMod.Iced.dll
MonoMod.ILHelpers.dll
MonoMod.RuntimeDetour.dll
MonoMod.Utils.dll
StardewValley.dll
StardewValley.GameData.dll
xTile.dll
```

这些文件包含游戏或运行时依赖，仓库不会通过 Git 提交它们。不要把游戏本体或未获授权的文件上传到仓库。

### 构建核心

```bash
dotnet build src/SMAPI/SMAPI.csproj -c "Android Release"
```

核心输出目录是：

```text
src/SMAPI/bin/Android Release/
```

### 打包分发文件

打包工具会读取核心输出、`dependencies.txt`，并从上游下载 `SMAPI.metadata.json`。请从工具目录运行：

```bash
cd src/PackSMAPIZip
dotnet run -c Release
```

产物会写入 `src/PackSMAPIZip/`，文件名形如：

```text
SMAPI-Android-4.5.2.x-(buildcode).zip
```

`SkiaSharp.dll` 由 ReSDW Launcher 提供，打包清单不会重复分发它。

## GitHub Actions

工作流文件位于 [`.github/workflows/build-smapi.yml`](.github/workflows/build-smapi.yml)，支持：

- 推送到 `develop` 或 `build-test`
- Pull request
- 手动触发
- `x.y.z` 版本 tag

由于游戏程序集被 `.gitignore` 排除，公开仓库的 CI 默认会执行配置检查和 `PackSMAPIZip` 工具构建。只有在 runner 提供完整 `src/DependenciesDll/` 时，才会继续构建 Android 核心和分发 zip。缺少这些文件时，工作流会明确跳过 Android 构建，不会把游戏文件上传为构建产物。

## 许可证与来源

本项目使用 LGPL-3.0，详见 [`LICENSE.txt`](LICENSE.txt) 和 [`NOTICE`](NOTICE)。项目基于 [Pathoschild/SMAPI](https://github.com/Pathoschild/SMAPI)，Android 适配层也参考了 NOTICE 中列出的相关项目。使用或再分发前请同时遵守上游和第三方组件的许可证要求。

问题反馈请提交到 [ReSDW Launcher Issues](https://github.com/qbhx224/ReSDW-Launcher/issues)。
