using System;
using System.Threading;
using HarmonyLib;
using StardewValley;
using AndroidUtils = Android.Util;

namespace StardewModdingAPI.Mobile;

public static class AndroidLogger
{
    private const string Tag = "SMAPI-Tag";

    /// <summary>Maximum non-critical logcat messages per second when ADB is enabled (0 = unlimited).</summary>
    internal static int MaxLogsPerSecond { get; set; } = 24;

    private static bool _adbEnabledCached;
    private static long _adbCheckMs = -100000;
    private static long _windowStartMs;
    private static int _windowCount;

    public static void Log(object msg)
    {
        if (msg == null)
            msg = "";

        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _adbCheckMs) > 10000)
        {
            Volatile.Write(ref _adbCheckMs, now);
            try
            {
                _adbEnabledCached = Android.Provider.Settings.Global.GetInt(
                    Android.App.Application.Context.ContentResolver,
                    Android.Provider.Settings.Global.AdbEnabled, 0
                ) == 1;
            }
            catch
            {
                _adbEnabledCached = false;
            }
        }

        if (!_adbEnabledCached)
            return;

        string text = msg.ToString() ?? "";
        int limit = MaxLogsPerSecond;
        if (limit > 0 && !IsPriorityLog(text))
        {
            long start = Volatile.Read(ref _windowStartMs);
            if (now - start >= 1000)
            {
                Volatile.Write(ref _windowStartMs, now);
                Interlocked.Exchange(ref _windowCount, 0);
            }
            if (Interlocked.Increment(ref _windowCount) > limit)
                return;
        }

        AndroidUtils.Log.Debug(Tag, text);
    }

    private static bool IsPriorityLog(string text) =>
        text.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("WARN", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("CRITICAL", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("EXCEPTION", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("FAILED", StringComparison.OrdinalIgnoreCase);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(SaveGame), "LogVerbose")]
    private static void Prefix_SaveGame_LogVerbose(string message)
    {
        Console.WriteLine("Prefix_SaveGame_LogVerbose: " + message);
    }
}
