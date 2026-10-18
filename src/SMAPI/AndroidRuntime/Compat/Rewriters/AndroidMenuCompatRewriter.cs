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
using Netcode;
using StardewModdingAPI.Framework.ModLoading.Framework;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Mobile;
using StardewValley.Network;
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
    private static ClickableTextureComponent? OffscreenTrashCan;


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
    private const string CraftingPageFullName = "StardewValley.Menus.CraftingPage";
    private const string MultiplayerFullName = "StardewValley.Multiplayer";

    private static readonly MethodInfo InventoryMenuSetPositionMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.InventoryMenu_SetPosition))!;
    private static readonly MethodInfo MenuWithInventoryGetHoverAmountMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.MenuWithInventory_GetHoverAmount))!;
    private static readonly MethodInfo MenuWithInventorySetHoverAmountMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.MenuWithInventory_SetHoverAmount))!;
    private static readonly MethodInfo CraftingPageGetTrashCanMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.CraftingPage_GetTrashCan))!;
    private static readonly MethodInfo CraftingPageSetTrashCanMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.CraftingPage_SetTrashCan))!;
    private static readonly MethodInfo MultiplayerFarmerRootsMethod = AccessTools.Method(typeof(AndroidMenuCompat), nameof(AndroidMenuCompat.Multiplayer_FarmerRoots))!;


    /*********
    ** Public methods
    *********/
    public AndroidMenuCompatRewriter()
        : base("Android PC 1.6 menu & multiplayer compatibility") { }

    /// <inheritdoc />
    public override bool Handle(ModuleDefinition module, ILProcessor cil, Instruction instruction)
    {
        if (instruction.Operand is FieldReference field)
        {
            if (field.DeclaringType.FullName == MenuWithInventoryFullName && field.Name == "hoverAmount")
            {
                if (instruction.OpCode == CecilOpCodes.Ldfld)
                {
                    instruction.OpCode = CecilOpCodes.Call;
                    instruction.Operand = module.ImportReference(MenuWithInventoryGetHoverAmountMethod);
                    this.Phrases.Add("MenuWithInventory.hoverAmount (get)");
                    return this.MarkRewritten();
                }

                if (instruction.OpCode == CecilOpCodes.Stfld)
                {
                    instruction.OpCode = CecilOpCodes.Call;
                    instruction.Operand = module.ImportReference(MenuWithInventorySetHoverAmountMethod);
                    this.Phrases.Add("MenuWithInventory.hoverAmount (set)");
                    return this.MarkRewritten();
                }
            }
            else if (field.DeclaringType.FullName == CraftingPageFullName && field.Name == "trashCan")
            {
                if (instruction.OpCode == CecilOpCodes.Ldfld)
                {
                    instruction.OpCode = CecilOpCodes.Call;
                    instruction.Operand = module.ImportReference(CraftingPageGetTrashCanMethod);
                    this.Phrases.Add("CraftingPage.trashCan (get)");
                    return this.MarkRewritten();
                }

                if (instruction.OpCode == CecilOpCodes.Stfld)
                {
                    instruction.OpCode = CecilOpCodes.Call;
                    instruction.Operand = module.ImportReference(CraftingPageSetTrashCanMethod);
                    this.Phrases.Add("CraftingPage.trashCan (set)");
                    return this.MarkRewritten();
                }
            }
        }
        else if (instruction.Operand is MethodReference method && (instruction.OpCode == CecilOpCodes.Call || instruction.OpCode == CecilOpCodes.Callvirt))
        {
            if (method.DeclaringType.FullName == InventoryMenuFullName
                && method.Name == "SetPosition"
                && method.Parameters.Count == 2
                && method.Parameters[0].ParameterType.FullName == "System.Int32"
                && method.Parameters[1].ParameterType.FullName == "System.Int32")
            {
                instruction.OpCode = CecilOpCodes.Call;
                instruction.Operand = module.ImportReference(InventoryMenuSetPositionMethod);
                this.Phrases.Add("InventoryMenu.SetPosition");
                return this.MarkRewritten();
            }

            if (method.DeclaringType.FullName == MultiplayerFullName
                && method.Name == "farmerRoots"
                && method.Parameters.Count == 0)
            {
                instruction.OpCode = CecilOpCodes.Call;
                instruction.Operand = module.ImportReference(MultiplayerFarmerRootsMethod);
                this.Phrases.Add("Multiplayer.farmerRoots");
                return this.MarkRewritten();
            }
        }

        return false;
    }
}
#endif
