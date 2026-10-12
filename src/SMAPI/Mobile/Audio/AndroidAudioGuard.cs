using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;
using StardewModdingAPI.Framework;

namespace StardewModdingAPI.Mobile.Audio;

/// <summary>
/// Cohesive Android OpenAL voice-limit and pool-pressure guard.
/// Reclaims finished <see cref="SoundEffectInstance"/> voices before OpenAL exhausts its source pool
/// and gracefully suppresses <see cref="InstancePlayLimitException"/> with rate-limited telemetry.
/// </summary>
internal static class AndroidAudioGuard
{
    private const long WarningIntervalMs = 30_000;

    private static readonly FieldInfo? IsXActField = AccessTools.Field(typeof(SoundEffectInstance), "_isXAct");
    private static readonly FieldInfo? IsDynamicField = AccessTools.Field(typeof(SoundEffectInstance), "_isDynamic");

    private static FieldInfo? AvailableSourcesField;
    private static FieldInfo? PlayingInstancesField;
    private static FieldInfo? PoolLockerField;
    private static Action<SoundEffectInstance>? ReturnToPoolDelegate;

    // Tracks instances currently mid-Play() so reclamation never recycles an active start transition.
    private static readonly Dictionary<SoundEffectInstance, int> ActiveStarts = new();

    private static long LastWarningTick;
    private static long ReclaimedCount;
    private static long DroppedCount;
    private static bool PoolReclaimEnabled;
    private static bool Initialized;

    private static bool IsXAct(SoundEffectInstance instance) => IsXActField?.GetValue(instance) is true;
    private static bool IsDynamic(SoundEffectInstance instance) => IsDynamicField?.GetValue(instance) is true;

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
            Type? poolType = AccessTools.TypeByName("Microsoft.Xna.Framework.Audio.SoundEffectInstancePool");
            MethodInfo? reserveMethod = controllerType is null ? null : AccessTools.Method(controllerType, "ReserveSource");
            MethodInfo? soundsAvailableGetter = poolType is null ? null : AccessTools.PropertyGetter(poolType, "SoundsAvailable");
            MethodInfo? addMethod = poolType is null ? null : AccessTools.Method(poolType, "Add", [typeof(SoundEffectInstance)]);

            AvailableSourcesField = controllerType is null ? null : AccessTools.Field(controllerType, "availableSourcesCollection");
            PlayingInstancesField = poolType is null ? null : AccessTools.Field(poolType, "_playingInstances");
            PoolLockerField = poolType is null ? null : AccessTools.Field(poolType, "_locker");

            if (reserveMethod is not null
                && soundsAvailableGetter is not null
                && addMethod is not null
                && AvailableSourcesField is not null
                && PlayingInstancesField is not null
                && PoolLockerField is not null)
            {
                ReturnToPoolDelegate = (Action<SoundEffectInstance>)Delegate.CreateDelegate(typeof(Action<SoundEffectInstance>), addMethod);
                PoolReclaimEnabled = true;

                harmony.Patch(
                    original: reserveMethod,
                    prefix: new HarmonyMethod(typeof(AndroidAudioGuard), nameof(Prefix_ReserveSource))
                );
                harmony.Patch(
                    original: soundsAvailableGetter,
                    prefix: new HarmonyMethod(typeof(AndroidAudioGuard), nameof(Prefix_SoundsAvailable))
                );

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

    private static void Prefix_Play(SoundEffectInstance __instance)
    {
        if (!PoolReclaimEnabled || __instance is null)
            return;

        object? locker = PoolLockerField?.GetValue(null);
        if (locker is null)
            return;

        lock (locker)
        {
            // Remove stale Stopped entries for this instance before re-playing it.
            if (!__instance.IsDisposed
                && !IsDynamic(__instance)
                && __instance.State == SoundState.Stopped
                && PlayingInstancesField?.GetValue(null) is IList playing)
            {
                for (int i = playing.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(playing[i], __instance))
                        playing.RemoveAt(i);
                }
            }

            ActiveStarts.TryGetValue(__instance, out int depth);
            ActiveStarts[__instance] = depth + 1;
        }
    }

    private static Exception? Finalizer_Play(SoundEffectInstance __instance, Exception? __exception)
    {
        if (PoolReclaimEnabled && __instance is not null)
        {
            object? locker = PoolLockerField?.GetValue(null);
            if (locker is not null)
            {
                lock (locker)
                {
                    if (ActiveStarts.TryGetValue(__instance, out int depth))
                    {
                        if (depth <= 1)
                            ActiveStarts.Remove(__instance);
                        else
                            ActiveStarts[__instance] = depth - 1;
                    }
                }
            }
        }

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
        if (PoolReclaimEnabled)
            ReclaimFinished();
    }

    internal static void ReclaimFinished()
    {
        if (!PoolReclaimEnabled
            || PlayingInstancesField?.GetValue(null) is not IList playing
            || PoolLockerField?.GetValue(null) is not object locker
            || ReturnToPoolDelegate is null)
            return;

        lock (locker)
        {
            for (int i = playing.Count - 1; i >= 0; i--)
            {
                if (playing[i] is not SoundEffectInstance sound)
                    continue;

                if (ActiveStarts.ContainsKey(sound)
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
}
