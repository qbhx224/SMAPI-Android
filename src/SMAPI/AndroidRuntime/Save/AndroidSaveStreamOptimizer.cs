using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using StardewModdingAPI.Framework;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Save;

/// <summary>
/// Zero-copy, adaptive-capacity save serialization optimizer for <see cref="SaveGame"/>.
/// <list type="bullet">
///   <item>Pre-sizes World/Farmer <see cref="MemoryStream"/> instances to the 64 KB-aligned last save size, eliminating repeated LOH doublings.</item>
///   <item>Replaces <see cref="MemoryStream.ToArray"/> with direct <see cref="MemoryStream.TryGetBuffer"/> exposure, cutting peak save RAM roughly in half.</item>
///   <item>Tracks live payload lengths in a tiny locked slot table (zero <c>ConditionalWeakTable</c> ephemeron overhead) and clears slots when the save enumerator disposes.</item>
/// </list>
/// </summary>
internal static class AndroidSaveStreamOptimizer
{
    private const int WorldCapacityLimit = 16 * 1024 * 1024;  // 16 MB
    private const int FarmerCapacityLimit = 256 * 1024;       // 256 KB
    private const int AlignmentBytes = 64 * 1024;             // 64 KB

    private static int ObservedWorldCapacity;
    private static int ObservedFarmerCapacity;
    private static bool Initialized;

    private readonly struct PayloadEntry
    {
        public readonly byte[] Buffer;
        public readonly int ActualLength;

        public PayloadEntry(byte[] buffer, int actualLength)
        {
            this.Buffer = buffer;
            this.ActualLength = actualLength;
        }
    }

    private static readonly object PayloadLock = new();
    private static readonly List<PayloadEntry> ActivePayloads = new(4);

    internal static void Init(Harmony harmony)
    {
        if (Initialized)
            return;
        Initialized = true;

        IMonitor? monitor = SCore.Instance?.SMAPIMonitor;

        try
        {
            Type? stateMachineType = typeof(SaveGame)
                .GetNestedTypes(BindingFlags.NonPublic)
                .SingleOrDefault(t => t.Name.StartsWith("<getSaveEnumerator>", StringComparison.Ordinal));

            MethodInfo? moveNext = stateMachineType?.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (stateMachineType is null || moveNext is null)
            {
                monitor?.Log("AndroidSaveStreamOptimizer skipped: SaveGame.<getSaveEnumerator>.MoveNext not found.", LogLevel.Debug);
                return;
            }

            List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(moveNext).ToList();
            if (original.Count(IsMemoryStreamCapacityCtor) != 2
                || original.Count(IsMemoryStreamToArray) != 2
                || original.Count(IsStreamWrite) != 4)
            {
                monitor?.Log("AndroidSaveStreamOptimizer skipped: SaveGame IL pattern did not match expected layout.", LogLevel.Debug);
                return;
            }

            harmony.Patch(
                original: moveNext,
                transpiler: new HarmonyMethod(typeof(AndroidSaveStreamOptimizer), nameof(Transpile_MoveNext))
            );

            MethodInfo? dispose = stateMachineType.GetMethod("System.IDisposable.Dispose", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? stateMachineType.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (dispose is not null)
            {
                harmony.Patch(
                    original: dispose,
                    postfix: new HarmonyMethod(typeof(AndroidSaveStreamOptimizer), nameof(Postfix_Dispose))
                );
            }

            monitor?.Log("AndroidSaveStreamOptimizer initialized (adaptive capacity + zero-copy save snapshot).", LogLevel.Trace);
        }
        catch (Exception ex)
        {
            monitor?.Log($"AndroidSaveStreamOptimizer disabled after init error: {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool IsMemoryStreamCapacityCtor(CodeInstruction ins)
    {
        if (ins.opcode != OpCodes.Newobj || ins.operand is not ConstructorInfo ctor || ctor.DeclaringType != typeof(MemoryStream))
            return false;

        ParameterInfo[] p = ctor.GetParameters();
        return p.Length == 1 && p[0].ParameterType == typeof(int);
    }

    private static bool IsMemoryStreamToArray(CodeInstruction ins)
    {
        return ins.operand is MethodInfo m
            && m.DeclaringType == typeof(MemoryStream)
            && m.Name == nameof(MemoryStream.ToArray)
            && m.GetParameters().Length == 0;
    }

    private static bool IsStreamWrite(CodeInstruction ins)
    {
        if (ins.operand is not MethodInfo m || m.DeclaringType != typeof(Stream) || m.Name != nameof(Stream.Write))
            return false;

        ParameterInfo[] p = m.GetParameters();
        return p.Length == 3
            && p[0].ParameterType == typeof(byte[])
            && p[1].ParameterType == typeof(int)
            && p[2].ParameterType == typeof(int);
    }

    private static IEnumerable<CodeInstruction> Transpile_MoveNext(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> list = instructions.ToList();
        if (list.Count(IsMemoryStreamCapacityCtor) != 2
            || list.Count(IsMemoryStreamToArray) != 2
            || list.Count(IsStreamWrite) != 4)
            return list;

        int ctorIndex = 0;
        int toArrayIndex = 0;

        MethodInfo createWorld = AccessTools.Method(typeof(AndroidSaveStreamOptimizer), nameof(CreateWorldStream));
        MethodInfo createFarmer = AccessTools.Method(typeof(AndroidSaveStreamOptimizer), nameof(CreateFarmerStream));
        MethodInfo captureWorld = AccessTools.Method(typeof(AndroidSaveStreamOptimizer), nameof(CaptureWorld));
        MethodInfo captureFarmer = AccessTools.Method(typeof(AndroidSaveStreamOptimizer), nameof(CaptureFarmer));
        MethodInfo writeSave = AccessTools.Method(typeof(AndroidSaveStreamOptimizer), nameof(WriteSave));

        for (int i = 0; i < list.Count; i++)
        {
            CodeInstruction ins = list[i];
            if (IsMemoryStreamCapacityCtor(ins))
            {
                ins.opcode = OpCodes.Call;
                ins.operand = (++ctorIndex == 1) ? createWorld : createFarmer;
            }
            else if (IsMemoryStreamToArray(ins))
            {
                ins.opcode = OpCodes.Call;
                ins.operand = (++toArrayIndex == 1) ? captureWorld : captureFarmer;
            }
            else if (IsStreamWrite(ins))
            {
                ins.opcode = OpCodes.Call;
                ins.operand = writeSave;
            }
        }

        return list;
    }

    private static MemoryStream CreateWorldStream(int initial)
    {
        return new MemoryStream(Math.Max(initial, Volatile.Read(ref ObservedWorldCapacity)));
    }

    private static MemoryStream CreateFarmerStream(int initial)
    {
        return new MemoryStream(Math.Max(initial, Volatile.Read(ref ObservedFarmerCapacity)));
    }

    private static byte[] CaptureWorld(MemoryStream stream)
    {
        return CapturePayload(stream, ref ObservedWorldCapacity, WorldCapacityLimit, "world");
    }

    private static byte[] CaptureFarmer(MemoryStream stream)
    {
        return CapturePayload(stream, ref ObservedFarmerCapacity, FarmerCapacityLimit, "farmer");
    }

    private static byte[] CapturePayload(MemoryStream stream, ref int observedCapacity, int capacityLimit, string kind)
    {
        if (stream.GetType() == typeof(MemoryStream)
            && stream.TryGetBuffer(out ArraySegment<byte> segment)
            && segment.Array is not null
            && segment.Offset == 0)
        {
            RegisterPayload(segment.Array, segment.Count);
            UpdateObservedCapacity(ref observedCapacity, segment.Count, capacityLimit);

            SCore.Instance?.SMAPIMonitor?.Log(
                $"AndroidSaveStreamOptimizer: zero-copy {kind} payload={segment.Count / 1024} KB (buffer={segment.Array.Length / 1024} KB).",
                LogLevel.Trace
            );
            return segment.Array;
        }

        byte[] copy = stream.ToArray();
        UpdateObservedCapacity(ref observedCapacity, copy.Length, capacityLimit);
        return copy;
    }

    private static void WriteSave(Stream destination, byte[] data, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (data is not null && TryGetPayloadLength(data, out int actualLength))
        {
            if (offset == 0 && count == data.Length)
                count = actualLength;

            if (offset < 0 || count < 0 || offset > actualLength - count)
                throw new ArgumentException($"Save write exceeds serialized payload (offset={offset}, count={count}, actual={actualLength}).");
        }

        destination.Write(data!, offset, count);
    }

    private static void Postfix_Dispose()
    {
        lock (PayloadLock)
        {
            ActivePayloads.Clear();
        }
    }

    private static void RegisterPayload(byte[] buffer, int actualLength)
    {
        lock (PayloadLock)
        {
            // Keep at most 4 entries so cancelled saves can never accumulate stale references.
            for (int i = ActivePayloads.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(ActivePayloads[i].Buffer, buffer))
                    ActivePayloads.RemoveAt(i);
            }

            if (ActivePayloads.Count >= 4)
                ActivePayloads.RemoveAt(0);

            ActivePayloads.Add(new PayloadEntry(buffer, actualLength));
        }
    }

    private static bool TryGetPayloadLength(byte[] buffer, out int actualLength)
    {
        lock (PayloadLock)
        {
            for (int i = ActivePayloads.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(ActivePayloads[i].Buffer, buffer))
                {
                    actualLength = ActivePayloads[i].ActualLength;
                    return true;
                }
            }
        }

        actualLength = 0;
        return false;
    }

    private static void UpdateObservedCapacity(ref int observedCapacity, int actualLength, int limit)
    {
        int aligned = (int)Math.Min(limit, ((long)actualLength + (AlignmentBytes - 1)) / AlignmentBytes * AlignmentBytes);
        Volatile.Write(ref observedCapacity, aligned);
    }
}
