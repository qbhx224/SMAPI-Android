#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Concurrent;
using StardewModdingAPI.Framework.Input;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Host;

/// <summary>In-process console command queue and virtual button injection bridge for Android.</summary>
internal static class AndroidConsoleInputBridge
{
    private static readonly BlockingCollection<string> CommandQueue = new(new ConcurrentQueue<string>());

    public static void EnqueueLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        try
        {
            CommandQueue.Add(line);
        }
        catch (InvalidOperationException)
        {
            // queue closed during shutdown
        }
    }

    public static string ReadLineBlocking()
    {
        try
        {
            return CommandQueue.Take();
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    public static void OverrideButton(SButton button, bool isPressed)
    {
        if (Game1.input is SInputState input)
            input.OverrideButton(button, isPressed);
    }
}
#endif
