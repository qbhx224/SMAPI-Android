using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;
using StardewModdingAPI.Mobile.Compat;

namespace StardewModdingAPI.Mobile;

internal class AndroidModFixManager : IMobileFixRegistry
{
    private readonly object RegistryLock = new();
    private readonly Dictionary<string, List<Action<Assembly>>> OnModLoadedRegistry = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Action<AssemblyDefinition>>> OnRewriteModRegistry = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<OnPostfixModEntryDelegate>> OnPostModEntryRegistry = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Action<Harmony>> OnCorePatchedCallbacks = [];
    private readonly Dictionary<IMobileFixPlugin, string> PluginDirectories = new();
    private readonly Dictionary<Func<GameTime, bool>, AndroidGameLoopManager.OnGameUpdatingDelegate> GameUpdatingHandlerMap = new();

    private static readonly Dictionary<Action<MobileRenderStep>, SCore.OnRenderedStepDelegate> RenderStepHandlerMap = new();

    public static AndroidModFixManager Instance { get; private set; } = null!;
    public IMonitor monitor;

    private AndroidModFixManager()
    {
        Instance = this;
        this.monitor = SCore.Instance.SMAPIMonitor;
    }

    public static AndroidModFixManager Init()
    {
        Instance = new();
        AppDomain.CurrentDomain.AssemblyLoad += CurrentDomain_AssemblyLoad;
        return Instance;
    }

    private static void CurrentDomain_AssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        Instance.OnAsmLoad(args.LoadedAssembly);
    }

    public static Action<Assembly>? OnModLoaded;

    private void OnAsmLoad(Assembly asm)
    {
        OnModLoaded?.Invoke(asm);

        string? name = asm.GetName().Name;
        if (string.IsNullOrEmpty(name))
            return;

        string dllFileName = name + ".dll";
        Action<Assembly>[]? callbacks;
        lock (this.RegistryLock)
        {
            callbacks = this.OnModLoadedRegistry.TryGetValue(dllFileName, out List<Action<Assembly>>? list)
                ? list.ToArray()
                : null;
        }

        if (callbacks is null)
            return;

        foreach (Action<Assembly> callback in callbacks)
        {
            try
            {
                callback.Invoke(asm);
            }
            catch (Exception ex)
            {
                SCore.Instance.SMAPIMonitor.Log(ex.ToString(), LogLevel.Error);
            }
        }
    }

    public void RegisterOnModLoaded(string asmDllFileName, Action<Assembly> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (this.RegistryLock)
        {
            if (!this.OnModLoadedRegistry.TryGetValue(asmDllFileName, out List<Action<Assembly>>? list))
            {
                list = [];
                this.OnModLoadedRegistry[asmDllFileName] = list;
            }
            list.Add(callback);
        }
    }

    // ---- IMobileFixRegistry（ApiVersion = 2）----
    int IMobileFixRegistry.ApiVersion => 2;

    IMonitor IMobileFixRegistry.Monitor => this.monitor;

    MobileRenderStep IMobileFixRegistry.CurrentRenderedStep => (MobileRenderStep)(int)SModHooks.CurrentRenderedStep;

    event Action<MobileRenderStep> IMobileFixRegistry.OnRenderedStep
    {
        add
        {
            SCore.OnRenderedStepDelegate handler = (step, spriteBatch, renderTarget) => value((MobileRenderStep)(int)step);
            lock (RenderStepHandlerMap)
                RenderStepHandlerMap[value] = handler;
            SCore.OnRenderedStepEvent += handler;
        }
        remove
        {
            SCore.OnRenderedStepDelegate? handler;
            lock (RenderStepHandlerMap)
                RenderStepHandlerMap.Remove(value, out handler);
            if (handler is not null)
                SCore.OnRenderedStepEvent -= handler;
        }
    }

    IMod? IMobileFixRegistry.GetMod(string uniqueId) => SCore.Instance.GetModRegistry().Get(uniqueId)?.Mod;

    void IMobileFixRegistry.RegisterRewriteModAssemblyDef(string assemblyName, Action<AssemblyDefinition> callback)
        => this.RegisterRewriteModAssemblyDef(assemblyName, callback);

    void IMobileFixRegistry.RegisterOnPostModEntry(string asmFileName, Action<IMod> onPostModEntry)
        => this.RegisterOnPostModEntry(asmFileName, new OnPostfixModEntryDelegate(onPostModEntry));

    Harmony IMobileFixRegistry.CreateHarmony(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new ArgumentException("Plugin Harmony ID cannot be null or whitespace.", nameof(pluginId));
        return new Harmony(pluginId);
    }

    void IMobileFixRegistry.RegisterOnCorePatched(Action<Harmony> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (this.RegistryLock)
            this.OnCorePatchedCallbacks.Add(callback);
    }

    void IMobileFixRegistry.RegisterOnGameUpdating(Func<GameTime, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        AndroidGameLoopManager.OnGameUpdatingDelegate wrapped = time => callback(time);
        lock (this.RegistryLock)
            this.GameUpdatingHandlerMap[callback] = wrapped;
        AndroidGameLoopManager.RegisterOnGameUpdating(wrapped);
    }

    void IMobileFixRegistry.UnregisterOnGameUpdating(Func<GameTime, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        AndroidGameLoopManager.OnGameUpdatingDelegate? wrapped;
        lock (this.RegistryLock)
            this.GameUpdatingHandlerMap.Remove(callback, out wrapped);
        if (wrapped is not null)
            AndroidGameLoopManager.UnregisterOnGameUpdating(wrapped);
    }

    void IMobileFixRegistry.RegisterGlobalAssemblyRewriter(string ruleName, Func<AssemblyDefinition, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        string safeName = string.IsNullOrWhiteSpace(ruleName) ? "PluginRule" : ruleName;
        AndroidCompatRewriterPipeline.RegisterExternalRule(safeName, callback);
    }

    event Action<AndroidLifecycleEvent> IMobileFixRegistry.OnLifecycleChanged
    {
        add => AndroidLifecycleGuard.OnLifecycleChanged += value;
        remove => AndroidLifecycleGuard.OnLifecycleChanged -= value;
    }

    string? IMobileFixRegistry.GetPluginDirectory(IMobileFixPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        lock (this.RegistryLock)
            return this.PluginDirectories.TryGetValue(plugin, out string? dir) ? dir : null;
    }

    internal void SetPluginDirectory(IMobileFixPlugin plugin, string directory)
    {
        lock (this.RegistryLock)
            this.PluginDirectories[plugin] = directory;
    }

    internal void OnCorePatched(Harmony coreHarmony)
    {
        Action<Harmony>[] callbacks;
        lock (this.RegistryLock)
            callbacks = this.OnCorePatchedCallbacks.ToArray();

        foreach (Action<Harmony> callback in callbacks)
        {
            try
            {
                callback(coreHarmony);
            }
            catch (Exception ex)
            {
                this.monitor.Log($"Mod fix plugin OnCorePatched error: {ex.GetLogSummary()}", LogLevel.Error);
            }
        }
    }

    internal void RegisterRewriteModAssemblyDef(string assemblyName, Action<AssemblyDefinition> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (this.RegistryLock)
        {
            if (!this.OnRewriteModRegistry.TryGetValue(assemblyName, out List<Action<AssemblyDefinition>>? list))
            {
                list = [];
                this.OnRewriteModRegistry[assemblyName] = list;
            }
            list.Add(callback);
        }
    }

    internal void TryRewriteMod(Framework.ModLoading.AssemblyParseResult assembly, out bool hasRewrite, out Exception? exception)
    {
        string assemblyName = assembly.Definition.Name.Name;
        hasRewrite = false;
        exception = null;

        Action<AssemblyDefinition>[]? callbacks;
        lock (this.RegistryLock)
        {
            callbacks = this.OnRewriteModRegistry.TryGetValue(assemblyName, out List<Action<AssemblyDefinition>>? list)
                ? list.ToArray()
                : null;
        }

        if (callbacks is null || callbacks.Length == 0)
            return;

        IMonitor mon = SCore.Instance.SMAPIMonitor;
        mon.Log($"Try ModFixManager rewrite mod: {assembly.Definition.Name} ({callbacks.Length} handler(s))");
        foreach (Action<AssemblyDefinition> callback in callbacks)
        {
            try
            {
                callback.Invoke(assembly.Definition);
                hasRewrite = true;
            }
            catch (Exception ex)
            {
                mon.Log(ex.ToString(), LogLevel.Error);
                exception = ex;
            }
        }

        if (hasRewrite && exception is null)
            mon.Log("Done rewrite mod: " + assembly.Definition.Name);
    }

    internal delegate void OnPostfixModEntryDelegate(IMod mod);

    internal void RegisterOnPostModEntry(string asmFileName, OnPostfixModEntryDelegate onPostModEntry)
    {
        ArgumentNullException.ThrowIfNull(onPostModEntry);
        lock (this.RegistryLock)
        {
            if (!this.OnPostModEntryRegistry.TryGetValue(asmFileName, out List<OnPostfixModEntryDelegate>? list))
            {
                list = [];
                this.OnPostModEntryRegistry[asmFileName] = list;
            }
            list.Add(onPostModEntry);
        }
    }

    internal void OnPostfixModEntry(IMod mod)
    {
        string? name = mod.GetType().Assembly.GetName().Name;
        if (string.IsNullOrEmpty(name))
            return;

        string asmFileName = name + ".dll";
        OnPostfixModEntryDelegate[]? callbacks;
        lock (this.RegistryLock)
        {
            callbacks = this.OnPostModEntryRegistry.TryGetValue(asmFileName, out List<OnPostfixModEntryDelegate>? list)
                ? list.ToArray()
                : null;
        }

        if (callbacks is null)
            return;

        foreach (OnPostfixModEntryDelegate callback in callbacks)
        {
            try
            {
                callback(mod);
            }
            catch (Exception ex)
            {
                SCore.Instance.SMAPIMonitor.Log(ex.GetLogSummary(), LogLevel.Error);
            }
        }
    }
}
