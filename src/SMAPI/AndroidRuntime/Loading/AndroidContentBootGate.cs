#if SMAPI_FOR_ANDROID
using System;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using StardewModdingAPI.Framework;
using StardewModdingAPI.AndroidRuntime.Audio;
using StardewModdingAPI.Internal;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Loading;

/// <summary>Drives Stardew Valley's incremental Android content loader within a per-frame time budget.</summary>
internal static class AndroidContentBootGate
{
    internal enum ContentState
    {
        Pending,
        Loading,
        Loaded
    }

    private const double FrameBudgetMs = 12.0;

    private static readonly FieldInfo SerializersReadyField = AccessTools.Field(typeof(Game1), "FinishedFirstInitSerializers");
    private static readonly FieldInfo ContentReadyField = AccessTools.Field(typeof(Game1), "FinishedFirstLoadContent");
    private static readonly FieldInfo SoundsReadyField = AccessTools.Field(typeof(Game1), "FinishedFirstInitSounds");
    private static readonly FieldInfo IncrementalDoneField = AccessTools.Field(typeof(Game1), "FinishedIncrementalLoad");
    private static readonly MethodInfo AfterLoadContentMethod = AccessTools.Method(typeof(Game1), "AfterLoadContent");

    private static bool customContentFinished;
    private static int tickCount;

    public static ContentState State { get; private set; } = ContentState.Pending;

    public static bool IsLoaded => State == ContentState.Loaded;

    internal static void StepIncrementalLoad()
    {
        tickCount++;
        if (tickCount == 1)
        {
            State = ContentState.Loading;
            Game1.CueModification = new AndroidAudioCueManager();
        }

        if (!customContentFinished && SGame.LoadContentEnumerator is { } enumerator)
        {
            long start = Stopwatch.GetTimestamp();
            do
            {
                if (!enumerator.MoveNext())
                {
                    ContentReadyField.SetValue(null, true);
                    customContentFinished = true;
                    break;
                }
            } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < FrameBudgetMs);
        }

        bool serializersDone = SerializersReadyField.GetValue(null) is true;
        bool contentDone = ContentReadyField.GetValue(null) is true;
        bool soundsDone = SoundsReadyField.GetValue(null) is true;

        if (contentDone && soundsDone && serializersDone && customContentFinished)
        {
            IncrementalDoneField.SetValue(null, true);
            SGame.LoadContentEnumerator = null;
            try
            {
                AfterLoadContentMethod.Invoke(Game1.game1, null);
            }
            catch (Exception ex)
            {
                Exception cause = (ex as TargetInvocationException)?.InnerException ?? ex;
                SCore.Instance.SMAPIMonitor.Log($"Android Game1.AfterLoadContent failed: {cause.GetLogSummary()}", LogLevel.Error);

                if (Game1.gameMode == 0)
                {
                    try
                    {
                        if (Game1.activeClickableMenu is null)
                            Game1.setGameMode(0);

                        Game1.loadTitleTexture();
                    }
                    catch (Exception recoveryError)
                    {
                        SCore.Instance.SMAPIMonitor.Log($"Android title screen recovery failed: {recoveryError.GetLogSummary()}", LogLevel.Error);
                    }
                }
            }
            finally
            {
                State = ContentState.Loaded;
                (SGame.game1 as SGame)?.OnAndroidContentLoaded();
            }
        }
    }
}
#endif
