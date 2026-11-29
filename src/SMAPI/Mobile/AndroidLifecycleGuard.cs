using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Android.App;
using Android.OS;
using Android.Views;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input.Touch;
using StardewModdingAPI.Framework;
using StardewValley;
using StardewValley.Mobile;

namespace StardewModdingAPI.Mobile;

/// <summary>Android app/window lifecycle transitions broadcast by <see cref="AndroidLifecycleGuard"/>.</summary>
public enum AndroidLifecycleEvent
{
    AppPause,
    AppResume,
    WindowActivated,
    WindowDeactivated
}

/// <summary>
/// Cohesive Android window-thread safety and pause/resume input recovery guard.
/// <list type="bullet">
///   <item>Marshals off-UI-thread <c>GraphicsDeviceManager.ForceSetFullScreen</c> calls onto Android's UI looper.</item>
///   <item>Resets VirtualJoypad, TapToMove, TouchPanelState, and PinchZoom cleanly on the first game tick after pause/resume.</item>
///   <item>Broadcasts <see cref="OnLifecycleChanged"/> so external fix plugins can cancel custom gesture/UI state cleanly.</item>
/// </list>
/// </summary>
internal static class AndroidLifecycleGuard
{
    private static long RequestedEpoch;
    private static long CompletedEpoch;
    private static bool ReportedFailure;
    private static bool Initialized;

    /// <summary>When enabled (default), disables MonoGame's UI-thread OrientationEventListener and polls display rotation safely on the game thread every 250ms.</summary>
    internal static bool EnableGameThreadOrientation { get; set; } = true;
    private static int OrientationDirty = 1;
    private static long LastOrientationPollMs;
    private static SurfaceOrientation LastSurfaceRotation = (SurfaceOrientation)(-1);
    private static readonly FieldInfo? ActivityOrientationListenerField = AccessTools.Field(typeof(AndroidGameActivity), "_orientationListener");
    private static MethodInfo? CachedWindowSetOrientationMethod;

    /// <summary>Raised when Android app/window pause, resume, activate, or deactivate transitions occur.</summary>
    internal static event Action<AndroidLifecycleEvent>? OnLifecycleChanged;

    // Cached reflection handles (invoked only on pause/resume transitions; zero DynamicMethod/UnsafeAccessor).
    private static readonly FieldInfo? TouchPanelStateField = AccessTools.Field(typeof(GameWindow), "TouchPanelState");
    private static readonly MethodInfo? ReleaseAllTouchesMethod = AccessTools.Method(typeof(TouchPanelState), "ReleaseAllTouches");
    private static readonly FieldInfo? TouchStateField = AccessTools.Field(typeof(TouchPanelState), "_touchState");
    private static readonly FieldInfo? GestureStateField = AccessTools.Field(typeof(TouchPanelState), "_gestureState");
    private static readonly FieldInfo? GestureListField = AccessTools.Field(typeof(TouchPanelState), "GestureList");
    private static readonly FieldInfo? PinchTouchField = AccessTools.Field(typeof(TouchPanelState), "_pinchTouch");
    private static readonly FieldInfo? PinchGestureStartedField = AccessTools.Field(typeof(TouchPanelState), "_pinchGestureStarted");
    private static readonly FieldInfo? TapDisabledField = AccessTools.Field(typeof(TouchPanelState), "_tapDisabled");
    private static readonly FieldInfo? HoldDisabledField = AccessTools.Field(typeof(TouchPanelState), "_holdDisabled");
    private static readonly FieldInfo? LastTapField = AccessTools.Field(typeof(TouchPanelState), "_lastTap");
    private static readonly FieldInfo? DragGestureStartedField = AccessTools.Field(typeof(TouchPanelState), "_dragGestureStarted");

    private static readonly FieldInfo? IsPinchingField = AccessTools.Field(typeof(PinchZoom), "_isPinching");
    private static readonly FieldInfo? StartDistanceField = AccessTools.Field(typeof(PinchZoom), "_startDistanceBetweenTouchPoints");
    private static readonly FieldInfo? JustPinchZoomedField = AccessTools.Field(typeof(PinchZoom), "justPinchZoomed");
    private static readonly FieldInfo? TapHoldActiveField = AccessTools.Field(typeof(TapToMove), "_tapHoldActive");

    internal static void Init(Harmony harmony)
    {
        if (Initialized)
            return;
        Initialized = true;

        IMonitor? monitor = SCore.Instance?.SMAPIMonitor;

        // 1. UI-thread marshaling for GraphicsDeviceManager.ForceSetFullScreen
        MethodInfo? forceFullScreen = AccessTools.Method(typeof(GraphicsDeviceManager), "ForceSetFullScreen");
        if (forceFullScreen is not null)
        {
            harmony.Patch(
                original: forceFullScreen,
                prefix: new HarmonyMethod(typeof(AndroidLifecycleGuard), nameof(Prefix_ForceSetFullScreen))
            );
        }

        // 2. Pause/Resume & Window Activated/Deactivated lifecycle hooks
        MethodInfo? lifecyclePrefix = AccessTools.Method(typeof(AndroidLifecycleGuard), nameof(Prefix_LifecycleChanged));
        PatchLifecycleTarget(harmony, AccessTools.Method(typeof(Game1), "OnAppPause"), lifecyclePrefix);
        PatchLifecycleTarget(harmony, AccessTools.Method(typeof(Game1), "OnAppResume"), lifecyclePrefix);
        PatchLifecycleTarget(harmony, AccessTools.Method(typeof(Game), "OnActivated"), lifecyclePrefix);
        PatchLifecycleTarget(harmony, AccessTools.Method(typeof(Game), "OnDeactivated"), lifecyclePrefix);

        if (EnableGameThreadOrientation)
            DisableUiOrientationListener();

        monitor?.Log($"AndroidLifecycleGuard initialized (UI-thread fullscreen marshaling + pause/resume input recovery + gameThreadOrientation={EnableGameThreadOrientation}).", LogLevel.Trace);
    }

    private static void PatchLifecycleTarget(Harmony harmony, MethodInfo? target, MethodInfo? prefix)
    {
        if (target is not null && prefix is not null)
            harmony.Patch(original: target, prefix: new HarmonyMethod(prefix));
    }

    private static bool Prefix_ForceSetFullScreen(GraphicsDeviceManager __instance, MethodBase __originalMethod)
    {
        if (Looper.MyLooper() == Looper.MainLooper)
            return true;

        Android.App.Activity? activity = SMAPIActivityTool.MainActivity;
        if (activity is null || activity.IsDestroyed || activity.IsFinishing)
            return false;

        activity.RunOnUiThread(() =>
        {
            if (activity.IsDestroyed || activity.IsFinishing)
                return;

            try
            {
                __originalMethod.Invoke(__instance, null);
            }
            catch (Exception ex)
            {
                SCore.Instance?.SMAPIMonitor?.Log($"AndroidLifecycleGuard: UI-thread ForceSetFullScreen failed: {ex}", LogLevel.Error);
            }
        });

        return false;
    }

    private static void Prefix_LifecycleChanged(MethodBase __originalMethod)
    {
        Interlocked.Increment(ref RequestedEpoch);

        AndroidLifecycleEvent? evt = __originalMethod.Name switch
        {
            "OnAppPause" => AndroidLifecycleEvent.AppPause,
            "OnAppResume" => AndroidLifecycleEvent.AppResume,
            "OnActivated" => AndroidLifecycleEvent.WindowActivated,
            "OnDeactivated" => AndroidLifecycleEvent.WindowDeactivated,
            _ => null
        };

        if (evt == AndroidLifecycleEvent.AppResume || evt == AndroidLifecycleEvent.WindowActivated)
        {
            if (EnableGameThreadOrientation)
            {
                DisableUiOrientationListener();
                Interlocked.Exchange(ref OrientationDirty, 1);
            }
        }

        if (evt.HasValue && OnLifecycleChanged is { } handlers)
        {
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<AndroidLifecycleEvent>)handler)(evt.Value);
                }
                catch (Exception ex)
                {
                    SCore.Instance?.SMAPIMonitor?.Log($"AndroidLifecycleGuard listener error ({evt.Value}): {ex}", LogLevel.Error);
                }
            }
        }
    }

    /// <summary>
    /// Called on the game thread at the start of <c>Game.DoUpdate</c>.
    /// Fast-paths with a single volatile compare when no pause/resume recovery is pending.
    /// </summary>
    internal static void ProcessPendingRecovery()
    {
        if (EnableGameThreadOrientation)
            PollOrientationOnGameThread();

        long targetEpoch = Volatile.Read(ref RequestedEpoch);
        if (targetEpoch == Volatile.Read(ref CompletedEpoch))
            return;

        try
        {
            Game1.virtualJoypad?.resetJoypad();

            TapToMove? tapToMove = Game1.currentLocation?.tapToMove;
            if (tapToMove is not null)
                TapHoldActiveField?.SetValue(tapToMove, false);

            GameWindow? window = (SGameRunner.instance as Game)?.Window;
            if (window is not null && TouchPanelStateField?.GetValue(window) is TouchPanelState touchState)
                ResetTouchPanelState(touchState);

            PinchZoom? pinchZoom = PinchZoom.Instance;
            if (pinchZoom is not null)
            {
                IsPinchingField?.SetValue(pinchZoom, false);
                StartDistanceField?.SetValue(pinchZoom, float.MaxValue);
                JustPinchZoomedField?.SetValue(pinchZoom, false);
            }

            Volatile.Write(ref CompletedEpoch, targetEpoch);
            ReportedFailure = false;
        }
        catch (Exception ex)
        {
            if (!ReportedFailure)
            {
                ReportedFailure = true;
                SCore.Instance?.SMAPIMonitor?.Log($"AndroidLifecycleGuard: input recovery will retry: {ex}", LogLevel.Error);
            }
        }
    }

    private static void ResetTouchPanelState(TouchPanelState state)
    {
        ReleaseAllTouchesMethod?.Invoke(state, null);
        (TouchStateField?.GetValue(state) as IList)?.Clear();
        (GestureStateField?.GetValue(state) as IList)?.Clear();
        (GestureListField?.GetValue(state) as Queue<GestureSample>)?.Clear();
        PinchGestureStartedField?.SetValue(state, false);
        TapDisabledField?.SetValue(state, false);
        HoldDisabledField?.SetValue(state, false);
        LastTapField?.SetValue(state, default(TouchLocation));
        DragGestureStartedField?.SetValue(state, GestureType.None);

        if (PinchTouchField?.GetValue(state) is Array pinch)
            Array.Clear(pinch, 0, pinch.Length);
    }

    private static void DisableUiOrientationListener()
    {
        try
        {
            Activity? act = SMAPIActivityTool.MainActivity;
            if (act is null || ActivityOrientationListenerField is null)
                return;
            if (ActivityOrientationListenerField.GetValue(act) is OrientationEventListener listener)
                listener.Disable();
        }
        catch { }
    }

    private static void PollOrientationOnGameThread()
    {
        long now = System.Environment.TickCount64;
        bool forced = Interlocked.Exchange(ref OrientationDirty, 0) == 1;
        if (!forced && now - Volatile.Read(ref LastOrientationPollMs) < 250)
            return;
        Volatile.Write(ref LastOrientationPollMs, now);

        Activity? act = SMAPIActivityTool.MainActivity;
        if (act is null || act.IsDestroyed || act.IsFinishing)
            return;

        if (SGameRunner.instance is not Game game || game.Window is null)
            return;

        try
        {
            Display? display = act.WindowManager?.DefaultDisplay;
            if (display is null)
                return;

            SurfaceOrientation rot = display.Rotation;
            if (!forced && rot == LastSurfaceRotation)
                return;
            LastSurfaceRotation = rot;

            DisplayOrientation dispOrientation = rot switch
            {
                SurfaceOrientation.Rotation90 => DisplayOrientation.LandscapeLeft,
                SurfaceOrientation.Rotation270 => DisplayOrientation.LandscapeRight,
                _ => DisplayOrientation.LandscapeLeft
            };

            CachedWindowSetOrientationMethod ??= game.Window.GetType().GetMethod(
                "SetOrientation",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            CachedWindowSetOrientationMethod?.Invoke(game.Window, new object[] { dispOrientation, false });
        }
        catch { }
    }
}
