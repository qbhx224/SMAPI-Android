#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using StardewModdingAPI.Framework;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Runtime;

/// <summary>
/// Bounded immutable token cache for <see cref="GameLocation.GetMapPropertySplitBySpaces"/>.
/// Eliminates redundant <see cref="ArgUtility.SplitBySpace"/> string/array allocations during save loads,
/// day starts, and large-map warps while preserving any mod patches on <c>TryGetMapProperty</c>.
/// </summary>
internal static class AndroidMapPropertyCache
{
    private const int MaxEntries = 2048;
    private static readonly ConcurrentDictionary<string, string[]> TokenCache = new(StringComparer.Ordinal);
    private static readonly MethodInfo? SplitBySpaceMethod = AccessTools.Method(typeof(ArgUtility), nameof(ArgUtility.SplitBySpace), [typeof(string)]);
    private static readonly MethodInfo SplitCachedMethod = AccessTools.Method(typeof(AndroidMapPropertyCache), nameof(SplitCached))!;

    internal static void Init(Harmony harmony)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(typeof(GameLocation), nameof(GameLocation.GetMapPropertySplitBySpaces), [typeof(string)]);
            if (target is null || SplitBySpaceMethod is null)
                return;

            int splitCallCount = 0;
            foreach (CodeInstruction ins in PatchProcessor.GetOriginalInstructions(target))
            {
                if (IsSplitBySpaceCall(ins))
                    splitCallCount++;
            }

            if (splitCallCount != 1)
            {
                SCore.Instance?.SMAPIMonitor?.Log(
                    $"AndroidMapPropertyCache skipped: unexpected GetMapPropertySplitBySpaces IL shape (splitCalls={splitCallCount}).",
                    LogLevel.Trace
                );
                return;
            }

            harmony.Patch(
                original: target,
                transpiler: new HarmonyMethod(typeof(AndroidMapPropertyCache), nameof(Transpile_GetMapPropertySplitBySpaces))
            );
            SCore.Instance?.SMAPIMonitor?.Log("AndroidMapPropertyCache initialized (bounded SplitBySpace token cache).");
        }
        catch (Exception ex)
        {
            SCore.Instance?.SMAPIMonitor?.Log($"AndroidMapPropertyCache initialization warning: {ex.Message}", LogLevel.Warn);
        }
    }

    internal static void Clear()
    {
        TokenCache.Clear();
    }

    private static bool IsSplitBySpaceCall(CodeInstruction ins)
    {
        return ins.operand is MethodInfo mi
            && mi.DeclaringType == typeof(ArgUtility)
            && mi.Name == nameof(ArgUtility.SplitBySpace)
            && mi.GetParameters().Length == 1
            && mi.GetParameters()[0].ParameterType == typeof(string);
    }

    private static IEnumerable<CodeInstruction> Transpile_GetMapPropertySplitBySpaces(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction ins in instructions)
        {
            if (IsSplitBySpaceCall(ins))
            {
                ins.opcode = OpCodes.Call;
                ins.operand = SplitCachedMethod;
            }
            yield return ins;
        }
    }

    private static string[] SplitCached(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return Array.Empty<string>();

        if (TokenCache.TryGetValue(value, out string[]? cached))
            return cached.Length == 0 ? Array.Empty<string>() : (string[])cached.Clone();

        string[] parsed = ArgUtility.SplitBySpace(value);
        if (TokenCache.Count >= MaxEntries)
            TokenCache.Clear();
        TokenCache[value] = parsed;
        return parsed.Length == 0 ? Array.Empty<string>() : (string[])parsed.Clone();
    }
}
#endif
