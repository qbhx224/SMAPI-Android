#if SMAPI_FOR_ANDROID
using System;
using System.Diagnostics;
using System.Threading;
using StardewModdingAPI.Framework;

namespace StardewModdingAPI.Mobile.Runtime;

/// <summary>
/// Lightweight, zero-allocation-per-frame runtime frame telemetry for Android gameplay diagnostics.
/// Samples frame cadence, update/draw durations, frame gaps, and GC pressure directly from
/// <see cref="SGameRunner"/> without installing extra Harmony trampolines or reading /proc/self/smaps.
/// </summary>
internal static class AndroidFrameTelemetry
{
    private const double ReportIntervalSeconds = 15.0;
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

    private static bool wasWorldReady;
    private static long windowStartTicks;
    private static long lastDrawEndTicks;

    private static int updateCount;
    private static double updateTotalMs;
    private static double updateMaxMs;

    private static int drawCount;
    private static double drawTotalMs;
    private static double drawMaxMs;
    private static double drawGapMaxMs;
    private static int gapsOver33Ms;
    private static int gapsOver50Ms;

    private static int gc0Start;
    private static int gc1Start;
    private static int gc2Start;

    private static bool renderOnUiThread;

    internal static void RecordStartupRuntime(bool isRenderOnUiThread)
    {
        renderOnUiThread = isRenderOnUiThread;
    }

    internal static long BeginTiming() => Stopwatch.GetTimestamp();

    internal static void EndUpdate(long startTicks)
    {
        bool isWorld = Context.IsWorldReady;
        if (!isWorld)
        {
            if (wasWorldReady)
                ResetWindow(Stopwatch.GetTimestamp(), false);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (!wasWorldReady)
            ResetWindow(now, true);

        double ms = (now - startTicks) * TicksToMs;
        updateCount++;
        updateTotalMs += ms;
        if (ms > updateMaxMs)
            updateMaxMs = ms;
    }

    internal static void EndDraw(long startTicks)
    {
        if (!wasWorldReady)
            return;

        long now = Stopwatch.GetTimestamp();
        double drawMs = (now - startTicks) * TicksToMs;
        drawCount++;
        drawTotalMs += drawMs;
        if (drawMs > drawMaxMs)
            drawMaxMs = drawMs;

        if (lastDrawEndTicks != 0)
        {
            double gapMs = (now - lastDrawEndTicks) * TicksToMs;
            if (gapMs > drawGapMaxMs)
                drawGapMaxMs = gapMs;
            if (gapMs > 33.3)
                gapsOver33Ms++;
            if (gapMs > 50.0)
                gapsOver50Ms++;
        }
        lastDrawEndTicks = now;

        double elapsedSec = (now - windowStartTicks) / (double)Stopwatch.Frequency;
        if (elapsedSec >= ReportIntervalSeconds)
        {
            EmitReport(elapsedSec, now);
            ResetWindow(now, true);
        }
    }

    private static void ResetWindow(long nowTicks, bool worldReady)
    {
        wasWorldReady = worldReady;
        windowStartTicks = nowTicks;
        lastDrawEndTicks = 0;

        updateCount = 0;
        updateTotalMs = 0;
        updateMaxMs = 0;

        drawCount = 0;
        drawTotalMs = 0;
        drawMaxMs = 0;
        drawGapMaxMs = 0;
        gapsOver33Ms = 0;
        gapsOver50Ms = 0;

        gc0Start = GC.CollectionCount(0);
        gc1Start = GC.CollectionCount(1);
        gc2Start = GC.CollectionCount(2);
    }

    private static void EmitReport(double elapsedSec, long nowTicks)
    {
        double fps = drawCount / Math.Max(0.001, elapsedSec);
        double updAvg = updateCount > 0 ? updateTotalMs / updateCount : 0;
        double drwAvg = drawCount > 0 ? drawTotalMs / drawCount : 0;
        int dGc0 = GC.CollectionCount(0) - gc0Start;
        int dGc1 = GC.CollectionCount(1) - gc1Start;
        int dGc2 = GC.CollectionCount(2) - gc2Start;
        int tid = Thread.CurrentThread.ManagedThreadId;
        string gcParams = Environment.GetEnvironmentVariable("MONO_GC_PARAMS") ?? "<default>";

        SCore.Instance?.SMAPIMonitor?.Log(
            $"[FrameTelemetry] world {elapsedSec:F1}s: fps={fps:F1}, upd={updAvg:F2}/{updateMaxMs:F1}ms, " +
            $"draw={drwAvg:F2}/{drawMaxMs:F1}ms, gapMax={drawGapMaxMs:F1}ms, >33ms={gapsOver33Ms}, >50ms={gapsOver50Ms}, " +
            $"gc={dGc0}/{dGc1}/{dGc2}, tid={tid}, mainTid={AndroidMainThread.MainThreadID}, renderOnUI={renderOnUiThread}, gcParams={gcParams}",
            LogLevel.Trace
        );
    }
}
#endif
