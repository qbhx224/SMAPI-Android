#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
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
        new AndroidSaveArchiveService().StartBackgroundBackup();

        ModFixPluginHost pluginHost = ModFixPluginHost.Initialize();
        ModFixPluginLoader.LoadPlugins(pluginHost);

        ApplyAllAnnotatedPatches();

        Harmony harmony = CoreHarmony!;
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

    [HarmonyPatch(typeof(Options), "setToDefaults_Mobile")]
    [HarmonyPostfix]
    private static void SetDefaultMobileDateTimeScale(Options __instance)
    {
        __instance.dateTimeScale = 1.1f;
    }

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
