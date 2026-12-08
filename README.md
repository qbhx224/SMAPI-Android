# SMAPI-Android

[Stardew Modding API](https://smapi.io) 的 Android 移植版，基于上游开源项目 [Pathoschild/SMAPI](https://github.com/Pathoschild/SMAPI)（`develop @ 79f9bbbe`，LGPL-3.0）独立构建。

让 SMAPI 与星露谷模组生态可在 Android 设备上以同进程方式稳定、高效地运行。

## 架构与核心特性

- **完整上游 SMAPI 4.5.2 基线**：模组加载、事件管线、Content / 存档 / 翻译、控制台命令等。
- **独立自研安卓运行时 (`src/SMAPI/AndroidRuntime/`)**：
  - `Bootstrap/`：`AndroidRuntimeBootstrap`（启动初始化与核心 Harmony 补丁）、`AndroidLifecycleGuard`（UI 线程全屏封送与前后台触控恢复）。
  - `Host/`：`AndroidHostBridge`（游戏线程亲和性、ADB 节流日志、宿主 Activity 与原生启动覆盖层桥接）、`AndroidConsoleInputBridge`。
  - `Loop/`：`AndroidGameLoopHost`（独立游戏线程绑定、固定步长防卡死保护）、`AndroidModHooks`（可配置帧预算任务调度）。
  - `Loading/`：`AndroidModBootCoordinator`（分帧 Mod 入口调度）、`AndroidContentBootGate`（增量内容加载）、`AndroidSaveLoadScheduler`（分帧读档）。
  - `Compat/`：`AndroidCompatRewriterPipeline`（可组合 PC→Android IL 兼容管线）、`AndroidMethodRedirectHandler`（表驱动方法重定向）、`ModRewriteCache`（磁盘持久化重写缓存）、`Shims/`（菜单 / 存档 / 图形 / 平台 API 适配器）。
  - `Audio/`：`AndroidAudioCueManager`、`AndroidVorbisAudio`、`AndroidAudioCompat`、`AudioPcmCache`（后台解码与 PCM 缓存）、`AndroidAudioGuard`。
  - `Plugins/`：`ModFixPluginHost` 与 `ModFixPluginLoader`（面向外置兼容性补丁的 `IMobileFixPlugin` v2 契约宿主）。
  - `Runtime/` & `Save/` & `UI/`：帧率遥测、地图属性缓存、资产存在性范围缓存、存档流优化、每日存档备份、标题页版本信息与农场地块布局适配。
- **打包工具 `src/PackSMAPIZip/`**：产出 `SMAPI-Android-4.x.x.x.zip`（核心 DLL + `smapi-internal`）。

## 构建

前置：.NET SDK 9.0.3xx（含 Android workload）、游戏本体 DLL 引用（`src/DependenciesDll/`）

```bash
# 构建 SMAPI Android
dotnet build src/SMAPI -c "Android Release"

# 打包 SMAPI-Android zip
dotnet run --project src/PackSMAPIZip -c Release
```

## 许可

LGPL-3.0（与上游 [Pathoschild/SMAPI](https://github.com/Pathoschild/SMAPI) 一致），见 [LICENSE.txt](LICENSE.txt) 与 [NOTICE](NOTICE)。
