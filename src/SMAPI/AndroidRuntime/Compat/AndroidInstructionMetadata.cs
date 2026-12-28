#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI.AndroidRuntime.Audio;
using StardewModdingAPI.AndroidRuntime.Compat.Rewriters;
using StardewModdingAPI.AndroidRuntime.Compat.Shims;
using StardewModdingAPI.Framework.ModLoading;
using StardewModdingAPI.Framework.ModLoading.Rewriters;
using StardewModdingAPI.Framework.ModLoading.Rewriters.StardewValley_1_6;
using StardewValley;
using StardewValley.Menus;

namespace StardewModdingAPI.AndroidRuntime.Compat;

/// <summary>Central registry of Android-specific CIL rewrite facades, type maps, and instruction handlers.</summary>
internal static class AndroidInstructionMetadata
{
    /// <summary>Register Android compatibility facades and type aliases on SMAPI's <see cref="ReplaceReferencesRewriter"/>.</summary>
    public static ReplaceReferencesRewriter RegisterAndroidFacades(this ReplaceReferencesRewriter rewriter)
    {
        Type menuBridge = typeof(MenuWithInventoryCompat);
        Type gameBridge = typeof(Game1Facade);
        const string Menu = "StardewValley.Menus.MenuWithInventory";
        const string GamePadField = "System.Boolean StardewValley.Game1::gamePadControlsImplemented";

        return rewriter
            .MapMethod($"StardewValley.Item {Menu}::get_heldItem()", menuBridge, nameof(MenuWithInventoryCompat.GetHeldItem))
            .MapMethod($"System.Void {Menu}::set_heldItem(StardewValley.Item)", menuBridge, nameof(MenuWithInventoryCompat.SetHeldItem))
            .MapMethod($"System.Void {Menu}::DropHeldItem()", menuBridge, nameof(MenuWithInventoryCompat.DropHeldItem))
            .MapMethod($"StardewValley.Menus.ItemExitBehavior {Menu}::get_HeldItemExitBehavior()", menuBridge, nameof(MenuWithInventoryCompat.GetHeldItemExitBehavior))
            .MapMethod($"System.Void {Menu}::set_HeldItemExitBehavior(StardewValley.Menus.ItemExitBehavior)", menuBridge, nameof(MenuWithInventoryCompat.SetHeldItemExitBehavior))
            .MapMethod($"System.Boolean {Menu}::get_AllowExitWithHeldItem()", menuBridge, nameof(MenuWithInventoryCompat.GetAllowExitWithHeldItem))
            .MapMethod($"System.Void {Menu}::set_AllowExitWithHeldItem(System.Boolean)", menuBridge, nameof(MenuWithInventoryCompat.SetAllowExitWithHeldItem))
            .MapFieldAccess($"StardewValley.Menus.ItemExitBehavior {Menu}::HeldItemExitBehavior",
                AccessTools.Method(menuBridge, nameof(MenuWithInventoryCompat.GetHeldItemExitBehavior)),
                AccessTools.Method(menuBridge, nameof(MenuWithInventoryCompat.SetHeldItemExitBehavior)))
            .MapFieldAccess($"System.Boolean {Menu}::AllowExitWithHeldItem",
                AccessTools.Method(menuBridge, nameof(MenuWithInventoryCompat.GetAllowExitWithHeldItem)),
                AccessTools.Method(menuBridge, nameof(MenuWithInventoryCompat.SetAllowExitWithHeldItem)))
            .MapMethod("System.Boolean StardewValley.Game1::get_gamePadControlsImplemented()", gameBridge, nameof(Game1Facade.GetGamePadControlsImplemented), [typeof(Game1)])
            .MapMethod("System.Void StardewValley.Game1::set_gamePadControlsImplemented(System.Boolean)", gameBridge, nameof(Game1Facade.SetGamePadControlsImplemented), [typeof(Game1), typeof(bool)])
            .MapFieldAccess(GamePadField,
                AccessTools.Method(gameBridge, nameof(Game1Facade.GetGamePadControlsImplemented), [typeof(Game1)]),
                AccessTools.Method(gameBridge, nameof(Game1Facade.SetGamePadControlsImplemented), [typeof(Game1), typeof(bool)]))
            .MapFieldAccess(GamePadField,
                AccessTools.Method(gameBridge, nameof(Game1Facade.GetGamePadControlsImplemented), Type.EmptyTypes),
                AccessTools.Method(gameBridge, nameof(Game1Facade.SetGamePadControlsImplemented), [typeof(bool)]), isStatic: true)
            .MapAndroidBaseConstructors()
            .MapType("StardewValley.Menus.ShopMenu/ShopTabClickableTextureComponent", typeof(ShopTabComponentCompat))
            .MapType("StardewValley.Menus.ShopMenu/ShopCachedTheme", typeof(ShopCachedThemeCompat))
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
            .MapType(typeof(KeyEventHandler).FullName!, typeof(KeyEventHandler))
            .MapType(typeof(CharacterEventArgs).FullName!, typeof(CharacterEventArgs))
            .MapType(typeof(CharEnteredHandler).FullName!, typeof(CharEnteredHandler))
            .MapType(typeof(InputKeyEventArgs).FullName!, typeof(InputKeyEventArgs))
            .MapMethod(
                "System.Void StardewValley.Menus.CollectionsPage::.ctor(System.Int32,System.Int32,System.Int32,System.Int32)",
                typeof(DesktopMiscCompatShims),
                nameof(DesktopMiscCompatShims.CreateCollectionsPage)
            )
            .MapMethod(
                "System.Void StardewValley.Menus.SkillsPage::.ctor(System.Int32,System.Int32,System.Int32,System.Int32)",
                typeof(DesktopMiscCompatShims),
                nameof(DesktopMiscCompatShims.CreateSkillsPage)
            )
            .MapType("StardewValley.Game1/BundleType", typeof(StardewValley.BundleType))
            .MapType("StardewValley.Game1/MineChestType", typeof(MineChestType))
            .MapType("StardewValley.Menus.CarpenterMenu/CarpentryAction", typeof(CarpenterMenuCompat.CarpentryAction))
            .MapType("StardewValley.Menus.ItemGrabMenu/TransferredItemSprite", typeof(TransferredItemSprite));
    }

    private static ReplaceReferencesRewriter MapAndroidBaseConstructors(this ReplaceReferencesRewriter rewriter)
    {
        Type[] itemGrabParameters = typeof(ItemGrabMenuCompat).GetConstructors().Single().GetParameters().Select(parameter => parameter.ParameterType).ToArray();
        Type[] mobileItemGrabParameters = [
            ..itemGrabParameters[..15],
            typeof(object), typeof(int), typeof(int), typeof(ItemGrabMenu.behaviorOnMobileItemChange), typeof(bool),
            typeof(ItemGrabMenu.behaviorOnItemAddtoItemsToGrab), typeof(bool), typeof(ItemGrabMenu.behaviorOnTapClose),
            typeof(object), typeof(bool)
        ];
        var setExitState = AccessTools.Method(typeof(MenuWithInventoryCompat), nameof(MenuWithInventoryCompat.SetExitState));
        Type[] npcPrefix = [typeof(AnimatedSprite), typeof(Vector2), typeof(string), typeof(int), typeof(string)];

        return rewriter
            .MapBaseConstructor(typeof(GameMenu), [typeof(int), typeof(int), typeof(bool)], [typeof(int), typeof(int)], [0, 1])
            .MapBaseConstructor(typeof(MenuWithInventory),
                [typeof(InventoryMenu.highlightThisItem), typeof(bool), typeof(bool), typeof(int), typeof(int), typeof(int), typeof(ItemExitBehavior), typeof(bool)],
                [typeof(InventoryMenu.highlightThisItem), typeof(bool), typeof(bool), typeof(int), typeof(int), typeof(int), typeof(int)],
                [0, 1, 2, -1, -1, -1, -1], initialize: (setExitState, [6, 7]))
            .MapBaseConstructor(typeof(ItemGrabMenu), itemGrabParameters, mobileItemGrabParameters,
                [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, -1, -1, -1, -1, -1, -1, -1, -1, 15, 17],
                initialize: (setExitState, [16, 17]))
            .MapBaseConstructor(typeof(DialogueBox), [typeof(string), typeof(List<Response>), typeof(int)],
                [typeof(string), typeof(Response[]), typeof(int)], [0, 1, 2],
                conversion: (1, AccessTools.Method(typeof(List<Response>), nameof(List<Response>.ToArray))))
            .MapBaseConstructor(typeof(NPC), [..npcPrefix, typeof(bool), typeof(Dictionary<int, int[]>), typeof(Texture2D)],
                [..npcPrefix, typeof(bool), typeof(Texture2D)], [0, 1, 2, 3, 4, 5, 7])
            .MapBaseConstructor(typeof(NPC), [..npcPrefix, typeof(Dictionary<int, int[]>), typeof(Texture2D), typeof(bool), typeof(string)],
                [..npcPrefix, typeof(Texture2D), typeof(bool)], [0, 1, 2, 3, 4, 6, 7],
                initialize: (AccessTools.Method(typeof(NpcFacade), nameof(NpcFacade.ApplySyncedPortrait)), [8]));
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
        var drawWithContext = AccessTools.Method(typeof(OptionsElementCompat), nameof(OptionsElementCompat.DrawWithContext));
        const string Draw4Args = "(Microsoft.Xna.Framework.Graphics.SpriteBatch,System.Int32,System.Int32,StardewValley.Menus.IClickableMenu)";

        return new AndroidMethodRedirectHandler()
            .RedirectMethod(OptionsElementCompat.DesktopDrawSignature, drawWithContext)
            .RedirectMethod($"System.Void StardewValley.Menus.OptionsButton::draw{Draw4Args}", drawWithContext)
            .RedirectMethod($"System.Void StardewValley.Menus.OptionsCheckbox::draw{Draw4Args}", drawWithContext)
            .RedirectMethod($"System.Void StardewValley.Menus.OptionsDropDown::draw{Draw4Args}", drawWithContext)
            .RedirectMethod($"System.Void StardewValley.Menus.OptionsInputListener::draw{Draw4Args}", drawWithContext)
            .RedirectMethod($"System.Void StardewValley.Menus.OptionsPlusMinus::draw{Draw4Args}", drawWithContext)
            .RedirectMethod($"System.Void StardewValley.Menus.OptionsPlusMinusButton::draw{Draw4Args}", drawWithContext)
            .RedirectMethod($"System.Void StardewValley.Menus.OptionsSlider::draw{Draw4Args}", drawWithContext)
            .RedirectMethod($"System.Void StardewValley.Menus.OptionsTextEntry::draw{Draw4Args}", drawWithContext)
            .RedirectMethod(
                "StardewValley.Menus.ShopMenu/ShopCachedTheme StardewValley.Menus.ShopMenu::get_VisualTheme()",
                AccessTools.Method(typeof(ShopMenuCompat), nameof(ShopMenuCompat.GetVisualTheme))
            )
            .RedirectMethod(
                $"{typeof(ShopCachedThemeCompat).FullName} StardewValley.Menus.ShopMenu::get_VisualTheme()",
                AccessTools.Method(typeof(ShopMenuCompat), nameof(ShopMenuCompat.GetVisualTheme))
            )
            .RedirectMethod(
                "System.Void StardewValley.Menus.ShopMenu::SetVisualTheme(StardewValley.GameData.Shops.ShopThemeData)",
                AccessTools.Method(typeof(ShopMenuCompat), nameof(ShopMenuCompat.SetVisualTheme))
            )
            .RedirectMethod(
                "System.Void StardewValley.Menus.ShopMenu::updatePosition()",
                AccessTools.Method(typeof(ShopMenuCompat), nameof(ShopMenuCompat.UpdatePosition))
            )
            .RedirectMethod(
                "System.Void StardewValley.Menus.ShopMenu::updateSaleButtonNeighbors()",
                AccessTools.Method(typeof(ShopMenuCompat), nameof(ShopMenuCompat.UpdateSaleButtonNeighbors))
            )
            .RedirectMethod(
                "System.Collections.Generic.List`1<System.String> StardewValley.Menus.CraftingPage::GetRecipesToDisplay()",
                AccessTools.Method(typeof(DesktopMiscCompatShims), nameof(DesktopMiscCompatShims.GetRecipesToDisplay))
            )
            .RedirectMethod(
                "System.Void StardewValley.Objects.Trinkets.Trinket::OnDamageMonster(StardewValley.Farmer,StardewValley.Monsters.Monster,System.Int32,System.Boolean,System.Boolean)",
                AccessTools.Method(typeof(DesktopMiscCompatShims), nameof(DesktopMiscCompatShims.TrinketOnDamageMonster))
            )
            .RedirectMethod(
                "System.Void StardewValley.Objects.Trinkets.TrinketEffect::OnDamageMonster(StardewValley.Farmer,StardewValley.Monsters.Monster,System.Int32,System.Boolean,System.Boolean)",
                AccessTools.Method(typeof(DesktopMiscCompatShims), nameof(DesktopMiscCompatShims.TrinketEffectOnDamageMonster))
            )
            .RedirectMethod(
                "System.Void StardewValley.Objects.Trinkets.FairyBoxTrinketEffect::OnDamageMonster(StardewValley.Farmer,StardewValley.Monsters.Monster,System.Int32,System.Boolean,System.Boolean)",
                AccessTools.Method(typeof(DesktopMiscCompatShims), nameof(DesktopMiscCompatShims.FairyBoxOnDamageMonster))
            )
            .RedirectMethod(
                "System.Single StardewValley.Menus.ProfileItem::HandleLayout(System.Single,Microsoft.Xna.Framework.Rectangle,System.Int32)",
                AccessTools.Method(typeof(DesktopMiscCompatShims), nameof(DesktopMiscCompatShims.ProfileItemHandleLayout))
            )
            .RedirectMethod(
                "System.Single StardewValley.Menus.PI_ItemList::HandleLayout(System.Single,Microsoft.Xna.Framework.Rectangle,System.Int32)",
                AccessTools.Method(typeof(DesktopMiscCompatShims), nameof(DesktopMiscCompatShims.PiItemListHandleLayout))
            )
            .RedirectMethod(
                "System.Int32 StardewValley.Menus.ShippingMenu::getCategoryIndexForObject(StardewValley.Item)",
                AccessTools.Method(typeof(DesktopMiscCompatShims), nameof(DesktopMiscCompatShims.ShippingMenuGetCategoryIndex))
            )
            .RedirectMethod(
                "System.Void StardewValley.KeyboardInput::add_CharEntered(StardewValley.CharEnteredHandler)",
                AccessTools.Method(typeof(PlatformApiShims), nameof(PlatformApiShims.IgnoreCharEnteredEvent))
            )
            .RedirectMethod(
                "System.Void StardewValley.KeyboardInput::remove_CharEntered(StardewValley.CharEnteredHandler)",
                AccessTools.Method(typeof(PlatformApiShims), nameof(PlatformApiShims.IgnoreCharEnteredEvent))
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
                "System.Void StardewValley.KeyboardInput::add_KeyDown(StardewValley.KeyEventHandler)",
                AccessTools.Method(typeof(PlatformApiShims), nameof(PlatformApiShims.IgnoreKeyboardKeyEvent))
            )
            .RedirectMethod(
                "System.Void StardewValley.KeyboardInput::remove_KeyDown(StardewValley.KeyEventHandler)",
                AccessTools.Method(typeof(PlatformApiShims), nameof(PlatformApiShims.IgnoreKeyboardKeyEvent))
            )
            .RedirectMethod(
                LetterViewerMenuCompat.OnPageChangeSignature,
                LetterViewerMenuCompat.OnPageChangeNoOpMethod
            )
            .TransformCallsOnType("Force.DeepCloner.DeepClonerExtensions", PlatformApiShims.TryRewriteDeepCloner)
            .TransformCallsOnType("Netcode.NetVersion", DesktopMiscCompatShims.TryRewriteNetVersionCtor)
            .TransformCallsOnType(typeof(GameWindow).FullName!, PlatformApiShims.TryRewriteGameWindow)
            .TransformCallsOnType(typeof(Texture2D).FullName!, Texture2DCompat.TryRewriteCall);
    }
}
#endif
