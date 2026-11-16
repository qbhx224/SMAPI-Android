#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using StardewModdingAPI.Framework;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Runtime;

/// <summary>
/// Scoped asset-existence probe cache active strictly during immutable bulk-load windows
/// (<see cref="Game1.loadForNewGame"/> and <see cref="GameLocation.DayUpdate"/>).
/// Eliminates thousands of redundant Android FUSE <c>stat()</c> calls when loading large modpacks
/// while guaranteeing zero stale state once the scope exits.
/// </summary>
internal static class AndroidAssetCheckScope
{
    private const int MaxEntries = 4096;
    private static int activeDepth;
    private static readonly ConcurrentDictionary<string, bool> Cache = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsActive => Volatile.Read(ref activeDepth) > 0;

    internal static void Init(Harmony harmony)
    {
        int hooked = 0;
        try
        {
            HarmonyMethod prefix = new(typeof(AndroidAssetCheckScope), nameof(Prefix_EnterScope));
            HarmonyMethod finalizer = new(typeof(AndroidAssetCheckScope), nameof(Finalizer_ExitScope));

            MethodInfo? loadNewGame = AccessTools.Method(typeof(Game1), nameof(Game1.loadForNewGame), [typeof(bool)]);
            if (loadNewGame is not null)
            {
                harmony.Patch(original: loadNewGame, prefix: prefix, finalizer: finalizer);
                hooked++;
            }

            MethodInfo? dayUpdate = AccessTools.Method(typeof(GameLocation), nameof(GameLocation.DayUpdate), [typeof(int)]);
            if (dayUpdate is not null)
            {
                harmony.Patch(original: dayUpdate, prefix: prefix, finalizer: finalizer);
                hooked++;
            }

            SCore.Instance?.SMAPIMonitor?.Log($"AndroidAssetCheckScope initialized ({hooked} bulk-load scope(s) hooked).");
        }
        catch (Exception ex)
        {
            SCore.Instance?.SMAPIMonitor?.Log($"AndroidAssetCheckScope initialization warning: {ex.Message}", LogLevel.Warn);
        }
    }

    internal static bool TryGet(string rootDir, string assetName, out bool exists)
    {
        if (!IsActive)
        {
            exists = false;
            return false;
        }

        return Cache.TryGetValue(MakeKey(rootDir, assetName), out exists);
    }

    internal static void Remember(string rootDir, string assetName, bool exists)
    {
        if (!IsActive)
            return;

        if (Cache.Count >= MaxEntries)
            Cache.Clear();

        Cache[MakeKey(rootDir, assetName)] = exists;
    }

    internal static void Clear()
    {
        Cache.Clear();
    }

    private static string MakeKey(string rootDir, string assetName) => string.Concat(rootDir, "|", assetName);

    private static void Prefix_EnterScope()
    {
        Interlocked.Increment(ref activeDepth);
    }

    private static void Finalizer_ExitScope()
    {
        if (Interlocked.Decrement(ref activeDepth) <= 0)
        {
            Volatile.Write(ref activeDepth, 0);
            Cache.Clear();
        }
    }
}
#endif
