using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;
using StardewModdingAPI.Framework.ModLoading.Framework;
using StardewModdingAPI.AndroidRuntime.Runtime;
using CecilMethodAttributes = Mono.Cecil.MethodAttributes;

namespace StardewModdingAPI.AndroidRuntime.Compat.Rewriters;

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
    /// <summary>Rules that must run before SMAPI's platform assembly reference swap (must not call <c>module.ImportReference</c> on game types).</summary>
    private static readonly IAndroidAssemblyRewriterRule[] PreRewriteRules =
    [
        new AndroidAssemblyRefRepairRule(),
        new AndroidFieldAliasRule()
    ];

    /// <summary>Rules that run immediately after SMAPI's platform assembly reference swap and before missing-member validation.</summary>
    private static readonly IAndroidAssemblyRewriterRule[] PostPlatformSwapRules =
    [
        new AndroidFieldTypeCompatRule(),
        new AndroidDefaultParamCallRule()
    ];

    /// <summary>Rules that run after SMAPI's built-in rewriter and missing-member validation.</summary>
    private static readonly IAndroidAssemblyRewriterRule[] PostRewriteRules =
    [
        new AndroidVisibilityCompatRule(),
        new MinigameScaleContractRule(),
        new AndroidReflectionCompatRule(),
        new AndroidAssemblyLocationRule(),
        new AndroidDebuggerCompatRule(),
        new SdvLocalizeInitCompatRule(),
        new DynamicFieldGetterCompatRule(),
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
        List<string> names = new(PreRewriteRules.Length + PostPlatformSwapRules.Length + PostRewriteRules.Length + 4);
        for (int i = 0; i < PreRewriteRules.Length; i++)
            names.Add("pre:" + PreRewriteRules[i].Name);
        for (int i = 0; i < PostPlatformSwapRules.Length; i++)
            names.Add("swap:" + PostPlatformSwapRules[i].Name);
        for (int i = 0; i < PostRewriteRules.Length; i++)
            names.Add(PostRewriteRules[i].Name);

        lock (ExternalRuleLock)
        {
            for (int i = 0; i < NamedExternalRules.Count; i++)
                names.Add("ext:" + NamedExternalRules[i].Name);
        }

        return string.Join("|", names);
    }

    /// <summary>Apply pre-validation compatibility rules (assembly ref repair &amp; PC→Android field aliases) before SMAPI's built-in missing-member checks.</summary>
    internal static bool PreRewrite(AssemblyDefinition assembly, List<string> appliedRules)
    {
        if (IsFrameworkAssembly(assembly.Name.Name))
            return false;

        bool changed = false;
        foreach (IAndroidAssemblyRewriterRule rule in PreRewriteRules)
        {
            if (rule.Rewrite(assembly))
            {
                changed = true;
                appliedRules.Add(rule.Name);
            }
        }
        return changed;
    }

    /// <summary>Apply compatibility rules and plugin-registered global rewriters after SMAPI's platform assembly swap (safe for <c>module.ImportReference</c>) and before missing-member checks.</summary>
    internal static bool PostPlatformSwapRewrite(AssemblyDefinition assembly, List<string> appliedRules)
    {
        string asmName = assembly.Name.Name;
        if (IsFrameworkAssembly(asmName))
            return false;

        bool changed = false;
        foreach (IAndroidAssemblyRewriterRule rule in PostPlatformSwapRules)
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

    /// <summary>Apply post-validation compatibility rules to a mod assembly.</summary>
    internal static bool PostRewrite(AssemblyDefinition assembly, List<string> appliedRules)
    {
        string asmName = assembly.Name.Name;
        if (IsFrameworkAssembly(asmName))
            return false;

        bool changed = false;

        foreach (IAndroidAssemblyRewriterRule rule in PostRewriteRules)
        {
            if (rule.Rewrite(assembly))
            {
                changed = true;
                appliedRules.Add(rule.Name);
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
    /// Keeps the access-check attribute for runtimes that honor it and bridges non-public game field
    /// reads and writes on Android Mono.
    /// </summary>
    private sealed class AndroidVisibilityCompatRule : IAndroidAssemblyRewriterRule
    {
        private const string AttrNamespace = "System.Runtime.CompilerServices";
        private const string AttrName = "IgnoresAccessChecksToAttribute";
        private const string AttrFullName = AttrNamespace + "." + AttrName;
        private const string TargetAssemblyName = "StardewValley";

        private static readonly MethodInfo GetTypeFromHandle = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), [typeof(RuntimeTypeHandle)])!;
        private static readonly MethodInfo GetInstanceField = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.GetInstanceField))!;
        private static readonly MethodInfo SetInstanceField = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.SetInstanceField))!;
        private static readonly MethodInfo GetStaticField = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.GetStaticField))!;
        private static readonly MethodInfo SetStaticField = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.SetStaticField))!;

        public string Name => "VisibilityCompat";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            ModuleDefinition module = assembly.MainModule;
            if (!module.AssemblyReferences.Any(reference => IsGameAssembly(reference.Name)))
                return false;

            bool changed = AddVisibilityAttribute(assembly);
            MethodReference? getType = null;
            foreach (TypeDefinition type in module.GetTypes())
            {
                foreach (MethodDefinition method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;

                    Collection<Instruction> instructions = method.Body.Instructions;
                    ILProcessor? il = null;
                    for (int index = 0; index < instructions.Count; index++)
                    {
                        Instruction instruction = instructions[index];
                        MethodInfo? bridge = instruction.OpCode.Code switch
                        {
                            Code.Ldfld => GetInstanceField,
                            Code.Stfld => SetInstanceField,
                            Code.Ldsfld => GetStaticField,
                            Code.Stsfld => SetStaticField,
                            _ => null
                        };
                        if (bridge is null || instruction.Operand is not FieldReference reference
                            || instruction.Previous?.OpCode.OpCodeType == OpCodeType.Prefix
                            || GetBridgeField(reference, type, instruction.OpCode.Code) is not { } field)
                            continue;

                        il ??= method.Body.GetILProcessor();
                        getType ??= module.ImportReference(GetTypeFromHandle);
                        GenericInstanceMethod bridgeCall = new(module.ImportReference(bridge));
                        bridgeCall.GenericArguments.Add(module.ImportReference(field.FieldType));

                        // Keep branches and exception boundaries pointing at the start of the access.
                        instruction.OpCode = OpCodes.Ldtoken;
                        instruction.Operand = module.ImportReference(field.DeclaringType);
                        instructions.Insert(++index, il.Create(OpCodes.Call, getType));
                        instructions.Insert(++index, il.Create(OpCodes.Ldstr, field.Name));
                        instructions.Insert(++index, il.Create(OpCodes.Call, bridgeCall));
                    }

                    if (il is null)
                        continue;

                    foreach (Instruction instruction in instructions)
                    {
                        OpCode? longJump = RewriteHelper.GetEquivalentLongJumpCode(instruction.OpCode);
                        if (longJump.HasValue)
                            instruction.OpCode = longJump.Value;
                    }
                    changed = true;
                }
            }

            return changed;
        }

        private static bool IsGameAssembly(string name) => name is TargetAssemblyName or "Stardew Valley";

        private static FieldDefinition? GetBridgeField(FieldReference reference, TypeDefinition caller, Code opcode)
        {
            TypeReference owner = reference.DeclaringType;
            if (!IsGameAssembly(owner.Scope.Name) || owner is GenericInstanceType || owner.HasGenericParameters)
                return null;

            try
            {
                FieldDefinition? field = reference.Resolve();
                bool staticAccess = opcode is Code.Ldsfld or Code.Stsfld;
                if (field is null || field.IsPublic || field.IsLiteral || field.IsStatic != staticAccess
                    || (opcode == Code.Stsfld && field.IsInitOnly)
                    || field.DeclaringType.HasGenericParameters || !IsGameAssembly(field.Module.Assembly.Name.Name)
                    || !RewriteHelper.IsSameType(reference.FieldType, field.FieldType))
                    return null;

                // An instance field on a struct consumes a managed pointer. The bridge needs an object reference.
                if (!field.IsStatic && field.DeclaringType.IsValueType)
                    return null;

                if (((field.IsFamily || field.IsFamilyOrAssembly) && IsDerivedFrom(caller, field.DeclaringType))
                    || !CanUseTypeArgument(field.FieldType))
                    return null;

                return field;
            }
            catch (AssemblyResolutionException)
            {
                return null;
            }
            catch (ResolutionException)
            {
                return null;
            }
        }

        private static bool IsDerivedFrom(TypeDefinition caller, TypeDefinition owner)
        {
            for (TypeDefinition? current = caller; current is not null && current.FullName != "System.Object";)
            {
                if (current.Module.Mvid == owner.Module.Mvid && current.FullName == owner.FullName)
                    return true;

                TypeReference? baseType = current.BaseType;
                current = baseType is null || baseType.FullName == "System.Object" ? null : baseType.Resolve();
            }
            return false;
        }

        private static bool CanUseTypeArgument(TypeReference type)
        {
            if (type is ByReferenceType or PointerType or FunctionPointerType or IModifierType
                || type.MetadataType == MetadataType.TypedByReference || type.ContainsGenericParameter)
                return false;

            if (type is GenericInstanceType generic && !generic.GenericArguments.All(CanUseTypeArgument))
                return false;

            return !type.IsValueType || type.IsPrimitive
                || (type.Resolve() is { } resolved && !resolved.CustomAttributes.Any(attribute =>
                    attribute.AttributeType.FullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute"));
        }

        private static bool AddVisibilityAttribute(AssemblyDefinition assembly)
        {
            foreach (CustomAttribute attr in assembly.CustomAttributes)
            {
                if (attr.AttributeType.FullName == AttrFullName
                    && attr.ConstructorArguments.Count == 1
                    && attr.ConstructorArguments[0].Value is string target
                    && string.Equals(target, TargetAssemblyName, StringComparison.Ordinal))
                    return false;
            }

            ModuleDefinition module = assembly.MainModule;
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
        private static readonly MethodInfo GetMethodByNameAndTypesInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.GetMethodByNameAndTypes))!;
        private static readonly MethodInfo GetMethodByNameFlagsAndTypesInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.GetMethodByNameFlagsAndTypes))!;
        private static readonly MethodInfo GetConstructorByTypesInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.GetConstructorByTypes))!;
        private static readonly MethodInfo GetConstructorByFlagsAndTypesInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.GetConstructorByFlagsAndTypes))!;
        private static readonly MethodInfo AccessToolsMethodInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.Method))!;
        private static readonly MethodInfo AccessToolsDeclaredMethodInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.DeclaredMethod))!;
        private static readonly MethodInfo AccessToolsConstructorInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.Constructor))!;
        private static readonly MethodInfo AccessToolsDeclaredConstructorInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.DeclaredConstructor))!;

        public string Name => "ReflectionBridge";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            bool changed = false;
            ModuleDefinition module = assembly.MainModule;
            MethodReference? importedGetMethod = null;
            MethodReference? importedGetMethodByTypes = null;
            MethodReference? importedGetMethodByFlags = null;
            MethodReference? importedGetCtor = null;
            MethodReference? importedGetCtorByFlags = null;
            MethodReference? importedMethod = null;
            MethodReference? importedDeclaredMethod = null;
            MethodReference? importedAccessCtor = null;
            MethodReference? importedAccessDeclaredCtor = null;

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

                        // Type.GetMethod(string, Type[])
                        if (mr.Name == "GetMethod"
                            && mr.DeclaringType.FullName == "System.Type"
                            && mr.Parameters.Count == 2
                            && mr.Parameters[0].ParameterType.FullName == "System.String"
                            && mr.Parameters[1].ParameterType.FullName == "System.Type[]")
                        {
                            importedGetMethodByTypes ??= module.ImportReference(GetMethodByNameAndTypesInfo);
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = importedGetMethodByTypes;
                            changed = true;
                            continue;
                        }

                        // Type.GetMethod(string, BindingFlags, Binder, Type[], ParameterModifier[])
                        if (mr.Name == "GetMethod"
                            && mr.DeclaringType.FullName == "System.Type"
                            && mr.Parameters.Count == 5
                            && mr.Parameters[0].ParameterType.FullName == "System.String"
                            && mr.Parameters[1].ParameterType.FullName == "System.Reflection.BindingFlags"
                            && mr.Parameters[3].ParameterType.FullName == "System.Type[]")
                        {
                            importedGetMethodByFlags ??= module.ImportReference(GetMethodByNameFlagsAndTypesInfo);
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = importedGetMethodByFlags;
                            changed = true;
                            continue;
                        }

                        // Type.GetConstructor(Type[])
                        if (mr.Name == "GetConstructor"
                            && mr.DeclaringType.FullName == "System.Type"
                            && mr.Parameters.Count == 1
                            && mr.Parameters[0].ParameterType.FullName == "System.Type[]")
                        {
                            importedGetCtor ??= module.ImportReference(GetConstructorByTypesInfo);
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = importedGetCtor;
                            changed = true;
                            continue;
                        }

                        // Type.GetConstructor(BindingFlags, Binder, Type[], ParameterModifier[])
                        if (mr.Name == "GetConstructor"
                            && mr.DeclaringType.FullName == "System.Type"
                            && mr.Parameters.Count == 4
                            && mr.Parameters[0].ParameterType.FullName == "System.Reflection.BindingFlags"
                            && mr.Parameters[2].ParameterType.FullName == "System.Type[]")
                        {
                            importedGetCtorByFlags ??= module.ImportReference(GetConstructorByFlagsAndTypesInfo);
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = importedGetCtorByFlags;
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
                            continue;
                        }

                        // AccessTools.Constructor / DeclaredConstructor (3-arg overload)
                        if (ins.OpCode == OpCodes.Call
                            && mr.DeclaringType.FullName == "HarmonyLib.AccessTools"
                            && mr.Name is ("Constructor" or "DeclaredConstructor")
                            && mr.Parameters.Count == 3
                            && mr.Parameters[0].ParameterType.FullName == "System.Type"
                            && mr.Parameters[1].ParameterType.FullName == "System.Type[]"
                            && mr.Parameters[2].ParameterType.FullName == "System.Boolean")
                        {
                            ins.Operand = mr.Name == "Constructor"
                                ? (importedAccessCtor ??= module.ImportReference(AccessToolsConstructorInfo))
                                : (importedAccessDeclaredCtor ??= module.ImportReference(AccessToolsDeclaredConstructorInfo));
                            changed = true;
                        }
                    }
                }
            }

            return changed;
        }
    }

    /// <summary>
    /// Redirects <see cref="Assembly.Location"/> getter calls to <see cref="AndroidReflectionBridge.GetAssemblyLocation"/>
    /// so memory-loaded rewritten mod assemblies still report their original on-disk DLL path.
    /// </summary>
    private sealed class AndroidAssemblyLocationRule : IAndroidAssemblyRewriterRule
    {
        private static readonly MethodInfo GetAssemblyLocationInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.GetAssemblyLocation))!;

        public string Name => "AssemblyLocation";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            bool changed = false;
            ModuleDefinition module = assembly.MainModule;
            MethodReference? importedGetLocation = null;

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

                        if (mr.Name == "get_Location"
                            && mr.DeclaringType.FullName == "System.Reflection.Assembly"
                            && mr.Parameters.Count == 0)
                        {
                            importedGetLocation ??= module.ImportReference(GetAssemblyLocationInfo);
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = importedGetLocation;
                            changed = true;
                        }
                    }
                }
            }

            return changed;
        }
    }

    /// <summary>
    /// Neutralizes accidental <see cref="System.Diagnostics.Debugger.Launch"/> calls shipped in release mod DLLs,
    /// which throw <see cref="NotImplementedException"/> on Android .NET/Mono.
    /// </summary>
    private sealed class AndroidDebuggerCompatRule : IAndroidAssemblyRewriterRule
    {
        public string Name => "DebuggerCompat";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            bool changed = false;
            ModuleDefinition module = assembly.MainModule;

            foreach (TypeDefinition type in module.GetTypes())
            {
                foreach (MethodDefinition method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;

                    foreach (Instruction ins in method.Body.Instructions)
                    {
                        if (ins.OpCode.Code != Code.Call || ins.Operand is not MethodReference mr)
                            continue;

                        if (mr.DeclaringType.FullName == "System.Diagnostics.Debugger"
                            && mr.Name == "Launch"
                            && mr.Parameters.Count == 0)
                        {
                            ins.OpCode = OpCodes.Ldc_I4_0;
                            ins.Operand = null;
                            changed = true;
                        }
                    }
                }
            }

            return changed;
        }
    }

    /// <summary>
    /// Guards <c>NermNermNerm.Stardew.LocalizeFromSource.SdvLocalize.L(string)</c> when Mono eagerly executes a
    /// <c>beforefieldinit</c> static constructor (e.g. <c>ModConfig..cctor</c> during <c>ReadConfig</c>) before
    /// <c>ModEntry.Entry</c> reaches <c>SdvLocalize.Initialize</c>.
    /// </summary>
    private sealed class SdvLocalizeInitCompatRule : IAndroidAssemblyRewriterRule
    {
        public string Name => "SdvLocalizeCompat";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            TypeDefinition? localizeType = assembly.MainModule.GetType("NermNermNerm.Stardew.LocalizeFromSource.SdvLocalize");
            if (localizeType is null)
                return false;

            FieldDefinition? translatorField = localizeType.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "translator");
            MethodDefinition? methodL = localizeType.Methods.FirstOrDefault(m =>
                m.IsStatic
                && m.Name == "L"
                && m.Parameters.Count == 1
                && m.Parameters[0].ParameterType.FullName == "System.String"
                && m.ReturnType.FullName == "System.String"
                && m.HasBody
                && m.Body.Instructions.Count > 0);
            if (translatorField is null || methodL is null)
                return false;

            ILProcessor il = methodL.Body.GetILProcessor();
            Instruction first = methodL.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldsfld, translatorField));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue_S, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            return true;
        }
    }

    /// <summary>
    /// Replaces open-generic helpers that emit <see cref="System.Reflection.Emit.DynamicMethod"/> field accessors
    /// (such as StardewUI's <c>GraphicsState.MakeFieldGetter</c> or Shockah.Kokoro's <c>ReflectionExt.EmitInstanceGetter</c>)
    /// with reflection-backed delegates from <see cref="AndroidReflectionBridge"/> so Mono (.NET 9 Android) never throws
    /// <see cref="FieldAccessException"/> on private game/MonoGame fields.
    /// </summary>
    private sealed class DynamicFieldGetterCompatRule : IAndroidAssemblyRewriterRule
    {
        private static readonly MethodInfo CreateFieldGetterInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.CreateFieldGetter))!;
        private static readonly MethodInfo CreateFieldSetterInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.CreateFieldSetter))!;
        private static readonly MethodInfo CreateStaticFieldGetterInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.CreateStaticFieldGetter))!;
        private static readonly MethodInfo CreateStaticFieldSetterInfo = typeof(AndroidReflectionBridge).GetMethod(nameof(AndroidReflectionBridge.CreateStaticFieldSetter))!;

        public string Name => "DynamicFieldGetter";

        public bool Rewrite(AssemblyDefinition assembly)
        {
            bool changed = false;
            ModuleDefinition module = assembly.MainModule;
            MethodReference? importedGetter = null;
            MethodReference? importedSetter = null;
            MethodReference? importedStaticGetter = null;
            MethodReference? importedStaticSetter = null;

            foreach (TypeDefinition type in module.GetTypes())
            {
                foreach (MethodDefinition method in type.Methods)
                {
                    if (!method.IsStatic || !method.HasBody || !method.HasGenericParameters)
                        continue;

                    ParameterDefinition? fieldParam = null;
                    for (int i = 0; i < method.Parameters.Count; i++)
                    {
                        if (method.Parameters[i].ParameterType.FullName == "System.Reflection.FieldInfo")
                        {
                            fieldParam = method.Parameters[i];
                            break;
                        }
                    }
                    if (fieldParam is null || !UsesDynamicMethod(method))
                        continue;

                    if (method.ReturnType is not GenericInstanceType retGeneric)
                        continue;

                    MethodReference? targetBridge = null;
                    string retName = retGeneric.ElementType.FullName;

                    if (method.GenericParameters.Count == 2
                        && retGeneric.GenericArguments.Count == 2
                        && retGeneric.GenericArguments[0] == method.GenericParameters[0]
                        && retGeneric.GenericArguments[1] == method.GenericParameters[1])
                    {
                        if (retName == "System.Func`2" && UsesEmitOpCodeField(method, "Ldfld"))
                            targetBridge = importedGetter ??= module.ImportReference(CreateFieldGetterInfo);
                        else if (retName == "System.Action`2" && UsesEmitOpCodeField(method, "Stfld"))
                            targetBridge = importedSetter ??= module.ImportReference(CreateFieldSetterInfo);
                    }
                    else if (method.GenericParameters.Count == 1
                        && retGeneric.GenericArguments.Count == 1
                        && retGeneric.GenericArguments[0] == method.GenericParameters[0])
                    {
                        if (retName == "System.Func`1" && UsesEmitOpCodeField(method, "Ldsfld"))
                            targetBridge = importedStaticGetter ??= module.ImportReference(CreateStaticFieldGetterInfo);
                        else if (retName == "System.Action`1" && UsesEmitOpCodeField(method, "Stsfld"))
                            targetBridge = importedStaticSetter ??= module.ImportReference(CreateStaticFieldSetterInfo);
                    }

                    if (targetBridge is null)
                        continue;

                    GenericInstanceMethod closedBridge = new(targetBridge);
                    for (int g = 0; g < method.GenericParameters.Count; g++)
                        closedBridge.GenericArguments.Add(method.GenericParameters[g]);

                    Mono.Cecil.Cil.MethodBody body = method.Body;
                    body.ExceptionHandlers.Clear();
                    body.Variables.Clear();
                    body.InitLocals = false;
                    body.Instructions.Clear();
                    if (method.DebugInformation is not null)
                    {
                        method.DebugInformation.SequencePoints.Clear();
                        method.DebugInformation.Scope = null;
                    }

                    ILProcessor il = body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg, fieldParam);
                    il.Emit(OpCodes.Call, closedBridge);
                    il.Emit(OpCodes.Ret);
                    changed = true;
                }
            }

            return changed;
        }

        private static bool UsesDynamicMethod(MethodDefinition method)
        {
            foreach (Instruction ins in method.Body.Instructions)
            {
                if (ins.Operand is MethodReference mr && mr.DeclaringType.FullName == "System.Reflection.Emit.DynamicMethod")
                    return true;
                if (ins.Operand is TypeReference tr && tr.FullName == "System.Reflection.Emit.DynamicMethod")
                    return true;
            }
            return false;
        }

        private static bool UsesEmitOpCodeField(MethodDefinition method, string opCodeFieldName)
        {
            foreach (Instruction ins in method.Body.Instructions)
            {
                if (ins.Operand is FieldReference fr
                    && fr.DeclaringType.FullName == "System.Reflection.Emit.OpCodes"
                    && fr.Name == opCodeFieldName)
                {
                    return true;
                }
            }
            return false;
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
