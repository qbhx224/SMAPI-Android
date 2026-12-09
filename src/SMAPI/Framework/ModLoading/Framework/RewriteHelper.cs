using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;

namespace StardewModdingAPI.Framework.ModLoading.Framework;

/// <summary>Provides helper methods for field rewriters.</summary>
internal static class RewriteHelper
{
    /*********
    ** Fields
    *********/
    /// <summary>The comparer which heuristically compares type definitions.</summary>
    private static readonly TypeReferenceComparer TypeDefinitionComparer = new();


    /*********
    ** Public methods
    *********/
    /****
    ** CIL helpers
    ****/
    /// <summary>Get the field reference from an instruction if it matches.</summary>
    /// <param name="instruction">The IL instruction.</param>
    public static FieldReference? AsFieldReference(Instruction instruction)
    {
        return instruction.OpCode == OpCodes.Ldfld || instruction.OpCode == OpCodes.Ldsfld || instruction.OpCode == OpCodes.Stfld || instruction.OpCode == OpCodes.Stsfld
            ? (FieldReference)instruction.Operand
            : null;
    }

    /// <summary>Get the method reference from an instruction if it matches.</summary>
    /// <param name="instruction">The IL instruction.</param>
    public static MethodReference? AsMethodReference(Instruction instruction)
    {
        return instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt || instruction.OpCode == OpCodes.Newobj
            ? (MethodReference)instruction.Operand
            : null;
    }

    /// <summary>Get the CIL instruction to load a value onto the stack.</summary>
    /// <param name="rawValue">The constant value to inject.</param>
    /// <returns>Returns the instruction, or <c>null</c> if the value type isn't supported.</returns>
    public static Instruction? GetLoadValueInstruction(object? rawValue)
    {
        return rawValue switch
        {
            null => Instruction.Create(OpCodes.Ldnull),
            bool value => Instruction.Create(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
            char value => Instruction.Create(OpCodes.Ldc_I4, (int)value),
            sbyte value => Instruction.Create(OpCodes.Ldc_I4, (int)value),
            byte value => Instruction.Create(OpCodes.Ldc_I4, (int)value),
            short value => Instruction.Create(OpCodes.Ldc_I4, (int)value),
            ushort value => Instruction.Create(OpCodes.Ldc_I4, (int)value),
            int value => Instruction.Create(OpCodes.Ldc_I4, value),
            uint value => Instruction.Create(OpCodes.Ldc_I4, unchecked((int)value)),
            ulong value => Instruction.Create(OpCodes.Ldc_I8, unchecked((long)value)),
            long value => Instruction.Create(OpCodes.Ldc_I8, value), // int64
            float value => Instruction.Create(OpCodes.Ldc_R4, value), // float32
            double value => Instruction.Create(OpCodes.Ldc_R8, value), // float64
            string value => Instruction.Create(OpCodes.Ldstr, value),
            _ => null
        };
    }

    /// <summary>Build a load of an optional parameter's default value.</summary>
    public static bool TryLoadDefault(ModuleDefinition module, ParameterDefinition parameter, List<Instruction> instructions, List<VariableDefinition> locals)
    {
        TypeReference type = parameter.ParameterType;
        if (!parameter.HasConstant || type.ContainsGenericParameter || type is ByReferenceType or PointerType or FunctionPointerType or IModifierType
            || type.MetadataType == MetadataType.TypedByReference)
            return false;

        if (parameter.Constant is null && type.IsValueType)
        {
            TypeReference importedType = module.ImportReference(type);
            VariableDefinition local = new(importedType);
            locals.Add(local);
            instructions.Add(Instruction.Create(OpCodes.Ldloca, local));
            instructions.Add(Instruction.Create(OpCodes.Initobj, importedType));
            instructions.Add(Instruction.Create(OpCodes.Ldloc, local));
            return true;
        }

        if (GetLoadValueInstruction(parameter.Constant) is not { } load)
            return false;

        instructions.Add(load);
        return true;
    }

    /// <summary>Replace an instruction in place, keeping branch targets and exception boundaries at the start of the replacement.</summary>
    public static void ReplaceWithSequence(ILProcessor cil, Instruction instruction, IReadOnlyList<Instruction> replacement)
    {
        instruction.OpCode = replacement[0].OpCode;
        instruction.Operand = replacement[0].Operand;
        for (int i = 1; i < replacement.Count; i++)
        {
            cil.InsertAfter(instruction, replacement[i]);
            instruction = replacement[i];
        }
    }

    /// <summary>Insert loads before a call and any CIL prefixes which belong to it.</summary>
    public static void InsertCallArguments(ILProcessor cil, Instruction call, List<Instruction> loads)
    {
        Instruction start = call;
        while (start.Previous is { } previous && previous.OpCode.OpCodeType == OpCodeType.Prefix)
            start = previous;

        Instruction original = Instruction.Create(OpCodes.Nop);
        original.OpCode = start.OpCode;
        original.Operand = start.Operand;
        loads.Add(original);
        ReplaceWithSequence(cil, start, loads);
    }

    /// <summary>Whether any prefix attached to a call has the specified opcode.</summary>
    public static bool HasCallPrefix(Instruction instruction, Code code)
    {
        for (Instruction? prefix = instruction.Previous; prefix?.OpCode.OpCodeType == OpCodeType.Prefix; prefix = prefix.Previous)
        {
            if (prefix.OpCode.Code == code)
                return true;
        }

        return false;
    }

    /// <summary>Try to replace a field load or store with a matching public accessor or static bridge.</summary>
    public static bool TryRewriteFieldAccess(Instruction instruction, FieldReference field, MethodReference accessor, bool allowFacadeReceiver = false)
    {
        if (instruction.Previous?.OpCode.OpCodeType == OpCodeType.Prefix)
            return false;

        bool read = instruction.OpCode.Code is Code.Ldfld or Code.Ldsfld;
        bool instance = instruction.OpCode.Code is Code.Ldfld or Code.Stfld;
        if (!read && instruction.OpCode.Code is not (Code.Stfld or Code.Stsfld))
            return false;

        if (accessor.HasGenericParameters || accessor.CallingConvention != MethodCallingConvention.Default || accessor.ExplicitThis
            || (instance && field.DeclaringType.IsValueType) || (!instance && accessor.HasThis))
            return false;

        int valueOffset = instance && !accessor.HasThis ? 1 : 0;
        if (accessor.Parameters.Count != valueOffset + (read ? 0 : 1))
            return false;

        bool nativeReceiver = false;
        if (instance)
        {
            TypeReference receiver = accessor.HasThis ? accessor.DeclaringType : accessor.Parameters[0].ParameterType;
            nativeReceiver = IsSameType(receiver, field.DeclaringType);
            if (!nativeReceiver && !(accessor.HasThis && allowFacadeReceiver))
                return false;
        }

        if (read
            ? !IsSameType(field.FieldType, accessor.ReturnType)
            : accessor.ReturnType.MetadataType != MetadataType.Void || !IsSameType(field.FieldType, accessor.Parameters[valueOffset].ParameterType))
            return false;

        instruction.OpCode = accessor.HasThis && nativeReceiver ? OpCodes.Callvirt : OpCodes.Call;
        instruction.Operand = accessor;
        return true;
    }

    /// <summary>Validate the stack signature of an exact call redirect to a static adapter.</summary>
    public static bool HasStaticAdapterSignature(MethodReference source, MethodReference adapter)
    {
        int offset = source.HasThis ? 1 : 0;
        return !adapter.HasThis && !source.ExplicitThis && !adapter.ExplicitThis
            && source.CallingConvention == adapter.CallingConvention
            && adapter.Parameters.Count == source.Parameters.Count + offset
            && (!source.HasThis || (!source.DeclaringType.IsValueType && IsSameType(source.DeclaringType, adapter.Parameters[0].ParameterType)))
            && IsSameType(source.ReturnType, adapter.ReturnType)
            && ParametersMatch(source, adapter, targetOffset: offset);
    }

    /// <summary>Whether each source parameter has a matching type in the target signature.</summary>
    public static bool ParametersMatch(MethodReference source, MethodReference target, int targetOffset = 0)
    {
        if (source.Parameters.Count + targetOffset > target.Parameters.Count)
            return false;

        for (int i = 0; i < source.Parameters.Count; i++)
        {
            if (!IsSameType(source.Parameters[i].ParameterType, target.Parameters[i + targetOffset].ParameterType))
                return false;
        }

        return true;
    }

    /// <summary>Get the long equivalent for a short-jump op code.</summary>
    /// <param name="shortJumpCode">The short-jump op code.</param>
    /// <returns>Returns the new op code, or <c>null</c> if it isn't a short jump.</returns>
    public static OpCode? GetEquivalentLongJumpCode(OpCode shortJumpCode)
    {
        return shortJumpCode.Code switch
        {
            Code.Beq_S => OpCodes.Beq,
            Code.Bge_S => OpCodes.Bge,
            Code.Bge_Un_S => OpCodes.Bge_Un,
            Code.Bgt_S => OpCodes.Bgt,
            Code.Bgt_Un_S => OpCodes.Bgt_Un,
            Code.Ble_S => OpCodes.Ble,
            Code.Ble_Un_S => OpCodes.Ble_Un,
            Code.Blt_S => OpCodes.Blt,
            Code.Blt_Un_S => OpCodes.Blt_Un,
            Code.Bne_Un_S => OpCodes.Bne_Un,
            Code.Br_S => OpCodes.Br,
            Code.Brfalse_S => OpCodes.Brfalse,
            Code.Brtrue_S => OpCodes.Brtrue,
            Code.Leave_S => OpCodes.Leave,
            _ => null
        };
    }

    /****
    ** Cecil helpers
    ****/
    /// <summary>Get the full name for a type in the Mono.Cecil format, like <c>Netcode.NetCollection`1&lt;StardewValley.Objects.Furniture&gt;</c>.</summary>
    /// <param name="type">The type info.</param>
    public static string GetFullCecilName(Type type)
    {
        if (type.IsGenericParameter)
            return (type.DeclaringMethod is null ? "!" : "!!") + type.GenericParameterPosition;
        if (type.HasElementType)
        {
            Type element = type.GetElementType()!;
            return GetFullCecilName(element) + type.Name[element.Name.Length..];
        }

        if (type.IsGenericType)
        {
            Type[] genericTypes = type.GetGenericArguments();
            return $"{type.Namespace}.{type.Name}<{string.Join(",", genericTypes.Select(RewriteHelper.GetFullCecilName))}>";
        }

        Type? parentType = type.DeclaringType;
        return parentType != null
            ? $"{RewriteHelper.GetFullCecilName(parentType)}/{type.Name}"
            : $"{type.Namespace}.{type.Name}";
    }

    /// <summary>Get the resolved type for a Cecil type reference.</summary>
    /// <param name="type">The type reference.</param>
    public static Type? GetCSharpType(TypeReference type)
    {
        string typeName = RewriteHelper.GetReflectionName(type);
        return Type.GetType(typeName, false);
    }

    /// <summary>Get the .NET reflection full name for a Cecil type reference.</summary>
    /// <param name="type">The type reference.</param>
    public static string GetReflectionName(TypeReference type)
    {
        if (!type.IsGenericInstance)
            return $"{type.FullName},{type.Scope.Name}";

        var genericInstance = (GenericInstanceType)type;
        var genericArgs = genericInstance.GenericArguments.Select(row => "[" + RewriteHelper.GetReflectionName(row) + "]");
        return $"{genericInstance.Namespace}.{type.Name}[{string.Join(",", genericArgs)}],{type.Scope.Name}";
    }

    /// <summary>Get whether a type matches a type reference.</summary>
    /// <param name="type">The defined type.</param>
    /// <param name="reference">The type reference.</param>
    public static bool IsSameType(Type type, TypeReference reference)
    {
        return GetFullCecilName(type) == reference.FullName
            && (type == typeof(void) || type.IsValueType == reference.IsValueType);
    }

    /// <summary>Get whether two Cecil signatures use the same type.</summary>
    public static bool IsSameType(TypeReference type, TypeReference reference)
    {
        return type.FullName == reference.FullName
            && (type.MetadataType == MetadataType.Void || type.IsValueType == reference.IsValueType);
    }

    /// <summary>Determine whether two type IDs look like the same type, accounting for placeholder values such as !0.</summary>
    /// <param name="typeA">The type ID to compare.</param>
    /// <param name="typeB">The other type ID to compare.</param>
    /// <returns>true if the type IDs look like the same type, false if not.</returns>
    public static bool LooksLikeSameType(TypeReference? typeA, TypeReference? typeB)
    {
        return RewriteHelper.TypeDefinitionComparer.Equals(typeA, typeB);
    }

    /// <summary>Get whether a type reference and definition have the same namespace and name. This does <strong>not</strong> guarantee they point to the same type due to generics.</summary>
    /// <param name="typeReference">The type reference.</param>
    /// <param name="typeDefinition">The type definition.</param>
    /// <remarks>This avoids an issue where we can't compare <see cref="TypeReference.FullName"/> to <see cref="TypeReference.FullName"/> because of the different ways they handle generics (e.g. <c>List`1&lt;System.String&gt;</c> vs <c>List`1</c>).</remarks>
    public static bool HasSameNamespaceAndName(TypeReference? typeReference, TypeDefinition? typeDefinition)
    {
        return
            typeReference?.Namespace == typeDefinition?.Namespace
            && typeReference?.Name == typeDefinition?.Name;
    }

    /// <summary>Get whether a method definition matches the signature expected by a method reference.</summary>
    /// <param name="definition">The method definition.</param>
    /// <param name="reference">The method reference.</param>
    public static bool HasMatchingSignature(MethodBase definition, MethodReference reference)
    {
        //
        // duplicated by HasMatchingSignature(MethodDefinition, MethodReference) below
        //

        // same name
        if (definition.Name != reference.Name || definition.IsStatic == reference.HasThis
            || (definition is MethodInfo method && (!IsSameType(method.ReturnType, reference.ReturnType)
                || method.GetGenericArguments().Length != reference.GetElementMethod().GenericParameters.Count)))
            return false;

        // same arguments
        ParameterInfo[] definitionParameters = definition.GetParameters();
        Collection<ParameterDefinition> referenceParameters = reference.Parameters;
        if (referenceParameters.Count != definitionParameters.Length)
            return false;
        for (int i = 0; i < referenceParameters.Count; i++)
        {
            if (!RewriteHelper.IsSameType(definitionParameters[i].ParameterType, referenceParameters[i].ParameterType))
                return false;
        }
        return true;
    }

    /// <summary>Get whether a method definition matches the signature expected by a method reference.</summary>
    /// <param name="definition">The method definition.</param>
    /// <param name="reference">The method reference.</param>
    public static bool HasMatchingSignature(MethodDefinition definition, MethodReference reference)
    {
        return definition.Name == reference.Name
            && definition.HasThis == reference.HasThis
            && definition.ExplicitThis == reference.ExplicitThis
            && definition.CallingConvention == reference.CallingConvention
            && definition.GenericParameters.Count == reference.GetElementMethod().GenericParameters.Count
            && IsSameType(definition.ReturnType, reference.ReturnType)
            && definition.Parameters.Count == reference.Parameters.Count
            && ParametersMatch(reference, definition);
    }

    /// <summary>Get whether a type has a method whose signature matches the one expected by a method reference.</summary>
    /// <param name="type">The type to check.</param>
    /// <param name="reference">The method reference.</param>
    public static bool HasMatchingSignature(Type type, MethodReference reference)
    {
        if (reference.Name == ".ctor")
        {
            foreach (ConstructorInfo constructor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly | BindingFlags.Public))
            {
                if (RewriteHelper.HasMatchingSignature(constructor, reference))
                    return true;
            }
        }
        else
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly | BindingFlags.Public))
            {
                if (RewriteHelper.HasMatchingSignature(method, reference))
                    return true;
            }
        }

        return false;
    }

    /****
    ** Infrastructure helpers
    ****/
    /// <summary>Throw an exception indicating that a facade was constructed, which should never happen since they're only used through CIL rewrites.</summary>
    /// <exception cref="InvalidOperationException">An exception indicating the constructor was called incorrectly.</exception>
    public static void ThrowFakeConstructorCalled()
    {
        throw new InvalidOperationException("This constructor is only intended for the compiler and should never be called at runtime.");
    }
}
