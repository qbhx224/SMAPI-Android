#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;

namespace StardewModdingAPI.AndroidRuntime.Loop;

/// <summary>
/// Frame-budgeted main-thread task dispatcher and tracked background task runner for Stardew Valley's mod hooks on Android.
/// </summary>
internal static class AndroidModHooks
{
    private readonly record struct MainThreadWorkItem(Task Task, string? Name);

    private static readonly ConcurrentQueue<MainThreadWorkItem> MainThreadQueue = new();
    private static readonly List<Task> ActiveBackgroundTasks = [];
    private static readonly Dictionary<string, int> ActiveBackgroundTaskIds = new(StringComparer.Ordinal);
    private static readonly object BackgroundLock = new();
    private static int activeBackgroundCount;
    private static volatile bool loopInitialized;

    internal static bool HasActiveBackgroundTask(string taskId)
    {
        if (string.IsNullOrEmpty(taskId))
            return false;

        lock (BackgroundLock)
            return ActiveBackgroundTaskIds.TryGetValue(taskId, out int count) && count > 0;
    }

    internal static double TaskBudgetMs { get; set; } = 8.0;

    private static IMonitor Monitor => SCore.Instance.SMAPIMonitor;

    internal static void Initialize()
    {
        loopInitialized = true;
        AndroidGameLoopHost.RegisterTick(OnGameTick);
    }

    /// <summary>Safely enqueue an action onto the Stardew Valley game main thread once the loop is active.</summary>
    public static bool TryEnqueueOnGameThread(Action callback, string? name = null)
    {
        if (!loopInitialized || callback is null)
            return false;

        EnqueueMainThreadTask(callback, name);
        return true;
    }

    internal static Task EnqueueMainThreadTask(Action callback, string? name = null)
        => EnqueueMainThreadTask(new Task(callback), name);

    internal static Task EnqueueMainThreadTask(Task task, string? name = null)
    {
        MainThreadQueue.Enqueue(new MainThreadWorkItem(task, name));
        return task;
    }

    internal static Task RunBackgroundTask(Action callback, string taskId)
        => RunBackgroundTask(new Task(callback), taskId);

    internal static Task RunBackgroundTask(Task gameTask, string taskId)
    {
        Monitor.Log($"Starting Android background hook task '{taskId}'.");

        Task runner = new(() =>
        {
            try
            {
                long start = Stopwatch.GetTimestamp();
                gameTask.RunSynchronously();
                double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Monitor.Log($"Completed Android background hook task '{taskId}' in {elapsedMs:F1}ms.");
            }
            catch (Exception ex)
            {
                Monitor.Log($"Android background hook task '{taskId}' failed:\n{ex.GetLogSummary()}", LogLevel.Error);
            }
            finally
            {
                lock (BackgroundLock)
                {
                    if (ActiveBackgroundTaskIds.TryGetValue(taskId, out int count))
                    {
                        if (count <= 1)
                            ActiveBackgroundTaskIds.Remove(taskId);
                        else
                            ActiveBackgroundTaskIds[taskId] = count - 1;
                    }
                }
            }
        });

        lock (BackgroundLock)
        {
            ActiveBackgroundTasks.Add(runner);
            ActiveBackgroundTaskIds[taskId] = ActiveBackgroundTaskIds.TryGetValue(taskId, out int existing) ? existing + 1 : 1;
            Volatile.Write(ref activeBackgroundCount, ActiveBackgroundTasks.Count);
        }

        runner.Start();
        return runner;
    }

    private static bool OnGameTick(GameTime gameTime)
    {
        bool yieldGameUpdate = false;
        double spentMs = 0;

        while (MainThreadQueue.TryDequeue(out MainThreadWorkItem item))
        {
            yieldGameUpdate = true;
            long start = Stopwatch.GetTimestamp();
            item.Task.RunSynchronously();
            spentMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;

            if (spentMs > 2000)
                Monitor.Log($"Main-thread task '{item.Name}' took {spentMs:F1}ms.", LogLevel.Warn);

            if (spentMs > TaskBudgetMs)
                break;
        }

        if (Volatile.Read(ref activeBackgroundCount) > 0)
        {
            lock (BackgroundLock)
            {
                if (ActiveBackgroundTasks.Count > 0)
                    ActiveBackgroundTasks.RemoveAll(static t => t.IsCompleted);

                Volatile.Write(ref activeBackgroundCount, ActiveBackgroundTasks.Count);
                if (ActiveBackgroundTasks.Count > 0)
                    yieldGameUpdate = true;
            }
        }

        return yieldGameUpdate;
    }
}
#endif
