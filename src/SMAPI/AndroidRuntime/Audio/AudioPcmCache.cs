#if SMAPI_FOR_ANDROID
using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Xna.Framework.Audio;
using NVorbis;
using StardewModdingAPI.Internal;

namespace StardewModdingAPI.AndroidRuntime.Audio;

/// <summary>
/// Decoded 16-bit PCM payload ready for lightweight OpenAL upload on the game thread.
/// </summary>
internal readonly struct DecodedPcmAudio
{
    public byte[] PcmBytes { get; }
    public int SampleRate { get; }
    public AudioChannels Channels { get; }
    public int TotalSamples { get; }
    public TimeSpan Duration { get; }

    public DecodedPcmAudio(byte[] pcmBytes, int sampleRate, AudioChannels channels, int totalSamples, TimeSpan duration)
    {
        this.PcmBytes = pcmBytes;
        this.SampleRate = sampleRate;
        this.Channels = channels;
        this.TotalSamples = totalSamples;
        this.Duration = duration;
    }
}

/// <summary>
/// Self-developed off-thread Vorbis-to-PCM streaming decoder and persistent disk cache.
/// Eliminates both the 4x transient LOH buffer spike during decoding and repeated OGG decoding on startup.
/// </summary>
internal static class AudioPcmCache
{
    private const uint Magic = 0x4D435053; // "SPCM"
    private const ushort FormatVersion = 1;
    private const int HeaderBytes = 32;
    private const int DecodeChunkSamples = 16384;
    private const long MaxCacheFileBytes = 32L * 1024 * 1024;
    private const long MaxTotalCacheBytes = 192L * 1024 * 1024;

    private static readonly TimeSpan TouchInterval = TimeSpan.FromDays(1);
    private static readonly string CacheDir = Path.Combine(EarlyConstants.ExternalFilesDir, ".smapi-cache", "audio-pcm-v1");
    private static int pruneScheduled;

    internal static DecodedPcmAudio LoadOrDecodeVorbis(string filePath, out bool cacheHit)
    {
        FileInfo fileInfo = new(filePath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException("Audio file not found.", filePath);

        string cachePath = GetCachePath(fileInfo);
        if (TryReadCache(cachePath, out DecodedPcmAudio cached))
        {
            TryTouchCacheEntry(cachePath);
            cacheHit = true;
            return cached;
        }

        cacheHit = false;
        DecodedPcmAudio decoded = DecodeVorbisStreaming(filePath);

        if (decoded.PcmBytes.Length <= MaxCacheFileBytes)
            TryWriteCacheAtomic(cachePath, decoded);

        return decoded;
    }

    /// <summary>
    /// Decodes an OGG Vorbis file using a pooled 16K-sample float chunk directly into the final 16-bit PCM byte buffer,
    /// avoiding separate full-track float[] + short[] LOH allocations.
    /// </summary>
    internal static DecodedPcmAudio DecodeVorbisStreaming(string filePath)
    {
        using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        using VorbisReader reader = new(stream, closeOnDispose: true);

        int sourceChannels = reader.Channels;
        int sampleRate = reader.SampleRate;
        long totalSamplesLong = reader.TotalSamples;
        TimeSpan duration = reader.TotalTime;

        AudioChannels audioChannels = sourceChannels == 1 ? AudioChannels.Mono : AudioChannels.Stereo;
        int outputChannels = (int)audioChannels;
        int expectedSampleValues = totalSamplesLong > 0
            ? checked((int)(totalSamplesLong * outputChannels))
            : DecodeChunkSamples * outputChannels;

        byte[] pcm = new byte[checked(expectedSampleValues * 2)];
        float[] chunk = ArrayPool<float>.Shared.Rent(DecodeChunkSamples * sourceChannels);

        try
        {
            int byteOffset = 0;
            int totalFramesRead = 0;

            while (true)
            {
                int read = reader.ReadSamples(chunk, 0, chunk.Length);
                if (read <= 0)
                    break;

                int frames = sourceChannels > 0 ? read / sourceChannels : 0;
                if (frames <= 0)
                    break;

                int outValues = frames * outputChannels;
                int neededBytes = checked(byteOffset + (outValues * 2));
                if (neededBytes > pcm.Length)
                {
                    int nextSize = Math.Max(neededBytes, pcm.Length * 2);
                    Array.Resize(ref pcm, nextSize);
                }

                ConvertFloatFramesToPcm16(chunk.AsSpan(0, frames * sourceChannels), sourceChannels, pcm.AsSpan(byteOffset, outValues * 2));
                byteOffset = neededBytes;
                totalFramesRead += frames;
            }

            if (byteOffset != pcm.Length)
                Array.Resize(ref pcm, byteOffset);

            return new DecodedPcmAudio(pcm, sampleRate, audioChannels, totalFramesRead, duration);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(chunk);
        }
    }

    internal static void ConvertFloatFramesToPcm16(ReadOnlySpan<float> src, int sourceChannels, Span<byte> dst)
    {
        if (sourceChannels <= 2)
        {
            int outIdx = 0;
            for (int i = 0; i < src.Length; i++)
            {
                int sample = Math.Clamp((int)(src[i] * 32767f), short.MinValue, short.MaxValue);
                dst[outIdx] = (byte)sample;
                dst[outIdx + 1] = (byte)(sample >> 8);
                outIdx += 2;
            }
            return;
        }

        const float CenterOrSurroundGain = 0.70710678f;
        int frames = src.Length / sourceChannels;
        int dstOffset = 0;
        for (int f = 0; f < frames; f++)
        {
            int baseIdx = f * sourceChannels;
            float left;
            float right;
            if (sourceChannels == 6)
            {
                // Standard Vorbis 5.1 layout: FL(0), C(1), FR(2), BL(3), BR(4), LFE(5)
                float center = src[baseIdx + 1] * CenterOrSurroundGain;
                left = src[baseIdx + 0] + center + (src[baseIdx + 3] * CenterOrSurroundGain);
                right = src[baseIdx + 2] + center + (src[baseIdx + 4] * CenterOrSurroundGain);
            }
            else
            {
                left = 0f;
                right = 0f;
                int leftCount = 0;
                int rightCount = 0;
                for (int c = 0; c < sourceChannels; c++)
                {
                    if ((c & 1) == 0)
                    {
                        left += src[baseIdx + c];
                        leftCount++;
                    }
                    else
                    {
                        right += src[baseIdx + c];
                        rightCount++;
                    }
                }
                if (leftCount > 0) left /= leftCount;
                if (rightCount > 0) right /= rightCount;
            }

            int lSample = Math.Clamp((int)(Math.Clamp(left, -1f, 1f) * 32767f), short.MinValue, short.MaxValue);
            int rSample = Math.Clamp((int)(Math.Clamp(right, -1f, 1f) * 32767f), short.MinValue, short.MaxValue);
            dst[dstOffset] = (byte)lSample;
            dst[dstOffset + 1] = (byte)(lSample >> 8);
            dst[dstOffset + 2] = (byte)rSample;
            dst[dstOffset + 3] = (byte)(rSample >> 8);
            dstOffset += 4;
        }
    }

    private static string GetCachePath(FileInfo file)
    {
        string keyInput = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|v{FormatVersion}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(keyInput));
        return Path.Combine(CacheDir, Convert.ToHexString(hash) + ".spcm");
    }

    private static bool TryReadCache(string cachePath, out DecodedPcmAudio audio)
    {
        audio = default;
        if (!File.Exists(cachePath))
            return false;

        try
        {
            using FileStream fs = new(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            if (fs.Length < HeaderBytes)
                return false;

            using BinaryReader br = new(fs, Encoding.UTF8, leaveOpen: true);
            uint magic = br.ReadUInt32();
            ushort version = br.ReadUInt16();
            ushort channels = br.ReadUInt16();
            int sampleRate = br.ReadInt32();
            int totalSamples = br.ReadInt32();
            long durationTicks = br.ReadInt64();
            int dataLen = br.ReadInt32();
            int reserved = br.ReadInt32();

            if (magic != Magic
                || version != FormatVersion
                || reserved != 0
                || (channels != 1 && channels != 2)
                || sampleRate <= 0
                || totalSamples < 0
                || dataLen < 0
                || fs.Length != HeaderBytes + (long)dataLen)
                return false;

            byte[] pcm = new byte[dataLen];
            int totalRead = 0;
            while (totalRead < dataLen)
            {
                int n = fs.Read(pcm, totalRead, dataLen - totalRead);
                if (n <= 0)
                    return false;
                totalRead += n;
            }

            audio = new DecodedPcmAudio(
                pcm,
                sampleRate,
                channels == 1 ? AudioChannels.Mono : AudioChannels.Stereo,
                totalSamples,
                TimeSpan.FromTicks(durationTicks)
            );
            return true;
        }
        catch
        {
            TryDeleteQuietly(cachePath);
            return false;
        }
    }

    private static void TryWriteCacheAtomic(string cachePath, DecodedPcmAudio audio)
    {
        string tempPath = cachePath + "." + Environment.CurrentManagedThreadId + ".tmp";
        try
        {
            Directory.CreateDirectory(CacheDir);
            using (FileStream fs = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (BinaryWriter bw = new(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(Magic);
                bw.Write(FormatVersion);
                bw.Write((ushort)(audio.Channels == AudioChannels.Mono ? 1 : 2));
                bw.Write(audio.SampleRate);
                bw.Write(audio.TotalSamples);
                bw.Write(audio.Duration.Ticks);
                bw.Write(audio.PcmBytes.Length);
                bw.Write(0);
                bw.Write(audio.PcmBytes, 0, audio.PcmBytes.Length);
            }

            File.Move(tempPath, cachePath, overwrite: true);
            SchedulePruneOnce();
        }
        catch
        {
            TryDeleteQuietly(tempPath);
        }
    }

    private static void SchedulePruneOnce()
    {
        if (System.Threading.Interlocked.CompareExchange(ref pruneScheduled, 1, 0) != 0)
            return;

        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(CacheDir))
                    return;

                FileInfo[] files = new DirectoryInfo(CacheDir).GetFiles("*.spcm");
                long total = 0;
                for (int i = 0; i < files.Length; i++)
                    total += files[i].Length;

                if (total <= MaxTotalCacheBytes)
                    return;

                Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                long target = (long)(MaxTotalCacheBytes * 0.75);
                for (int i = 0; i < files.Length && total > target; i++)
                {
                    long len = files[i].Length;
                    if (TryDeleteQuietly(files[i].FullName))
                        total -= len;
                }
            }
            catch
            {
                // best-effort pruning
            }
        });
    }

    private static void TryTouchCacheEntry(string path)
    {
        try
        {
            DateTime now = DateTime.UtcNow;
            if (now - File.GetLastWriteTimeUtc(path) > TouchInterval)
                File.SetLastWriteTimeUtc(path, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Timestamp refresh is optional on Android storage.
        }
    }

    private static bool TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
#endif
