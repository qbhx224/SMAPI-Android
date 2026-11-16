#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using StardewModdingAPI.Framework;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Runtime;

/// <summary>
/// Thread-safe read/write guard around <see cref="Game1"/>'s internal <c>Dictionary&lt;string, GameLocation&gt;</c>
/// location lookup cache. Uses a <see cref="ReaderWriterLockSlim"/> so concurrent reads never block one another
/// while mutations (<c>set_Item</c>, <c>Clear</c>, <c>RemoveWhere</c>) execute exclusively without corrupting
/// dictionary buckets when PC mods query locations off the game thread.
/// </summary>
internal static class AndroidLocationLookupGuard
{
    private static readonly ReaderWriterLockSlim LookupLock = new(LockRecursionPolicy.SupportsRecursion);

    private static readonly MethodInfo ReadMethod = AccessTools.Method(typeof(AndroidLocationLookupGuard), nameof(GuardedTryGetValue))!;
    private static readonly MethodInfo WriteMethod = AccessTools.Method(typeof(AndroidLocationLookupGuard), nameof(GuardedSetItem))!;
    private static readonly MethodInfo ClearMethod = AccessTools.Method(typeof(AndroidLocationLookupGuard), nameof(GuardedClear))!;
    private static readonly MethodInfo RemoveWhereMethod = AccessTools.Method(typeof(AndroidLocationLookupGuard), nameof(GuardedRemoveWhere))!;

    private static readonly HashSet<string> TargetMethodNames = new(StringComparer.Ordinal)
    {
        "getLocationFromName",
        "getLocationFromNameInLocationsList",
        "flushLocationLookup",
        "removeLocationFromLocationLookup",
        "ResetIslandLocations"
    };

    internal static void Init(Harmony harmony)
    {
        int patchedCount = 0;
        try
        {
            MethodInfo[] candidates = typeof(Game1)
                .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => TargetMethodNames.Contains(m.Name) && m.GetMethodBody() != null)
                .ToArray();

            HarmonyMethod transpiler = new(typeof(AndroidLocationLookupGuard), nameof(Transpile_LocationLookup));
            foreach (MethodInfo method in candidates)
            {
                if (!HasTargetDictionaryCall(method))
                    continue;

                harmony.Patch(original: method, transpiler: transpiler);
                patchedCount++;
            }

            SCore.Instance?.SMAPIMonitor?.Log($"AndroidLocationLookupGuard initialized (RW-lock protected {patchedCount} Game1 lookup method(s)).");
        }
        catch (Exception ex)
        {
            SCore.Instance?.SMAPIMonitor?.Log($"AndroidLocationLookupGuard initialization warning: {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool HasTargetDictionaryCall(MethodInfo method)
    {
        foreach (CodeInstruction ins in PatchProcessor.GetOriginalInstructions(method))
        {
            if (GetReplacementMethod(ins.operand as MethodInfo) is not null)
                return true;
        }
        return false;
    }

    private static MethodInfo? GetReplacementMethod(MethodInfo? target)
    {
        if (target is null)
            return null;

        if (target.DeclaringType == typeof(Dictionary<string, GameLocation>))
        {
            return target.Name switch
            {
                nameof(Dictionary<string, GameLocation>.TryGetValue) => ReadMethod,
                "set_Item" => WriteMethod,
                nameof(Dictionary<string, GameLocation>.Clear) => ClearMethod,
                _ => null
            };
        }

        if (target.Name == "RemoveWhere" && target.IsGenericMethod)
        {
            Type[] genArgs = target.GetGenericArguments();
            if (genArgs.Length == 2 && genArgs[0] == typeof(string) && genArgs[1] == typeof(GameLocation))
                return RemoveWhereMethod;
        }

        return null;
    }

    private static IEnumerable<CodeInstruction> Transpile_LocationLookup(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction ins in instructions)
        {
            MethodInfo? replacement = GetReplacementMethod(ins.operand as MethodInfo);
            if (replacement is not null)
            {
                ins.opcode = OpCodes.Call;
                ins.operand = replacement;
            }
            yield return ins;
        }
    }

    private static bool GuardedTryGetValue(Dictionary<string, GameLocation> lookup, string key, out GameLocation? value)
    {
        LookupLock.EnterReadLock();
        try
        {
            return lookup.TryGetValue(key, out value);
        }
        finally
        {
            LookupLock.ExitReadLock();
        }
    }

    private static void GuardedSetItem(Dictionary<string, GameLocation> lookup, string key, GameLocation value)
    {
        LookupLock.EnterWriteLock();
        try
        {
            lookup[key] = value;
        }
        finally
        {
            LookupLock.ExitWriteLock();
        }
    }

    private static void GuardedClear(Dictionary<string, GameLocation> lookup)
    {
        LookupLock.EnterWriteLock();
        try
        {
            lookup.Clear();
        }
        finally
        {
            LookupLock.ExitWriteLock();
        }
    }

    private static int GuardedRemoveWhere(IDictionary<string, GameLocation> lookup, Func<KeyValuePair<string, GameLocation>, bool> predicate)
    {
        LookupLock.EnterWriteLock();
        try
        {
            List<string>? toRemove = null;
            foreach (KeyValuePair<string, GameLocation> pair in lookup)
            {
                if (predicate(pair))
                    (toRemove ??= []).Add(pair.Key);
            }

            if (toRemove is null)
                return 0;

            for (int i = 0; i < toRemove.Count; i++)
                lookup.Remove(toRemove[i]);

            return toRemove.Count;
        }
        finally
        {
            LookupLock.ExitWriteLock();
        }
    }
}
#endif
