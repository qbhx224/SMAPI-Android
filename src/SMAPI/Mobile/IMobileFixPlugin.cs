using System;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Mono.Cecil;

namespace StardewModdingAPI.Mobile;

/// <summary>Android app/window lifecycle transitions broadcast to compatibility plugins.</summary>
public enum AndroidLifecycleEvent
{
    AppPause,
    AppResume,
    WindowActivated,
    WindowDeactivated
}

/// <summary>
/// mod 修复插件注册表（SMAPI 提供，插件通过它挂接修复与体验增强回调）。
/// 本接口为插件 API 契约：语义稳定，核心实现可重构但成员语义不变；
/// 版本不匹配时插件会被显式跳过（见 <see cref="ApiVersion"/>）。
/// </summary>
public interface IMobileFixRegistry
{
    /// <summary>注册表 API 版本。插件 <see cref="IMobileFixPlugin.ApiVersion"/> 必须与之严格一致，否则拒绝加载。</summary>
    int ApiVersion { get; }

    /// <summary>SMAPI 日志（插件用它输出日志）。</summary>
    IMonitor Monitor { get; }

    /// <summary>当前渲染步骤（语义：每帧渲染管线按序切换，Overlays 为界面覆盖层阶段）。</summary>
    MobileRenderStep CurrentRenderedStep { get; }

    /// <summary>渲染步骤事件（每次渲染步骤切换时触发，用于在 Overlays 阶段绘制覆盖层）。</summary>
    event Action<MobileRenderStep> OnRenderedStep;

    /// <summary>按唯一 ID 获取已加载的 mod 实例（未加载返回 null）。</summary>
    IMod? GetMod(string uniqueId);

    /// <summary>目标 mod 程序集加载完成后回调（对应 AppDomain.AssemblyLoad，支持多插件并发订阅）。</summary>
    /// <param name="dllFileName">目标 DLL 文件名（如 "SpaceCore.dll"）。</param>
    /// <param name="callback">回调（参数为已加载的程序集）。</param>
    void RegisterOnModLoaded(string dllFileName, Action<Assembly> callback);

    /// <summary>目标 mod 程序集 IL 重写阶段回调（mod 加载管线内，可用 Mono.Cecil 修改 IL，支持多插件并发订阅）。</summary>
    /// <param name="assemblyName">目标程序集名（去 .dll）。</param>
    /// <param name="callback">回调（参数为可写的 AssemblyDefinition）。</param>
    void RegisterRewriteModAssemblyDef(string assemblyName, Action<AssemblyDefinition> callback);

    /// <summary>目标 mod 入口类实例化后回调（支持多插件并发订阅）。</summary>
    /// <param name="asmFileName">目标 DLL 文件名。</param>
    /// <param name="onPostModEntry">回调（参数为 mod 实例）。</param>
    void RegisterOnPostModEntry(string asmFileName, Action<IMod> onPostModEntry);

    // ---- ApiVersion 2 新增能力 ----

    /// <summary>创建带唯一 ID 的 Harmony 实例（统一命名与运行时版本）。</summary>
    /// <param name="pluginId">插件唯一标识（如 "SDWModFixes.MenuAutoFit"）。</param>
    Harmony CreateHarmony(string pluginId);

    /// <summary>在 SMAPI 核心 Harmony 补丁全部应用完成后触发（供不依赖特定 Mod 的通用体验插件挂载）。</summary>
    /// <param name="callback">回调（参数为 SMAPI 核心 Harmony 实例，插件亦可调用 <see cref="CreateHarmony"/> 创建独立实例）。</param>
    void RegisterOnCorePatched(Action<Harmony> callback);

    /// <summary>注册游戏帧更新前钩子（线程安全；返回 true 表示跳过本帧原版 GameUpdate）。</summary>
    void RegisterOnGameUpdating(Func<GameTime, bool> callback);

    /// <summary>注销先前注册的游戏帧更新前钩子。</summary>
    void UnregisterOnGameUpdating(Func<GameTime, bool> callback);

    /// <summary>注册全局程序集 IL 重写规则（对所有非框架 Mod 程序集生效，返回 true 表示已修改）。</summary>
    /// <param name="ruleName">用于日志诊断的短规则名。</param>
    /// <param name="callback">重写回调。</param>
    void RegisterGlobalAssemblyRewriter(string ruleName, Func<AssemblyDefinition, bool> callback);

    /// <summary>Android 应用与窗口生命周期事件（切后台/恢复/窗口激活/失活）。</summary>
    event Action<AndroidLifecycleEvent> OnLifecycleChanged;

    /// <summary>获取插件 DLL 所在目录绝对路径（便于读取同目录 <c>config.json</c> 等独立配置）。</summary>
    string? GetPluginDirectory(IMobileFixPlugin plugin);
}

/// <summary>
/// mod 修复插件：放入启动器 ExternalFilesDir/ModFixes 目录，SMAPI 启动时自动发现并加载。
/// 版本约定：ApiVersion 必须与注册表一致，否则插件被跳过并记录警告。
/// </summary>
public interface IMobileFixPlugin
{
    /// <summary>插件要求的注册表 API 版本（须与 <see cref="IMobileFixRegistry.ApiVersion"/> 严格一致）。</summary>
    int ApiVersion { get; }

    /// <summary>初始化插件并注册修复回调。</summary>
    /// <param name="registry">修复注册表。</param>
    void Init(IMobileFixRegistry registry);
}
