#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI.Framework.ModLoading.Framework;
using StardewModdingAPI.Framework.ModLoading.Rewriters;
using StardewValley;
using StardewValley.Menus;

namespace StardewModdingAPI.AndroidRuntime.Compat.Shims;

/// <summary>Bridges desktop <see cref="GameMenu"/> constructor overloads to Android.</summary>
public class GameMenuCompat : GameMenu, IRewriteFacade
{
    public GameMenuCompat(int startingTab, int extra = -1, bool playOpeningSound = true)
        : base(startingTab, extra)
    {
    }
}

/// <summary>Exposes <see cref="LoadGameMenu.currentItemIndex"/> for rewritten desktop mods.</summary>
public class LoadGameMenuCompat : LoadGameMenu, IRewriteFacade
{
    private LoadGameMenuCompat()
        : base()
    {
        RewriteHelper.ThrowFakeConstructorCalled();
    }

    public new int currentItemIndex
    {
        get => base.currentItemIndex;
        set => base.currentItemIndex = value;
    }
}

/// <summary>Bridges desktop <see cref="MenuWithInventory"/> held-item lifecycle and constructor signature to Android.</summary>
[HarmonyPatch]
public class MenuWithInventoryCompat : MenuWithInventory, IRewriteFacade
{
    private static readonly ConditionalWeakTable<MenuWithInventory, ExitState> ExitStates = new();

    private sealed class ExitState
    {
        public ItemExitBehavior Behavior = ItemExitBehavior.ReturnToPlayer;
        public bool AllowExitWithHeldItem;
    }

    public static Item? GetHeldItem(MenuWithInventory menu) => menu.heldItem;

    public static void SetHeldItem(MenuWithInventory menu, Item? value)
    {
        if (menu is null)
            throw new NullReferenceException();
        value?.onDetachedFromParent();
        menu.heldItem = value;
    }

    public static ItemExitBehavior GetHeldItemExitBehavior(MenuWithInventory menu)
        => ExitStates.TryGetValue(menu, out ExitState? state) ? state.Behavior : ItemExitBehavior.ReturnToPlayer;

    public static void SetHeldItemExitBehavior(MenuWithInventory menu, ItemExitBehavior value)
        => ExitStates.GetValue(menu, static _ => new ExitState()).Behavior = value;

    public static bool GetAllowExitWithHeldItem(MenuWithInventory menu)
        => ExitStates.TryGetValue(menu, out ExitState? state) && state.AllowExitWithHeldItem;

    public static void SetAllowExitWithHeldItem(MenuWithInventory menu, bool value)
        => ExitStates.GetValue(menu, static _ => new ExitState()).AllowExitWithHeldItem = value;

    public static void SetExitState(MenuWithInventory menu, ItemExitBehavior behavior, bool allowExit)
    {
        ExitState state = ExitStates.GetValue(menu, static _ => new ExitState());
        state.Behavior = behavior;
        state.AllowExitWithHeldItem = allowExit;
    }

    public MenuWithInventoryCompat(
        InventoryMenu.highlightThisItem? highlighterMethod = null,
        bool okButton = false,
        bool trashCan = false,
        int inventoryXOffset = 0,
        int inventoryYOffset = 0,
        int menuOffsetHack = 0,
        ItemExitBehavior heldItemExitBehavior = ItemExitBehavior.ReturnToPlayer,
        bool allowExitWithHeldItem = false)
        : base(highlighterMethod, okButton, trashCan)
    {
        SetExitState(this, heldItemExitBehavior, allowExitWithHeldItem);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(MenuWithInventory), MethodType.Constructor, [typeof(InventoryMenu.highlightThisItem), typeof(bool), typeof(bool), typeof(int), typeof(int), typeof(int), typeof(int)])]
    private static void EnsureTrashCanInitialized(MenuWithInventory __instance, bool trashCan)
    {
        if (!trashCan || __instance.trashCan is not null)
            return;

        __instance.trashCan = new ClickableTextureComponent(
            new Rectangle(__instance.xPositionOnScreen + __instance.width + 4, __instance.yPositionOnScreen + __instance.height - 192 - 32 - borderWidth - 104, 64, 104),
            Game1.mouseCursors,
            new Rectangle(564 + (Game1.player?.trashCanLevel ?? 0) * 18, 102, 18, 26),
            4f
        )
        {
            myID = 5948,
            downNeighborID = 4857,
            leftNeighborID = 12,
            upNeighborID = 106
        };
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(MenuWithInventory), nameof(readyToClose))]
    private static void AllowCloseWithHeldItem(MenuWithInventory __instance, ref bool __result)
    {
        __result |= GetAllowExitWithHeldItem(__instance);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(IClickableMenu), nameof(cleanupBeforeExit))]
    private static void BeforeCleanup(IClickableMenu __instance)
    {
        if (__instance is MenuWithInventory menu && ExitStates.TryGetValue(menu, out ExitState? state))
            RescueHeldItemOnExit(menu, state.Behavior);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(IClickableMenu), nameof(emergencyShutDown))]
    private static void BeforeEmergencyShutdown(IClickableMenu __instance)
        => BeforeCleanup(__instance);

    private static void RescueHeldItemOnExit(MenuWithInventory menu, ItemExitBehavior behavior)
    {
        if (menu.heldItem is not { } item)
            return;

        switch (behavior)
        {
            case ItemExitBehavior.ReturnToPlayer:
                SetHeldItem(menu, Game1.player.addItemToInventory(item));
                break;
            case ItemExitBehavior.ReturnToMenu:
                SetHeldItem(menu, menu.inventory.tryToAddItem(item));
                break;
            case ItemExitBehavior.Discard:
                SetHeldItem(menu, null);
                break;
        }

        DropHeldItem(menu);
    }

    public static void DropHeldItem(MenuWithInventory menu)
    {
        if (menu.heldItem is not { } item)
            return;

        Game1.playSound("throwDownITem");
        Game1.createItemDebris(item, Game1.player.getStandingPosition(), Game1.player.FacingDirection);
        menu.inventory.onAddItem?.Invoke(item, Game1.player);
        SetHeldItem(menu, null);
    }
}

/// <summary>Bridges desktop <see cref="IClickableMenu.drawToolTip"/> overload including <c>additionalCraftMaterials</c>.</summary>
internal class ClickableMenuCompat : IClickableMenu, IRewriteFacade
{
    public static void drawToolTip(
        SpriteBatch b,
        string hoverText,
        string hoverTitle,
        Item? hoveredItem,
        bool heldItem = false,
        int healAmountToDisplay = -1,
        int currencySymbol = 0,
        string? extraItemToShowIndex = null,
        int extraItemToShowAmount = -1,
        CraftingRecipe? craftingIngredients = null,
        int moneyAmountToShowAtBottom = -1,
        IList<Item>? additionalCraftMaterials = null)
    {
        StardewValley.Object? edibleObj = hoveredItem as StardewValley.Object;
        bool isEdible = edibleObj is not null && edibleObj.edibility.Value != -300;
        string[]? buffIcons = isEdible && hoveredItem is not null && Game1.objectData.TryGetValue(hoveredItem.ItemId, out var data)
            ? GetBuffIcons(hoveredItem, data)
            : null;

        int offset = heldItem ? 40 : 0;
        drawHoverText(
            b,
            hoverText,
            Game1.smallFont,
            offset,
            offset,
            moneyAmountToShowAtBottom,
            hoverTitle,
            isEdible ? edibleObj!.edibility.Value : -1,
            buffIcons,
            hoveredItem,
            currencySymbol,
            extraItemToShowIndex,
            extraItemToShowAmount,
            -1,
            -1,
            1f,
            craftingIngredients,
            additional_craft_materials: additionalCraftMaterials
        );
    }
}

/// <summary>Bridges desktop 18-parameter <see cref="ItemGrabMenu"/> constructor to Android's mobile overload.</summary>
public class ItemGrabMenuCompat : ItemGrabMenu, IRewriteFacade
{
    public ItemGrabMenuCompat(
        IList<Item> inventory,
        bool reverseGrab,
        bool showReceivingMenu,
        InventoryMenu.highlightThisItem? highlightFunction,
        behaviorOnItemSelect? behaviorOnItemSelectFunction,
        string? message,
        behaviorOnItemSelect? behaviorOnItemGrab = null,
        bool snapToBottom = false,
        bool canBeExitedWithKey = false,
        bool playRightClickSound = true,
        bool allowRightClick = true,
        bool showOrganizeButton = false,
        int source = 0,
        Item? sourceItem = null,
        int whichSpecialButton = -1,
        object? context = null,
        ItemExitBehavior heldItemExitBehavior = ItemExitBehavior.ReturnToPlayer,
        bool allowExitWithHeldItem = false)
        : base(
            inventory,
            reverseGrab,
            showReceivingMenu,
            highlightFunction,
            behaviorOnItemSelectFunction,
            message,
            behaviorOnItemGrab,
            snapToBottom,
            canBeExitedWithKey,
            playRightClickSound,
            allowRightClick,
            showOrganizeButton,
            source,
            sourceItem,
            whichSpecialButton,
            context: context,
            allowExitWithHeldItem: allowExitWithHeldItem)
    {
        MenuWithInventoryCompat.SetExitState(this, heldItemExitBehavior, allowExitWithHeldItem);
    }
}

/// <summary>Exposes non-public <c>InventoryPage.hoveredItem</c> for desktop mods.</summary>
public class InventoryPageCompat : InventoryPage, IRewriteFacade
{
    private static readonly FieldInfo? HoveredItemField = typeof(InventoryPage).GetField("hoveredItem", BindingFlags.Instance | BindingFlags.NonPublic);

    public InventoryPageCompat(int x, int y, int width, int height)
        : base(x, y, width, height)
    {
    }

    public Item? hoveredItem
    {
        get => HoveredItemField?.GetValue(this) as Item;
        set => HoveredItemField?.SetValue(this, value);
    }
}

/// <summary>Exposes non-public <c>Toolbar.hoverItem</c> for desktop mods.</summary>
public class ToolbarCompat : Toolbar, IRewriteFacade
{
    private static readonly FieldInfo? HoverItemField = typeof(Toolbar).GetField("hoverItem", BindingFlags.Instance | BindingFlags.NonPublic);

    public Item? hoverItem
    {
        get => HoverItemField?.GetValue(this) as Item;
        set => HoverItemField?.SetValue(this, value);
    }
}

/// <summary>Exposes <c>OptionsPage.options</c> and restores desktop dialog-sound checkbox option on Android.</summary>
[HarmonyPatch]
public class OptionsPageCompat : OptionsPage, IRewriteFacade
{
    private static readonly FieldInfo? OptionsField = typeof(OptionsPage).GetField("options", BindingFlags.Instance | BindingFlags.NonPublic);

    public OptionsPageCompat(int x, int y, int width, int height, float widthMod = 1f, float heightMod = 1f)
        : base(x, y, width, height, widthMod, heightMod)
    {
    }

    public List<OptionsElement>? options
    {
        get => OptionsField?.GetValue(this) as List<OptionsElement>;
        set => OptionsField?.SetValue(this, value);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(OptionsPage), MethodType.Constructor, [typeof(int), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float)])]
    private static void PostfixOptionsPageCtor(ref List<OptionsElement>? ___options)
    {
        if (___options is null)
            return;

        int anchorIndex = ___options.FindIndex(e => e is OptionsCheckbox { whichOption: 43 });
        if (anchorIndex < 0)
            return;

        ___options.Insert(
            anchorIndex,
            new OptionsCheckbox(Game1.content.LoadString("Strings\\StringsFromCSFiles:OptionsPage.cs.11246"), 3)
        );
    }
}

/// <summary>Restores desktop <c>SocialPage.drawNPCSlotHeart</c> helper for Android mods.</summary>
public class SocialPageCompat : SocialPage, IRewriteFacade
{
    public SocialPageCompat(int x, int y, int width, int height)
        : base(x, y, width, height)
    {
    }

    public void drawNPCSlotHeart(SpriteBatch b, int npcIndex, SocialEntry entry, int hearts, bool isDating, bool isCurrentSpouse)
    {
        bool locked = entry.IsDatable && !isDating && !isCurrentSpouse && hearts >= 8;
        int srcX = (hearts < entry.HeartLevel || locked) ? 211 : 218;
        Color tint = (hearts < 10 && locked) ? (Color.Black * 0.35f) : Color.White;

        int x = this.xPositionOnScreen + 316 + (hearts < 10 ? hearts : hearts - 10) * 32;
        int y = this.sprites[npcIndex].bounds.Y + (hearts < 10 ? 36 : 64);

        b.Draw(
            Game1.mouseCursors,
            new Vector2(x, y),
            new Rectangle(srcX, 428, 7, 6),
            tint,
            0f,
            Vector2.Zero,
            4f,
            SpriteEffects.None,
            0.88f
        );
    }
}

/// <summary>Bridges desktop 4-argument <see cref="OptionsDropDown.draw"/> to Android's 3-argument overload.</summary>
public class OptionsDropDownCompat : OptionsDropDown, IRewriteFacade
{
    public OptionsDropDownCompat(string label, int whichOption, int x = -1, int y = -1)
        : base(label, whichOption, x, y)
    {
    }

    public void draw(SpriteBatch b, int slotX, int slotY, IClickableMenu? context = null)
        => base.draw(b, slotX, slotY);
}

/// <summary>Desktop <c>ShopMenu.ShopTabClickableTextureComponent</c> compatibility component.</summary>
public class ShopTabComponentCompat : ClickableTextureComponent
{
    public Func<ISalable, bool>? Filter;

    public ShopTabComponentCompat(string name, Rectangle bounds, string label, string hoverText, Texture2D texture, Rectangle sourceRect, float scale, bool drawShadow = false)
        : base(name, bounds, label, hoverText, texture, sourceRect, scale, drawShadow)
    {
    }

    public ShopTabComponentCompat(Rectangle bounds, Texture2D texture, Rectangle sourceRect, float scale, bool drawShadow = false)
        : base(bounds, texture, sourceRect, scale, drawShadow)
    {
    }
}

/// <summary>Adapts desktop 4-argument <see cref="OptionsElement.draw"/> calls to Android's 3-argument virtual method.</summary>
public static class OptionsElementCompat
{
    internal const string DesktopDrawSignature = "System.Void StardewValley.Menus.OptionsElement::draw(Microsoft.Xna.Framework.Graphics.SpriteBatch,System.Int32,System.Int32,StardewValley.Menus.IClickableMenu)";

    private static readonly Type[] DesktopDrawParams = [typeof(SpriteBatch), typeof(int), typeof(int), typeof(IClickableMenu)];
    private static readonly ConcurrentDictionary<Type, MethodInfo?> OverrideCache = new();

    [ThreadStatic]
    private static int drawDepth;

    public static void DrawWithContext(this OptionsElement element, SpriteBatch b, int slotX, int slotY, IClickableMenu? context = null)
    {
        Type runtimeType = element.GetType();
        if (runtimeType == typeof(OptionsElement))
        {
            element.draw(b, slotX, slotY);
            return;
        }

        MethodInfo? overrideMethod = OverrideCache.GetOrAdd(
            runtimeType,
            static t => t.GetMethod("draw", BindingFlags.Public | BindingFlags.Instance, null, DesktopDrawParams, null)
        );

        if (overrideMethod is not null && drawDepth == 0)
        {
            drawDepth++;
            try
            {
                overrideMethod.Invoke(element, [b, slotX, slotY, context]);
                return;
            }
            finally
            {
                drawDepth--;
            }
        }

        element.draw(b, slotX, slotY);
    }
}

/// <summary>Emulates desktop <c>LetterViewerMenu.OnPageChange()</c> hook on Android.</summary>
[HarmonyPatch]
public static class LetterViewerMenuCompat
{
    internal const string OnPageChangeSignature = "System.Void StardewValley.Menus.LetterViewerMenu::OnPageChange()";
    internal static readonly MethodInfo OnPageChangeNoOpMethod = AccessTools.Method(typeof(LetterViewerMenuCompat), nameof(OnPageChangeNoOp));

    private static readonly ConcurrentDictionary<Type, MethodInfo?> SubclassHookCache = new();

    public static void OnPageChangeNoOp(this LetterViewerMenu menu)
    {
    }

    internal static void ApplyRuntimePatches(Harmony harmony)
    {
        Type menuType = typeof(LetterViewerMenu);
        HarmonyMethod notifyAfterCtor = new(typeof(LetterViewerMenuCompat), nameof(PostfixNotifyAfterCtor));

        harmony.Patch(AccessTools.Constructor(menuType, [typeof(string)]), postfix: notifyAfterCtor);
        harmony.Patch(AccessTools.Constructor(menuType, [typeof(int)]), postfix: notifyAfterCtor);
    }

    private static void NotifySubclassIfPresent(LetterViewerMenu menu)
    {
        MethodInfo? hook = SubclassHookCache.GetOrAdd(
            menu.GetType(),
            static t => AccessTools.Method(t, "OnPageChange")
        );
        hook?.Invoke(menu, null);
    }

    private static void PostfixNotifyAfterCtor(LetterViewerMenu __instance)
        => NotifySubclassIfPresent(__instance);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(LetterViewerMenu), nameof(LetterViewerMenu.receiveGamePadButton))]
    private static void PrefixReceiveGamePadButton(LetterViewerMenu __instance, out int __state)
        => __state = __instance.page;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LetterViewerMenu), nameof(LetterViewerMenu.receiveGamePadButton))]
    private static void PostfixReceiveGamePadButton(LetterViewerMenu __instance, int __state)
    {
        if (__instance.page != __state)
            NotifySubclassIfPresent(__instance);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(LetterViewerMenu), nameof(LetterViewerMenu.receiveLeftClick))]
    private static void PrefixReceiveLeftClick(LetterViewerMenu __instance, out int __state)
        => __state = __instance.page;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LetterViewerMenu), nameof(LetterViewerMenu.receiveLeftClick))]
    private static void PostfixReceiveLeftClick(LetterViewerMenu __instance, int __state)
    {
        if (__instance.page != __state)
            NotifySubclassIfPresent(__instance);
    }
}
#endif
