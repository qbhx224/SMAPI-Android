#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using StardewModdingAPI.AndroidRuntime.Bootstrap;
using StardewModdingAPI.AndroidRuntime.Compat.Rewriters;
using StardewModdingAPI.AndroidRuntime.Loop;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Framework.ModLoading;
using StardewModdingAPI.Internal;
using StardewModdingAPI.Mobile;

namespace StardewModdingAPI.AndroidRuntime.Plugins;

/// <summary>
/// Runtime host implementing <see cref="IMobileFixRegistry"/> v2 for external compatibility plugins
/// loaded from <c>ExternalFilesDir/ModFixes</c>.
/// </summary>
internal sealed class ModFixPluginHost : IMobileFixRegistry
{
    private readonly object syncLock = new();
    private readonly Dictionary<string, List<Action<Assembly>>> modLoadedHandlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Action<AssemblyDefinition>>> rewriteHandlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Action<IMod>>> postModEntryHandlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Action<Harmony>> corePatchedHandlers = [];
    private readonly Dictionary<IMobileFixPlugin, string> pluginDirectories = new();
    private readonly Dictionary<Func<GameTime, bool>, AndroidGameLoopHost.TickCallback> tickHandlerMap = new();
    private readonly Dictionary<Action<MobileRenderStep>, SCore.OnRenderedStepDelegate> renderStepHandlerMap = new();

    internal static ModFixPluginHost Instance { get; private set; } = null!;

    private readonly IMonitor monitor;

    private ModFixPluginHost(IMonitor monitor)
    {
        this.monitor = monitor;
    }

    internal static ModFixPluginHost Initialize()
    {
        Instance = new ModFixPluginHost(SCore.Instance.SMAPIMonitor);
        AppDomain.CurrentDomain.AssemblyLoad += HandleDomainAssemblyLoad;
        return Instance;
    }

    private static void HandleDomainAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
        => Instance.DispatchAssemblyLoaded(args.LoadedAssembly);

    private void DispatchAssemblyLoaded(Assembly assembly)
    {
        string? simpleName = assembly.GetName().Name;
        if (string.IsNullOrEmpty(simpleName))
            return;

        string dllName = simpleName + ".dll";
        Action<Assembly>[]? snapshot;
        lock (this.syncLock)
        {
            snapshot = this.modLoadedHandlers.TryGetValue(dllName, out List<Action<Assembly>>? list)
                ? list.ToArray()
                : null;
        }

        if (snapshot is null)
            return;

        foreach (Action<Assembly> callback in snapshot)
        {
            try
            {
                callback(assembly);
            }
            catch (Exception ex)
            {
                this.monitor.Log(ex.ToString(), LogLevel.Error);
            }
        }
    }

    // ---- IMobileFixRegistry (ApiVersion = 2) ----
    int IMobileFixRegistry.ApiVersion => 2;

    IMonitor IMobileFixRegistry.Monitor => this.monitor;

    MobileRenderStep IMobileFixRegistry.CurrentRenderedStep => (MobileRenderStep)(int)SModHooks.CurrentRenderedStep;

    event Action<MobileRenderStep> IMobileFixRegistry.OnRenderedStep
    {
        add
        {
            if (value is null)
                return;
            SCore.OnRenderedStepDelegate wrapped;
            lock (this.syncLock)
            {
                if (this.renderStepHandlerMap.ContainsKey(value))
                    return;
                wrapped = (step, _, _) => value((MobileRenderStep)(int)step);
                this.renderStepHandlerMap[value] = wrapped;
            }
            SCore.OnRenderedStepEvent += wrapped;
        }
        remove
        {
            if (value is null)
                return;
            SCore.OnRenderedStepDelegate? wrapped;
            lock (this.syncLock)
                this.renderStepHandlerMap.Remove(value, out wrapped);
            if (wrapped is not null)
                SCore.OnRenderedStepEvent -= wrapped;
        }
    }

    IMod? IMobileFixRegistry.GetMod(string uniqueId)
        => SCore.Instance.GetModRegistry().Get(uniqueId)?.Mod;

    public void RegisterOnModLoaded(string asmDllFileName, Action<Assembly> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (this.syncLock)
        {
            if (!this.modLoadedHandlers.TryGetValue(asmDllFileName, out List<Action<Assembly>>? list))
            {
                list = [];
                this.modLoadedHandlers[asmDllFileName] = list;
            }
            list.Add(callback);
        }
    }

    public void RegisterRewriteModAssemblyDef(string assemblyName, Action<AssemblyDefinition> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (this.syncLock)
        {
            if (!this.rewriteHandlers.TryGetValue(assemblyName, out List<Action<AssemblyDefinition>>? list))
            {
                list = [];
                this.rewriteHandlers[assemblyName] = list;
            }
            list.Add(callback);
        }
    }

    public void RegisterOnPostModEntry(string asmFileName, Action<IMod> onPostModEntry)
    {
        ArgumentNullException.ThrowIfNull(onPostModEntry);
        lock (this.syncLock)
        {
            if (!this.postModEntryHandlers.TryGetValue(asmFileName, out List<Action<IMod>>? list))
            {
                list = [];
                this.postModEntryHandlers[asmFileName] = list;
            }
            list.Add(onPostModEntry);
        }
    }

    Harmony IMobileFixRegistry.CreateHarmony(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new ArgumentException("Plugin Harmony ID cannot be null or whitespace.", nameof(pluginId));
        return new Harmony(pluginId);
    }

    void IMobileFixRegistry.RegisterOnCorePatched(Action<Harmony> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (this.syncLock)
            this.corePatchedHandlers.Add(callback);
    }

    void IMobileFixRegistry.RegisterOnGameUpdating(Func<GameTime, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        AndroidGameLoopHost.TickCallback wrapped;
        lock (this.syncLock)
        {
            if (this.tickHandlerMap.ContainsKey(callback))
                return;
            wrapped = time => callback(time);
            this.tickHandlerMap[callback] = wrapped;
        }
        AndroidGameLoopHost.RegisterTick(wrapped);
    }

    void IMobileFixRegistry.UnregisterOnGameUpdating(Func<GameTime, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        AndroidGameLoopHost.TickCallback? wrapped;
        lock (this.syncLock)
            this.tickHandlerMap.Remove(callback, out wrapped);
        if (wrapped is not null)
            AndroidGameLoopHost.UnregisterTick(wrapped);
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
        lock (this.syncLock)
            return this.pluginDirectories.TryGetValue(plugin, out string? dir) ? dir : null;
    }

    internal void SetPluginDirectory(IMobileFixPlugin plugin, string directory)
    {
        lock (this.syncLock)
            this.pluginDirectories[plugin] = directory;
    }

    internal void NotifyCorePatched(Harmony coreHarmony)
    {
        Action<Harmony>[] snapshot;
        lock (this.syncLock)
            snapshot = this.corePatchedHandlers.ToArray();

        foreach (Action<Harmony> callback in snapshot)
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

    internal void ApplyAssemblyRewriters(AssemblyParseResult assembly, out bool modified, out Exception? error)
    {
        string assemblyName = assembly.Definition.Name.Name;
        modified = false;
        error = null;

        Action<AssemblyDefinition>[]? snapshot;
        lock (this.syncLock)
        {
            snapshot = this.rewriteHandlers.TryGetValue(assemblyName, out List<Action<AssemblyDefinition>>? list)
                ? list.ToArray()
                : null;
        }

        if (snapshot is null || snapshot.Length == 0)
            return;

        this.monitor.Log($"Running {snapshot.Length} plugin assembly rewriter(s) for {assembly.Definition.Name}.");
        foreach (Action<AssemblyDefinition> callback in snapshot)
        {
            try
            {
                callback(assembly.Definition);
                modified = true;
            }
            catch (Exception ex)
            {
                this.monitor.Log(ex.ToString(), LogLevel.Error);
                error = ex;
            }
        }
    }

    internal void NotifyPostModEntry(IMod mod)
    {
        string? simpleName = mod.GetType().Assembly.GetName().Name;
        if (string.IsNullOrEmpty(simpleName))
            return;

        string dllName = simpleName + ".dll";
        Action<IMod>[]? snapshot;
        lock (this.syncLock)
        {
            snapshot = this.postModEntryHandlers.TryGetValue(dllName, out List<Action<IMod>>? list)
                ? list.ToArray()
                : null;
        }

        if (snapshot is null)
            return;

        foreach (Action<IMod> callback in snapshot)
        {
            try
            {
                callback(mod);
            }
            catch (Exception ex)
            {
                this.monitor.Log(ex.GetLogSummary(), LogLevel.Error);
            }
        }
    }
}
#endif
