using System;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;
using StardewModdingAPI.Mobile.Audio;

namespace StardewModdingAPI.Mobile.Facade;

public class SoundEffectVorbis : SoundEffect
{
    public SoundEffectVorbis(byte[] buffer, int sampleRate, AudioChannels channels) : base(buffer, sampleRate, channels)
    {
    }

    public SoundEffectVorbis(byte[] buffer, int offset, int count, int sampleRate, AudioChannels channels, int loopStart, int loopLength)
        : base(buffer, offset, count, sampleRate, channels, loopStart, loopLength)
    {
    }

    private static readonly FieldInfo? DurationField = AccessTools.Field(typeof(SoundEffect), "_duration");
    private static readonly MethodInfo? InitializeMethod = AccessTools.Method(typeof(SoundEffect), "Initialize");
    private static readonly MethodInfo? PlatformInitializePcmMethod = AccessTools.Method(typeof(SoundEffect), "PlatformInitializePcm");

    public static SoundEffectVorbis CreateFromFilePath(string soundFilePath)
    {
#if SMAPI_FOR_ANDROID
        DecodedPcmAudio decoded = AudioPcmCache.LoadOrDecodeVorbis(soundFilePath, out _);
        return CreateFromDecodedPcm(decoded);
#else
        throw new NotSupportedException("SoundEffectVorbis is only supported on Android.");
#endif
    }

#if SMAPI_FOR_ANDROID
    internal static SoundEffectVorbis CreateFromDecodedPcm(DecodedPcmAudio decoded)
    {
        SoundEffectVorbis soundEffect = AccessTools.CreateInstance<SoundEffectVorbis>();
        InitializeMethod?.Invoke(soundEffect, null);
        DurationField?.SetValue(soundEffect, decoded.Duration);
        PlatformInitializePcmMethod?.Invoke(soundEffect, [
            decoded.PcmBytes,
            0,
            decoded.PcmBytes.Length,
            16,
            decoded.SampleRate,
            decoded.Channels,
            0,
            decoded.TotalSamples
        ]);
        return soundEffect;
    }
#endif
}
