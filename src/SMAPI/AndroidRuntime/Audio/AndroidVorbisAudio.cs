#if SMAPI_FOR_ANDROID
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;
using NVorbis;
using StardewModdingAPI.Framework;
using Monitor = System.Threading.Monitor;

namespace StardewModdingAPI.AndroidRuntime.Audio;

internal readonly record struct VorbisStreamMetadata(int SampleRate, AudioChannels Channels, long TotalSamplesPerChannel);

/// <summary>
/// Streaming OGG Vorbis <see cref="SoundEffect"/> implementation for Android, backed by cached header probing
/// and a bounded ring-buffer decoder thread.
/// </summary>
public class AndroidOggStreamEffect : SoundEffect
{
    private static readonly FieldInfo? DurationField = AccessTools.Field(typeof(SoundEffect), "_duration");
    private static readonly ConcurrentDictionary<(string FullPath, long Length, long LastWriteUtcTicks), Lazy<VorbisStreamMetadata>> HeaderCache = new();

    private string filePath = string.Empty;
    private int sampleRate;
    private AudioChannels channels;

    public AndroidOggStreamEffect(byte[] buffer, int sampleRate, AudioChannels channels)
        : base(buffer, sampleRate, channels)
    {
    }

    public AndroidOggStreamEffect(byte[] buffer, int offset, int count, int sampleRate, AudioChannels channels, int loopStart, int loopLength)
        : base(buffer, offset, count, sampleRate, channels, loopStart, loopLength)
    {
    }

    public static AndroidOggStreamEffect CreateFromFile(string oggFilePath)
        => CreateFromMetadata(oggFilePath, ProbeMetadata(oggFilePath));

    internal static VorbisStreamMetadata ProbeMetadata(string oggFilePath)
    {
        FileInfo file = new(Path.GetFullPath(oggFilePath));
        if (!file.Exists)
            throw new FileNotFoundException("Audio file not found.", file.FullName);

        var cacheKey = (file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        Lazy<VorbisStreamMetadata> lazy = HeaderCache.GetOrAdd(cacheKey, static key => new Lazy<VorbisStreamMetadata>(() =>
        {
            using FileStream stream = File.OpenRead(key.FullPath);
            using VorbisReader reader = new(stream);
            AudioChannels ch = reader.Channels == 2 ? AudioChannels.Stereo : AudioChannels.Mono;
            return new VorbisStreamMetadata(reader.SampleRate, ch, reader.TotalSamples);
        }));

        try
        {
            return lazy.Value;
        }
        catch
        {
            HeaderCache.TryRemove(new(cacheKey, lazy));
            throw;
        }
    }

    internal static AndroidOggStreamEffect CreateFromMetadata(string oggFilePath, VorbisStreamMetadata metadata)
    {
        AndroidOggStreamEffect effect = AccessTools.CreateInstance<AndroidOggStreamEffect>();
        effect.filePath = oggFilePath;
        effect.sampleRate = metadata.SampleRate;
        effect.channels = metadata.Channels;
        if (metadata.SampleRate > 0 && metadata.TotalSamplesPerChannel > 0)
            DurationField?.SetValue(effect, TimeSpan.FromSeconds((double)metadata.TotalSamplesPerChannel / metadata.SampleRate));

        return effect;
    }

    public override SoundEffectInstance GetPooledInstance(bool forXAct)
        => new AndroidOggStreamInstance(this.filePath, this.sampleRate, this.channels) { _isXAct = forXAct };

    private sealed class AndroidOggStreamInstance : DynamicSoundEffectInstance
    {
        private const int ChunkSamples = 8192;
        private const int RingBufferCount = 4;
        private const int TargetPendingBufferCount = 3;

        private static readonly FieldInfo QueueLockerField = AccessTools.Field(typeof(DynamicSoundEffectInstance), "_queueLocker");
        private static readonly AccessTools.FieldRef<DynamicSoundEffectInstance, int> BuffersNeeded
            = AccessTools.FieldRefAccess<DynamicSoundEffectInstance, int>("_buffersNeeded");

        private readonly string path;
        private readonly int channelCount;
        private readonly object queueLocker;
        private DecoderSession? session;

        public AndroidOggStreamInstance(string path, int sampleRate, AudioChannels channels)
            : base(sampleRate, channels)
        {
            this.path = path;
            this.channelCount = (int)channels;
            this.queueLocker = QueueLockerField.GetValue(this)!;
            this.BufferNeeded += this.OnBufferNeeded;
        }

        public override void Play()
        {
            if (this.State != SoundState.Stopped)
            {
                base.Play();
                return;
            }

            // XACT sets LoopCount after GetPooledInstance and before Play.
            uint loopCount = this.LoopCount;
            DecoderSession playback = new();
            if (Interlocked.CompareExchange(ref this.session, playback, null) is not null)
                return;

            try
            {
                base.Play();
                lock (playback)
                {
                    if (playback.Cancelled)
                        return;

                    Thread decoder = new(() => this.DecodeLoop(playback, loopCount))
                    {
                        Name = "SMAPI.AndroidOggDecoder",
                        IsBackground = true,
                        Priority = ThreadPriority.AboveNormal
                    };
                    decoder.Start();
                    playback.Decoder = decoder;
                }
            }
            catch
            {
                if (Interlocked.CompareExchange(ref this.session, null, playback) == playback && !this.IsDisposed && this.State != SoundState.Stopped)
                    base.Stop(immediate: true);
                throw;
            }
        }

        public override void Stop(bool immediate)
        {
            if (immediate)
                this.StopDecoder();

            base.Stop(immediate);
        }

        protected override void Dispose(bool disposing)
        {
            this.StopDecoder();
            base.Dispose(disposing);
        }

        private void StopDecoder()
        {
            DecoderSession? playback = Volatile.Read(ref this.session);
            if (playback is null)
                return;

            lock (playback)
            {
                playback.Cancelled = true;
                Monitor.Pulse(playback);
            }

            playback.Decoder?.Join();
            Interlocked.CompareExchange(ref this.session, null, playback);
        }

        private void OnBufferNeeded(object? sender, EventArgs args)
        {
            DecoderSession? playback = Volatile.Read(ref this.session);
            if (playback is null)
                return;

            // MonoGame holds its queue lock for the callback, serializing consumers and native teardown.
            while (true)
            {
                (byte[] Buffer, int ByteCount) chunk;
                lock (playback)
                {
                    if (playback.Cancelled)
                        return;

                    if (!playback.ReadyChunks.TryPeek(out chunk))
                    {
                        if (playback.DecoderFinished)
                            this.FinishedQueueing();
                        return;
                    }
                }

                if (this.PendingBufferCount >= TargetPendingBufferCount)
                    return;

                this.SubmitBuffer(chunk.Buffer, 0, chunk.ByteCount);

                // Keep the slot occupied until OpenAL has copied the PCM.
                lock (playback)
                {
                    playback.ReadyChunks.Dequeue();
                    Monitor.Pulse(playback);
                }
            }
        }

        private void DecodeLoop(DecoderSession playback, uint remainingLoops)
        {
            try
            {
                if (playback.Cancelled)
                    return;

                using FileStream stream = File.OpenRead(this.path);
                using VorbisReader reader = new(stream);
                float[] samples = new float[ChunkSamples];
                byte[][] ring = new byte[RingBufferCount][];
                for (int i = 0; i < ring.Length; i++)
                    ring[i] = new byte[ChunkSamples * sizeof(short)];

                int writeIndex = 0;
                bool decodedSamples = false;
                while (true)
                {
                    lock (playback)
                    {
                        while (!playback.Cancelled && playback.ReadyChunks.Count == ring.Length)
                            Monitor.Wait(playback);

                        if (playback.Cancelled)
                            return;
                    }

                    int read = reader.ReadSamples(samples, 0, samples.Length);
                    read -= read % this.channelCount;
                    if (read == 0)
                    {
                        if (!decodedSamples || remainingLoops == 0)
                            break;

                        if (remainingLoops < 255)
                            remainingLoops--;

                        reader.SeekTo(0L);
                        decodedSamples = false;
                        continue;
                    }

                    decodedSamples = true;
                    byte[] buffer = ring[writeIndex];
                    writeIndex = (writeIndex + 1) % ring.Length;
                    int byteCount = read * sizeof(short);
                    ConvertFloatToPcm16(samples.AsSpan(0, read), buffer.AsSpan(0, byteCount));

                    bool wasEmpty;
                    lock (playback)
                    {
                        if (playback.Cancelled)
                            return;

                        wasEmpty = playback.ReadyChunks.Count == 0;
                        playback.ReadyChunks.Enqueue((buffer, byteCount));
                    }

                    if (wasEmpty)
                        this.RequestBufferCheck(playback);
                }
            }
            catch (Exception ex)
            {
                SCore.Instance?.SMAPIMonitor?.Log($"Error decoding streaming OGG '{this.path}': {ex}", LogLevel.Warn);
            }
            finally
            {
                lock (playback)
                    playback.DecoderFinished = true;

                this.RequestBufferCheck(playback);
            }
        }

        private void RequestBufferCheck(DecoderSession playback)
        {
            // After an underrun, MonoGame only checks again if a native buffer was processed.
            // Rearm the callback under the queue lock. Stop can join us from inside that lock.
            while (!playback.Cancelled)
            {
                if (!Monitor.TryEnter(this.queueLocker, 1))
                    continue;

                try
                {
                    if (!playback.Cancelled && BuffersNeeded(this) == 0)
                        BuffersNeeded(this) = 1;
                }
                finally
                {
                    Monitor.Exit(this.queueLocker);
                }
                return;
            }
        }

        private sealed class DecoderSession
        {
            public readonly Queue<(byte[] Buffer, int ByteCount)> ReadyChunks = new(RingBufferCount);
            public volatile bool Cancelled;
            public bool DecoderFinished;
            public Thread? Decoder;
        }
    }

    private static void ConvertFloatToPcm16(ReadOnlySpan<float> samples, Span<byte> pcmBytes)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            int clamped = Math.Clamp((int)(samples[i] * 32767f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(pcmBytes.Slice(i * sizeof(short), sizeof(short)), (short)clamped);
        }
    }
}

/// <summary>PCM-cached OGG Vorbis <see cref="SoundEffect"/> backed by <see cref="AudioPcmCache"/>.</summary>
public class AndroidVorbisSoundEffect : SoundEffect
{
    private static readonly FieldInfo? DurationField = AccessTools.Field(typeof(SoundEffect), "_duration");
    private static readonly MethodInfo? InitializeMethod = AccessTools.Method(typeof(SoundEffect), "Initialize");
    private static readonly MethodInfo? PlatformInitializePcmMethod = AccessTools.Method(typeof(SoundEffect), "PlatformInitializePcm");

    public AndroidVorbisSoundEffect(byte[] buffer, int sampleRate, AudioChannels channels)
        : base(buffer, sampleRate, channels)
    {
    }

    public AndroidVorbisSoundEffect(byte[] buffer, int offset, int count, int sampleRate, AudioChannels channels, int loopStart, int loopLength)
        : base(buffer, offset, count, sampleRate, channels, loopStart, loopLength)
    {
    }

    public static AndroidVorbisSoundEffect CreateFromFilePath(string soundFilePath)
    {
        DecodedPcmAudio decoded = AudioPcmCache.LoadOrDecodeVorbis(soundFilePath, out _);
        return CreateFromDecodedPcm(decoded);
    }

    internal static AndroidVorbisSoundEffect CreateFromDecodedPcm(DecodedPcmAudio decoded)
    {
        AndroidVorbisSoundEffect effect = AccessTools.CreateInstance<AndroidVorbisSoundEffect>();
        InitializeMethod?.Invoke(effect, null);
        DurationField?.SetValue(effect, decoded.Duration);
        PlatformInitializePcmMethod?.Invoke(effect, [
            decoded.PcmBytes,
            0,
            decoded.PcmBytes.Length,
            16,
            decoded.SampleRate,
            decoded.Channels,
            0,
            decoded.TotalSamples
        ]);
        return effect;
    }
}
#endif
