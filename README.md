# SMAPI-Android

面向 [**ReSDW Launcher**](https://github.com/qbhx224/ReSDW-Launcher) 维护的《星露谷物语》[Stardew Modding API](https://smapi.io) 社区 Android 移植版，基于上游开源项目 [Pathoschild/SMAPI](https://github.com/Pathoschild/SMAPI)（`develop @ 79f9bbbe`，LGPL-3.0）构建。

> - **玩家安装**：请直接通过 [ReSDW Launcher](https://github.com/qbhx224/ReSDW-Launcher) 的「SMAPI」页面在线下载或更新核心，无需自行编译。
> - **问题反馈**：Android 端适配、闪退或启动器相关问题请统一提交至 [ReSDW-Launcher Issues](https://github.com/qbhx224/ReSDW-Launcher/issues)，避免打扰上游 PC SMAPI 维护者。
> - **版本说明**：`RawApiVersion = 4.5.2` 严格锚定上游 PC SMAPI 4.5.2 API 基线（用于 Mod 的 `MinimumApiVersion` 检查）；`RawApiVersionForAndroid`（如 `4.5.2.5`）与 `FileVersion` 为 Android 移植完整构建版本号，详见 [`src/SMAPI/Constants.cs`](src/SMAPI/Constants.cs)。

## 架构与核心特性

- **完整上游 SMAPI 4.5.2 基线**：模组加载、事件管线、Content / 存档 / 翻译、控制台命令等。
- **独立安卓运行时 (`src/SMAPI/AndroidRuntime/`)**：
  - `Bootstrap/`：`AndroidRuntimeBootstrap`（启动初始化与核心 Harmony 补丁）、`AndroidLifecycleGuard`（UI 线程全屏封送与前后台触控恢复）。
  - `Host/`：`AndroidHostBridge`（游戏线程亲和性、ADB 节流日志、宿主 Activity 与多语言启动遮罩透传桥接）、`AndroidConsoleInputBridge`。
  - `Loop/`：`AndroidGameLoopHost`（独立游戏线程绑定、固定步长防卡死保护）、`AndroidModHooks`（可配置帧预算任务调度）。
  - `Loading/`：`AndroidModBootCoordinator`（分帧 Mod 入口调度）、`AndroidContentBootGate`（增量内容加载）、`AndroidSaveLoadScheduler`（分帧读档）。
  - `Compat/`：`AndroidCompatRewriterPipeline`（可组合 PC→Android IL 兼容管线）、`AndroidMethodRedirectHandler`（表驱动方法重定向）、`ModRewriteCache`（磁盘持久化重写缓存）、`Shims/`（菜单 / 存档 / 图形 / 平台 API 适配器）。
  - `Audio/`：`AndroidAudioCueManager`、`AndroidVorbisAudio`、`AndroidAudioCompat`、`AudioPcmCache`（后台解码与 PCM 缓存）、`AndroidAudioGuard`（含多声道 OGG 下混处理）。
  - `Plugins/`：`ModFixPluginHost` 与 `ModFixPluginLoader`（面向外置兼容性补丁 [SDWModFixes](https://github.com/qbhx224/SDWModFixes) 的 `IMobileFixPlugin` v2 契约宿主，支持扫描剪枝与回调隔离）。
  - `Runtime/` & `Save/` & `UI/`：帧率遥测、地图属性只读副本缓存、资产存在性范围缓存、存档流优化、每日清晨原子备份、标题页版本信息与农场地块布局适配。
- **打包工具 `src/PackSMAPIZip/`**：产出 `SMAPI-Android-4.x.x.x.zip`（核心 DLL + `smapi-internal`）。

## 构建与打包

### 前置依赖
- **.NET 9 SDK**（含 `android` workload：`dotnet workload install android`）
- **游戏本体程序集**（不入库，需从你自己合法安装的 Android 版《星露谷物语》`1.6.15.3+` 提取并放入 `src/DependenciesDll/`）：
  - `BmFont.dll`
  - `Lidgren.Network.dll`
  - `MonoGame.Framework.dll`
  - `StardewValley.dll`
  - `StardewValley.GameData.dll`
  - `xTile.dll`

### 构建命令
```bash
# 构建 SMAPI Android（输出到 src/SMAPI/bin/Android Release/，与 PackSMAPIZip 和 SDWModFixes 默认引用路径一致）
dotnet build src/SMAPI/SMAPI.csproj -c "Android Release"

# 使用 PackSMAPIZip 打包（工具按相对路径向上两级查找输出目录、读取 dependencies.txt，并会联网拉取 SMAPI.metadata.json，请先进入工具目录）
cd src/PackSMAPIZip
dotnet run -c Release
```
> 注意：
> - 打包输出清单已排除 `SkiaSharp.dll`（由 ReSDW Launcher 宿主统一提供匹配架构版本），分发至 `resdw-registry` 时重命名为 `smapi-core-<版本>.zip`。
> - 上游 `build/common.targets` 默认仍会校验桌面版游戏路径（`GamePath`）；如在仅准备了 `src/DependenciesDll/` 的环境构建，请按需指定占位路径或配置对应构建属性。

## 许可

LGPL-3.0（与上游 [Pathoschild/SMAPI](https://github.com/Pathoschild/SMAPI) 一致），见 [LICENSE.txt](LICENSE.txt) 与 [NOTICE](NOTICE)。仓库内如保留上游 `.github/FUNDING.yml` 仅指向原版 SMAPI 作者 Pathoschild，用于支持上游 SMAPI 开发。
