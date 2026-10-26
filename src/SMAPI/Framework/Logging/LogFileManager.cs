using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace StardewModdingAPI.Framework.Logging;

/// <summary>Manages reading and writing to log file.</summary>
internal class LogFileManager : IDisposable
{
    /*********
    ** Fields
    *********/
    /// <summary>The underlying stream writer.</summary>
    private readonly StreamWriter Stream;

#if SMAPI_FOR_ANDROID
    private const int FlushIntervalMs = 500;
    private readonly ConcurrentQueue<string> PendingLines = new();
    private readonly AutoResetEvent WakeSignal = new(false);
    private readonly object StreamLock = new();
    private readonly Thread WriterThread;
    private volatile bool IsDisposing;
#endif


    /*********
    ** Accessors
    *********/
    /// <summary>The full path to the log file being written.</summary>
    public string Path { get; }


    /*********
    ** Public methods
    *********/
    /// <summary>Construct an instance.</summary>
    /// <param name="path">The log file to write.</param>
    public LogFileManager(string path)
    {
        this.Path = path;

        // create log directory if needed
        string? logDir = System.IO.Path.GetDirectoryName(path);
        if (logDir == null)
            throw new ArgumentException($"The log path '{path}' is not valid.");
        Directory.CreateDirectory(logDir);

        // open log file stream
#if SMAPI_FOR_ANDROID
        // Avoid synchronous FUSE disk writes on the 60 FPS Android game thread.
        this.Stream = new StreamWriter(path, append: false) { AutoFlush = false };
        this.WriterThread = new Thread(this.BackgroundWriteLoop)
        {
            Name = "SMAPI.AsyncLogWriter",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        this.WriterThread.Start();
#else
        this.Stream = new StreamWriter(path, append: false) { AutoFlush = true };
#endif
    }

    /// <summary>Write a message to the log.</summary>
    /// <param name="message">The message to log.</param>
    public void WriteLine(string message)
    {
        // always use Windows-style line endings for convenience
        // (Linux/macOS editors are fine with them, Windows editors often require them)
#if SMAPI_FOR_ANDROID
        if (this.IsDisposing)
            return;

        this.PendingLines.Enqueue(message ?? string.Empty);
        this.WakeSignal.Set();
#else
        this.Stream.Write(message + "\r\n");
#endif
    }

    /// <summary>Flush all queued log entries to disk immediately (e.g. before writing a crash log).</summary>
    public void Flush()
    {
#if SMAPI_FOR_ANDROID
        lock (this.StreamLock)
        {
            this.DrainToStreamLocked();
            this.Stream.Flush();
        }
#else
        this.Stream.Flush();
#endif
    }

    /// <summary>Release all resources.</summary>
    public void Dispose()
    {
#if SMAPI_FOR_ANDROID
        if (this.IsDisposing)
            return;

        this.IsDisposing = true;
        this.WakeSignal.Set();
        try
        {
            this.WriterThread.Join(millisecondsTimeout: 1000);
        }
        catch
        {
            // ignore join interruption during shutdown
        }

        lock (this.StreamLock)
        {
            this.DrainToStreamLocked();
            this.Stream.Flush();
            this.Stream.Dispose();
        }
        this.WakeSignal.Dispose();
#else
        this.Stream.Dispose();
#endif
    }

#if SMAPI_FOR_ANDROID
    private void BackgroundWriteLoop()
    {
        long lastFlushTick = Environment.TickCount64;
        bool hasUnflushed = false;

        while (!this.IsDisposing)
        {
            this.WakeSignal.WaitOne(FlushIntervalMs);

            bool wroteAny;
            lock (this.StreamLock)
            {
                wroteAny = this.DrainToStreamLocked();
                if (wroteAny)
                    hasUnflushed = true;

                long now = Environment.TickCount64;
                if (hasUnflushed && (now - lastFlushTick >= FlushIntervalMs || this.IsDisposing))
                {
                    try
                    {
                        this.Stream.Flush();
                    }
                    catch (IOException)
                    {
                        // ignore transient storage errors
                    }
                    hasUnflushed = false;
                    lastFlushTick = now;
                }
            }
        }
    }

    private bool DrainToStreamLocked()
    {
        bool wroteAny = false;
        while (this.PendingLines.TryDequeue(out string? line))
        {
            try
            {
                this.Stream.Write(line);
                this.Stream.Write("\r\n");
                wroteAny = true;
            }
            catch (IOException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }

        return wroteAny;
    }
#endif
}
