#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Microsoft.Xna.Framework;

namespace StardewModdingAPI.AndroidRuntime.Runtime;

/// <summary>
/// Short-lived, memory-bounded LRU cache for premultiplied decoded PNG pixel buffers on Android.
/// Avoids repeated SkiaSharp decodes during save-load, season changes, and stacked Content Patcher edits
/// while automatically releasing all memory after a brief idle window.
/// </summary>
internal static class AndroidDecodedTextureCache
{
    private readonly record struct TextureFileKey(string Path, long ByteLength, long LastWriteUtcTicks);

    private sealed class CachedTextureEntry
    {
        public TextureFileKey Key { get; }
        public int Width { get; }
        public int Height { get; }
        public Color[] Pixels { get; }
        public long ByteSize { get; }
        public long LastTouchedTimestamp { get; set; }

        public CachedTextureEntry(TextureFileKey key, int width, int height, Color[] pixels, long nowTimestamp)
        {
            this.Key = key;
            this.Width = width;
            this.Height = height;
            this.Pixels = pixels;
            this.ByteSize = (long)pixels.Length * 4L;
            this.LastTouchedTimestamp = nowTimestamp;
        }
    }

    private const long MaxBudgetBytes = 40L * 1024 * 1024;
    private const long MaxSingleEntryBytes = 16L * 1024 * 1024;
    private const int SweepIntervalMs = 15_000;
    private static readonly long EntryLifetimeTicks = Stopwatch.Frequency * 45L;

    private static readonly object Gate = new();
    private static readonly Dictionary<TextureFileKey, LinkedListNode<CachedTextureEntry>> Index = new();
    private static readonly LinkedList<CachedTextureEntry> LruOrder = new();
    private static long currentBytes;
    private static Timer? sweepTimer;

    internal static bool TryGet(
        string fullPath,
        long byteLength,
        long lastWriteUtcTicks,
        bool clonePixels,
        out int width,
        out int height,
        out Color[]? pixels)
    {
        width = 0;
        height = 0;
        pixels = null;

        if (string.IsNullOrEmpty(fullPath) || byteLength <= 0)
            return false;

        var key = new TextureFileKey(fullPath, byteLength, lastWriteUtcTicks);
        long now = Stopwatch.GetTimestamp();

        lock (Gate)
        {
            if (!Index.TryGetValue(key, out LinkedListNode<CachedTextureEntry>? node))
                return false;

            CachedTextureEntry entry = node.Value;
            if (now - entry.LastTouchedTimestamp > EntryLifetimeTicks)
            {
                RemoveNodeLocked(node);
                StopTimerIfEmptyLocked();
                return false;
            }

            entry.LastTouchedTimestamp = now;
            if (!ReferenceEquals(LruOrder.First, node))
            {
                LruOrder.Remove(node);
                LruOrder.AddFirst(node);
            }

            width = entry.Width;
            height = entry.Height;
            pixels = clonePixels ? (Color[])entry.Pixels.Clone() : entry.Pixels;
            return true;
        }
    }

    internal static void Store(
        string fullPath,
        long byteLength,
        long lastWriteUtcTicks,
        int width,
        int height,
        Color[] pixels,
        bool callerMayMutate)
    {
        if (string.IsNullOrEmpty(fullPath) || byteLength <= 0 || pixels is null || pixels.Length == 0)
            return;

        long entryBytes = (long)pixels.Length * 4L;
        if (entryBytes > MaxSingleEntryBytes)
            return;

        Color[] storedPixels = callerMayMutate ? (Color[])pixels.Clone() : pixels;
        var key = new TextureFileKey(fullPath, byteLength, lastWriteUtcTicks);
        long now = Stopwatch.GetTimestamp();

        lock (Gate)
        {
            if (Index.TryGetValue(key, out LinkedListNode<CachedTextureEntry>? existing))
                RemoveNodeLocked(existing);

            EvictExpiredLocked(now);
            while (currentBytes + entryBytes > MaxBudgetBytes && LruOrder.Last is not null)
                RemoveNodeLocked(LruOrder.Last);

            if (currentBytes + entryBytes > MaxBudgetBytes)
                return;

            var node = new LinkedListNode<CachedTextureEntry>(new CachedTextureEntry(key, width, height, storedPixels, now));
            LruOrder.AddFirst(node);
            Index[key] = node;
            currentBytes += entryBytes;

            sweepTimer ??= new Timer(OnSweepTimer, null, SweepIntervalMs, SweepIntervalMs);
        }
    }

    private static void OnSweepTimer(object? state)
    {
        long now = Stopwatch.GetTimestamp();
        lock (Gate)
        {
            EvictExpiredLocked(now);
            StopTimerIfEmptyLocked();
        }
    }

    private static void EvictExpiredLocked(long now)
    {
        while (LruOrder.Last is { } tail && now - tail.Value.LastTouchedTimestamp > EntryLifetimeTicks)
            RemoveNodeLocked(tail);
    }

    private static void RemoveNodeLocked(LinkedListNode<CachedTextureEntry> node)
    {
        LruOrder.Remove(node);
        Index.Remove(node.Value.Key);
        currentBytes -= node.Value.ByteSize;
        if (currentBytes < 0)
            currentBytes = 0;
    }

    private static void StopTimerIfEmptyLocked()
    {
        if (Index.Count == 0 && sweepTimer is not null)
        {
            sweepTimer.Dispose();
            sweepTimer = null;
        }
    }
}
#endif
