#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;
using StardewModdingAPI.AndroidRuntime.Compat.Shims;
using StardewModdingAPI.Framework.ModLoading.Framework;

namespace StardewModdingAPI.AndroidRuntime.Compat.Rewriters;

/// <summary>
/// Pre-validation rule that repairs PC→Android field type divergences (e.g., <c>IList&lt;T&gt;</c> vs <c>List&lt;T&gt;</c>
/// on <c>Game1._locations</c>/<c>Game1.onScreenMenus</c>, <c>ClickableTextureComponent</c> vs <c>ClickableComponent</c>
/// on <c>CarpenterMenu</c>/<c>AnimalQueryMenu</c>) and PC field → Android property conversions (e.g., <c>OptionsSlider.value</c>).
/// </summary>
internal sealed class AndroidFieldTypeCompatRule : IAndroidAssemblyRewriterRule
{
    private static readonly MethodInfo ToListCompatMethod = typeof(PlatformApiShims).GetMethod(nameof(PlatformApiShims.ToListCompat))!;

    public string Name => "FieldTypeCompat";

    public bool Rewrite(AssemblyDefinition assembly)
    {
        ModuleDefinition module = assembly.MainModule;
        if (!module.AssemblyReferences.Any(r => IsGameAssembly(r.Name)))
            return false;

        bool changed = false;
        MethodReference? importedToList = null;

        foreach (TypeDefinition type in module.GetTypes())
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                Collection<Instruction> instructions = method.Body.Instructions;
                ILProcessor? il = null;

                for (int i = 0; i < instructions.Count; i++)
                {
                    Instruction ins = instructions[i];
                    Code code = ins.OpCode.Code;
                    if (code is not (Code.Ldfld or Code.Stfld or Code.Ldsfld or Code.Stsfld))
                        continue;
                    if (ins.Operand is not FieldReference fieldRef)
                        continue;
                    if (ins.Previous?.OpCode.OpCodeType == OpCodeType.Prefix)
                        continue;
                    if (!IsGameAssembly(fieldRef.DeclaringType.Scope.Name)
                        || fieldRef.DeclaringType is GenericInstanceType
                        || fieldRef.DeclaringType.HasGenericParameters)
                        continue;

                    // If the exact field reference already resolves with matching type, skip.
                    if (TryResolveExactField(fieldRef))
                        continue;

                    TypeDefinition? ownerDef = TryResolveType(fieldRef.DeclaringType);
                    if (ownerDef is null)
                        continue;

                    bool isStatic = code is Code.Ldsfld or Code.Stsfld;
                    bool isWrite = code is Code.Stfld or Code.Stsfld;

                    // 1. Check same-name field with covariant / compatible type
                    FieldDefinition? actualField = FindFieldInHierarchy(ownerDef, fieldRef.Name, isStatic);
                    if (actualField is not null)
                    {
                        // Case 1a: PC IList<T> <-> Android List<T>
                        if (TryGetListElementType(fieldRef.FieldType, "System.Collections.Generic.IList`1", out TypeReference? elemType)
                            && TryGetListElementType(actualField.FieldType, "System.Collections.Generic.List`1", out TypeReference? actualElem)
                            && IsSameNormalizedType(elemType!, actualElem!))
                        {
                            FieldReference importedField = module.ImportReference(actualField);
                            if (!isWrite)
                            {
                                ins.Operand = importedField;
                            }
                            else
                            {
                                il ??= method.Body.GetILProcessor();
                                importedToList ??= module.ImportReference(ToListCompatMethod);
                                GenericInstanceMethod toListCall = new(importedToList);
                                toListCall.GenericArguments.Add(module.ImportReference(actualElem!));

                                // Preserve branch targets pointing at ins by replacing ins in-place with conversion call
                                OpCode storeOp = ins.OpCode;
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = toListCall;
                                instructions.Insert(++i, il.Create(storeOp, importedField));
                            }
                            changed = true;
                            continue;
                        }

                        // Case 1b: PC derived reference type (e.g. ClickableTextureComponent) -> Android base type (ClickableComponent)
                        if (IsDerivedReferenceType(fieldRef.FieldType, actualField.FieldType))
                        {
                            FieldReference importedField = module.ImportReference(actualField);
                            ins.Operand = importedField;
                            if (!isWrite)
                            {
                                il ??= method.Body.GetILProcessor();
                                instructions.Insert(++i, il.Create(OpCodes.Isinst, module.ImportReference(fieldRef.FieldType)));
                            }
                            changed = true;
                            continue;
                        }

                        continue;
                    }

                    // 2. Check PC field -> Android property of identical type (e.g., OptionsSlider.value)
                    PropertyDefinition? actualProp = FindPropertyInHierarchy(ownerDef, fieldRef.Name, isStatic);
                    if (actualProp is not null && IsSameNormalizedType(fieldRef.FieldType, actualProp.PropertyType))
                    {
                        MethodDefinition? accessor = isWrite ? actualProp.SetMethod : actualProp.GetMethod;
                        if (accessor is not null)
                        {
                            ins.OpCode = isStatic ? OpCodes.Call : OpCodes.Callvirt;
                            ins.Operand = module.ImportReference(accessor);
                            changed = true;
                        }
                    }
                }

                if (il is not null)
                    UpgradeShortBranches(instructions);
            }
        }

        return changed;
    }

    private static bool TryResolveExactField(FieldReference fieldRef)
    {
        try
        {
            FieldDefinition? def = fieldRef.Resolve();
            return def is not null && IsSameNormalizedType(fieldRef.FieldType, def.FieldType);
        }
        catch
        {
            return false;
        }
    }

    private static TypeDefinition? TryResolveType(TypeReference typeRef)
    {
        try
        {
            return typeRef.Resolve();
        }
        catch
        {
            return null;
        }
    }

    private static FieldDefinition? FindFieldInHierarchy(TypeDefinition start, string name, bool isStatic)
    {
        for (TypeDefinition? cur = start; cur is not null; cur = TryResolveType(cur.BaseType))
        {
            foreach (FieldDefinition f in cur.Fields)
            {
                if (f.Name == name && f.IsStatic == isStatic)
                    return f;
            }
            if (isStatic || cur.BaseType is null)
                break;
        }
        return null;
    }

    private static PropertyDefinition? FindPropertyInHierarchy(TypeDefinition start, string name, bool isStatic)
    {
        for (TypeDefinition? cur = start; cur is not null; cur = TryResolveType(cur.BaseType))
        {
            foreach (PropertyDefinition p in cur.Properties)
            {
                if (p.Name != name) continue;
                MethodDefinition? m = p.GetMethod ?? p.SetMethod;
                if (m is not null && m.IsStatic == isStatic)
                    return p;
            }
            if (isStatic || cur.BaseType is null)
                break;
        }
        return null;
    }

    private static bool TryGetListElementType(TypeReference typeRef, string genericFullName, out TypeReference? elem)
    {
        elem = null;
        if (typeRef is GenericInstanceType git
            && git.ElementType.FullName == genericFullName
            && git.GenericArguments.Count == 1)
        {
            elem = git.GenericArguments[0];
            return true;
        }
        return false;
    }

    private static bool IsDerivedReferenceType(TypeReference derivedRef, TypeReference baseRef)
    {
        if (derivedRef.IsValueType || baseRef.IsValueType)
            return false;
        TypeDefinition? derivedDef = TryResolveType(derivedRef);
        TypeDefinition? baseDef = TryResolveType(baseRef);
        if (derivedDef is null || baseDef is null)
            return false;

        for (TypeDefinition? cur = TryResolveType(derivedDef.BaseType); cur is not null; cur = cur.BaseType is null ? null : TryResolveType(cur.BaseType))
        {
            if (cur.FullName == baseDef.FullName)
                return true;
        }
        return false;
    }

    internal static bool IsGameAssembly(string name) => name is "StardewValley" or "Stardew Valley";

    internal static bool IsSameNormalizedType(TypeReference a, TypeReference b) =>
        a.FullName.Replace("Stardew Valley", "StardewValley") == b.FullName.Replace("Stardew Valley", "StardewValley");

    internal static void UpgradeShortBranches(Collection<Instruction> instructions)
    {
        foreach (Instruction instruction in instructions)
        {
            OpCode? longJump = RewriteHelper.GetEquivalentLongJumpCode(instruction.OpCode);
            if (longJump.HasValue)
                instruction.OpCode = longJump.Value;
        }
    }
}

/// <summary>
/// Pre-validation rule that automatically bridges PC method/constructor calls to Android overloads
/// that added trailing optional parameters with default values (e.g., <c>IClickableMenu.drawTextureBox</c>,
/// <c>IClickableMenu.drawHoverText</c>, <c>Game1.parseText</c>, <c>Utility.addItemToInventory</c>,
/// <c>Farmer.couldInventoryAcceptThisItem</c>, <c>ShopMenu</c>/<c>InventoryMenu</c>/<c>CraftingPage</c>/<c>TextBox</c> ctors).
/// </summary>
internal sealed class AndroidDefaultParamCallRule : IAndroidAssemblyRewriterRule
{
    public string Name => "DefaultParamCall";

    public bool Rewrite(AssemblyDefinition assembly)
    {
        ModuleDefinition module = assembly.MainModule;
        if (!module.AssemblyReferences.Any(r => AndroidFieldTypeCompatRule.IsGameAssembly(r.Name)))
            return false;

        bool changed = false;

        foreach (TypeDefinition type in module.GetTypes())
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                Collection<Instruction> instructions = method.Body.Instructions;
                ILProcessor? il = null;

                for (int i = 0; i < instructions.Count; i++)
                {
                    Instruction ins = instructions[i];
                    Code code = ins.OpCode.Code;
                    if (code is not (Code.Call or Code.Callvirt or Code.Newobj))
                        continue;
                    if (ins.Operand is not MethodReference mr)
                        continue;
                    if (mr is GenericInstanceMethod || mr.HasGenericParameters
                        || mr.DeclaringType is GenericInstanceType || mr.DeclaringType.HasGenericParameters)
                        continue;
                    if (RewriteHelper.HasCallPrefix(ins, Code.Constrained))
                        continue;
                    if (!AndroidFieldTypeCompatRule.IsGameAssembly(mr.DeclaringType.Scope.Name))
                        continue;

                    // Skip calls that already resolve cleanly on Android
                    if (TryResolveMethod(mr) is not null)
                        continue;

                    TypeDefinition? ownerDef = TryResolveType(mr.DeclaringType);
                    if (ownerDef is null)
                        continue;

                    MethodDefinition? candidate = FindUniqueTrailingDefaultCandidate(ownerDef, mr);
                    if (candidate is null)
                        continue;

                    MethodReference importedTarget = module.ImportReference(candidate);
                    int extraCount = candidate.Parameters.Count - mr.Parameters.Count;
                    if (extraCount == 0)
                    {
                        ins.Operand = importedTarget;
                        changed = true;
                        continue;
                    }

                    il ??= method.Body.GetILProcessor();
                    List<Instruction>? defaultOps = BuildDefaultParamInstructions(module, method, il, candidate, mr.Parameters.Count);
                    if (defaultOps is null || defaultOps.Count == 0)
                        continue;

                    // Replace ins in-place with the first default value instruction so branch targets stay valid
                    OpCode callOp = ins.OpCode;
                    ins.OpCode = defaultOps[0].OpCode;
                    ins.Operand = defaultOps[0].Operand;

                    for (int k = 1; k < defaultOps.Count; k++)
                        instructions.Insert(++i, defaultOps[k]);

                    instructions.Insert(++i, il.Create(callOp, importedTarget));
                    changed = true;
                }

                if (il is not null)
                    AndroidFieldTypeCompatRule.UpgradeShortBranches(instructions);
            }
        }

        return changed;
    }

    private static MethodDefinition? FindUniqueTrailingDefaultCandidate(TypeDefinition startType, MethodReference pcCall)
    {
        bool isCtor = pcCall.Name == ".ctor";
        bool isStatic = !pcCall.HasThis;
        MethodDefinition? match = null;
        int matchCount = 0;

        for (TypeDefinition? cur = startType; cur is not null; cur = (isCtor || isStatic || cur.BaseType is null) ? null : TryResolveType(cur.BaseType))
        {
            foreach (MethodDefinition cand in cur.Methods)
            {
                if (cand.Name != pcCall.Name
                    || cand.IsStatic != isStatic
                    || cand.HasGenericParameters
                    || !(cand.IsPublic || cand.IsFamily || cand.IsFamilyOrAssembly))
                    continue;

                if (!AndroidFieldTypeCompatRule.IsSameNormalizedType(pcCall.ReturnType, cand.ReturnType))
                    continue;

                if (cand.Parameters.Count < pcCall.Parameters.Count)
                    continue;

                bool prefixOk = true;
                for (int p = 0; p < pcCall.Parameters.Count; p++)
                {
                    if (!IsCompatParam(pcCall.Parameters[p].ParameterType, cand.Parameters[p].ParameterType))
                    {
                        prefixOk = false;
                        break;
                    }
                }
                if (!prefixOk)
                    continue;

                bool trailingAllDefault = true;
                for (int p = pcCall.Parameters.Count; p < cand.Parameters.Count; p++)
                {
                    ParameterDefinition extra = cand.Parameters[p];
                    if (!extra.IsOptional && !extra.HasConstant)
                    {
                        trailingAllDefault = false;
                        break;
                    }
                }
                if (!trailingAllDefault)
                    continue;

                match = cand;
                matchCount++;
            }

            if (matchCount > 0)
                break;
        }

        return matchCount == 1 ? match : null;
    }

    private static bool IsCompatParam(TypeReference pcParam, TypeReference andParam)
    {
        if (AndroidFieldTypeCompatRule.IsSameNormalizedType(pcParam, andParam))
            return true;

        // Allow PC List<T> -> Android IList<T>
        string a = pcParam.FullName.Replace("Stardew Valley", "StardewValley");
        string b = andParam.FullName.Replace("Stardew Valley", "StardewValley");
        return a.StartsWith("System.Collections.Generic.List`1<", StringComparison.Ordinal)
            && b == "System.Collections.Generic.IList`1" + a["System.Collections.Generic.List`1".Length..];
    }

    private static List<Instruction>? BuildDefaultParamInstructions(
        ModuleDefinition module,
        MethodDefinition callerMethod,
        ILProcessor il,
        MethodDefinition target,
        int startIndex)
    {
        List<Instruction> ops = new(target.Parameters.Count - startIndex);
        for (int p = startIndex; p < target.Parameters.Count; p++)
        {
            ParameterDefinition param = target.Parameters[p];
            TypeReference paramType = module.ImportReference(param.ParameterType);

            if (param.HasConstant)
            {
                object? c = param.Constant;
                if (c is null)
                {
                    if (paramType.IsValueType)
                    {
                        EmitDefaultValueType(callerMethod, il, paramType, ops);
                    }
                    else
                    {
                        ops.Add(il.Create(OpCodes.Ldnull));
                    }
                    continue;
                }

                switch (c)
                {
                    case bool bv:
                        ops.Add(il.Create(bv ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                        break;
                    case sbyte sbv:
                        ops.Add(il.Create(OpCodes.Ldc_I4, (int)sbv));
                        break;
                    case byte byv:
                        ops.Add(il.Create(OpCodes.Ldc_I4, (int)byv));
                        break;
                    case short shv:
                        ops.Add(il.Create(OpCodes.Ldc_I4, (int)shv));
                        break;
                    case ushort ushv:
                        ops.Add(il.Create(OpCodes.Ldc_I4, (int)ushv));
                        break;
                    case char chv:
                        ops.Add(il.Create(OpCodes.Ldc_I4, (int)chv));
                        break;
                    case int iv:
                        ops.Add(il.Create(OpCodes.Ldc_I4, iv));
                        break;
                    case uint uiv:
                        ops.Add(il.Create(OpCodes.Ldc_I4, unchecked((int)uiv)));
                        break;
                    case long lv:
                        ops.Add(il.Create(OpCodes.Ldc_I8, lv));
                        break;
                    case ulong ulv:
                        ops.Add(il.Create(OpCodes.Ldc_I8, unchecked((long)ulv)));
                        break;
                    case float fv:
                        ops.Add(il.Create(OpCodes.Ldc_R4, fv));
                        break;
                    case double dv:
                        ops.Add(il.Create(OpCodes.Ldc_R8, dv));
                        break;
                    case string sv:
                        ops.Add(il.Create(OpCodes.Ldstr, sv));
                        break;
                    default:
                        return null;
                }
            }
            else if (paramType.IsValueType)
            {
                EmitDefaultValueType(callerMethod, il, paramType, ops);
            }
            else
            {
                ops.Add(il.Create(OpCodes.Ldnull));
            }
        }
        return ops;
    }

    private static void EmitDefaultValueType(MethodDefinition callerMethod, ILProcessor il, TypeReference valueType, List<Instruction> ops)
    {
        callerMethod.Body.InitLocals = true;
        VariableDefinition local = new(valueType);
        callerMethod.Body.Variables.Add(local);
        ops.Add(il.Create(OpCodes.Ldloca, local));
        ops.Add(il.Create(OpCodes.Initobj, valueType));
        ops.Add(il.Create(OpCodes.Ldloc, local));
    }

    private static MethodDefinition? TryResolveMethod(MethodReference mr)
    {
        try
        {
            return mr.Resolve();
        }
        catch
        {
            return null;
        }
    }

    private static TypeDefinition? TryResolveType(TypeReference typeRef)
    {
        try
        {
            return typeRef.Resolve();
        }
        catch
        {
            return null;
        }
    }
}
#endif
