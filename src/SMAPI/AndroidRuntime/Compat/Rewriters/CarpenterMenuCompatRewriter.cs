#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using StardewModdingAPI.Framework.ModLoading.Framework;
using StardewValley;
using StardewValley.Menus;

namespace StardewModdingAPI.AndroidRuntime.Compat.Rewriters;

/// <summary>Bridges PC Stardew Valley 1.6.9+ <see cref="CarpenterMenu"/> API members onto Mobile 1.6.15.3.</summary>
public static class CarpenterMenuCompat
{
    /*********
    ** Nested types
    *********/
    /// <summary>Matches PC Stardew Valley 1.6.9+ <c>CarpenterMenu.CarpentryAction</c> enum values.</summary>
    public enum CarpentryAction
    {
        None = 0,
        Demolish = 1,
        Move = 2,
        Paint = 3,
        Upgrade = 4
    }


    /*********
    ** Fields
    *********/
    private static readonly FieldInfo? DemolishingField = AccessTools.Field(typeof(CarpenterMenu), "demolishing");
    private static readonly FieldInfo? MovingField = AccessTools.Field(typeof(CarpenterMenu), "moving");
    private static readonly FieldInfo? PaintingField = AccessTools.Field(typeof(CarpenterMenu), "painting");
    private static readonly FieldInfo? UpgradingField = AccessTools.Field(typeof(CarpenterMenu), "upgrading");
    private static readonly FieldInfo? BlueprintsField = AccessTools.Field(typeof(CarpenterMenu), "blueprints");
    private static readonly FieldInfo? CurrentBlueprintIndexField = AccessTools.Field(typeof(CarpenterMenu), "currentBlueprintIndex");


    /*********
    ** Public methods
    *********/
    /// <summary>Get the active carpentry action derived from Mobile's boolean action flags.</summary>
    public static CarpentryAction GetAction(CarpenterMenu menu)
    {
        if (menu is null)
            return CarpentryAction.None;

        if (GetBool(UpgradingField, menu))
            return CarpentryAction.Upgrade;
        if (GetBool(PaintingField, menu))
            return CarpentryAction.Paint;
        if (GetBool(MovingField, menu))
            return CarpentryAction.Move;
        if (GetBool(DemolishingField, menu))
            return CarpentryAction.Demolish;
        return CarpentryAction.None;
    }

    /// <summary>Set Mobile's boolean action flags from a PC <see cref="CarpentryAction"/> value.</summary>
    public static void SetAction(CarpenterMenu menu, CarpentryAction action)
    {
        if (menu is null)
            return;

        DemolishingField?.SetValue(menu, action == CarpentryAction.Demolish);
        MovingField?.SetValue(menu, action == CarpentryAction.Move);
        PaintingField?.SetValue(menu, action == CarpentryAction.Paint);
        UpgradingField?.SetValue(menu, action == CarpentryAction.Upgrade);
    }

    /// <summary>Get the currently selected blueprint entry.</summary>
    public static CarpenterMenu.BlueprintEntry? GetBlueprint(CarpenterMenu menu)
    {
        if (menu is null)
            return null;

        try
        {
            return menu.CurrentBlueprint;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Select a blueprint entry if present in the menu's blueprint list.</summary>
    public static void SetBlueprint(CarpenterMenu menu, CarpenterMenu.BlueprintEntry? blueprint)
    {
        if (menu is null || blueprint is null)
            return;

        if (BlueprintsField?.GetValue(menu) is List<CarpenterMenu.BlueprintEntry> list)
        {
            int idx = list.IndexOf(blueprint);
            if (idx < 0 && !string.IsNullOrEmpty(blueprint.Id))
                idx = list.FindIndex(b => string.Equals(b.Id, blueprint.Id, StringComparison.Ordinal));
            if (idx >= 0)
                CurrentBlueprintIndexField?.SetValue(menu, idx);
        }
    }

    /// <summary>Replicates PC 1.6.9+ <c>BlueprintEntry.DisplayNameForGeneralType</c> using Mobile's <c>robinConstructionMessage</c> logic.</summary>
    public static string GetDisplayNameForGeneralType(CarpenterMenu.BlueprintEntry? entry)
    {
        if (entry is null)
            return string.Empty;

        string? displayName = entry.DisplayName;
        if (string.IsNullOrWhiteSpace(displayName))
            return string.Empty;

        string[] parts = ArgUtility.SplitBySpace(displayName);
        if (parts.Length == 0)
            return displayName;

        return LocalizedContentManager.CurrentLanguageCode switch
        {
            LocalizedContentManager.LanguageCode.de => parts.Last().Split('-').Last(),
            LocalizedContentManager.LanguageCode.pt
                or LocalizedContentManager.LanguageCode.es
                or LocalizedContentManager.LanguageCode.it => parts[0],
            _ => parts.Last()
        };
    }


    /*********
    ** Private methods
    *********/
    private static bool GetBool(FieldInfo? field, object target)
    {
        return field?.GetValue(target) is true;
    }
}

/// <summary>Rewrites PC 1.6.9+ <see cref="CarpenterMenu"/> field/property references onto <see cref="CarpenterMenuCompat"/> on Android.</summary>
internal sealed class CarpenterMenuRewriter : BaseInstructionHandler
{
    /*********
    ** Fields
    *********/
    private const string CarpenterMenuFullName = "StardewValley.Menus.CarpenterMenu";
    private const string BlueprintEntryFullName = "StardewValley.Menus.CarpenterMenu/BlueprintEntry";

    private static readonly MethodInfo GetActionMethod = AccessTools.Method(typeof(CarpenterMenuCompat), nameof(CarpenterMenuCompat.GetAction))!;
    private static readonly MethodInfo SetActionMethod = AccessTools.Method(typeof(CarpenterMenuCompat), nameof(CarpenterMenuCompat.SetAction))!;
    private static readonly MethodInfo GetBlueprintMethod = AccessTools.Method(typeof(CarpenterMenuCompat), nameof(CarpenterMenuCompat.GetBlueprint))!;
    private static readonly MethodInfo SetBlueprintMethod = AccessTools.Method(typeof(CarpenterMenuCompat), nameof(CarpenterMenuCompat.SetBlueprint))!;
    private static readonly MethodInfo GetDisplayNameForGeneralTypeMethod = AccessTools.Method(typeof(CarpenterMenuCompat), nameof(CarpenterMenuCompat.GetDisplayNameForGeneralType))!;


    /*********
    ** Public methods
    *********/
    public CarpenterMenuRewriter()
        : base("CarpenterMenu PC 1.6.9+ compatibility") { }

    /// <inheritdoc />
    public override bool Handle(ModuleDefinition module, ILProcessor cil, Instruction instruction)
    {
        if (instruction.Operand is FieldReference field && field.DeclaringType.FullName == CarpenterMenuFullName)
        {
            if (field.Name == "Action")
            {
                if (instruction.OpCode == OpCodes.Ldfld)
                {
                    instruction.OpCode = OpCodes.Call;
                    instruction.Operand = module.ImportReference(GetActionMethod);
                    this.Phrases.Add("CarpenterMenu.Action (get)");
                    return this.MarkRewritten();
                }

                if (instruction.OpCode == OpCodes.Stfld)
                {
                    instruction.OpCode = OpCodes.Call;
                    instruction.Operand = module.ImportReference(SetActionMethod);
                    this.Phrases.Add("CarpenterMenu.Action (set)");
                    return this.MarkRewritten();
                }
            }
            else if (field.Name == "Blueprint")
            {
                if (instruction.OpCode == OpCodes.Ldfld)
                {
                    instruction.OpCode = OpCodes.Call;
                    instruction.Operand = module.ImportReference(GetBlueprintMethod);
                    this.Phrases.Add("CarpenterMenu.Blueprint (get)");
                    return this.MarkRewritten();
                }

                if (instruction.OpCode == OpCodes.Stfld)
                {
                    instruction.OpCode = OpCodes.Call;
                    instruction.Operand = module.ImportReference(SetBlueprintMethod);
                    this.Phrases.Add("CarpenterMenu.Blueprint (set)");
                    return this.MarkRewritten();
                }
            }
        }
        else if (instruction.Operand is MethodReference method && (instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt))
        {
            if (method.DeclaringType.FullName == BlueprintEntryFullName && method.Name == "get_DisplayNameForGeneralType" && method.Parameters.Count == 0)
            {
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = module.ImportReference(GetDisplayNameForGeneralTypeMethod);
                this.Phrases.Add("CarpenterMenu.BlueprintEntry.DisplayNameForGeneralType");
                return this.MarkRewritten();
            }

            if (method.DeclaringType.FullName == CarpenterMenuFullName && method.Name == "get_Blueprint" && method.Parameters.Count == 0)
            {
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = module.ImportReference(GetBlueprintMethod);
                this.Phrases.Add("CarpenterMenu.Blueprint (property)");
                return this.MarkRewritten();
            }
        }

        return false;
    }
}
#endif
