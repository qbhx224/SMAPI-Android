#if SMAPI_FOR_ANDROID
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Code = Mono.Cecil.Cil.Code;
using Netcode;
using StardewModdingAPI.Framework.ModLoading.Framework;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Mobile;
using StardewValley.Network;
using StardewValley.Objects;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace StardewModdingAPI.AndroidRuntime.Compat.Rewriters;

/// <summary>Bridges PC 1.6 UI and multiplayer members missing or differently-typed on Mobile 1.6.15.3.</summary>
public static class AndroidMenuCompat
{
    /*********
    ** Fields
    *********/
    private static readonly ConditionalWeakTable<MenuWithInventory, StrongBox<int>> HoverAmounts = new();
    private static readonly ConditionalWeakTable<ItemGrabMenu, StrongBox<int>> StorageSpaceTopBorderOffsets = new();
    private static readonly FieldInfo? ItemGrabMenuSourceItemField = AccessTools.Field(typeof(ItemGrabMenu), "sourceItem");
    private static ClickableTextureComponent? OffscreenTrashCan;
    private static InventoryMenu? OffscreenCraftingInventory;


    /*********
    ** Public methods
    *********/
    /// <summary>Implements PC <c>InventoryMenu.SetPosition(int x, int y)</c> via Mobile's <see cref="InventoryMenu.movePosition"/>.</summary>
    public static void InventoryMenu_SetPosition(InventoryMenu? menu, int x, int y)
    {
        if (menu is null)
            return;

        menu.movePosition(x - menu.xPositionOnScreen, y - menu.yPositionOnScreen);
    }

    /// <summary>Gets PC <c>MenuWithInventory.hoverAmount</c> backed per-instance via <see cref="ConditionalWeakTable{TKey, TValue}"/>.</summary>
    public static int MenuWithInventory_GetHoverAmount(MenuWithInventory? menu)
    {
        if (menu is null)
            return 0;

        return HoverAmounts.TryGetValue(menu, out StrongBox<int>? box) ? box.Value : 0;
    }

    /// <summary>Sets PC <c>MenuWithInventory.hoverAmount</c> backed per-instance via <see cref="ConditionalWeakTable{TKey, TValue}"/>.</summary>
    public static void MenuWithInventory_SetHoverAmount(MenuWithInventory? menu, int value)
    {
        if (menu is null)
            return;

        HoverAmounts.GetOrCreateValue(menu).Value = value;
    }

    /// <summary>Provides a safe non-null off-screen <see cref="ClickableTextureComponent"/> for PC <c>CraftingPage.trashCan</c>.</summary>
    public static ClickableTextureComponent CraftingPage_GetTrashCan(CraftingPage? menu)
    {
        return OffscreenTrashCan ??= new ClickableTextureComponent(
            new Rectangle(-10000, -10000, 0, 0),
            Game1.mouseCursors,
            new Rectangle(564, 102, 18, 26),
            4f
        )
        {
            visible = false
        };
    }

    /// <summary>No-op setter for PC <c>CraftingPage.trashCan</c>.</summary>
    public static void CraftingPage_SetTrashCan(CraftingPage? menu, ClickableTextureComponent? value)
    {
    }

    /// <summary>Provides a safe non-null off-screen <see cref="InventoryMenu"/> for PC <c>CraftingPage.inventory</c>.</summary>
    public static InventoryMenu CraftingPage_GetInventory(CraftingPage? menu)
    {
        return OffscreenCraftingInventory ??= new InventoryMenu(
            xPosition: -10000,
            yPosition: -10000,
            playerInventory: false,
            actualInventory: new List<Item>(),
            capacity: 1,
            rows: 1,
            drawSlots: false,
            showTrash: false,
            showOrganizeButton: false
        );
    }

    /// <summary>No-op setter for PC <c>CraftingPage.inventory</c>.</summary>
    public static void CraftingPage_SetInventory(CraftingPage? menu, InventoryMenu? value)
    {
    }

    /// <summary>Gets PC 1.6 <c>ItemGrabMenu.storageSpaceTopBorderOffset</c> backed per-instance.</summary>
    public static int ItemGrabMenu_GetStorageSpaceTopBorderOffset(ItemGrabMenu? menu)
    {
        if (menu is null)
            return 0;

        return StorageSpaceTopBorderOffsets.TryGetValue(menu, out StrongBox<int>? box) ? box.Value : 0;
    }

    /// <summary>Sets PC 1.6 <c>ItemGrabMenu.storageSpaceTopBorderOffset</c> backed per-instance.</summary>
    public static void ItemGrabMenu_SetStorageSpaceTopBorderOffset(ItemGrabMenu? menu, int value)
    {
        if (menu is null)
            return;

        StorageSpaceTopBorderOffsets.GetOrCreateValue(menu).Value = value;
    }

    /// <summary>Implements PC 1.6 <c>ItemGrabMenu.CanHaveColorPicker()</c>.</summary>
    public static bool ItemGrabMenu_CanHaveColorPicker(ItemGrabMenu? menu)
    {
        return menu?.source == 1
            && ItemGrabMenuSourceItemField?.GetValue(menu) is Chest chest
            && chest.SpecialChestType is Chest.SpecialChestTypes.None or Chest.SpecialChestTypes.BigChest;
    }

    /// <summary>No-op shim for PC 1.6 <c>ItemGrabMenu.RepositionSideButtons()</c> on Android.</summary>
    public static void ItemGrabMenu_RepositionSideButtons(ItemGrabMenu? menu)
    {
    }

    /// <summary>No-op shim for PC 1.6 <c>ItemGrabMenu.SetupBorderNeighbors()</c> on Android.</summary>
    public static void ItemGrabMenu_SetupBorderNeighbors(ItemGrabMenu? menu)
    {
    }

    /// <summary>Implements PC 1.6 static <c>InventoryPage.ShouldShowJunimoNoteIcon()</c>.</summary>
    public static bool InventoryPage_ShouldShowJunimoNoteIcon()
    {
        return Game1.player is not null
            && Game1.MasterPlayer is not null
            && Game1.player.hasOrWillReceiveMail("canReadJunimoText")
            && !Game1.player.hasOrWillReceiveMail("JojaMember")
            && !Game1.MasterPlayer.hasCompletedCommunityCenter();
    }

    /// <summary>Implements PC 1.6 static <c>DiscreteColorPicker.totalColors</c>.</summary>
    public static int DiscreteColorPicker_GetTotalColors() => 21;

    /// <summary>Implements PC 1.6 static <c>DiscreteColorPicker.getColorFromSelection(int)</c>.</summary>
    public static Color DiscreteColorPicker_GetColorFromSelection(int selection)
    {
        return selection switch
        {
            1 => new Color(85, 85, 255),
            2 => new Color(119, 191, 255),
            3 => new Color(0, 170, 170),
            4 => new Color(0, 234, 175),
            5 => new Color(0, 170, 0),
            6 => new Color(159, 236, 0),
            7 => new Color(255, 234, 18),
            8 => new Color(255, 167, 18),
            9 => new Color(255, 105, 18),
            10 => new Color(255, 0, 0),
            11 => new Color(135, 0, 35),
            12 => new Color(255, 173, 199),
            13 => new Color(255, 117, 195),
            14 => new Color(172, 0, 198),
            15 => new Color(143, 0, 255),
            16 => new Color(89, 11, 142),
            17 => new Color(64, 64, 64),
            18 => new Color(100, 100, 100),
            19 => new Color(200, 200, 200),
            20 => new Color(254, 254, 254),
            _ => Color.Black
        };
    }

    /// <summary>Implements PC 1.6 static <c>DiscreteColorPicker.getSelectionFromColor(Color)</c>.</summary>
    public static int DiscreteColorPicker_GetSelectionFromColor(Color c)
    {
        for (int i = 0; i < 21; i++)
        {
            if (DiscreteColorPicker_GetColorFromSelection(i).Equals(c))
                return i;
        }
        return 0;
    }

    /// <summary>Bridges PC 1.6 <c>new DiscreteColorPicker(int, int, Color, Item)</c> to Android's <c>int startingColor</c> constructor.</summary>
    public static DiscreteColorPicker DiscreteColorPicker_Create(int xPosition, int yPosition, Color startingColor, Item? itemToDrawColored)
    {
        return new DiscreteColorPicker(xPosition, yPosition, DiscreteColorPicker_GetSelectionFromColor(startingColor), itemToDrawColored);
    }

    /// <summary>Implements PC <c>Multiplayer.farmerRoots()</c> returning <see cref="IEnumerable{T}"/> of <see cref="NetFarmerRoot"/>.</summary>
    public static IEnumerable<NetFarmerRoot> Multiplayer_FarmerRoots(Multiplayer? multiplayer)
    {
        if (Game1.serverHost is not null)
            yield return Game1.serverHost;

        if (Game1.otherFarmers?.Roots is null)
            yield break;

        foreach (NetRoot<Farmer> root in Game1.otherFarmers.Roots.Values)
        {
            if ((Game1.serverHost is null || !ReferenceEquals(root, Game1.serverHost)) && root is NetFarmerRoot farmerRoot)
                yield return farmerRoot;
        }
    }

    /// <summary>Guards Mobile <see cref="GameMenu"/> against null dereferences when mods replace built-in tabs (such as <see cref="CraftingPage"/> or <see cref="InventoryPage"/>).</summary>
    internal static void ApplyGameMenuSafetyPatches(Harmony harmony)
    {
        MethodInfo? drawMethod = AccessTools.Method(typeof(GameMenu), nameof(GameMenu.draw), [typeof(SpriteBatch)]);
        if (drawMethod is not null)
        {
            harmony.Patch(
                original: drawMethod,
                transpiler: new HarmonyMethod(typeof(AndroidMenuCompat), nameof(Transpile_GameMenu_Draw))
            );
        }

        MethodInfo? changeTabMethod = AccessTools.Method(typeof(GameMenu), nameof(GameMenu.changeTab), [typeof(int), typeof(bool)]);
        if (changeTabMethod is not null)
        {
            harmony.Patch(
                original: changeTabMethod,
                transpiler: new HarmonyMethod(typeof(AndroidMenuCompat), nameof(Transpile_GameMenu_ChangeTab))
            );
        }
    }

    public static tweeningSprite? SafeGetCraftedItemTween(CraftingPage? page) => page?.craftedItemTween;
    public static InventoryMenu? SafeGetInventory(InventoryPage? page) => page?.inventory;
    public static void SafeDrawDragItem(InventoryMenu? menu, SpriteBatch b) => menu?.drawDragItem(b);
    public static void SafeResetCraftingPage(CraftingPage? page) => page?.reset();

    private static IEnumerable<CodeInstruction> Transpile_GameMenu_Draw(IEnumerable<CodeInstruction> instructions)
    {
        FieldInfo? craftedItemTweenField = AccessTools.Field(typeof(CraftingPage), nameof(CraftingPage.craftedItemTween));
        FieldInfo? inventoryField = AccessTools.Field(typeof(InventoryPage), nameof(InventoryPage.inventory));
        MethodInfo? drawDragItemMethod = AccessTools.Method(typeof(InventoryMenu), nameof(InventoryMenu.drawDragItem), [typeof(SpriteBatch)]);

        MethodInfo safeTween = AccessTools.Method(typeof(AndroidMenuCompat), nameof(SafeGetCraftedItemTween))!;
        MethodInfo safeInv = AccessTools.Method(typeof(AndroidMenuCompat), nameof(SafeGetInventory))!;
        MethodInfo safeDrag = AccessTools.Method(typeof(AndroidMenuCompat), nameof(SafeDrawDragItem))!;

        foreach (CodeInstruction code in instructions)
        {
            if (code.opcode == EmitOpCodes.Ldfld && craftedItemTweenField is not null && Equals(code.operand, craftedItemTweenField))
            {
                code.opcode = EmitOpCodes.Call;
                code.operand = safeTween;
            }
            else if (code.opcode == EmitOpCodes.Ldfld && inventoryField is not null && Equals(code.operand, inventoryField))
            {
                code.opcode = EmitOpCodes.Call;
                code.operand = safeInv;
            }
            else if ((code.opcode == EmitOpCodes.Call || code.opcode == EmitOpCodes.Callvirt) && drawDragItemMethod is not null && Equals(code.operand, drawDragItemMethod))
            {
                code.opcode = EmitOpCodes.Call;
                code.operand = safeDrag;
            }
            yield return code;
        }
    }

    private static IEnumerable<CodeInstruction> Transpile_GameMenu_ChangeTab(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo? resetMethod = AccessTools.Method(typeof(CraftingPage), nameof(CraftingPage.reset), []);
        MethodInfo safeReset = AccessTools.Method(typeof(AndroidMenuCompat), nameof(SafeResetCraftingPage))!;

        foreach (CodeInstruction code in instructions)
        {
            if ((code.opcode == EmitOpCodes.Call || code.opcode == EmitOpCodes.Callvirt) && resetMethod is not null && Equals(code.operand, resetMethod))
            {
                code.opcode = EmitOpCodes.Call;
                code.operand = safeReset;
            }
            yield return code;
        }
    }
}

/// <summary>Rewrites PC 1.6 menu &amp; multiplayer member references onto <see cref="AndroidMenuCompat"/> on Android.</summary>
internal sealed class AndroidMenuCompatRewriter : BaseInstructionHandler
{
    /*********
    ** Fields
    *********/
    private const string InventoryMenuFullName = "StardewValley.Menus.InventoryMenu";
    private const string MenuWithInventoryFullName = "StardewValley.Menus.MenuWithInventory";
    private const string ItemGrabMenuFullName = "StardewValley.Menus.ItemGrabMenu";
    private const string InventoryPageFullName = "StardewValley.Menus.InventoryPage";
    private const string DiscreteColorPickerFullName = "StardewValley.Menus.DiscreteColorPicker";
    private const string CraftingPageFullName = "StardewValley.Menus.CraftingPage";
    private const string MultiplayerFullName = "StardewValley.Multiplayer";

    private static readonly MethodInfo InventoryMenuSetPositionMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.InventoryMenu_SetPosition))!;
    private static readonly MethodInfo MenuWithInventoryGetHoverAmountMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.MenuWithInventory_GetHoverAmount))!;
    private static readonly MethodInfo MenuWithInventorySetHoverAmountMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.MenuWithInventory_SetHoverAmount))!;
    private static readonly MethodInfo CraftingPageGetTrashCanMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.CraftingPage_GetTrashCan))!;
    private static readonly MethodInfo CraftingPageSetTrashCanMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.CraftingPage_SetTrashCan))!;
    private static readonly MethodInfo CraftingPageGetInventoryMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.CraftingPage_GetInventory))!;
    private static readonly MethodInfo CraftingPageSetInventoryMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.CraftingPage_SetInventory))!;
    private static readonly MethodInfo ItemGrabMenuGetStorageSpaceTopBorderOffsetMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.ItemGrabMenu_GetStorageSpaceTopBorderOffset))!;
    private static readonly MethodInfo ItemGrabMenuSetStorageSpaceTopBorderOffsetMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.ItemGrabMenu_SetStorageSpaceTopBorderOffset))!;
    private static readonly MethodInfo ItemGrabMenuCanHaveColorPickerMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.ItemGrabMenu_CanHaveColorPicker))!;
    private static readonly MethodInfo ItemGrabMenuRepositionSideButtonsMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.ItemGrabMenu_RepositionSideButtons))!;
    private static readonly MethodInfo ItemGrabMenuSetupBorderNeighborsMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.ItemGrabMenu_SetupBorderNeighbors))!;
    private static readonly MethodInfo InventoryPageShouldShowJunimoNoteIconMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.InventoryPage_ShouldShowJunimoNoteIcon))!;
    private static readonly MethodInfo DiscreteColorPickerGetTotalColorsMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.DiscreteColorPicker_GetTotalColors))!;
    private static readonly MethodInfo DiscreteColorPickerGetColorFromSelectionMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.DiscreteColorPicker_GetColorFromSelection))!;
    private static readonly MethodInfo DiscreteColorPickerGetSelectionFromColorMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.DiscreteColorPicker_GetSelectionFromColor))!;
    private static readonly MethodInfo DiscreteColorPickerCreateMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.DiscreteColorPicker_Create))!;
    private static readonly MethodInfo MultiplayerFarmerRootsMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.Multiplayer_FarmerRoots))!;


    /*********
    ** Public methods
    *********/
    public AndroidMenuCompatRewriter()
        : base("Android PC 1.6 menu & multiplayer compatibility") { }

    /// <inheritdoc />
    public override bool Handle(ModuleDefinition module, ILProcessor cil, Instruction instruction)
    {
        if (instruction.OpCode == CecilOpCodes.Ldsfld && instruction.Operand is FieldReference staticField)
        {
            if (staticField.DeclaringType.FullName == DiscreteColorPickerFullName && staticField.Name == "totalColors")
            {
                instruction.OpCode = CecilOpCodes.Call;
                instruction.Operand = module.ImportReference(DiscreteColorPickerGetTotalColorsMethod);
                this.Phrases.Add("DiscreteColorPicker.totalColors (static get)");
                return this.MarkRewritten();
            }
        }
        else if (RewriteHelper.AsFieldReference(instruction) is { } field)
        {
            bool read = instruction.OpCode == CecilOpCodes.Ldfld;
            MethodInfo? accessor = (field.DeclaringType.FullName, field.Name) switch
            {
                (MenuWithInventoryFullName, "hoverAmount") => read ? MenuWithInventoryGetHoverAmountMethod : MenuWithInventorySetHoverAmountMethod,
                (CraftingPageFullName, "trashCan") => read ? CraftingPageGetTrashCanMethod : CraftingPageSetTrashCanMethod,
                (CraftingPageFullName, "inventory") => read ? CraftingPageGetInventoryMethod : CraftingPageSetInventoryMethod,
                (ItemGrabMenuFullName, "storageSpaceTopBorderOffset") => read ? ItemGrabMenuGetStorageSpaceTopBorderOffsetMethod : ItemGrabMenuSetStorageSpaceTopBorderOffsetMethod,
                _ => null
            };

            if (accessor is not null && RewriteHelper.TryRewriteFieldAccess(instruction, field, module.ImportReference(accessor)))
            {
                this.Phrases.Add($"{field.DeclaringType.Name}.{field.Name} ({(read ? "get" : "set")})");
                return this.MarkRewritten();
            }
        }
        else if (instruction.OpCode == CecilOpCodes.Newobj && instruction.Operand is MethodReference ctor)
        {
            if (ctor.DeclaringType.FullName == DiscreteColorPickerFullName
                && ctor.Name == ".ctor"
                && ctor.Parameters.Count == 4
                && ctor.Parameters[2].ParameterType.FullName == "Microsoft.Xna.Framework.Color")
            {
                instruction.OpCode = CecilOpCodes.Call;
                instruction.Operand = module.ImportReference(DiscreteColorPickerCreateMethod);
                this.Phrases.Add("DiscreteColorPicker..ctor(int, int, Color, Item)");
                return this.MarkRewritten();
            }
        }
        else if (instruction.OpCode.Code is Code.Call or Code.Callvirt && instruction.Operand is MethodReference method)
        {
            MethodInfo? adapter = (method.DeclaringType.FullName, method.Name, method.HasThis) switch
            {
                (InventoryMenuFullName, "SetPosition", true) => InventoryMenuSetPositionMethod,
                (ItemGrabMenuFullName, "CanHaveColorPicker", true) => ItemGrabMenuCanHaveColorPickerMethod,
                (ItemGrabMenuFullName, "RepositionSideButtons", true) => ItemGrabMenuRepositionSideButtonsMethod,
                (ItemGrabMenuFullName, "SetupBorderNeighbors", true) => ItemGrabMenuSetupBorderNeighborsMethod,
                (MultiplayerFullName, "farmerRoots", true) => MultiplayerFarmerRootsMethod,
                (InventoryPageFullName, "ShouldShowJunimoNoteIcon", false) => InventoryPageShouldShowJunimoNoteIconMethod,
                (DiscreteColorPickerFullName, "getColorFromSelection", false) => DiscreteColorPickerGetColorFromSelectionMethod,
                (DiscreteColorPickerFullName, "getSelectionFromColor", false) => DiscreteColorPickerGetSelectionFromColorMethod,
                _ => null
            };

            if (adapter is not null && !RewriteHelper.HasCallPrefix(instruction, Code.Constrained))
            {
                MethodReference target = module.ImportReference(adapter);
                if (!RewriteHelper.HasStaticAdapterSignature(method, target))
                    return false;

                instruction.OpCode = CecilOpCodes.Call;
                instruction.Operand = target;
                this.Phrases.Add($"{method.DeclaringType.Name}.{method.Name}");
                return this.MarkRewritten();
            }
        }

        return false;
    }
}
#endif
