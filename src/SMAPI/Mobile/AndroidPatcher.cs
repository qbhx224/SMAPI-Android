using System;
using HarmonyLib;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;
using StardewModdingAPI.Mobile.Audio;
using StardewModdingAPI.Mobile.Facade;
using StardewModdingAPI.Mobile.Vectors;
using StardewValley;
using StardewValley.Menus;

namespace StardewModdingAPI.Mobile;

[HarmonyPatch]
internal static class AndroidPatcher
{
    public static Harmony? harmony { get; private set; }
    internal static void Setup()
    {
        AndroidLogger.Log("===========================");
        AndroidLogger.Log("===========================");
        AndroidLogger.Log("On AndroidPatcher.Setup()");

        try
        {
            //setup
            Log.enabled = true;
            harmony = new Harmony(nameof(AndroidPatcher));

            VersionInfoMenu.Init();
        }
        catch (Exception ex)
        {
            Console.WriteLine("Error on AndroidPatcher.Setup()");
            AndroidLogger.Log(ex);
            throw;
        }
    }
    static void ApplyHarmonyPatchAll()
    {
        var monitor = SCore.Instance.SMAPIMonitor;
        monitor.Log("On ApplyHarmonyPatchAll()..");
        try
        {
            harmony.PatchAll();
            monitor.Log("Done harmony.PatchAll()");
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
            monitor.Log(ex.GetLogSummary(), LogLevel.Error);
            throw;
        }
    }
    static void SetupModFix()
    {
        //Register mod fix here
        var modFix = AndroidModFixManager.Init();
        //外部修复插件（管理器安装到 ExternalFilesDir/ModFixes）
        ModFixPluginLoader.LoadPlugins(modFix);
    }
    internal static void OnBeforeSCoreRun()
    {
        var saveBackupZip = new SaveBackupZip();
        saveBackupZip.Start();

        SetupModFix();
        ApplyHarmonyPatchAll();
        AndroidAudioGuard.Init(harmony!);
        AndroidLifecycleGuard.Init(harmony!);
        AndroidSaveStreamOptimizer.Init(harmony!);
        StardewModdingAPI.Mobile.Runtime.AndroidMapPropertyCache.Init(harmony!);
        StardewModdingAPI.Mobile.Runtime.AndroidLocationLookupGuard.Init(harmony!);
        StardewModdingAPI.Mobile.Runtime.AndroidAssetCheckScope.Init(harmony!);
        VectorTypeConverterFix.ApplyPatch(harmony);
        MobileFarmChooserPatcher.Patch(harmony);
        LetterViewerMenuRewriter.ApplyPatch(harmony);
        AndroidModFixManager.Instance.OnCorePatched(harmony!);
    }


    // Disable checkForAndLoadEmergencySave for Emergency Save
    [HarmonyPatch(typeof(TitleMenu), nameof(TitleMenu.checkForAndLoadEmergencySave))]
    [HarmonyPrefix]
    static bool Disable_checkForAndLoadEmergencySave(ref bool __result)
    {
        TitleMenu.PromptedEmergencySave = true;
        __result = false;
        return false;
    }

    // Use a sensible 110% default date/time box size for new saves on high-DPI Android screens
    // (existing saves overwrite dateTimeScale during XML deserialization, so player choices stay intact).
    [HarmonyPatch(typeof(Options), "setToDefaults_Mobile")]
    [HarmonyPostfix]
    static void SetDefaultMobileDateTimeScale(Options __instance)
    {
        __instance.dateTimeScale = 1.1f;
    }
}
