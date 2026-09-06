#if SMAPI_FOR_ANDROID
using Microsoft.Xna.Framework;
using StardewModdingAPI.AndroidRuntime.Loop;
using StardewModdingAPI.Enums;
using StardewModdingAPI.Framework;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Loading;

/// <summary>Advances Stardew Valley's save-loading enumerator across Android game ticks and raises SMAPI load stages.</summary>
internal static class AndroidSaveLoadScheduler
{
    private static Monitor? activeMonitor;

    internal static void Begin()
    {
        activeMonitor = SCore.Instance.SMAPIMonitor as Monitor;
        activeMonitor?.Log("Advancing Android save loader on game loop.", Monitor.ContextLogLevel);
        AndroidGameLoopHost.RegisterTick(StepSaveLoader);
    }

    private static bool StepSaveLoader(GameTime gameTime)
    {
        Game1.game1.UpdateTitleScreenDuringLoadingMode();
        SCore core = SCore.Instance;

        int? step = Game1.currentLoader?.Current;
        switch (step)
        {
            case 20 when Context.LoadStage != LoadStage.SaveParsed && SaveGame.loaded is not null:
                core.OnLoadStageChanged(LoadStage.SaveParsed);
                break;

            case 36:
                core.OnLoadStageChanged(LoadStage.SaveLoadedBasicInfo);
                break;

            case 50:
                core.OnLoadStageChanged(LoadStage.SaveLoadedLocations);
                break;

            default:
                if (Game1.gameMode == Game1.playingGameMode)
                    core.OnLoadStageChanged(LoadStage.Preloaded);
                break;
        }

        if (step is null)
        {
            activeMonitor?.Log("Android save loader completed.", Monitor.ContextLogLevel);
            AndroidGameLoopHost.UnregisterTick(StepSaveLoader);
            return false;
        }

        return true;
    }
}
#endif
