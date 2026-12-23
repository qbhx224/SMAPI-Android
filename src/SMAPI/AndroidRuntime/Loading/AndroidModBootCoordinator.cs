#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI.AndroidRuntime.Host;
using StardewModdingAPI.AndroidRuntime.Plugins;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;
using StardewModdingAPI.Internal.ConsoleWriting;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Loading;

/// <summary>
/// Coordinates frame-sliced mod entry execution on the Android game thread and streams startup progress
/// to either the native launcher overlay or a fallback in-game canvas log.
/// </summary>
internal static class AndroidModBootCoordinator
{
    internal enum BootPhase
    {
        Idle = 0,
        LoadingMods = 1,
        AwaitingConfirmation = 2,
        Ready = 3
    }

    private readonly record struct LogLine(ConsoleLogLevel Level, string Text);

    private const int MaxBufferedLines = 160;
    private const double EntrySliceBudgetMs = 12.0;

    private static int phaseValue = (int)BootPhase.Idle;
    private static readonly Queue<Task> PendingEntries = new();
    private static readonly object EntryQueueLock = new();
    private static readonly List<LogLine> ScreenLines = new(MaxBufferedLines);
    private static readonly object ScreenLogLock = new();

    private static int activeOverlaySessions;
    private static int plannedMods;
    private static int enteredMods;
    private static int plannedContentPacks;
    private static LocalizedContentManager? fallbackContent;
    private static SpriteFont? fallbackFont;
    private static float fallbackLineHeight;

    public static BootPhase Phase
    {
        get => (BootPhase)Volatile.Read(ref phaseValue);
        set => Volatile.Write(ref phaseValue, (int)value);
    }

    internal static void PumpEntryQueue()
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            Task? next;
            lock (EntryQueueLock)
            {
                if (!PendingEntries.TryDequeue(out next))
                    break;
            }

            try
            {
                next.RunSynchronously();
            }
            catch (Exception ex)
            {
                SCore.Instance?.SMAPIMonitor?.Log($"Mod entry dispatch failed: {ex.GetLogSummary()}", LogLevel.Trace);
            }

            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= EntrySliceBudgetMs)
                break;
        }
    }

    internal static void NotifyModsPlanned(int modCount, int contentPackCount)
    {
        Volatile.Write(ref plannedMods, Math.Max(0, modCount));
        Volatile.Write(ref enteredMods, 0);
        Volatile.Write(ref plannedContentPacks, Math.Max(0, contentPackCount));
        AndroidHostActivity.ReportStartupMetrics(1, 0, Math.Max(0, modCount), Math.Max(0, contentPackCount), string.Empty);
    }

    internal static void NotifyContentPhase()
    {
        int total = Volatile.Read(ref plannedMods);
        int packs = Volatile.Read(ref plannedContentPacks);
        AndroidHostActivity.ReportStartupMetrics(2, total, total, packs, string.Empty);
    }

    internal static void InvokeModEntryOnGameThread(IMod mod)
    {
        string modName = mod.ModManifest?.Name ?? string.Empty;
        int current = Interlocked.Increment(ref enteredMods);
        int total = Volatile.Read(ref plannedMods);
        int packs = Volatile.Read(ref plannedContentPacks);
        AndroidHostActivity.ReportStartupMetrics(1, current, total, packs, modName);

        Task entryTask = new(() =>
        {
            mod.Entry(mod.Helper);
            ModFixPluginHost.Instance.NotifyPostModEntry(mod);
        });

        lock (EntryQueueLock)
            PendingEntries.Enqueue(entryTask);

        try
        {
            entryTask.Wait();
        }
        catch
        {
            if (entryTask.Exception is not null)
                throw entryTask.Exception;
            throw;
        }
    }

    internal static void BeginStartupOverlay()
    {
        if (fallbackContent is null && !AndroidHostActivity.HasHostStartupOverlay)
        {
            fallbackContent = Game1.game1.CreateContentManager(Game1.content.ServiceProvider, Game1.content.RootDirectory);
            fallbackFont = fallbackContent.Load<SpriteFont>("Fonts\\SmallFont");
            fallbackLineHeight = fallbackFont.MeasureString("AAA").Y;
            SGameRunner.RegisterOnDraw(DrawFallbackOverlay);
        }

        StardewModdingAPI.Framework.Monitor.RegisterOnLogImpl(HandleLogLine);
        activeOverlaySessions++;
        Volatile.Write(ref plannedMods, 0);
        Volatile.Write(ref enteredMods, 0);
        Volatile.Write(ref plannedContentPacks, 0);
        ClearScreenLines();
        AndroidHostActivity.SetLoadingInputBlocked(true);
        AndroidHostActivity.ReportStartupMetrics(0, 0, 0, 0, string.Empty);
        AndroidHostActivity.ReportStartupProgress(System.AppContext.GetData("ReSDW.Startup.Loading") as string ?? "正在加载 SMAPI 模组与游戏内容...", 0, false);
    }

    internal static void EndStartupOverlay()
    {
        if (activeOverlaySessions > 0)
        {
            StardewModdingAPI.Framework.Monitor.UnregisterOnLogImpl(HandleLogLine);
            activeOverlaySessions--;
        }

        if (activeOverlaySessions > 0)
            return;

        activeOverlaySessions = 0;
        SGameRunner.UnregisterOnDraw(DrawFallbackOverlay);

        LocalizedContentManager? toDispose = fallbackContent;
        fallbackContent = null;
        fallbackFont = null;
        toDispose?.Dispose();

        ClearScreenLines();
        AndroidHostActivity.SetLoadingInputBlocked(false);
        int total = Volatile.Read(ref plannedMods);
        int packs = Volatile.Read(ref plannedContentPacks);
        AndroidHostActivity.ReportStartupMetrics(3, total, total, packs, string.Empty);
        AndroidHostActivity.ReportStartupProgress(System.AppContext.GetData("ReSDW.Startup.Ready") as string ?? "启动完成", 0, true);
    }

    private static void ClearScreenLines()
    {
        lock (ScreenLogLock)
            ScreenLines.Clear();
    }

    private static void HandleLogLine(ConsoleLogLevel level, string message)
    {
        if (fallbackContent is not null)
        {
            lock (ScreenLogLock)
            {
                string[] lines = message.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
                foreach (string line in lines)
                    ScreenLines.Add(new LogLine(level, line));

                if (ScreenLines.Count > MaxBufferedLines)
                    ScreenLines.RemoveRange(0, ScreenLines.Count - MaxBufferedLines);
            }
        }

        if (string.IsNullOrWhiteSpace(message))
            return;

        string summary = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(summary))
            return;

        if (summary.Length > 100)
            summary = summary[..100] + "…";

        int severity = level is ConsoleLogLevel.Error or ConsoleLogLevel.Alert
            ? 2
            : level == ConsoleLogLevel.Warn ? 1 : 0;

        AndroidHostActivity.ReportStartupProgress(summary, severity, false);
    }

    private static void DrawFallbackOverlay(GameTime gameTime)
    {
        if (activeOverlaySessions <= 0 || fallbackFont is not { } font)
            return;

        LogLine[] snapshot;
        lock (ScreenLogLock)
        {
            if (ScreenLines.Count == 0)
            {
                Game1.game1.GraphicsDevice.Clear(Color.Black);
                return;
            }
            snapshot = ScreenLines.ToArray();
        }

        SpriteBatch spriteBatch = Game1.spriteBatch;
        spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp);
        Game1.game1.GraphicsDevice.Clear(Color.Black);

        const float scale = 1.3f;
        float lineHeight = scale * fallbackLineHeight;
        int startY = Game1.game1.localMultiplayerWindow.Height - 30;

        for (int i = 0; i < snapshot.Length; i++)
        {
            float y = startY - (lineHeight * (i + 1));
            if (y < 0)
                break;

            LogLine entry = snapshot[snapshot.Length - i - 1];
            Color color = entry.Level switch
            {
                ConsoleLogLevel.Alert => new Color(155, 56, 255),
                ConsoleLogLevel.Warn => new Color(255, 146, 56),
                ConsoleLogLevel.Error or ConsoleLogLevel.Critical => new Color(255, 56, 70),
                _ => Color.White
            };

            spriteBatch.DrawString(font, entry.Text, new Vector2(100, y), color, 0f, Vector2.Zero, scale, SpriteEffects.None, 10f);
        }

        spriteBatch.End();
    }
}
#endif
