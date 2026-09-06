#if SMAPI_FOR_ANDROID
using StardewModdingAPI.AndroidRuntime.Host;

namespace StardewModdingAPI.Mobile;

/// <summary>Public compatibility forwarder for third-party Android virtual keyboard mods.</summary>
public static class MobileCommandTool
{
    public static void SendCommand(string command)
        => AndroidConsoleInputBridge.EnqueueLine(command);
}

/// <summary>Public compatibility forwarder for third-party Android virtual keyboard mods.</summary>
public static class MobileInputTool
{
    public static void OverrideButton(SButton sButton, bool setDown)
        => AndroidConsoleInputBridge.OverrideButton(sButton, setDown);
}
#endif
