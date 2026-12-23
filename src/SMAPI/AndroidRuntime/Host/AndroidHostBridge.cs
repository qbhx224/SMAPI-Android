#if SMAPI_FOR_ANDROID
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content.PM;
using Android.OS;
using HarmonyLib;
using StardewModdingAPI.AndroidRuntime.Loop;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;
using StardewValley;
using AndroidLog = Android.Util.Log;

namespace StardewModdingAPI.AndroidRuntime.Host;

/// <summary>Throttled Android logcat sink active only when ADB debugging is enabled.</summary>
internal static class AndroidLogSink
{
    private const string LogTag = "SMAPI-Android";
    private const long AdbPollIntervalMs = 10_000;

    internal static int MaxLogsPerSecond { get; set; } = 24;

    private static bool adbEnabled;
    private static long lastAdbPollMs = -AdbPollIntervalMs;
    private static long rateWindowStartMs;
    private static int rateWindowCount;

    public static void Write(object? message)
    {
        long now = System.Environment.TickCount64;
        if (now - Volatile.Read(ref lastAdbPollMs) > AdbPollIntervalMs)
        {
            Volatile.Write(ref lastAdbPollMs, now);
            adbEnabled = QueryAdbEnabled();
        }

        if (!adbEnabled)
            return;

        string text = message?.ToString() ?? string.Empty;
        int limit = MaxLogsPerSecond;
        if (limit > 0 && !IsPriorityMessage(text))
        {
            long windowStart = Volatile.Read(ref rateWindowStartMs);
            if (now - windowStart >= 1000)
            {
                Volatile.Write(ref rateWindowStartMs, now);
                Interlocked.Exchange(ref rateWindowCount, 0);
            }

            if (Interlocked.Increment(ref rateWindowCount) > limit)
                return;
        }

        AndroidLog.Debug(LogTag, text);
    }

    private static bool QueryAdbEnabled()
    {
        try
        {
            return Android.Provider.Settings.Global.GetInt(
                Application.Context.ContentResolver,
                Android.Provider.Settings.Global.AdbEnabled,
                0
            ) == 1;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPriorityMessage(string text)
        => text.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
        || text.Contains("WARN", StringComparison.OrdinalIgnoreCase)
        || text.Contains("CRITICAL", StringComparison.OrdinalIgnoreCase)
        || text.Contains("EXCEPTION", StringComparison.OrdinalIgnoreCase)
        || text.Contains("FAILED", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Tracks MonoGame's active Android game-loop thread and marshals cross-thread actions onto it.</summary>
internal static class AndroidThreadAffinity
{
    private static Thread? gameThread;
    private static int gameThreadId = -1;

    internal static Thread? GameThread => Volatile.Read(ref gameThread);
    internal static int GameThreadId => Volatile.Read(ref gameThreadId);
    internal static bool IsOnGameThread => Thread.CurrentThread.ManagedThreadId == Volatile.Read(ref gameThreadId);
    internal static bool IsOnBackgroundThread => !IsOnGameThread;

    internal static void Initialize()
        => BindCurrentThread();

    internal static void BindGameThread()
        => BindCurrentThread();

    private static void BindCurrentThread()
    {
        Thread current = Thread.CurrentThread;
        Volatile.Write(ref gameThread, current);
        Volatile.Write(ref gameThreadId, current.ManagedThreadId);
    }

    internal static void InvokeOnGameThread(Action callback, string? taskName = null)
    {
        ArgumentNullException.ThrowIfNull(callback);

        if (IsOnGameThread)
        {
            callback();
            return;
        }

        Task task = new(callback);
        AndroidModHooks.EnqueueMainThreadTask(task, taskName);
        task.Wait();
    }
}

/// <summary>Reads version metadata for the host Android launcher package.</summary>
internal static class AndroidHostAppInfo
{
    private static readonly PackageInfo? HostPackage = ResolvePackageInfo(Application.Context.PackageName);

    public static string CurrentVersionString
    {
        get
        {
            string? raw = HostPackage?.VersionName?.Trim();
            return string.IsNullOrEmpty(raw) ? "unknown" : raw;
        }
    }

    public static ISemanticVersion? CurrentSemanticVersion
        => SemanticVersion.TryParse(CurrentVersionString, out ISemanticVersion? parsed) ? parsed : null;

    public static Version CurrentVersion => ParseNumericVersion(HostPackage?.VersionName);

    public static int CurrentBuild
    {
        get
        {
            if (HostPackage is null)
                return 0;

#pragma warning disable CA1422 // Guarded by Build.VERSION.SdkInt check
            return Build.VERSION.SdkInt >= BuildVersionCodes.P
                ? (int)HostPackage.LongVersionCode
                : HostPackage.VersionCode;
#pragma warning restore CA1422
        }
    }

    private static PackageInfo? ResolvePackageInfo(string? packageName)
    {
        if (string.IsNullOrEmpty(packageName))
            return null;

        try
        {
            PackageManager? pm = Application.Context.PackageManager;
            if (pm is null)
                return null;

            return Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu
                ? pm.GetPackageInfo(packageName, PackageManager.PackageInfoFlags.Of(PackageInfoFlagsLong.None))
                : pm.GetPackageInfo(packageName, 0);
        }
        catch
        {
            return null;
        }
    }

    private static Version ParseNumericVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new Version(0, 0);

        string core = raw.Split(['-', '+', ' '])[0].Trim();
        return Version.TryParse(core, out Version? parsed) ? parsed : new Version(0, 0);
    }
}

/// <summary>Bridges SMAPI core to the host Android <see cref="Activity"/> lifecycle and native startup overlay hooks.</summary>
internal static class AndroidHostActivity
{
    private static Activity? cachedActivity;
    private static bool hooksResolved;
    private static MethodInfo? reportStartupProgressMethod;
    private static MethodInfo? reportStartupMetricsMethod;
    private static MethodInfo? setLoadingInputBlockedMethod;

    public static Activity? Current
    {
        get
        {
            if (cachedActivity is null)
            {
                FieldInfo? instanceField = AccessTools.Field(typeof(MainActivity), "instance");
                cachedActivity = instanceField?.GetValue(null) as Activity;
            }

            return cachedActivity;
        }
    }

    public static bool HasHostStartupOverlay
    {
        get
        {
            EnsureHostHooksResolved(Current);
            return reportStartupProgressMethod is not null;
        }
    }

    public static void ReportStartupProgress(string message, int severity, bool ready)
    {
        try
        {
            Activity? activity = Current;
            EnsureHostHooksResolved(activity);
            reportStartupProgressMethod?.Invoke(activity, [message, severity, ready]);
        }
        catch
        {
            // optional host overlay hook
        }
    }

    public static void ReportStartupMetrics(int phase, int completed, int total, int contentPacks, string detail)
    {
        try
        {
            Activity? activity = Current;
            EnsureHostHooksResolved(activity);
            reportStartupMetricsMethod?.Invoke(activity, [phase, completed, total, contentPacks, detail]);
        }
        catch
        {
            // optional host overlay hook
        }
    }

    public static void SetLoadingInputBlocked(bool blocked)
    {
        try
        {
            Activity? activity = Current;
            EnsureHostHooksResolved(activity);
            setLoadingInputBlockedMethod?.Invoke(activity, [blocked]);
        }
        catch
        {
            // optional host overlay hook
        }
    }

    public static void ExitGame()
    {
        IMonitor? monitor = SCore.Instance?.SMAPIMonitor;
        monitor?.Log("Exiting Android host activity.");
        try
        {
            Current?.Finish();
        }
        catch (Exception ex)
        {
            monitor?.Log(ex.GetLogSummary(), LogLevel.Error);
            throw;
        }
    }

    private static void EnsureHostHooksResolved(Activity? activity)
    {
        if (hooksResolved || activity is null)
            return;

        hooksResolved = true;
        try
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type hostType = activity.GetType();
            reportStartupProgressMethod = hostType.GetMethod("ReportStartupProgress", Flags, null, [typeof(string), typeof(int), typeof(bool)], null);
            reportStartupMetricsMethod = hostType.GetMethod("ReportStartupMetrics", Flags, null, [typeof(int), typeof(int), typeof(int), typeof(int), typeof(string)], null);
            setLoadingInputBlockedMethod = hostType.GetMethod("SetLoadingInputBlocked", Flags, null, [typeof(bool)], null);
        }
        catch
        {
            // best-effort reflection
        }
    }
}
#endif
