using System;
using System.Threading;
using System.Threading.Tasks;

namespace StardewModdingAPI.Mobile;

internal static class AndroidMainThread
{
    private static Thread? mainThread;
    private static int mainThreadId = -1;

    internal static Thread? MainThread => Volatile.Read(ref mainThread);
    internal static int MainThreadID => Volatile.Read(ref mainThreadId);
    internal static bool IsOnMainThread => Thread.CurrentThread.ManagedThreadId == Volatile.Read(ref mainThreadId);
    internal static bool IsOnBackgroundThread => !IsOnMainThread;

    /// <summary>Initial bind at program entry point (may later be rebound to the dedicated MonoGame loop thread).</summary>
    public static void Init(string[] args)
    {
        BindCurrentThread();
    }

    /// <summary>Rebind main thread identity to the active MonoGame game-loop thread.</summary>
    internal static void BindGameThread()
    {
        BindCurrentThread();
    }

    private static void BindCurrentThread()
    {
        Thread current = Thread.CurrentThread;
        Volatile.Write(ref mainThread, current);
        Volatile.Write(ref mainThreadId, current.ManagedThreadId);
    }

    public static void InvokeOnMainThread(Action callback, string? taskName = null)
    {
        ArgumentNullException.ThrowIfNull(callback);

        // Short-circuit when already on the game thread to prevent self-deadlock.
        if (IsOnMainThread)
        {
            callback();
            return;
        }

        Task task = new(callback);
        AndroidSModHooks.AddTaskRunOnMainThread(task, taskName);
        task.Wait();
    }
}
