#if SMAPI_FOR_ANDROID
using System;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI.AndroidRuntime.Bootstrap;
using StardewModdingAPI.AndroidRuntime.Host;
using StardewModdingAPI.AndroidRuntime.Runtime;
using StardewModdingAPI.Framework;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Loop;

/// <summary>
/// Manages MonoGame's Android update loop: binds game-thread affinity, dispatches registered frame ticks,
/// drains lifecycle recovery, and clamps <c>_accumulatedElapsedTime</c> to prevent fixed-timestep freeze loops.
/// </summary>
[HarmonyPatch]
internal static class AndroidGameLoopHost
{
    internal delegate bool TickCallback(GameTime gameTime);

    private static readonly CopyOnWriteCallbacks<TickCallback> TickCallbacks = new();
    private static readonly TimeSpan MaxAccumulatedElapsed = TimeSpan.FromMilliseconds(150);
    private static readonly FieldInfo? AccumulatedElapsedField = AccessTools.Field(typeof(Game), "_accumulatedElapsedTime");

    public static bool SkipOriginalUpdate { get; private set; }

    internal static void RegisterTick(TickCallback callback)
        => TickCallbacks.Add(callback);

    internal static void UnregisterTick(TickCallback callback)
        => TickCallbacks.Remove(callback);

    internal static void DispatchTick(GameTime gameTime)
    {
        SkipOriginalUpdate = false;

        TickCallback[] snapshot = TickCallbacks.Current;
        for (int i = 0; i < snapshot.Length; i++)
        {
            TickCallback callback = snapshot[i];
            try
            {
                if (callback(gameTime))
                    SkipOriginalUpdate = true;
            }
            catch (Exception ex)
            {
                string source = callback.Method.DeclaringType is { } declaring
                    ? $"{declaring.FullName}.{callback.Method.Name}"
                    : callback.Method.Name;
                SCore.Instance?.SMAPIMonitor?.Log($"Unhandled exception in game update tick callback ({source}): {ex}", LogLevel.Error);
            }
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Game), "DoInitialize")]
    private static void PrefixDoInitialize()
    {
        int previous = AndroidThreadAffinity.GameThreadId;
        AndroidThreadAffinity.BindGameThread();
        SCore.Instance?.SMAPIMonitor?.Log($"Android game thread bound: startup={previous}, game={AndroidThreadAffinity.GameThreadId}.");
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Game1), nameof(Game1.IsOnMainThread))]
    private static bool PrefixIsOnMainThread(ref bool __result)
    {
        __result = AndroidThreadAffinity.IsOnGameThread;
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Game), "DoUpdate")]
    private static void PrefixDoUpdate()
    {
        if (!AndroidThreadAffinity.IsOnGameThread)
        {
            int previous = AndroidThreadAffinity.GameThreadId;
            AndroidThreadAffinity.BindGameThread();
            SCore.Instance?.SMAPIMonitor?.Log($"Android game thread rebound on DoUpdate: previous={previous}, game={AndroidThreadAffinity.GameThreadId}.");
        }

        AndroidLifecycleGuard.ProcessPendingRecovery();
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(Game), "DoUpdate")]
    private static void PostfixDoUpdate(GameTime gameTime)
    {
        if (!gameTime.IsRunningSlowly && gameTime.ElapsedGameTime.TotalMilliseconds <= 50.0)
            return;

        if (SGameRunner.instance is not Game game || AccumulatedElapsedField is null)
            return;

        if (AccumulatedElapsedField.GetValue(game) is TimeSpan accumulated && accumulated > MaxAccumulatedElapsed)
            AccumulatedElapsedField.SetValue(game, TimeSpan.Zero);
    }
}
#endif
