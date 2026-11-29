using System;
using System.Reflection;
using Android.App;
using HarmonyLib;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;
using StardewValley;

namespace StardewModdingAPI.Mobile;

internal static class SMAPIActivityTool
{
    private static Activity? _activity;
    private static bool _hostHooksResolved;
    private static MethodInfo? _reportStartupProgressMethod;
    private static MethodInfo? _setLoadingInputBlockedMethod;

    public static Activity? MainActivity
    {
        get
        {
            if (_activity == null)
            {
                var activityField = AccessTools.Field(typeof(MainActivity), "instance");
                _activity = activityField?.GetValue(null) as Activity;
            }
            return _activity;
        }
    }

    private static void EnsureHostHooksResolved(Activity? activity)
    {
        if (_hostHooksResolved || activity == null)
            return;
        _hostHooksResolved = true;
        try
        {
            var type = activity.GetType();
            _reportStartupProgressMethod = type.GetMethod(
                "ReportStartupProgress",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(string), typeof(int), typeof(bool) },
                null);
            _setLoadingInputBlockedMethod = type.GetMethod(
                "SetLoadingInputBlocked",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(bool) },
                null);
        }
        catch { }
    }

    /// <summary>Optional host launcher contract: notifies native startup overlay of live loading status.</summary>
    public static void ReportStartupProgress(string message, int severity, bool ready)
    {
        try
        {
            var act = MainActivity;
            EnsureHostHooksResolved(act);
            _reportStartupProgressMethod?.Invoke(act, new object[] { message, severity, ready });
        }
        catch { }
    }

    /// <summary>Optional host launcher contract: blocks/unblocks touch input during SMAPI startup loading.</summary>
    public static void SetLoadingInputBlocked(bool blocked)
    {
        try
        {
            var act = MainActivity;
            EnsureHostHooksResolved(act);
            _setLoadingInputBlockedMethod?.Invoke(act, new object[] { blocked });
        }
        catch { }
    }

    public static void ExitGame()
    {
        IMonitor? monitor = SCore.Instance?.SMAPIMonitor;
        monitor?.Log("Try Exit Game At SMAPIActivityTool");
        try
        {
            MainActivity?.Finish();
            monitor?.Log("Done Exit Game.");
        }
        catch (Exception ex)
        {
            monitor?.Log(ex.GetLogSummary());
            Console.WriteLine(ex);
            throw;
        }
    }
}
