using System;
using System.Collections.Generic;
using System.Reflection.Emit;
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
        PatchSkipInternalFilesMigration(harmony!);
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

    /// <summary>
    /// Skip Stardew Valley's legacy Context.FilesDir -> ExternalFilesDir copy-and-delete migration
    /// inside Game1.InitializeRunner(). In launcher-hosted Android builds, Context.FilesDir holds
    /// launcher/Flutter runtime data (not Stardew saves), so running that migration copies unrelated
    /// files into ExternalFilesDir and then deletes them from internal storage.
    /// The first half of InitializeRunner() (Saves/, Screenshots/, unlocked_multiplayer) stays intact.
    /// </summary>
    private static void PatchSkipInternalFilesMigration(Harmony harmony)
    {
        try
        {
            var target = AccessTools.Method(typeof(Game1), "InitializeRunner");
            if (target == null)
            {
                SCore.Instance.SMAPIMonitor.Log("Game1.InitializeRunner not found; skipping internal files migration patch.", LogLevel.Trace);
                return;
            }

            var transpiler = new HarmonyMethod(typeof(AndroidPatcher), nameof(TranspileSkipInternalFilesMigration));
            harmony.Patch(target, transpiler: transpiler);
        }
        catch (Exception ex)
        {
            SCore.Instance.SMAPIMonitor.Log($"Failed to patch Game1.InitializeRunner: {ex}", LogLevel.Warn);
        }
    }

    private static IEnumerable<CodeInstruction> TranspileSkipInternalFilesMigration(IEnumerable<CodeInstruction> instructions)
    {
        var list = new List<CodeInstruction>(instructions);
        bool patched = false;

        for (int i = 0; i < list.Count - 1; i++)
        {
            if ((list[i].opcode == OpCodes.Brfalse_S || list[i].opcode == OpCodes.Brfalse)
                && list[i + 1].opcode == OpCodes.Ldstr
                && list[i + 1].operand is string text
                && text.Contains("GetFilesDir == GetExternalFilesDir", StringComparison.Ordinal))
            {
                // Mutate in-place so existing labels and exception blocks remain intact.
                list[i].opcode = OpCodes.Pop;
                list[i].operand = null;
                patched = true;
                break;
            }
        }

        SCore.Instance.SMAPIMonitor.Log(
            patched
                ? "Patched Game1.InitializeRunner to skip Context.FilesDir -> ExternalFilesDir migration."
                : "Game1.InitializeRunner migration anchor not found (already patched or game version changed); left unmodified.",
            LogLevel.Trace);

        return list;
    }
}
