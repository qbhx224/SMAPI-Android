using System;
using System.Threading;

namespace StardewModdingAPI.AndroidRuntime.Runtime;

/// <summary>
/// Lock-free read-side callback registry optimized for 60 FPS game loop dispatch.
/// Writers acquire a private lock to publish an immutable snapshot; readers traverse
/// the snapshot with zero locks and zero per-frame allocations.
/// </summary>
internal sealed class CopyOnWriteCallbacks<T> where T : Delegate
{
    private readonly object WriteLock = new();
    private T[] Snapshot = Array.Empty<T>();

    /// <summary>Get the current immutable snapshot of registered callbacks.</summary>
    internal T[] Current => Volatile.Read(ref this.Snapshot);

    /// <summary>Add a callback if not already registered, preserving insertion order.</summary>
    internal void Add(T callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        lock (this.WriteLock)
        {
            T[] current = this.Snapshot;
            if (Array.IndexOf(current, callback) >= 0)
                return;

            T[] next = new T[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[current.Length] = callback;
            Volatile.Write(ref this.Snapshot, next);
        }
    }

    /// <summary>Remove a previously registered callback.</summary>
    internal void Remove(T callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        lock (this.WriteLock)
        {
            T[] current = this.Snapshot;
            int index = Array.IndexOf(current, callback);
            if (index < 0)
                return;

            if (current.Length == 1)
            {
                Volatile.Write(ref this.Snapshot, Array.Empty<T>());
                return;
            }

            T[] next = new T[current.Length - 1];
            if (index > 0)
                Array.Copy(current, 0, next, 0, index);
            if (index < current.Length - 1)
                Array.Copy(current, index + 1, next, index, current.Length - index - 1);

            Volatile.Write(ref this.Snapshot, next);
        }
    }
}
