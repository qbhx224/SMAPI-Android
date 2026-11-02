using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;
using StardewModdingAPI.Framework;
using StardewModdingAPI.AndroidRuntime.Runtime;
using Monitor = System.Threading.Monitor;

namespace StardewModdingAPI.AndroidRuntime.Audio;

/// <summary>
/// Cohesive Android OpenAL voice-limit and pool-pressure guard.
/// Reclaims finished <see cref="SoundEffectInstance"/> voices before OpenAL exhausts its source pool
/// and gracefully suppresses <see cref="InstancePlayLimitException"/> with rate-limited telemetry.
/// </summary>
internal static class AndroidAudioGuard
{
    private const long WarningIntervalMs = 30_000;
    private const int ReclaimVoiceThreshold = 24;

    private static readonly FieldInfo? IsXActField = AccessTools.Field(typeof(SoundEffectInstance), "_isXAct");
    private static readonly FieldInfo? IsDynamicField = AccessTools.Field(typeof(SoundEffectInstance), "_isDynamic");
    private static readonly Func<SoundEffectInstance, bool>? GetIsDynamic = FastFieldAccessor.CreateFieldGetter<SoundEffectInstance, bool>("_isDynamic");
    private static readonly bool HasDirectXActField = IsXActField is { IsPublic: true, IsStatic: false, IsInitOnly: false } && IsXActField.FieldType == typeof(bool);

    private static FieldInfo? AvailableSourcesField;
    private static FieldInfo? PauseMutexField;
    private static object? PauseMutex;
    private static List<SoundEffectInstance>? PlayingInstances;
    private static List<SoundEffectInstance>? PooledInstances;
    private static object? PoolLocker;
    private static Action<SoundEffectInstance>? ReturnToPoolDelegate;

    // Both counts are protected by the pool locker. A cue can call Play before its own start finishes.
    private static readonly Dictionary<SoundEffectInstance, int> ActiveStarts = new();
    private static readonly Dictionary<SoundEffectInstance, int> CueStarts = new();

    private static long LastWarningTick;
    private static long ReclaimedCount;
    private static long DroppedCount;
    private static volatile bool PoolReclaimEnabled;
    private static bool Initialized;

    // Keep the direct field reference out of the guard's fallback path on other MonoGame builds.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ref bool XActFlag(SoundEffectInstance instance) => ref instance._isXAct;

    private static bool IsXAct(SoundEffectInstance instance) => HasDirectXActField ? XActFlag(instance) : IsXActField?.GetValue(instance) is true;
    private static bool IsDynamic(SoundEffectInstance instance) => GetIsDynamic?.Invoke(instance) ?? (IsDynamicField?.GetValue(instance) is true);

    internal static void Init(Harmony harmony)
    {
        if (Initialized)
            return;
        Initialized = true;

        IMonitor? monitor = SCore.Instance?.SMAPIMonitor;

        // Layer 1 (always active): guard Play() start state and suppress InstancePlayLimitException.
        MethodInfo? playMethod = AccessTools.Method(typeof(SoundEffectInstance), nameof(SoundEffectInstance.Play));
        if (playMethod is not null)
        {
            harmony.Patch(
                original: playMethod,
                prefix: new HarmonyMethod(typeof(AndroidAudioGuard), nameof(Prefix_Play)),
                finalizer: new HarmonyMethod(typeof(AndroidAudioGuard), nameof(Finalizer_Play))
            );
        }

        // Layer 2 (feature-probed): proactive voice reclamation when OpenAL pool runs dry.
        try
        {
            Type? controllerType = AccessTools.TypeByName("Microsoft.Xna.Framework.Audio.OpenALSoundController");
            Type? managerType = AccessTools.TypeByName("Microsoft.Xna.Framework.Audio.OpenALSoundEffectInstanceManager");
            Type? poolType = AccessTools.TypeByName("Microsoft.Xna.Framework.Audio.SoundEffectInstancePool");
            MethodInfo? reserveMethod = controllerType is null ? null : AccessTools.Method(controllerType, "ReserveSource");
            MethodInfo? soundsAvailableGetter = poolType is null ? null : AccessTools.PropertyGetter(poolType, "SoundsAvailable");
            MethodInfo? addMethod = poolType is null ? null : AccessTools.Method(poolType, "Add", [typeof(SoundEffectInstance)]);
            MethodInfo? cuePlayMethod = AccessTools.Method(typeof(Cue), "PlaySoundInstance", [typeof(SoundEffectInstance), typeof(int)]);

            AvailableSourcesField = controllerType is null ? null : AccessTools.Field(controllerType, "availableSourcesCollection");
            FieldInfo? pauseMutexField = managerType is null ? null : AccessTools.Field(managerType, "pauseMutex");
            if (pauseMutexField is { IsStatic: true, IsInitOnly: true })
                PauseMutex = pauseMutexField.GetValue(null);
            else if (pauseMutexField is { IsStatic: true })
                PauseMutexField = pauseMutexField;

            if (poolType is not null)
            {
                PoolLocker = AccessTools.Field(poolType, "_locker")?.GetValue(null);
                PlayingInstances = AccessTools.Field(poolType, "_playingInstances")?.GetValue(null) as List<SoundEffectInstance>;
                PooledInstances = AccessTools.Field(poolType, "_pooledInstances")?.GetValue(null) as List<SoundEffectInstance>;
            }

            if (reserveMethod is not null
                && soundsAvailableGetter is not null
                && addMethod is not null
                && AvailableSourcesField is not null
                && (PauseMutex is not null || PauseMutexField is not null)
                && PlayingInstances is not null
                && PooledInstances is not null
                && PoolLocker is not null
                && IsDynamicField is not null
                && IsXActField is not null)
            {
                harmony.Patch(
                    original: addMethod,
                    prefix: new HarmonyMethod(typeof(AndroidAudioGuard), nameof(Prefix_PoolAdd))
                );
                ReturnToPoolDelegate = (Action<SoundEffectInstance>)Delegate.CreateDelegate(typeof(Action<SoundEffectInstance>), addMethod);

                if (cuePlayMethod is not null)
                {
                    harmony.Patch(
                        original: cuePlayMethod,
                        prefix: new HarmonyMethod(typeof(AndroidAudioGuard), nameof(Prefix_CuePlaySoundInstance)),
                        finalizer: new HarmonyMethod(typeof(AndroidAudioGuard), nameof(Finalizer_CuePlaySoundInstance))
                    );
                }
                harmony.Patch(
                    original: reserveMethod,
                    prefix: new HarmonyMethod(typeof(AndroidAudioGuard), nameof(Prefix_ReserveSource))
                );
                harmony.Patch(
                    original: soundsAvailableGetter,
                    prefix: new HarmonyMethod(typeof(AndroidAudioGuard), nameof(Prefix_SoundsAvailable))
                );

                PoolReclaimEnabled = true;
                monitor?.Log("AndroidAudioGuard initialized (voice-limit protection + proactive OpenAL pool reclamation).", LogLevel.Trace);
            }
            else
            {
                monitor?.Log("AndroidAudioGuard initialized in fallback mode (voice-limit protection only; MonoGame pool internals not matched).", LogLevel.Debug);
            }
        }
        catch (Exception ex)
        {
            PoolReclaimEnabled = false;
            monitor?.Log($"AndroidAudioGuard pool reclamation disabled after probe error: {ex.Message}", LogLevel.Warn);
        }
    }

    private static bool Prefix_PoolAdd(SoundEffectInstance __0)
    {
        if (!PoolReclaimEnabled || __0 is null || PoolLocker is not { } locker ||
            PlayingInstances is not { } playing || PooledInstances is not { } pooled)
            return true;

        lock (locker)
        {
            if (ActiveStarts.ContainsKey(__0))
            {
                // StopPooledInstances holds this lock and retries until its stopped entry is removed.
                if (playing.Contains(__0) && (__0.IsDisposed || __0.State == SoundState.Stopped))
                    playing.Remove(__0);
                return false;
            }

            if (!__0.IsDisposed && __0.State != SoundState.Stopped)
                return false;

            if (!playing.Contains(__0))
                return false;

            if (pooled.Contains(__0))
            {
                playing.Remove(__0);
                return false;
            }

            return true;
        }
    }

    private static void Prefix_CuePlaySoundInstance(SoundEffectInstance __0, out bool __state)
    {
        __state = BeginPlay(__0, fromCue: true);
    }

    private static void Finalizer_CuePlaySoundInstance(SoundEffectInstance __0, bool __state)
    {
        if (__state)
            EndPlay(__0, fromCue: true);
    }

    [HarmonyPriority(Priority.First)]
    private static void Prefix_Play(SoundEffectInstance __instance, out bool __state)
    {
        __state = BeginPlay(__instance, fromCue: false);
    }

    private static bool BeginPlay(SoundEffectInstance sound, bool fromCue)
    {
        if (!PoolReclaimEnabled || sound is null || PoolLocker is not { } locker || PlayingInstances is not { } playing)
            return false;

        lock (locker)
        {
            if (!fromCue && CueStarts.ContainsKey(sound))
            {
                if (HasDirectXActField)
                    XActFlag(sound) = true;
                else
                    IsXActField?.SetValue(sound, true);
            }

            // Remove stale Stopped entries for this instance before re-playing it.
            if (!sound.IsDisposed
                && !IsDynamic(sound)
                && sound.State == SoundState.Stopped)
            {
                for (int i = playing.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(playing[i], sound))
                        playing.RemoveAt(i);
                }
            }

            ActiveStarts[sound] = ActiveStarts.GetValueOrDefault(sound) + 1;
            if (fromCue)
                CueStarts[sound] = CueStarts.GetValueOrDefault(sound) + 1;
            return true;
        }
    }

    private static void EndPlay(SoundEffectInstance sound, bool fromCue)
    {
        if (sound is null || PoolLocker is not { } locker)
            return;

        lock (locker)
        {
            if (fromCue)
                EndStart(CueStarts, sound);
            EndStart(ActiveStarts, sound);
        }
    }

    private static void EndStart(Dictionary<SoundEffectInstance, int> starts, SoundEffectInstance sound)
    {
        int depth = starts[sound];
        if (depth == 1)
            starts.Remove(sound);
        else
            starts[sound] = depth - 1;
    }

    private static Exception? Finalizer_Play(SoundEffectInstance __instance, bool __state, Exception? __exception)
    {
        if (__state)
            EndPlay(__instance, fromCue: false);

        if (__exception is not InstancePlayLimitException)
            return __exception;

        long dropped = Interlocked.Increment(ref DroppedCount);
        long now = Environment.TickCount64;
        long previous = Volatile.Read(ref LastWarningTick);
        if ((previous == 0 || now - previous >= WarningIntervalMs)
            && Interlocked.CompareExchange(ref LastWarningTick, now, previous) == previous)
        {
            long reclaimed = Volatile.Read(ref ReclaimedCount);
            SCore.Instance?.SMAPIMonitor?.Log(
                $"Audio voice limit reached: skipped sound effect to protect playback (reclaimed={reclaimed}, dropped={dropped}).",
                LogLevel.Warn
            );
        }

        return null;
    }

    private static void Prefix_ReserveSource(object __instance)
    {
        if (!PoolReclaimEnabled || AvailableSourcesField?.GetValue(__instance) is not ICollection available)
            return;

        lock (available)
        {
            if (available.Count > 0)
                return;
        }

        ReclaimFinished();
    }

    private static void Prefix_SoundsAvailable()
    {
        if (!PoolReclaimEnabled || PoolLocker is not { } locker || PlayingInstances is not { } playing)
            return;

        lock (locker)
        {
            if (playing.Count < ReclaimVoiceThreshold)
                return;
        }

        ReclaimFinished();
    }

    internal static void ReclaimFinished()
    {
        if (!PoolReclaimEnabled
            || (PauseMutex ?? PauseMutexField?.GetValue(null)) is not { } pauseMutex
            || PlayingInstances is not { } playing
            || PoolLocker is not { } locker
            || ReturnToPoolDelegate is null
            || !Monitor.TryEnter(pauseMutex, 0))
            return;

        try
        {
            lock (locker)
            {
                for (int i = playing.Count - 1; i >= 0; i--)
                {
                    SoundEffectInstance sound = playing[i];
                    if (sound is null
                        || ActiveStarts.ContainsKey(sound)
                        || sound.IsDisposed
                        || IsDynamic(sound)
                        || sound.State != SoundState.Stopped)
                        continue;

                    sound.Stop(immediate: true);

                    if (ActiveStarts.ContainsKey(sound)
                        || sound.IsDisposed
                        || sound.State != SoundState.Stopped)
                        continue;

                    if (IsXAct(sound))
                        playing.RemoveAt(i);
                    else
                        ReturnToPoolDelegate(sound);

                    Interlocked.Increment(ref ReclaimedCount);
                }
            }
        }
        finally
        {
            Monitor.Exit(pauseMutex);
        }
    }
}
