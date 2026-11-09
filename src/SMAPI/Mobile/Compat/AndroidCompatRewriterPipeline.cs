using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;
using StardewModdingAPI.Mobile.Runtime;
using CecilMethodAttributes = Mono.Cecil.MethodAttributes;

namespace StardewModdingAPI.Mobile.Compat;

/// <summary>A single composable PC-to-Android IL compatibility rewrite rule.</summary>
internal interface IAndroidAssemblyRewriterRule
{
    /// <summary>Short diagnostic name reported when this rule modifies a mod assembly.</summary>
    string Name { get; }

    /// <summary>Inspect and rewrite <paramref name="assembly"/> in place; returns whether any IL/metadata changed.</summary>
    bool Rewrite(AssemblyDefinition assembly);
}

/// <summary>
/// Composable, rule-based PC-to-Android IL compatibility pipeline.
/// Runs built-in core compatibility rules followed by any plugin-registered global rules.
/// </summary>
internal static class AndroidCompatRewriterPipeline
{
    private static readonly IAndroidAssemblyRewriterRule[] BuiltInRules =
    [
        new AndroidAssemblyRefRepairRule(),
        new AndroidVisibilityCompatRule(),
        new AndroidFieldAliasRule(),
        new MinigameScaleContractRule(),
        new AndroidReflectionCompatRule(),
        new SafeStaticPlayerDelegateRule()
    ];

    private static readonly CopyOnWriteCallbacks<Func<AssemblyDefinition, bool>> ExternalRules = new();
    private static readonly object ExternalRuleLock = new();
    private static readonly List<(string Name, Func<AssemblyDefinition, bool> Rule)> NamedExternalRules = [];

    internal static void RegisterExternalRule(string ruleName, Func<AssemblyDefinition, bool> rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        lock (ExternalRuleLock)
            NamedExternalRules.Add((ruleName, rule));
        ExternalRules.Add(rule);
    }

    /// <summary>Get a deterministic signature of all active built-in and external rules for rewrite cache keying.</summary>
    internal static string GetRulesSignature()
    {
        List<string> names = new(BuiltInRules.Length + 4);
        for (int i = 0; i < BuiltInRules.Length; i++)
            names.Add(BuiltInRules[i].Name);

        lock (ExternalRuleLock)
        {
            for (int i = 0; i < NamedExternalRules.Count; i++)
                names.Add("ext:" + NamedExternalRules[i].Name);
        }

        return string.Join("|", names);
    }

    /// <summary>Apply all eligible compatibility rules to a mod assembly.</summary>
    internal static bool Rewrite(AssemblyDefinition assembly, List<string> appliedRules)
    {
        string asmName = assembly.Name.Name;
        if (IsFrameworkAssembly(asmName))
            return false;

        bool changed = false;

        foreach (IAndroidAssemblyRewriterRule rule in BuiltInRules)
        {
            if (rule.Rewrite(assembly))
            {
                changed = true;
                appliedRules.Add(rule.Name);
            }
        }

        if (ExternalRules.Current.Length > 0)
        {
            (string Name, Func<AssemblyDefinition, bool> Rule)[] external;
            lock (ExternalRuleLock)
                external = NamedExternalRules.ToArray();

            for (int i = 0; i < external.Length; i++)
            {
                try
                {
                    if (external[i].Rule(assembly))
                    {
                        changed = true;
                        appliedRules.Add(external[i].Name);
                    }
                }
                catch (Exception ex)
                {
                    StardewModdingAPI.Framework.SCore.Instance?.SMAPIMonitor?.Log(
                        $"External compat rule '{external[i].Name}' failed on {asmName}: {ex.Message}",
                        LogLevel.Error
                    );
                }
            }
        }

        return changed;
    }

    private static bool IsFrameworkAssembly(string name)
    {
        return name is "0Harmony" or "StardewModdingAPI" or "StardewValley" or "Stardew Valley" or "MonoGame.Framework"
            || name.StartsWith("System.", StringComparison.Ordinal);
    }

    /// <summary>
    /// Repairs stale/PC assembly reference metadata (e.g., PC "Stardew Valley" space-named refs or mismatched
    /// public-key-token / version pins on core Android game assemblies) so older PC mods bind cleanly on Android.
    /// </summary>
    private sealed class AndroidAssemblyRefRepairRule : IAndroidAssemblyRewriterRule
    {
        private static readonly Version GameAssemblyVersion = typeof(StardewValley.Game1).Assembly.GetName().Version ?? new Version(1, 6, 0, 0);
        private static readonly Version GameDataVersion = typeof(StardewValley.GameData.AudioCueData).Assembly.GetName().Version ?? new Version(1, 6, 0, 0);

        public string Name => "AssemblyRefRepair";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            bool changed = false;
            Collection<AssemblyNameReference> refs = assembly.MainModule.AssemblyReferences;

            for (int i = 0; i < refs.Count; i++)
            {
                AssemblyNameReference r = refs[i];
                if (r.Name == "Stardew Valley")
                {
                    r.Name = "StardewValley";
                    r.PublicKeyToken = Array.Empty<byte>();
                    r.Version = GameAssemblyVersion;
                    changed = true;
                }
                else if (r.Name == "StardewValley" && r.PublicKeyToken is { Length: > 0 })
                {
                    r.PublicKeyToken = Array.Empty<byte>();
                    r.Version = GameAssemblyVersion;
                    changed = true;
                }
                else if (r.Name == "StardewValley.GameData" && r.PublicKeyToken is { Length: > 0 })
                {
                    r.PublicKeyToken = Array.Empty<byte>();
                    r.Version = GameDataVersion;
                    changed = true;
                }
            }

            return changed;
        }
    }

    /// <summary>
    /// Injects <c>[assembly: IgnoresAccessChecksTo("StardewValley")]</c> on mod assemblies that reference
    /// StardewValley, preventing <see cref="FieldAccessException"/> / <see cref="MethodAccessException"/> on
    /// fields that are public on PC 1.6 but private on Android 1.6 (e.g. <c>BobberBar.treasure</c>).
    /// </summary>
    private sealed class AndroidVisibilityCompatRule : IAndroidAssemblyRewriterRule
    {
        private const string AttrNamespace = "System.Runtime.CompilerServices";
        private const string AttrName = "IgnoresAccessChecksToAttribute";
        private const string AttrFullName = AttrNamespace + "." + AttrName;
        private const string TargetAssemblyName = "StardewValley";

        public string Name => "VisibilityCompat";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            ModuleDefinition module = assembly.MainModule;
            bool referencesGame = module.AssemblyReferences.Any(
                r => r.Name is ("StardewValley" or "Stardew Valley")
            );
            if (!referencesGame)
                return false;

            // Skip if assembly already ignores access checks for StardewValley.
            foreach (CustomAttribute attr in assembly.CustomAttributes)
            {
                if (attr.AttributeType.FullName == AttrFullName
                    && attr.ConstructorArguments.Count == 1
                    && attr.ConstructorArguments[0].Value is string target
                    && string.Equals(target, TargetAssemblyName, StringComparison.Ordinal))
                    return false;
            }

            MethodReference? ctor = FindOrCreateAttributeCtor(module);
            if (ctor is null)
                return false;

            CustomAttribute ignoreAttr = new(ctor);
            ignoreAttr.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, TargetAssemblyName));
            assembly.CustomAttributes.Add(ignoreAttr);
            return true;
        }

        private static MethodReference? FindOrCreateAttributeCtor(ModuleDefinition module)
        {
            TypeDefinition? existing = module.GetType(AttrFullName);
            if (existing is not null)
            {
                MethodDefinition? existingCtor = existing.Methods.FirstOrDefault(
                    m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"
                );
                if (existingCtor is not null)
                    return existingCtor;
            }

            MethodReference? baseAttrCtor = module.ImportReference(typeof(Attribute).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null));
            if (baseAttrCtor is null)
                return null;

            TypeDefinition attrType = new(
                @namespace: AttrNamespace,
                name: AttrName,
                attributes: Mono.Cecil.TypeAttributes.NotPublic | Mono.Cecil.TypeAttributes.BeforeFieldInit,
                baseType: module.ImportReference(typeof(Attribute))
            );

            FieldDefinition field = new("AssemblyName", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.InitOnly, module.TypeSystem.String);
            attrType.Fields.Add(field);

            MethodDefinition ctor = new(
                name: ".ctor",
                attributes: CecilMethodAttributes.Public | CecilMethodAttributes.HideBySig | CecilMethodAttributes.SpecialName | CecilMethodAttributes.RTSpecialName,
                returnType: module.TypeSystem.Void
            );
            ctor.Parameters.Add(new ParameterDefinition("assemblyName", Mono.Cecil.ParameterAttributes.None, module.TypeSystem.String));

            ILProcessor il = ctor.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, baseAttrCtor);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);

            attrType.Methods.Add(ctor);
            module.Types.Add(attrType);
            return ctor;
        }
    }

    /// <summary>Table-driven PC-to-Android field rename rewriter (e.g. PurchaseAnimalsMenu.textBoxEvent -> e).</summary>
    private sealed class AndroidFieldAliasRule : IAndroidAssemblyRewriterRule
    {
        private readonly record struct FieldAlias(string DeclaringType, string PcName, string FieldType, string AndroidName);

        private static readonly FieldAlias[] Aliases =
        [
            new("StardewValley.Menus.PurchaseAnimalsMenu", "textBoxEvent", "StardewValley.Menus.TextBoxEvent", "e")
        ];

        public string Name => "FieldAlias";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            bool changed = false;
            foreach (TypeDefinition type in assembly.MainModule.GetTypes())
            {
                foreach (MethodDefinition method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;

                    foreach (Instruction ins in method.Body.Instructions)
                    {
                        if (ins.OpCode.Code is not (Code.Ldfld or Code.Ldflda or Code.Stfld))
                            continue;

                        if (ins.Operand is not FieldReference fieldRef)
                            continue;

                        for (int i = 0; i < Aliases.Length; i++)
                        {
                            FieldAlias alias = Aliases[i];
                            if (fieldRef.Name == alias.PcName
                                && fieldRef.DeclaringType.FullName == alias.DeclaringType
                                && fieldRef.FieldType.FullName == alias.FieldType)
                            {
                                ins.Operand = new FieldReference(alias.AndroidName, fieldRef.FieldType, fieldRef.DeclaringType);
                                changed = true;
                                break;
                            }
                        }
                    }
                }
            }

            return changed;
        }
    }

    /// <summary>Injects Android's <c>IMinigame.GetForcedScaleFactor()</c> onto concrete PC minigame classes.</summary>
    private sealed class MinigameScaleContractRule : IAndroidAssemblyRewriterRule
    {
        public string Name => "MinigameScale";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            bool changed = false;
            ModuleDefinition module = assembly.MainModule;

            foreach (TypeDefinition type in module.GetTypes().ToArray())
            {
                if (type.IsInterface || type.IsAbstract)
                    continue;

                InterfaceImplementation? minigameIface = type.Interfaces.FirstOrDefault(
                    iface => iface.InterfaceType.FullName == "StardewValley.Minigames.IMinigame"
                );
                if (minigameIface is null || HasScaleMethodOrUnresolvableBase(type))
                    continue;

                TypeReference game1Ref = new("StardewValley", "Game1", module, minigameIface.InterfaceType.Scope);
                MethodReference nativeZoomGetter = new("get_NativeZoomLevel", module.TypeSystem.Single, game1Ref)
                {
                    HasThis = false
                };

                MethodDefinition method = new(
                    name: "GetForcedScaleFactor",
                    attributes: CecilMethodAttributes.Public | CecilMethodAttributes.Final | CecilMethodAttributes.Virtual | CecilMethodAttributes.HideBySig | CecilMethodAttributes.NewSlot,
                    returnType: module.TypeSystem.Single
                );
                method.Body.Instructions.Add(Instruction.Create(OpCodes.Call, nativeZoomGetter));
                method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                type.Methods.Add(method);
                changed = true;
            }

            return changed;
        }

        private static bool HasScaleMethodOrUnresolvableBase(TypeDefinition? type)
        {
            HashSet<string> visited = new(StringComparer.Ordinal);
            while (type is not null)
            {
                if (!visited.Add(type.FullName))
                    return true;

                if (type.Methods.Any(m =>
                    m.Name == "GetForcedScaleFactor"
                    || m.Name.EndsWith(".GetForcedScaleFactor", StringComparison.Ordinal)
                    || m.Overrides.Any(o => o.Name == "GetForcedScaleFactor")))
                    return true;

                if (type.BaseType is null || type.BaseType.FullName == "System.Object")
                    return false;

                try
                {
                    type = type.BaseType.Resolve();
                    if (type is null)
                        return true;
                }
                catch (AssemblyResolutionException)
                {
                    return true;
                }
            }

            return true;
        }
    }

    /// <summary>Redirects reflection calls prone to Android signature mismatches to <see cref="AndroidReflectionBridge"/>.</summary>
    private sealed class AndroidReflectionCompatRule : IAndroidAssemblyRewriterRule
    {
        private static readonly MethodInfo GetMethodByNameInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.GetMethodByName))!;
        private static readonly MethodInfo AccessToolsMethodInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.Method))!;
        private static readonly MethodInfo AccessToolsDeclaredMethodInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.DeclaredMethod))!;

        public string Name => "ReflectionBridge";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            bool changed = false;
            ModuleDefinition module = assembly.MainModule;
            MethodReference? importedGetMethod = null;
            MethodReference? importedMethod = null;
            MethodReference? importedDeclaredMethod = null;

            foreach (TypeDefinition type in module.GetTypes())
            {
                foreach (MethodDefinition method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;

                    foreach (Instruction ins in method.Body.Instructions)
                    {
                        if (ins.OpCode.Code is not (Code.Call or Code.Callvirt) || ins.Operand is not MethodReference mr)
                            continue;

                        // Type.GetMethod(string)
                        if (mr.Name == "GetMethod"
                            && mr.DeclaringType.FullName == "System.Type"
                            && mr.Parameters.Count == 1
                            && mr.Parameters[0].ParameterType.FullName == "System.String")
                        {
                            importedGetMethod ??= module.ImportReference(GetMethodByNameInfo);
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = importedGetMethod;
                            changed = true;
                            continue;
                        }

                        // AccessTools.Method / DeclaredMethod (4-arg overload)
                        if (ins.OpCode == OpCodes.Call
                            && mr.DeclaringType.FullName == "HarmonyLib.AccessTools"
                            && mr.Name is ("Method" or "DeclaredMethod")
                            && mr.Parameters.Count == 4
                            && mr.Parameters[0].ParameterType.FullName == "System.Type"
                            && mr.Parameters[1].ParameterType.FullName == "System.String"
                            && mr.Parameters[2].ParameterType.FullName == "System.Type[]"
                            && mr.Parameters[3].ParameterType.FullName == "System.Type[]")
                        {
                            ins.Operand = mr.Name == "Method"
                                ? (importedMethod ??= module.ImportReference(AccessToolsMethodInfo))
                                : (importedDeclaredMethod ??= module.ImportReference(AccessToolsDeclaredMethodInfo));
                            changed = true;
                        }
                    }
                }
            }

            return changed;
        }
    }

    /// <summary>Guards static constructors capturing <c>Game1.player.&lt;BoolMethod&gt;</c> into a <c>Func&lt;bool&gt;</c> before a save is loaded.</summary>
    private sealed class SafeStaticPlayerDelegateRule : IAndroidAssemblyRewriterRule
    {
        public string Name => "SafePlayerPredicate";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            bool changed = false;
            ModuleDefinition module = assembly.MainModule;

            foreach (TypeDefinition type in module.GetTypes().ToArray())
            {
                MethodDefinition? cctor = type.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.HasBody && m.Body.ExceptionHandlers.Count == 0);
                if (cctor is null)
                    continue;

                Collection<Instruction> code = cctor.Body.Instructions;
                for (int i = 0; i + 2 < code.Count; i++)
                {
                    if (code[i].OpCode != OpCodes.Call
                        || code[i].Operand is not MethodReference getPlayer
                        || getPlayer.DeclaringType.FullName != "StardewValley.Game1"
                        || getPlayer.Name != "get_player"
                        || getPlayer.ReturnType.FullName != "StardewValley.Farmer")
                        continue;

                    if (code[i + 1].OpCode != OpCodes.Ldftn
                        || code[i + 1].Operand is not MethodReference targetMethod
                        || targetMethod.DeclaringType.FullName != "StardewValley.Farmer"
                        || !targetMethod.HasThis
                        || targetMethod.Parameters.Count != 0
                        || targetMethod.ReturnType.FullName != "System.Boolean")
                        continue;

                    if (code[i + 2].OpCode != OpCodes.Newobj
                        || code[i + 2].Operand is not MethodReference { DeclaringType: GenericInstanceType funcType }
                        || funcType.ElementType.FullName != "System.Func`1"
                        || funcType.GenericArguments.Count != 1
                        || funcType.GenericArguments[0].FullName != "System.Boolean")
                        continue;

                    // Ensure no branch jumps into the middle of the 3-instruction sequence.
                    Instruction ins1 = code[i + 1];
                    Instruction ins2 = code[i + 2];
                    if (IsBranchTarget(code, ins1) || IsBranchTarget(code, ins2))
                        continue;

                    MethodDefinition helper = new(
                        name: $"__smapi_safePlayerPredicate_{type.Methods.Count}",
                        attributes: CecilMethodAttributes.Private | CecilMethodAttributes.Static | CecilMethodAttributes.HideBySig,
                        returnType: module.TypeSystem.Boolean
                    );
                    ILProcessor il = helper.Body.GetILProcessor();
                    Instruction callTarget = Instruction.Create(OpCodes.Call, targetMethod);
                    il.Emit(OpCodes.Call, getPlayer);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brtrue, callTarget);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    il.Append(callTarget);
                    il.Emit(OpCodes.Ret);

                    type.Methods.Add(helper);
                    code[i].OpCode = OpCodes.Ldnull;
                    code[i].Operand = null;
                    code[i + 1].Operand = helper;
                    changed = true;
                }
            }

            return changed;
        }

        private static bool IsBranchTarget(Collection<Instruction> instructions, Instruction target)
        {
            for (int i = 0; i < instructions.Count; i++)
            {
                object? operand = instructions[i].Operand;
                if (ReferenceEquals(operand, target))
                    return true;
                if (operand is Instruction[] targets)
                {
                    for (int j = 0; j < targets.Length; j++)
                    {
                        if (ReferenceEquals(targets[j], target))
                            return true;
                    }
                }
            }

            return false;
        }
    }
}
