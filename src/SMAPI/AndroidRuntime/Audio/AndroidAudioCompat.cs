#if SMAPI_FOR_ANDROID
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;
using StardewValley;
using StardewValley.Audio;

namespace StardewModdingAPI.AndroidRuntime.Audio;

/// <summary>
/// Static compatibility adapters bridging desktop <see cref="IAudioEngine"/>, <see cref="ISoundBank"/>,
/// and <see cref="ICue"/> APIs to Android's MonoGame audio stack.
/// </summary>
public static class AndroidAudioCompat
{
    internal const string AudioEngineGetCategoryIndexSig = "System.Int32 StardewValley.Audio.IAudioEngine::GetCategoryIndex(System.String)";
    internal const string SoundBankAddCueSig = "System.Void StardewValley.ISoundBank::AddCue(Microsoft.Xna.Framework.Audio.CueDefinition)";
    internal const string SoundBankExistsSig = "System.Boolean StardewValley.ISoundBank::Exists(System.String)";
    internal const string CueGetVolumeSig = "System.Single StardewValley.ICue::get_Volume()";
    internal const string CueSetVolumeSig = "System.Void StardewValley.ICue::set_Volume(System.Single)";
    internal const string CueGetPitchSig = "System.Single StardewValley.ICue::get_Pitch()";
    internal const string CueSetPitchSig = "System.Void StardewValley.ICue::set_Pitch(System.Single)";
    internal const string CueGetIsPitchRpcSig = "System.Boolean StardewValley.ICue::get_IsPitchBeingControlledByRPC()";

    private static readonly FieldInfo? CategoriesField = AccessTools.Field(typeof(AudioEngine), "_categories");
    private static readonly FieldInfo? SoundBankField = AccessTools.Field(typeof(SoundBankWrapper), "soundBank");

    // Weakly associated per-cue state so disposed cues are reclaimed without leaking memory.
    private static readonly ConditionalWeakTable<ICue, StrongBox<float>> CueVolumes = new();
    private static readonly ConditionalWeakTable<ICue, StrongBox<float>> CuePitches = new();

    internal static readonly MethodInfo GetCategoryIndexMethod = AccessTools.Method(typeof(AndroidAudioCompat), nameof(GetCategoryIndex));
    internal static readonly MethodInfo AddCueMethod = AccessTools.Method(typeof(AndroidAudioCompat), nameof(AddCue));
    internal static readonly MethodInfo CueExistsMethod = AccessTools.Method(typeof(AndroidAudioCompat), nameof(CueExists));
    internal static readonly MethodInfo GetCueVolumeMethod = AccessTools.Method(typeof(AndroidAudioCompat), nameof(GetCueVolume));
    internal static readonly MethodInfo SetCueVolumeMethod = AccessTools.Method(typeof(AndroidAudioCompat), nameof(SetCueVolume));
    internal static readonly MethodInfo GetCuePitchMethod = AccessTools.Method(typeof(AndroidAudioCompat), nameof(GetCuePitch));
    internal static readonly MethodInfo SetCuePitchMethod = AccessTools.Method(typeof(AndroidAudioCompat), nameof(SetCuePitch));
    internal static readonly MethodInfo GetCueIsPitchRpcMethod = AccessTools.Method(typeof(AndroidAudioCompat), nameof(GetCueIsPitchControlledByRpc));

    public static SoundBank? UnwrapSoundBank(this SoundBankWrapper wrapper)
        => SoundBankField?.GetValue(wrapper) as SoundBank;

    public static int GetCategoryIndex(this IAudioEngine audioEngine, string categoryName)
    {
        switch (audioEngine)
        {
            case AudioEngineWrapper wrapper:
                try
                {
                    if (CategoriesField?.GetValue(wrapper.Engine) is AudioCategory[] categories)
                    {
                        for (int i = 0; i < categories.Length; i++)
                        {
                            if (categories[i].Name == categoryName)
                                return i;
                        }
                    }
                }
                catch (Exception ex)
                {
                    SCore.Instance?.SMAPIMonitor?.Log(ex.GetLogSummary(), LogLevel.Trace);
                }
                return -1;

            case DummyAudioEngine:
                return -1;

            default:
                MethodInfo? method = AccessTools.Method(audioEngine.GetType(), "GetCategoryIndex", [typeof(string)]);
                return method?.Invoke(audioEngine, [categoryName]) is int idx ? idx : -1;
        }
    }

    public static void AddCue(this ISoundBank soundBank, CueDefinition cue)
    {
        if (soundBank is SoundBankWrapper wrapper)
        {
            wrapper.UnwrapSoundBank()?.AddCue(cue);
            return;
        }

        AccessTools.Method(soundBank.GetType(), "AddCue", [typeof(CueDefinition)])?.Invoke(soundBank, [cue]);
    }

    public static bool CueExists(this ISoundBank soundBank, string cueName)
    {
        return soundBank switch
        {
            SoundBankWrapper wrapper => wrapper.UnwrapSoundBank()?.Exists(cueName) == true,
            DummySoundBank => true,
            _ => AccessTools.Method(soundBank.GetType(), "Exists", [typeof(string)])?.Invoke(soundBank, [cueName]) is true
        };
    }

    public static float GetCueVolume(this ICue cue)
    {
        if (cue is CueWrapper or DummyCue)
            return CueVolumes.GetValue(cue, static _ => new StrongBox<float>(1f)).Value;

        return AccessTools.Property(cue.GetType(), "Volume")?.GetValue(cue) is float value ? value : 1f;
    }

    public static void SetCueVolume(this ICue cue, float volume)
    {
        if (cue is CueWrapper or DummyCue)
        {
            CueVolumes.GetValue(cue, static _ => new StrongBox<float>(1f)).Value = volume;
            return;
        }

        AccessTools.Property(cue.GetType(), "Volume")?.SetValue(cue, volume);
    }

    public static float GetCuePitch(this ICue cue)
    {
        return cue switch
        {
            DummyCue => 0f,
            CueWrapper => CuePitches.GetValue(cue, static _ => new StrongBox<float>(0f)).Value,
            _ => AccessTools.Property(cue.GetType(), "Pitch")?.GetValue(cue) is float value ? value : 0f
        };
    }

    public static void SetCuePitch(this ICue cue, float pitch)
    {
        if (cue is CueWrapper or DummyCue)
        {
            CuePitches.GetValue(cue, static _ => new StrongBox<float>(0f)).Value = pitch;
            return;
        }

        AccessTools.Property(cue.GetType(), "Pitch")?.SetValue(cue, pitch);
    }

    public static bool GetCueIsPitchControlledByRpc(this ICue cue)
        => false;
}
#endif
