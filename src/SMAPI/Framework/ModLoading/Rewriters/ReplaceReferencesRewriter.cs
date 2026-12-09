using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using StardewModdingAPI.Framework.ModLoading.Framework;

namespace StardewModdingAPI.Framework.ModLoading.Rewriters;

/// <summary>Rewrites references to types or type members so they point to a different type or member.</summary>
/// <remarks>
///   <para>
///     When a type or member was moved/renamed as-is in the game code, you can map it directly using methods like
///     <see cref="MapField"/>.
///   </para>
///
///   <para>
///     Otherwise you can use <see cref="MapFacade"/> to create a 'facade' type. This is a type which subclasses
///     the original type (if needed), and provides any number of members with the old signatures which internally
///     call the new members.
///   </para>
///
///   <para>Member mappings are only used in cases where the reference to the original member can't be resolved.</para>
///
///   <para>
///     To auto-map members to a facade type:
///     <list type="bullet">
///       <item>
///         <strong>Field</strong>: add a public property with the old name and type. Field reads/writes will be
///         auto-mapped to the property's get/set methods, if present. If a get/set method isn't present, that
///         reference will be kept as-is (so you can rewrite only reads or only writes if needed).
///       </item>
///       <item>
///         <strong>Property</strong> or <strong>Method</strong>: add a public property/method with the old name
///         and signature.
///       </item>
///       <item>
///         <strong>Constructor:</strong> add a public constructor with the old signature, <em>OR</em> a public
///         static method named 'Constructor' with the old signature which returns an instance of the intended
///         type. The latter avoids returning a facade instance to the calling code, which can cause errors (e.g.
///         when trying to write it to the save file).</item>
///     </list>
///   </para>
///
///   <para>
///     When adding a facade for a type with a required constructor, you'll need a constructor on the facade type.
///     This should be private and will never be called (unless you want to rewrite references to the original
///     constructors per the above). You can call <see cref="RewriteHelper.ThrowFakeConstructorCalled"/> in the
///     private constructor to enforce that facades aren't constructed manually.
///   </para>
/// </remarks>
internal class ReplaceReferencesRewriter : BaseInstructionHandler
{
    /*********
    ** Fields
    *********/
    /// <summary>The new types to reference, indexed by the old type's full name.</summary>
    private readonly Dictionary<string, Type> TypeMap = new();

    /// <summary>The new members to reference, indexed by the old member's full name.</summary>
    private readonly Dictionary<string, MemberInfo> MemberMap = new();

    private readonly Dictionary<(string Signature, bool IsStatic), (MethodInfo Getter, MethodInfo Setter)> FieldAccessMap = new();
    private readonly Dictionary<string, BaseConstructor> BaseConstructors = new();

    private sealed record BaseConstructor(
        ConstructorInfo Target,
        int[] ArgumentOrder,
        (int Argument, MethodInfo Method)? Conversion,
        (MethodInfo Method, int[] Arguments)? Initialize
    );


    /*********
    ** Public methods
    *********/
    /// <summary>Construct an instance.</summary>
    public ReplaceReferencesRewriter()
        : base(defaultPhrase: "type or member reference") { } // overridden by this.Phrases when a reference is replaced

    /****
    ** Management
    ****/
    /// <summary>Rewrite type references to point to another type.</summary>
    /// <param name="fromFullName">The full type name, like <c>Microsoft.Xna.Framework.Vector2</c>.</param>
    /// <param name="toType">The new type to reference.</param>
    public ReplaceReferencesRewriter MapType(string fromFullName, Type toType)
    {
        // validate parameters
        if (string.IsNullOrWhiteSpace(fromFullName))
            throw new ArgumentException("Can't replace a type given an empty name.", nameof(fromFullName));
        if (toType is null)
            throw new ArgumentException("Can't replace a type given a null target type.", nameof(toType));

        // add mapping
        if (!this.TypeMap.TryAdd(fromFullName, toType))
            throw new InvalidOperationException($"The '{fromFullName}' type is already mapped.");

        return this;
    }

    /// <summary>Rewrite field references to point to another field with the same field type (not necessarily on the same parent).</summary>
    /// <param name="fromFullName">The full field name, like <c>Microsoft.Xna.Framework.Vector2 StardewValley.Character::Tile</c>.</param>
    /// <param name="toType">The new type which will have the field.</param>
    /// <param name="toName">The new field name to reference.</param>
    public ReplaceReferencesRewriter MapField(string fromFullName, Type toType, string toName)
    {
        // validate parameters
        if (string.IsNullOrWhiteSpace(fromFullName))
            throw new ArgumentException("Can't replace a field given an empty name.", nameof(fromFullName));
        if (toType is null)
            throw new ArgumentException("Can't replace a field given a null target type.", nameof(toType));
        if (string.IsNullOrWhiteSpace(toName))
            throw new ArgumentException("Can't replace a field given an empty target name.", nameof(toName));

        // get field
        FieldInfo? toField;
        try
        {
            toField = toType.GetField(toName);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Required field {toType.FullName}::{toName} could not be loaded.", ex);
        }
        if (toField is null)
            throw new InvalidOperationException($"Required field {toType.FullName}::{toName} could not be found.");

        // add mapping
        return this.MapMember(fromFullName, toField, "field");
    }

    /// <summary>Rewrite field references to point to another field with the field and parent type.</summary>
    /// <param name="type">The type which has the old and new fields.</param>
    /// <param name="fromName">The field name.</param>
    /// <param name="toName">The new field name to reference.</param>
    public ReplaceReferencesRewriter MapFieldName(Type type, string fromName, string toName)
    {
        // validate parameters
        if (type is null)
            throw new ArgumentException("Can't replace a field given a null target type.", nameof(type));
        if (string.IsNullOrWhiteSpace(fromName))
            throw new ArgumentException("Can't replace a field given an empty name.", nameof(fromName));
        if (string.IsNullOrWhiteSpace(toName))
            throw new ArgumentException("Can't replace a field given an empty target name.", nameof(toName));

        // get field
        FieldInfo? toField;
        try
        {
            toField = type.GetField(toName);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Required field {type.FullName}::{toName} could not be loaded.", ex);
        }
        if (toField is null)
            throw new InvalidOperationException($"Required field {type.FullName}::{toName} could not be found.");

        // add mapping
        string fromFullName = $"{this.FormatCecilType(toField.FieldType)} {this.FormatCecilType(type)}::{fromName}";
        return this.MapMember(fromFullName, toField, "field");
    }

    /// <summary>Rewrite field references to point to a property with the same return type.</summary>
    /// <param name="fromFullName">The full field name, like <c>Microsoft.Xna.Framework.Vector2 StardewValley.Character::Tile</c>.</param>
    /// <param name="toType">The new type which will have the field.</param>
    /// <param name="toName">The new field name to reference.</param>
    public ReplaceReferencesRewriter MapFieldToProperty(string fromFullName, Type toType, string toName)
    {
        // validate parameters
        if (string.IsNullOrWhiteSpace(fromFullName))
            throw new ArgumentException("Can't replace a field given an empty name.", nameof(fromFullName));
        if (toType is null)
            throw new ArgumentException("Can't replace a field given a null target type.", nameof(toType));
        if (string.IsNullOrWhiteSpace(toName))
            throw new ArgumentException("Can't replace a field given an empty target name.", nameof(toType));

        // get field
        PropertyInfo? toProperty;
        try
        {
            toProperty = toType.GetProperty(toName);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Required property {toType.FullName}::{toName} could not be loaded.", ex);
        }
        if (toProperty is null)
            throw new InvalidOperationException($"Required property {toType.FullName}::{toName} could not be found.");

        // add mapping
        return this.MapMember(fromFullName, toProperty, "field-to-property");
    }

    /// <summary>Map ordinary field reads and writes to typed static bridges.</summary>
    public ReplaceReferencesRewriter MapFieldAccess(string fromFullName, MethodInfo getter, MethodInfo setter, bool isStatic = false)
    {
        this.FieldAccessMap.Add((fromFullName, isStatic), (getter, setter));
        return this;
    }

    /// <summary>Adapt a legacy base constructor call to a native constructor. An argument index of -1 loads the native default.</summary>
    public ReplaceReferencesRewriter MapBaseConstructor(
        Type type, Type[] legacyParameters, Type[] nativeParameters, int[] argumentOrder,
        (int Argument, MethodInfo Method)? conversion = null,
        (MethodInfo Method, int[] Arguments)? initialize = null)
    {
        ConstructorInfo target = type.GetConstructor(nativeParameters)
            ?? throw new InvalidOperationException($"Missing native constructor on {type.FullName}.");
        ParameterInfo[] parameters = target.GetParameters();
        if (argumentOrder.Length != parameters.Length)
            throw new ArgumentException("The argument order must match the native constructor's parameter count.", nameof(argumentOrder));

        for (int i = 0; i < argumentOrder.Length; i++)
        {
            int index = argumentOrder[i];
            if (index == -1 && parameters[i].IsOptional)
                continue;

            if (index < 0 || index >= legacyParameters.Length)
                throw new ArgumentException("Invalid native constructor argument index.", nameof(argumentOrder));

            Type argumentType = legacyParameters[index];
            if (conversion is { } adapter && adapter.Argument == index)
            {
                Type[] inputs = adapter.Method.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
                if (adapter.Method.IsStatic ? !inputs.SequenceEqual([argumentType]) : inputs.Length != 0 || adapter.Method.DeclaringType != argumentType)
                    throw new ArgumentException("The conversion must accept the legacy constructor argument.", nameof(conversion));
                argumentType = adapter.Method.ReturnType;
            }
            if (argumentType != nativeParameters[i])
                throw new ArgumentException("The argument type must match the native constructor parameter.", nameof(argumentOrder));
        }

        if (initialize is { } initializer)
        {
            ParameterInfo[] inputs = initializer.Method.GetParameters();
            if (!initializer.Method.IsStatic || initializer.Method.ReturnType != typeof(void)
                || inputs.Length != initializer.Arguments.Length + 1 || !inputs[0].ParameterType.IsAssignableFrom(type)
                || !inputs.Skip(1).Select(parameter => parameter.ParameterType).SequenceEqual(initializer.Arguments.Select(index => legacyParameters[index])))
                throw new ArgumentException("The initializer must accept the native instance and the selected legacy arguments.", nameof(initialize));
        }

        string signature = $"System.Void {this.FormatCecilType(type)}::.ctor({string.Join(",", legacyParameters.Select(this.FormatCecilType))})";
        this.BaseConstructors.Add(signature, new BaseConstructor(target, argumentOrder, conversion, initialize));
        return this;
    }

    /// <summary>Rewrite method references to point to another method with the same signature.</summary>
    /// <param name="fromFullName">The full method name, like <c>Microsoft.Xna.Framework.Vector2 StardewValley.Character::getTileLocation()</c>.</param>
    /// <param name="toType">The new type which will have the method.</param>
    /// <param name="toName">The new method name to reference.</param>
    /// <param name="parameterTypes">The method's parameter types to disambiguate between overloads, if needed.</param>
    public ReplaceReferencesRewriter MapMethod(string fromFullName, Type toType, string toName, Type[]? parameterTypes = null)
    {
        // validate parameters
        if (string.IsNullOrWhiteSpace(fromFullName))
            throw new ArgumentException("Can't replace a field given an empty name.", nameof(fromFullName));
        if (toType is null)
            throw new ArgumentException("Can't replace a field given a null target type.", nameof(toType));
        if (string.IsNullOrWhiteSpace(toName))
            throw new ArgumentException("Can't replace a field given an empty target name.", nameof(toType));

        // get method
        MethodInfo? method;
        try
        {
            method = parameterTypes is not null
                ? toType.GetMethod(toName, parameterTypes)
                : toType.GetMethod(toName);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Required method {toType.FullName}::{toName} could not be loaded.", ex);
        }
        if (method is null)
            throw new InvalidOperationException($"Required method {toType.FullName}::{toName} could not be found.");

        // add mapping
        return this.MapMember(fromFullName, method, "method");
    }

    /// <summary>Rewrite field, property, constructor, and method references to point to a matching equivalent on another class.</summary>
    /// <typeparam name="TFromType">The type to which references should be rewritten.</typeparam>
    /// <typeparam name="TFacade">The facade type to which to point matching references.</typeparam>
    /// <param name="mapDefaultConstructor">If the facade has a public constructor with no parameters, whether to rewrite references to empty constructors to use that one. (This is needed because .NET has no way to distinguish between an implicit and explicit constructor.)</param>
    public ReplaceReferencesRewriter MapFacade<TFromType, TFacade>(bool mapDefaultConstructor = false)
        where TFacade : TFromType, IRewriteFacade
    {
        if (typeof(IRewriteFacade).IsAssignableFrom(typeof(TFromType)))
            throw new InvalidOperationException("Can't rewrite a rewrite facade.");

        return this.MapFacade(typeof(TFromType).FullName!, typeof(TFacade), mapDefaultConstructor);
    }

    /// <summary>Rewrite field, property, constructor, and method references to point to a matching equivalent on another class.</summary>
    /// <param name="fromTypeName">The full name of the type to which references should be rewritten.</param>
    /// <param name="toType">The facade type to which to point matching references.</param>
    /// <param name="mapDefaultConstructor">If the facade has a public constructor with no parameters, whether to rewrite references to empty constructors to use that one. (This is needed because .NET has no way to distinguish between an implicit and explicit constructor.)</param>
    public ReplaceReferencesRewriter MapFacade(string fromTypeName, Type toType, bool mapDefaultConstructor = false)
    {
        // properties
        foreach (PropertyInfo property in toType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            string propertyType = this.FormatCecilType(property.PropertyType);

            // add getter
            MethodInfo? get = property.GetMethod;
            if (get is not null)
                this.MapMember($"{propertyType} {fromTypeName}::get_{property.Name}()", get, "method");

            // add setter
            MethodInfo? set = property.SetMethod;
            if (set is not null)
                this.MapMember($"System.Void {fromTypeName}::set_{property.Name}({propertyType})", set, "method");

            // add field => property
            this.MapMember($"{propertyType} {fromTypeName}::{property.Name}", property, "field-to-property");
        }

        // methods
        foreach (MethodInfo method in toType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (method.Name.StartsWith("get_") || method.Name.StartsWith("set_"))
                continue; // handled via properties above

            // map method
            {
                string fromFullName = $"{this.FormatCecilType(method.ReturnType)} {fromTypeName}::{method.Name}({this.FormatCecilParameterList(method.GetParameters())})";
                this.MapMember(fromFullName, method, "method");
            }

            // map constructor to static methods
            if (method is { IsStatic: true, Name: "Constructor" })
            {
                string fromFullName = $"System.Void {fromTypeName}::.ctor({this.FormatCecilParameterList(method.GetParameters())})";
                this.MapMember(fromFullName, method, "method");
            }
        }

        // constructors
        ConstructorInfo[] constructors = toType.GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        foreach (ConstructorInfo constructor in constructors)
        {
            ParameterInfo[] parameters = constructor.GetParameters();
            string fromFullName = $"System.Void {fromTypeName}::.ctor({this.FormatCecilParameterList(parameters)})";

            if (!mapDefaultConstructor && parameters.Length == 0)
                continue;

            this.MapMember(fromFullName, constructor, "constructor");
        }

        return this;
    }

    /****
    ** Handlers
    ****/
    /// <inheritdoc />
    public override bool Handle(ModuleDefinition module, TypeReference type, Action<TypeReference> replaceWith)
    {
        if (this.TypeMap.TryGetValue(type.FullName, out Type? newType))
        {
            replaceWith(module.ImportReference(newType));

            this.Phrases.Add($"{type.FullName} type");
            return this.MarkRewritten();
        }

        return false;
    }

    /// <inheritdoc />
    public override bool Handle(ModuleDefinition module, ILProcessor cil, Instruction instruction)
    {
        if (instruction.Operand is not MemberReference fromMember)
            return false;

        if (fromMember is MethodReference { Name: ".ctor", HasThis: true } baseConstructor && instruction.OpCode == OpCodes.Call)
        {
            return this.BaseConstructors.TryGetValue(baseConstructor.FullName, out BaseConstructor? adapter)
                && RewriteBaseConstructor(module, cil, instruction, baseConstructor, adapter)
                && this.OnRewritten(baseConstructor, "base constructor");
        }

        if (RewriteHelper.AsFieldReference(instruction) is { } field
            && this.FieldAccessMap.TryGetValue((field.FullName, instruction.OpCode.Code is Code.Ldsfld or Code.Stsfld), out var accessors))
        {
            MethodInfo accessor = instruction.OpCode.Code is Code.Ldfld or Code.Ldsfld ? accessors.Getter : accessors.Setter;
            return RewriteHelper.TryRewriteFieldAccess(instruction, field, module.ImportReference(accessor))
                && this.OnRewritten(field, "field");
        }

        // get target member
        if (!this.MemberMap.TryGetValue(fromMember.FullName, out MemberInfo? mappedToMethod))
        {
            // If this is a generic type, there's two cases where the above might not match:
            //   1. we mapped an open generic type like "Netcode.NetFieldBase`2::op_Implicit" without specific
            //      generic types;
            //   2. or due to Cecil's odd generic type handling, which can result in type names like
            //      "Netcode.NetFieldBase`2<!0,!1>".
            //
            // In either case, we can check for a mapping registered using the simple generic name like
            // "Netcode.NetFieldBase`2" (without type args) by using `GetElementType().FullName` instead.
            if (fromMember.DeclaringType is not GenericInstanceType)
                return false;
            if (!this.MemberMap.TryGetValue($"{fromMember.DeclaringType.GetElementType().FullName}::{fromMember.Name}", out mappedToMethod))
                return false;
        }

        // apply
        switch (mappedToMethod)
        {
            // constructor
            case ConstructorInfo toConstructor when fromMember is MethodReference constructor:
                if (instruction.OpCode != OpCodes.Newobj || constructor.Name != ".ctor" || !constructor.HasThis
                    || !RewriteHelper.HasMatchingSignature(toConstructor, constructor))
                    return false;

                instruction.Operand = module.ImportReference(toConstructor);
                return this.OnRewritten(fromMember, "constructor");

            // method
            case MethodInfo toMethod when fromMember is MethodReference fromMethod:
                if (instruction.OpCode.Code is not (Code.Call or Code.Callvirt or Code.Newobj or Code.Ldftn))
                    return false;

                // resolve generic method to a specific implementation
                if (toMethod.DeclaringType?.IsGenericTypeDefinition is true && fromMember.DeclaringType is GenericInstanceType generic)
                {
                    // get generic argument types
                    Type[] genericArgTypes = new Type[generic.GenericArguments.Count];
                    for (int i = 0; i < generic.GenericArguments.Count; i++)
                    {
                        Type? type = RewriteHelper.GetCSharpType(generic.GenericArguments[i]);
                        if (type is null)
                            return false;

                        genericArgTypes[i] = type;
                    }

                    // get method
                    MethodInfo? newMethod = toMethod.DeclaringType.MakeGenericType(genericArgTypes!)?.GetMethod(toMethod.Name);
                    if (newMethod is null)
                        return false;

                    toMethod = newMethod;
                }

                return RewriteMethod(module, instruction, fromMethod, toMethod)
                    && this.OnRewritten(fromMethod, "method");

            case FieldInfo toField when fromMember is FieldReference fromField:
                if (instruction.OpCode.Code is not (Code.Ldfld or Code.Ldflda or Code.Stfld or Code.Ldsfld or Code.Ldsflda or Code.Stsfld)
                    || toField.IsStatic != (instruction.OpCode.Code is Code.Ldsfld or Code.Ldsflda or Code.Stsfld)
                    || !RewriteHelper.IsSameType(toField.FieldType, fromField.FieldType)
                    || (!toField.IsStatic && fromField.DeclaringType.IsValueType != toField.DeclaringType!.IsValueType))
                    return false;

                instruction.Operand = module.ImportReference(toField);
                return this.OnRewritten(fromField, "field");

            case PropertyInfo toProperty when RewriteHelper.AsFieldReference(instruction) is { } fromField:
                MethodInfo? accessor = instruction.OpCode.Code is Code.Ldfld or Code.Ldsfld ? toProperty.GetMethod : toProperty.SetMethod;
                if (accessor is not { IsPublic: true })
                    return false;

                return RewriteHelper.TryRewriteFieldAccess(instruction, fromField, module.ImportReference(accessor),
                        allowFacadeReceiver: HasFieldlessFacadeReceiver(accessor.DeclaringType!, fromField.DeclaringType))
                    && this.OnRewritten(fromField, "field");
        }

        return false;
    }


    /*********
    ** Private methods
    *********/
    private static bool RewriteBaseConstructor(ModuleDefinition module, ILProcessor cil, Instruction instruction, MethodReference source, BaseConstructor adapter)
    {
        MethodDefinition caller = cil.Body.Method;
        if (source.ExplicitThis || source.CallingConvention != MethodCallingConvention.Default
            || !caller.IsConstructor || caller.IsStatic || caller.DeclaringType.BaseType is not { } baseType
            || !RewriteHelper.IsSameType(baseType, source.DeclaringType)
            || instruction.Previous?.OpCode.OpCodeType == OpCodeType.Prefix)
            return false;

        MethodReference target = module.ImportReference(adapter.Target);
        ParameterInfo[] parameters = adapter.Target.GetParameters();
        VariableDefinition[] arguments = source.Parameters.Select(parameter => new VariableDefinition(parameter.ParameterType)).ToArray();
        List<VariableDefinition> defaultLocals = new();
        List<Instruction> replacement = new();

        // Spill only the arguments. The uninitialized receiver is consumed by its native base constructor.
        for (int i = arguments.Length - 1; i >= 0; i--)
            replacement.Add(cil.Create(OpCodes.Stloc, arguments[i]));

        for (int i = 0; i < adapter.ArgumentOrder.Length; i++)
        {
            int index = adapter.ArgumentOrder[i];
            if (index < 0)
            {
                ParameterDefinition parameter = new(target.Parameters[i].ParameterType) { Constant = parameters[i].DefaultValue };
                if (!RewriteHelper.TryLoadDefault(module, parameter, replacement, defaultLocals))
                    return false;
            }
            else
            {
                replacement.Add(cil.Create(OpCodes.Ldloc, arguments[index]));
                if (adapter.Conversion is { } conversion && conversion.Argument == index)
                    replacement.Add(cil.Create(conversion.Method.IsStatic ? OpCodes.Call : OpCodes.Callvirt, module.ImportReference(conversion.Method)));
            }
        }
        replacement.Add(cil.Create(OpCodes.Call, target));

        if (adapter.Initialize is { } initializer)
        {
            replacement.Add(cil.Create(OpCodes.Ldarg_0));
            foreach (int index in initializer.Arguments)
                replacement.Add(cil.Create(OpCodes.Ldloc, arguments[index]));
            replacement.Add(cil.Create(OpCodes.Call, module.ImportReference(initializer.Method)));
        }

        foreach (VariableDefinition local in arguments.Concat(defaultLocals))
            cil.Body.Variables.Add(local);
        RewriteHelper.ReplaceWithSequence(cil, instruction, replacement);
        return true;
    }

    private static bool RewriteMethod(ModuleDefinition module, Instruction instruction, MethodReference source, MethodInfo method)
    {
        MethodReference target = module.ImportReference(method);
        if (instruction.OpCode == OpCodes.Newobj)
        {
            if (source.Name != ".ctor" || !source.HasThis || source.ReturnType.MetadataType != MetadataType.Void
                || source.ExplicitThis || source.CallingConvention != MethodCallingConvention.Default
                || !method.IsStatic || target.HasGenericParameters || target.Parameters.Count != source.Parameters.Count
                || !RewriteHelper.ParametersMatch(source, target)
                || !RewriteHelper.IsSameType(target.ReturnType, source.DeclaringType))
                return false;

            instruction.OpCode = OpCodes.Call;
            instruction.Operand = target;
            return true;
        }

        if (source.Name is ".ctor" or ".cctor" || source.ExplicitThis || target.ExplicitThis
            || source.CallingConvention != target.CallingConvention || (instruction.OpCode == OpCodes.Callvirt && !source.HasThis))
            return false;

        OpCode opcode = instruction.OpCode;
        if (source.HasThis && !target.HasThis)
        {
            if (instruction.OpCode == OpCodes.Ldftn || RewriteHelper.HasCallPrefix(instruction, Code.Constrained)
                || !RewriteHelper.HasStaticAdapterSignature(source, target))
                return false;

            opcode = OpCodes.Call;
        }
        else if (source.HasThis != target.HasThis || source.Parameters.Count != target.Parameters.Count)
            return false;
        else if (!source.ContainsGenericParameter && !target.ContainsGenericParameter
            && (!RewriteHelper.IsSameType(source.ReturnType, target.ReturnType) || !RewriteHelper.ParametersMatch(source, target)))
            return false;
        else if (source.HasThis)
        {
            // A function pointer or constrained call needs a receiver compatible with the actual declaring type.
            bool sameReceiver = RewriteHelper.IsSameType(source.DeclaringType, target.DeclaringType);
            if (!sameReceiver && (instruction.OpCode == OpCodes.Ldftn || RewriteHelper.HasCallPrefix(instruction, Code.Constrained)))
                return false;

            if (method.IsVirtual && !sameReceiver)
            {
                MethodInfo nativeSlot = method.GetBaseDefinition();
                if (nativeSlot != method && RewriteHelper.IsSameType(nativeSlot.DeclaringType!, source.DeclaringType))
                    target = module.ImportReference(nativeSlot);
                else if (HasFieldlessFacadeReceiver(method.DeclaringType!, source.DeclaringType))
                    opcode = OpCodes.Call;
                else
                    return false;
            }
        }

        if (source is GenericInstanceMethod generic)
        {
            if (target.GenericParameters.Count != generic.GenericArguments.Count)
                return false;

            GenericInstanceMethod closed = new(target);
            foreach (TypeReference argument in generic.GenericArguments)
                closed.GenericArguments.Add(argument);
            target = closed;
        }
        else if (target.HasGenericParameters && instruction.OpCode != OpCodes.Ldftn)
            return false;

        instruction.OpCode = opcode;
        instruction.Operand = target;
        return true;
    }

    private static bool HasFieldlessFacadeReceiver(Type facade, TypeReference receiver)
    {
        if (receiver.IsValueType)
            return false;

        for (Type? type = facade; type is not null && typeof(IRewriteFacade).IsAssignableFrom(type); type = type.BaseType)
        {
            if (type.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length != 0)
                return false;

            if (type.BaseType is { } parent && RewriteHelper.IsSameType(parent, receiver))
                return true;
        }

        return false;
    }

    /// <summary>Add a member to replace.</summary>
    /// <param name="fromFullName">The full member name, like <c>Microsoft.Xna.Framework.Vector2 StardewValley.Character::getTileLocation()</c>.</param>
    /// <param name="toMember">The new member to reference.</param>
    /// <param name="typeLabel">A human-readable label for the reference type, like 'field' or 'method'.</param>
    private ReplaceReferencesRewriter MapMember(string fromFullName, MemberInfo toMember, string typeLabel)
    {
        // validate parameters
        if (string.IsNullOrWhiteSpace(fromFullName))
            throw new ArgumentException($"Can't replace a {typeLabel} given an empty name.", nameof(fromFullName));
        if (toMember is null)
            throw new InvalidOperationException($"The replacement {typeLabel} for '{fromFullName}' can't be null.");

        // add mapping
        if (!this.MemberMap.TryAdd(fromFullName, toMember))
            throw new InvalidOperationException($"The '{fromFullName}' {typeLabel} is already mapped.");

        return this;
    }

    /// <summary>Update the rewriter state after an reference is replaced.</summary>
    /// <param name="fromMember">The previous member reference.</param>
    /// <param name="typeLabel">A human-readable label for the reference type, like 'field' or 'method'.</param>
    public bool OnRewritten(MemberReference fromMember, string typeLabel)
    {
        this.Phrases.Add($"{fromMember.DeclaringType!.Name}.{fromMember.Name} {typeLabel}");
        return this.MarkRewritten();
    }

    /// <summary>Get a formatted type name in the Cecil full-method-name format.</summary>
    /// <param name="type">The type to format.</param>
    private string FormatCecilType(Type type)
    {
        return RewriteHelper.GetFullCecilName(type);
    }

    /// <summary>Get a formatted parameter list in the Cecil full-method-name format.</summary>
    /// <param name="parameters">The parameter list to format.</param>
    private string FormatCecilParameterList(ParameterInfo[] parameters)
    {
        var paramTypes = parameters.Select(p => RewriteHelper.GetFullCecilName(p.ParameterType));
        return string.Join(",", paramTypes);
    }
}
