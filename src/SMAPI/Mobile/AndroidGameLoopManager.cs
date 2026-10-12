using System;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Android.App;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Mobile.Runtime;
using StardewValley;

namespace StardewModdingAPI.Mobile;

[HarmonyPatch]
internal static class AndroidGameLoopManager
{
    internal delegate bool OnGameUpdatingDelegate(GameTime gameTime);

    private static readonly CopyOnWriteCallbacks<OnGameUpdatingDelegate> Callbacks = new();
    private static readonly TimeSpan MaxAccumulatedElapsedTime = TimeSpan.FromMilliseconds(150);

    // Cached once at startup (avoids both per-frame reflection lookup and Mono .NET 9 ARM64 SGen hazards with DynamicMethod/UnsafeAccessor).
    private static readonly FieldInfo? AccumulatedElapsedTimeField = AccessTools.Field(typeof(Game), "_accumulatedElapsedTime");

    /// <summary>Register a frame-update callback (thread-safe).</summary>
    internal static void RegisterOnGameUpdating(OnGameUpdatingDelegate onGameUpdate)
    {
        Callbacks.Add(onGameUpdate);
    }

    /// <summary>Unregister a frame-update callback (thread-safe).</summary>
    internal static void UnregisterOnGameUpdating(OnGameUpdatingDelegate onGameUpdate)
    {
        Callbacks.Remove(onGameUpdate);
    }

    public static bool IsSkipOriginalGameUpdating { get; private set; } = false;

    internal static void UpdateFrame_OnGameUpdating(GameTime gameTime)
    {
        IsSkipOriginalGameUpdating = false;

        OnGameUpdatingDelegate[] snapshot = Callbacks.Current;
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i](gameTime))
                IsSkipOriginalGameUpdating = true;
        }
    }

    /// <summary>Bind <see cref="AndroidMainThread"/> to MonoGame's dedicated game thread before initialization.</summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(Game), "DoInitialize")]
    private static void Prefix_DoInitialize()
    {
        int previousThreadId = AndroidMainThread.MainThreadID;
        AndroidMainThread.BindGameThread();
        SCore.Instance?.SMAPIMonitor?.Log($"Android game thread bound: startup={previousThreadId}, game={AndroidMainThread.MainThreadID}.");
    }

    /// <summary>Ensure <see cref="Game1.IsOnMainThread"/> reflects the bound Android game thread.</summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(Game1), nameof(Game1.IsOnMainThread))]
    private static bool Prefix_IsOnMainThread(ref bool __result)
    {
        __result = AndroidMainThread.IsOnMainThread;
        return false;
    }

    // Process any pending pause/resume input state recovery at the start of the game update tick.
    [HarmonyPrefix]
    [HarmonyPatch(typeof(Game), "DoUpdate")]
    private static void Prefix_DoUpdate()
    {
        // Self-heal main thread identity if DoInitialize ran on startup/UI thread before MonoGame entered its dedicated loop thread.
        if (!AndroidMainThread.IsOnMainThread)
        {
            int previousThreadId = AndroidMainThread.MainThreadID;
            AndroidMainThread.BindGameThread();
            SCore.Instance?.SMAPIMonitor?.Log($"Android game thread rebound on DoUpdate: previous={previousThreadId}, game={AndroidMainThread.MainThreadID}.");
        }

        AndroidLifecycleGuard.ProcessPendingRecovery();
    }

    // Prevent Game.DoUpdate catch-up freeze loop when frame spikes occur with IsFixedTimeStep.
    [HarmonyPostfix]
    [HarmonyPatch(typeof(Game), "DoUpdate")]
    private static void Postfix_DoUpdate(GameTime gameTime)
    {
        // Fast path: avoid reflection + TimeSpan boxing on normal 60 FPS ticks.
        if (!gameTime.IsRunningSlowly && gameTime.ElapsedGameTime.TotalMilliseconds <= 50.0)
            return;

        if (SGameRunner.instance is not Game game || AccumulatedElapsedTimeField is null)
            return;

        if (AccumulatedElapsedTimeField.GetValue(game) is TimeSpan accumulated && accumulated > MaxAccumulatedElapsedTime)
            AccumulatedElapsedTimeField.SetValue(game, TimeSpan.Zero);

#if false
        PrintMemory();
#endif
    }

    private static readonly Stopwatch TimerLogMemory = Stopwatch.StartNew();

    private static void PrintMemory()
    {
        const int refreshTime = 1000;
        if (TimerLogMemory.Elapsed.TotalMilliseconds < refreshTime)
            return;

        TimerLogMemory.Restart();

        Android.App.Activity mainActivity = SMAPIActivityTool.MainActivity;
        ActivityManager? activityManager = mainActivity.GetSystemService(Service.ActivityService) as ActivityManager;
        if (activityManager is null)
            return;

        ActivityManager.MemoryInfo memoryInfo = new();
        activityManager.GetMemoryInfo(memoryInfo);

        StringBuilder log = new();
        log.AppendLine("====== Log Mem Info ======");
        log.AppendLine($"Total Mem: {memoryInfo.TotalMem.BytesToMB():F3} MB");
        log.AppendLine($"Available Mem: {memoryInfo.AvailMem.BytesToMB():F3} MB");
        log.AppendLine($"Is Low Mem: {memoryInfo.LowMemory}");
        SCore.Instance?.SMAPIMonitor?.Log(log.ToString(), LogLevel.Trace);
    }

    private static float BytesToMB(this long val) => val / (1024f * 1024f);
}
