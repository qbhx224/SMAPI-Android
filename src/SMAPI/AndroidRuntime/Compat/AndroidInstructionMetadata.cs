#if SMAPI_FOR_ANDROID
using System.Collections.Generic;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI.AndroidRuntime.Audio;
using StardewModdingAPI.AndroidRuntime.Compat.Rewriters;
using StardewModdingAPI.AndroidRuntime.Compat.Shims;
using StardewModdingAPI.Framework.ModLoading;
using StardewModdingAPI.Framework.ModLoading.Rewriters;
using StardewValley;
using StardewValley.Menus;

namespace StardewModdingAPI.AndroidRuntime.Compat;

/// <summary>Central registry of Android-specific CIL rewrite facades, type maps, and instruction handlers.</summary>
internal static class AndroidInstructionMetadata
{
    /// <summary>Register Android compatibility facades and type aliases on SMAPI's <see cref="ReplaceReferencesRewriter"/>.</summary>
    public static ReplaceReferencesRewriter RegisterAndroidFacades(this ReplaceReferencesRewriter rewriter)
    {
        return rewriter
            .MapType("StardewValley.Menus.ShopMenu/ShopTabClickableTextureComponent", typeof(ShopTabComponentCompat))
            .MapFacade<GameMenu, GameMenuCompat>()
            .MapFacade<LoadGameMenu, LoadGameMenuCompat>()
            .MapFacade<MenuWithInventory, MenuWithInventoryCompat>()
            .MapFacade<IClickableMenu, ClickableMenuCompat>()
            .MapFacade<SaveGame, SaveGameCompat>()
            .MapFacade<ItemGrabMenu, ItemGrabMenuCompat>()
            .MapFacade<InventoryPage, InventoryPageCompat>()
            .MapFacade<Toolbar, ToolbarCompat>()
            .MapFacade<OptionsPage, OptionsPageCompat>()
            .MapFacade<SocialPage, SocialPageCompat>()
            .MapFacade<OptionsDropDown, OptionsDropDownCompat>()
            .MapType("Microsoft.Xna.Framework.Audio.OggStreamSoundEffect", typeof(AndroidOggStreamEffect))
            .MapMethod(
                $"System.Void {typeof(AndroidOggStreamEffect).FullName}::.ctor(System.String)",
                typeof(AndroidOggStreamEffect),
                nameof(AndroidOggStreamEffect.CreateFromFile),
                [typeof(string)]
            )
            .MapType(typeof(KeyboardInput).FullName!, typeof(KeyboardInput))
            .MapType(typeof(KeyEventArgs).FullName!, typeof(KeyEventArgs))
            .MapType(typeof(InputKeyEventArgs).FullName!, typeof(InputKeyEventArgs))
            .MapType("StardewValley.Game1/BundleType", typeof(StardewValley.BundleType))
            .MapType("StardewValley.Game1/MineChestType", typeof(MineChestType))
            .MapType("StardewValley.Menus.CarpenterMenu/CarpentryAction", typeof(CarpenterMenuCompat.CarpentryAction))
            .MapType("StardewValley.Menus.ItemGrabMenu/TransferredItemSprite", typeof(TransferredItemSprite));
    }

    /// <summary>Create Android instruction handlers executed before heuristic rewriters.</summary>
    public static IEnumerable<IInstructionHandler> CreatePreHeuristicHandlers()
    {
        yield return new CarpenterMenuRewriter();
        yield return new AndroidMenuCompatRewriter();
    }

    /// <summary>Create the table-driven Android method redirect and call-transform handler.</summary>
    public static IInstructionHandler CreateMethodRedirectHandler()
    {
        return new AndroidMethodRedirectHandler()
            .RedirectMethod(
                OptionsElementCompat.DesktopDrawSignature,
                AccessTools.Method(typeof(OptionsElementCompat), nameof(OptionsElementCompat.DrawWithContext))
            )
            .RedirectMethod(AndroidAudioCompat.AudioEngineGetCategoryIndexSig, AndroidAudioCompat.GetCategoryIndexMethod)
            .RedirectMethod(AndroidAudioCompat.SoundBankAddCueSig, AndroidAudioCompat.AddCueMethod)
            .RedirectMethod(AndroidAudioCompat.CueGetVolumeSig, AndroidAudioCompat.GetCueVolumeMethod)
            .RedirectMethod(AndroidAudioCompat.CueSetVolumeSig, AndroidAudioCompat.SetCueVolumeMethod)
            .RedirectMethod(AndroidAudioCompat.CueGetPitchSig, AndroidAudioCompat.GetCuePitchMethod)
            .RedirectMethod(AndroidAudioCompat.CueSetPitchSig, AndroidAudioCompat.SetCuePitchMethod)
            .RedirectMethod(AndroidAudioCompat.CueGetIsPitchRpcSig, AndroidAudioCompat.GetCueIsPitchRpcMethod)
            .RedirectMethod(AndroidAudioCompat.SoundBankExistsSig, AndroidAudioCompat.CueExistsMethod)
            .RedirectMethod(
                "SkiaSharp.SKSurface SkiaSharp.SKSurface::Create(System.Int32,System.Int32,SkiaSharp.SKColorType,SkiaSharp.SKAlphaType)",
                AccessTools.Method(typeof(SkiaSharpCompat), nameof(SkiaSharpCompat.CreateSurface))
            )
            .RedirectMethod(
                "SkiaSharp.SKSurface SkiaSharp.SKSurface::Create(System.Int32,System.Int32,SkiaSharp.SKColorType,SkiaSharp.SKAlphaType,SkiaSharp.SKSurfaceProperties)",
                AccessTools.Method(typeof(SkiaSharpCompat), nameof(SkiaSharpCompat.CreateSurfaceWithProps))
            )
            .RedirectMethod(
                "System.Void StardewValley.KeyEventHandler::.ctor(System.Object,System.IntPtr)",
                AccessTools.Method(typeof(PlatformApiShims), nameof(PlatformApiShims.IgnoreKeyEventHandlerCtor))
            )
            .RedirectMethod(
                LetterViewerMenuCompat.OnPageChangeSignature,
                LetterViewerMenuCompat.OnPageChangeNoOpMethod
            )
            .TransformCallsOnType("Force.DeepCloner.DeepClonerExtensions", PlatformApiShims.TryRewriteDeepCloner)
            .TransformCallsOnType(typeof(GameWindow).FullName!, PlatformApiShims.TryRewriteGameWindow)
            .TransformCallsOnType("StardewValley.KeyboardInput", PlatformApiShims.TryRewriteKeyboardInput)
            .TransformCallsOnType(typeof(Texture2D).FullName!, Texture2DCompat.TryRewriteCall);
    }
}
#endif
