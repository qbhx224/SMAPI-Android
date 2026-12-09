#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Code = Mono.Cecil.Cil.Code;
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
        if (RewriteHelper.AsFieldReference(instruction) is { } field && field.DeclaringType.FullName == CarpenterMenuFullName)
        {
            bool read = instruction.OpCode == OpCodes.Ldfld;
            MethodInfo? accessor = field.Name switch
            {
                "Action" => read ? GetActionMethod : SetActionMethod,
                "Blueprint" => read ? GetBlueprintMethod : SetBlueprintMethod,
                _ => null
            };

            if (accessor is not null && RewriteHelper.TryRewriteFieldAccess(instruction, field, module.ImportReference(accessor)))
            {
                this.Phrases.Add($"CarpenterMenu.{field.Name} ({(read ? "get" : "set")})");
                return this.MarkRewritten();
            }
        }
        else if (instruction.OpCode.Code is Code.Call or Code.Callvirt && instruction.Operand is MethodReference { HasThis: true } method
            && !RewriteHelper.HasCallPrefix(instruction, Code.Constrained))
        {
            MethodInfo? adapter = (method.DeclaringType.FullName, method.Name) switch
            {
                (BlueprintEntryFullName, "get_DisplayNameForGeneralType") => GetDisplayNameForGeneralTypeMethod,
                (CarpenterMenuFullName, "get_Blueprint") => GetBlueprintMethod,
                _ => null
            };

            if (adapter is not null)
            {
                MethodReference target = module.ImportReference(adapter);
                if (!RewriteHelper.HasStaticAdapterSignature(method, target))
                    return false;

                instruction.OpCode = OpCodes.Call;
                instruction.Operand = target;
                this.Phrases.Add($"{method.DeclaringType.Name}.{method.Name} (property)");
                return this.MarkRewritten();
            }
        }

        return false;
    }
}
#endif
