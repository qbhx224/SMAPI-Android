#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using StardewModdingAPI.AndroidRuntime.Compat.Rewriters;
using StardewModdingAPI.AndroidRuntime.Compat.Shims;
using StardewModdingAPI.AndroidRuntime.Host;
using StardewModdingAPI.AndroidRuntime.Plugins;
using StardewModdingAPI.AndroidRuntime.Runtime;
using StardewModdingAPI.AndroidRuntime.Save;
using StardewModdingAPI.AndroidRuntime.UI;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;
using StardewModdingAPI.AndroidRuntime.Audio;
using StardewValley;
using StardewValley.Menus;

namespace StardewModdingAPI.AndroidRuntime.Bootstrap;

/// <summary>Orchestrates Android runtime initialization, core Harmony patches, and plugin startup hooks.</summary>
[HarmonyPatch]
internal static class AndroidRuntimeBootstrap
{
    internal static Harmony? CoreHarmony { get; private set; }

    internal static void InitializeEarly()
    {
        AndroidLogSink.Write("AndroidRuntimeBootstrap.InitializeEarly()");
        try
        {
            CoreHarmony = new Harmony("SMAPI.AndroidRuntime.Core");
            AndroidTitleScreenOverlay.Initialize();
        }
        catch (Exception ex)
        {
            AndroidLogSink.Write(ex);
            throw;
        }
    }

    internal static void BeforeCoreRun()
    {
        ModFixPluginHost pluginHost = ModFixPluginHost.Initialize();
        ModFixPluginLoader.LoadPlugins(pluginHost);

        // Start background daily backup after plugins initialize so SmartSaveBackup can recover
        // interrupted morning holds before saves are archived.
        new AndroidSaveArchiveService().StartBackgroundBackup();

        ApplyAllAnnotatedPatches();

        Harmony harmony = CoreHarmony!;
        PatchHarmonyOriginalMethodFallback(harmony);
        PatchHarmonyArgumentIndexFallback(harmony);
        PatchSkipInternalFilesMigration(harmony);
        AndroidAudioGuard.Init(harmony);
        AndroidLifecycleGuard.Init(harmony);
        AndroidSaveStreamOptimizer.Init(harmony);
        AndroidMapPropertyCache.Init(harmony);
        AndroidLocationLookupGuard.Init(harmony);
        AndroidAssetCheckScope.Init(harmony);
        VectorTypeConverterCompat.Register();
        AndroidFarmChooserLayout.ApplyPatches(harmony);
        LetterViewerMenuCompat.ApplyRuntimePatches(harmony);
        AndroidMenuCompat.ApplyGameMenuSafetyPatches(harmony);
        pluginHost.NotifyCorePatched(harmony);
    }

    private static void ApplyAllAnnotatedPatches()
    {
        IMonitor monitor = SCore.Instance.SMAPIMonitor;
        try
        {
            CoreHarmony!.PatchAll();
            monitor.Log("Applied AndroidRuntime core Harmony patches.");
        }
        catch (Exception ex)
        {
            monitor.Log(ex.GetLogSummary(), LogLevel.Error);
            throw;
        }
    }

    [HarmonyPatch(typeof(TitleMenu), nameof(TitleMenu.checkForAndLoadEmergencySave))]
    [HarmonyPrefix]
    private static bool DisableEmergencySavePrompt(ref bool __result)
    {
        TitleMenu.PromptedEmergencySave = true;
        __result = false;
        return false;
    }

    [HarmonyPatch(typeof(SaveGame), nameof(SaveGame.checkForAndLoadEmergencySave))]
    [HarmonyPrefix]
    private static bool DisableSaveGameEmergencyLoad(ref bool __result)
    {
        __result = false;
        return false;
    }

    [HarmonyPatch(typeof(SaveGame), nameof(SaveGame.Save), [typeof(bool), typeof(bool)])]
    [HarmonyPrefix]
    private static void RecoverStaleSaveInProgress(bool wholeBackup, bool emergencyBackup)
    {
        if (wholeBackup || emergencyBackup || !SaveGame.saveInProgress)
            return;

        // If an earlier OnPause emergencyBackup() left SaveGame.saveInProgress stuck true while no
        // background 'Save' task is actually running, SaveGame.Save() would yield break immediately
        // and leave SaveGameMenu spinning forever at 60 FPS waiting for loader.Current >= 100.
        if (!Loop.AndroidModHooks.HasActiveBackgroundTask("Save"))
        {
            SaveGame.saveInProgress = false;
            SaveGame.IsProcessing = false;
            SCore.Instance?.SMAPIMonitor.Log(
                "Reset stale SaveGame.saveInProgress flag before end-of-day save (no active background Save task).",
                LogLevel.Warn
            );
        }
    }

    [HarmonyPatch(typeof(LocalizedContentManager), nameof(LocalizedContentManager.CurrentLanguageCode), MethodType.Setter)]
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> TranspileLanguageChange(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo invoke = AccessTools.Method(typeof(LocalizedContentManager.LanguageChangedHandler), nameof(LocalizedContentManager.LanguageChangedHandler.Invoke));
        MethodInfo replacement = AccessTools.Method(typeof(AndroidRuntimeBootstrap), nameof(InvokeLanguageChangeHandlers));
        bool patched = false;

        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.Calls(invoke))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
                patched = true;
            }

            yield return instruction;
        }

        if (!patched)
            SCore.Instance?.SMAPIMonitor.Log("Could not find the OnLanguageChange invocation in LocalizedContentManager.CurrentLanguageCode.", LogLevel.Warn);
    }

    private static void InvokeLanguageChangeHandlers(LocalizedContentManager.LanguageChangedHandler handlers, LocalizedContentManager.LanguageCode code)
    {
        foreach (LocalizedContentManager.LanguageChangedHandler handler in handlers.GetInvocationList())
        {
            try
            {
                handler(code);
            }
            catch (Exception ex)
            {
                MethodInfo method = handler.Method;
                SCore.Instance?.SMAPIMonitor.Log($"OnLanguageChange subscriber '{method.DeclaringType?.FullName}.{method.Name}' in '{method.Module.Assembly.GetName().Name}' failed: {ex.GetLogSummary()}", LogLevel.Error);
            }
        }
    }

    [HarmonyPatch(typeof(Options), "setToDefaults_Mobile")]
    [HarmonyPostfix]
    private static void SetDefaultMobileDateTimeScale(Options __instance)
    {
        __instance.dateTimeScale = 1.1f;
    }

    [HarmonyPatch(typeof(Game1), "takeMapScreenshot", [typeof(GameLocation), typeof(float), typeof(string), typeof(Action)])]
    [HarmonyPrefix]
    private static void EnsureMapScreenshotDirectory(string screenshot_name)
    {
        if (string.IsNullOrWhiteSpace(screenshot_name))
            return;

        string? baseDir = Game1.screenshotsPath;
        if (string.IsNullOrWhiteSpace(baseDir))
            return;

        try
        {
            string fullPath = Path.Combine(baseDir, screenshot_name + ".png");
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            SCore.Instance?.SMAPIMonitor.Log($"Failed to create screenshot directory for '{screenshot_name}': {ex.Message}", LogLevel.Trace);
        }
    }

    private static void PatchHarmonyOriginalMethodFallback(Harmony harmony)
    {
        try
        {
            Type? patchToolsType = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchTools");
            MethodInfo? target = patchToolsType?.GetMethod("GetOriginalMethod", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (target is null)
            {
                SCore.Instance.SMAPIMonitor.Log("HarmonyLib.PatchTools.GetOriginalMethod not found; skipping attribute patch signature fallback.", LogLevel.Trace);
                return;
            }

            harmony.Patch(target, postfix: new HarmonyMethod(typeof(AndroidRuntimeBootstrap), nameof(PostfixHarmonyGetOriginalMethod)));
        }
        catch (Exception ex)
        {
            SCore.Instance.SMAPIMonitor.Log($"Failed to patch HarmonyLib.PatchTools.GetOriginalMethod: {ex}", LogLevel.Warn);
        }
    }

    private static void PostfixHarmonyGetOriginalMethod(HarmonyMethod? attr, ref MethodBase? __result)
    {
        if (__result is not null || attr?.declaringType is null)
            return;

        try
        {
            MethodType methodType = attr.methodType ?? MethodType.Normal;
            switch (methodType)
            {
                case MethodType.Normal:
                    if (!string.IsNullOrEmpty(attr.methodName))
                        __result = AndroidReflectionBridge.ResolveCompatibleMethod(attr.declaringType, attr.methodName, attr.argumentTypes, declaredOnly: true);
                    break;

                case MethodType.Constructor:
                    if (attr.argumentTypes is not null)
                        __result = AndroidReflectionBridge.GetConstructorByTypes(attr.declaringType, attr.argumentTypes);
                    break;

                case MethodType.Enumerator:
                    if (!string.IsNullOrEmpty(attr.methodName))
                    {
                        MethodInfo? method = AndroidReflectionBridge.ResolveCompatibleMethod(attr.declaringType, attr.methodName, attr.argumentTypes, declaredOnly: true);
                        if (method is not null)
                            __result = AccessTools.EnumeratorMoveNext(method);
                    }
                    break;

                case MethodType.Async:
                    if (!string.IsNullOrEmpty(attr.methodName))
                    {
                        MethodInfo? method = AndroidReflectionBridge.ResolveCompatibleMethod(attr.declaringType, attr.methodName, attr.argumentTypes, declaredOnly: true);
                        if (method is not null)
                            __result = AccessTools.AsyncMoveNext(method);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            SCore.Instance?.SMAPIMonitor.Log($"Harmony attribute signature fallback failed for {attr.declaringType.FullName}.{attr.methodName}: {ex.Message}", LogLevel.Trace);
        }
    }

    private static void PatchHarmonyArgumentIndexFallback(Harmony harmony)
    {
        try
        {
            Type? extType = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchArgumentExtensions");
            MethodInfo? target = extType?.GetMethod("GetArgumentIndex", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (target is null)
            {
                SCore.Instance.SMAPIMonitor.Log("HarmonyLib.PatchArgumentExtensions.GetArgumentIndex not found; skipping parameter name fallback.", LogLevel.Trace);
                return;
            }

            harmony.Patch(target, postfix: new HarmonyMethod(typeof(AndroidRuntimeBootstrap), nameof(PostfixHarmonyGetArgumentIndex)));
        }
        catch (Exception ex)
        {
            SCore.Instance.SMAPIMonitor.Log($"Failed to patch HarmonyLib.PatchArgumentExtensions.GetArgumentIndex: {ex}", LogLevel.Warn);
        }
    }

    private static void PostfixHarmonyGetArgumentIndex(string[]? originalParameterNames, ParameterInfo? patchParam, ref int __result)
    {
        if (__result >= 0 || originalParameterNames is null || patchParam is null)
            return;

        string? patchName = patchParam.Name;
        if (string.IsNullOrEmpty(patchName) || patchName.StartsWith("__", StringComparison.Ordinal))
            return;

        Type paramType = patchParam.ParameterType.IsByRef
            ? patchParam.ParameterType.GetElementType()!
            : patchParam.ParameterType;
        if (string.Equals(patchName, "button", StringComparison.Ordinal)
            && paramType == typeof(Microsoft.Xna.Framework.Input.Buttons))
        {
            int idx = Array.IndexOf(originalParameterNames, "b");
            if (idx >= 0)
            {
                __result = idx;
                return;
            }
        }

        string normalizedPatch = NormalizeParamName(patchName);
        int matchedIndex = -1;
        for (int i = 0; i < originalParameterNames.Length; i++)
        {
            string? orig = originalParameterNames[i];
            if (string.IsNullOrEmpty(orig))
                continue;

            if (string.Equals(NormalizeParamName(orig), normalizedPatch, StringComparison.OrdinalIgnoreCase))
            {
                if (matchedIndex >= 0)
                    return;
                matchedIndex = i;
            }
        }

        if (matchedIndex >= 0)
            __result = matchedIndex;
    }

    private static string NormalizeParamName(string name)
        => name.IndexOf('_') >= 0 ? name.Replace("_", string.Empty) : name;

    private static void PatchSkipInternalFilesMigration(Harmony harmony)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(typeof(Game1), "InitializeRunner");
            if (target is null)
            {
                SCore.Instance.SMAPIMonitor.Log("Game1.InitializeRunner not found; skipping internal files migration patch.", LogLevel.Trace);
                return;
            }

            harmony.Patch(target, transpiler: new HarmonyMethod(typeof(AndroidRuntimeBootstrap), nameof(TranspileSkipInternalFilesMigration)));
        }
        catch (Exception ex)
        {
            SCore.Instance.SMAPIMonitor.Log($"Failed to patch Game1.InitializeRunner: {ex}", LogLevel.Warn);
        }
    }

    private static IEnumerable<CodeInstruction> TranspileSkipInternalFilesMigration(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> list = new(instructions);
        bool patched = false;

        for (int i = 0; i < list.Count - 1; i++)
        {
            if ((list[i].opcode == OpCodes.Brfalse_S || list[i].opcode == OpCodes.Brfalse)
                && list[i + 1].opcode == OpCodes.Ldstr
                && list[i + 1].operand is string text
                && text.Contains("GetFilesDir == GetExternalFilesDir", StringComparison.Ordinal))
            {
                list[i].opcode = OpCodes.Pop;
                list[i].operand = null;
                patched = true;
                break;
            }
        }

        SCore.Instance.SMAPIMonitor.Log(
            patched
                ? "Patched Game1.InitializeRunner to skip Context.FilesDir -> ExternalFilesDir migration."
                : "Game1.InitializeRunner migration anchor not found; left unmodified.",
            LogLevel.Trace
        );
        return list;
    }
}
#endif
