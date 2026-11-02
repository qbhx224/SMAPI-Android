#if SMAPI_FOR_ANDROID
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;
using NVorbis;

namespace StardewModdingAPI.AndroidRuntime.Audio;

internal readonly record struct VorbisStreamMetadata(int SampleRate, AudioChannels Channels, long TotalSamplesPerChannel);

/// <summary>
/// Streaming OGG Vorbis <see cref="SoundEffect"/> implementation for Android, backed by cached header probing
/// and a bounded ring-buffer decoder thread.
/// </summary>
public class AndroidOggStreamEffect : SoundEffect
{
    private const int ChunkSamples = 8192;
    private const int ChunkBytes = ChunkSamples * sizeof(short);
    private const int RingBufferCount = 4;

    private static readonly ConcurrentDictionary<(string FullPath, long Length, long LastWriteUtcTicks), Lazy<VorbisStreamMetadata>> HeaderCache = new();

    private string filePath = string.Empty;
    private long totalSamplesPerChannel;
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
            using VorbisReader reader = new(key.FullPath);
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
        effect.totalSamplesPerChannel = metadata.TotalSamplesPerChannel;
        effect.sampleRate = metadata.SampleRate;
        effect.channels = metadata.Channels;
        return effect;
    }

    public override SoundEffectInstance GetPooledInstance(bool forXAct)
    {
        DynamicSoundEffectInstance instance = new(this.sampleRate, this.channels)
        {
            _isXAct = forXAct
        };

        ConcurrentQueue<byte[]> readyChunks = new();
        object gate = new();
        bool decoderFinished = false;

        instance.BufferNeeded += (_, _) =>
        {
            try
            {
                while (!instance.IsDisposed)
                {
                    int submitted = 0;
                    while (readyChunks.TryDequeue(out byte[]? pcmChunk))
                    {
                        instance.SubmitBuffer(pcmChunk);
                        submitted++;
                    }

                    lock (gate)
                    {
                        Monitor.PulseAll(gate);
                        if (submitted > 0)
                            return;

                        if (decoderFinished || instance.IsDisposed)
                            break;

                        Monitor.Wait(gate, 20);
                    }
                }

                if (!instance.IsDisposed)
                    instance.Stop();
            }
            catch
            {
                // ignore playback teardown races
            }
        };

        Thread decoder = new(() => DecodeLoop(this.filePath, this.channels, this.totalSamplesPerChannel, instance, readyChunks, gate, ref decoderFinished))
        {
            Name = "SMAPI.AndroidOggDecoder",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        decoder.Start();

        return instance;
    }

    private static void DecodeLoop(
        string path,
        AudioChannels channelLayout,
        long totalSamplesPerChannel,
        DynamicSoundEffectInstance instance,
        ConcurrentQueue<byte[]> readyChunks,
        object gate,
        ref bool decoderFinished)
    {
        int tailBytes = (int)(totalSamplesPerChannel * (long)channelLayout * sizeof(short) % ChunkBytes);
        float[] floatScratch = new float[ChunkSamples];
        byte[][] ring = new byte[RingBufferCount][];
        for (int i = 0; i < RingBufferCount; i++)
            ring[i] = new byte[ChunkBytes];
        byte[] tailBuffer = new byte[tailBytes];
        int ringCursor = 0;
        int loopIndex = 0;

        using VorbisReader reader = new(path);
        long totalSamples = reader.TotalSamples;

        try
        {
            do
            {
                reader.SeekTo(0);
                while (!instance.IsDisposed)
                {
                    bool produced = false;
                    bool reachedEnd = false;

                    while (readyChunks.Count < RingBufferCount - 1 && reader.SamplePosition < totalSamples)
                    {
                        int requested = Math.Min(ChunkSamples, (int)((totalSamples - reader.SamplePosition) * (long)channelLayout));
                        byte[] destination = requested == ChunkSamples ? ring[ringCursor++ & (RingBufferCount - 1)] : tailBuffer;

                        int read = reader.ReadSamples(floatScratch, 0, requested);
                        ConvertFloatToPcm16(floatScratch.AsSpan(0, read), destination.AsSpan(0, read * sizeof(short)));

                        readyChunks.Enqueue(destination);
                        produced = true;

                        if (reader.SamplePosition >= totalSamples)
                        {
                            reachedEnd = true;
                            break;
                        }
                    }

                    lock (gate)
                    {
                        if (produced || reachedEnd)
                            Monitor.PulseAll(gate);

                        if (reachedEnd)
                            break;

                        if (!instance.IsDisposed && readyChunks.Count >= RingBufferCount - 1)
                            Monitor.Wait(gate, 500);
                    }
                }
            }
            while (!instance.IsDisposed && (instance.LoopCount >= 255 || loopIndex++ < instance.LoopCount));
        }
        finally
        {
            lock (gate)
            {
                decoderFinished = true;
                Monitor.PulseAll(gate);
            }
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
