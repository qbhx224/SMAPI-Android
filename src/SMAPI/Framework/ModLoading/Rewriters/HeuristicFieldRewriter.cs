using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Mono.Cecil;
using Mono.Cecil.Cil;
using StardewModdingAPI.Framework.ModLoading.Framework;

namespace StardewModdingAPI.Framework.ModLoading.Rewriters;

/// <summary>Automatically fix references to fields that have been replaced by a property or const field.</summary>
internal class HeuristicFieldRewriter : BaseInstructionHandler
{
    /*********
    ** Fields
    *********/
    /// <summary>The assembly names to which to rewrite broken references.</summary>
    private readonly ISet<string> RewriteReferencesToAssemblies;


    /*********
    ** Public methods
    *********/
    /// <summary>Construct an instance.</summary>
    /// <param name="rewriteReferencesToAssemblies">The assembly names to which to rewrite broken references.</param>
    public HeuristicFieldRewriter(ISet<string> rewriteReferencesToAssemblies)
        : base(defaultPhrase: "field changed to property") // ignored since we specify phrases
    {
        this.RewriteReferencesToAssemblies = rewriteReferencesToAssemblies;
    }

    /// <inheritdoc />
    public override bool Handle(ModuleDefinition module, ILProcessor cil, Instruction instruction)
    {
        // get field ref
        FieldReference? fieldRef = RewriteHelper.AsFieldReference(instruction);
        if (fieldRef is null || !this.ShouldValidate(fieldRef.DeclaringType)
            || fieldRef.DeclaringType is GenericInstanceType || instruction.Previous?.OpCode.OpCodeType == OpCodeType.Prefix)
            return false;

        // skip if not broken
        FieldDefinition? fieldDefinition = fieldRef.Resolve();
        if (fieldDefinition?.HasConstant == false && RewriteHelper.HasSameNamespaceAndName(fieldRef.DeclaringType, fieldDefinition.DeclaringType))
            return false;

        // rewrite if possible
        TypeDefinition? declaringType = fieldRef.DeclaringType.Resolve();
        bool isRead = instruction.OpCode == OpCodes.Ldsfld || instruction.OpCode == OpCodes.Ldfld;
        return
            this.TryRewriteToProperty(module, instruction, fieldRef, declaringType, isRead)
            || this.TryRewriteToConstField(instruction, fieldRef, fieldDefinition)
            || this.TryRewriteToInheritedField(module, instruction, fieldRef, fieldDefinition);
    }


    /*********
    ** Private methods
    *********/
    /// <summary>Whether references to the given type should be validated.</summary>
    /// <param name="type">The type reference.</param>
    private bool ShouldValidate([NotNullWhen(true)] TypeReference? type)
    {
        return type != null && this.RewriteReferencesToAssemblies.Contains(type.Scope.Name);
    }

    /// <summary>Try rewriting the field into a matching property.</summary>
    /// <param name="module">The assembly module containing the instruction.</param>
    /// <param name="instruction">The CIL instruction to rewrite.</param>
    /// <param name="fieldRef">The field reference.</param>
    /// <param name="declaringType">The type on which the field was defined.</param>
    /// <param name="isRead">Whether the field is being read; else it's being written to.</param>
    private bool TryRewriteToProperty(ModuleDefinition module, Instruction instruction, FieldReference fieldRef, TypeDefinition? declaringType, bool isRead)
    {
        MethodReference? accessor = null;
        if (declaringType is null)
            return false;

        foreach (PropertyDefinition property in declaringType.Properties)
        {
            if (property.Name != fieldRef.Name || property.HasParameters || !RewriteHelper.IsSameType(property.PropertyType, fieldRef.FieldType))
                continue;

            MethodDefinition? candidate = isRead ? property.GetMethod : property.SetMethod;
            bool isStatic = instruction.OpCode.Code is Code.Ldsfld or Code.Stsfld;
            if (candidate is not { IsPublic: true } || candidate.IsStatic != isStatic)
                continue;

            if (accessor is not null)
                return false;

            accessor = module.ImportReference(candidate);
        }

        if (accessor is null || !RewriteHelper.TryRewriteFieldAccess(instruction, fieldRef, accessor))
            return false;

        this.Phrases.Add($"{fieldRef.DeclaringType.Name}.{fieldRef.Name} (field => property)");
        return this.MarkRewritten();
    }

    /// <summary>Try rewriting the field into a matching const field.</summary>
    /// <param name="instruction">The CIL instruction to rewrite.</param>
    /// <param name="field">The field definition.</param>
    /// <param name="reference">The field reference used by the caller.</param>
    private bool TryRewriteToConstField(Instruction instruction, FieldReference reference, FieldDefinition? field)
    {
        // must have been a static field read, and the new field must be const
        if (instruction.OpCode != OpCodes.Ldsfld || field is not { HasConstant: true, IsLiteral: true, IsStatic: true, IsPublic: true }
            || !RewriteHelper.IsSameType(reference.FieldType, field.FieldType) || (field.Constant is null && field.FieldType.IsValueType))
            return false;

        // get opcode for value type
        Instruction? loadInstruction = RewriteHelper.GetLoadValueInstruction(field.Constant);
        if (loadInstruction == null)
            return false;

        // rewrite to constant
        instruction.OpCode = loadInstruction.OpCode;
        instruction.Operand = loadInstruction.Operand;

        this.Phrases.Add($"{field.DeclaringType.Name}.{field.Name} (field => const)");
        return this.MarkRewritten();
    }

    /// <summary>Try rewriting the field into a matching inherited field.</summary>
    /// <param name="module">The assembly module containing the instruction.</param>
    /// <param name="instruction">The CIL instruction to rewrite.</param>
    /// <param name="fieldRef">The field reference.</param>
    /// <param name="fieldDefinition">The actual field resolved by Cecil.</param>
    private bool TryRewriteToInheritedField(ModuleDefinition module, Instruction instruction, FieldReference fieldRef, FieldDefinition? fieldDefinition)
    {
        // skip if not resolvable
        if (fieldDefinition == null)
            return false;

        // skip if no rewrite needed
        if (RewriteHelper.HasSameNamespaceAndName(fieldRef.DeclaringType, fieldDefinition.DeclaringType))
            return false;

        if (instruction.OpCode.Code is not (Code.Ldfld or Code.Stfld)
            || fieldDefinition.IsStatic || !fieldDefinition.IsPublic
            || (instruction.OpCode == OpCodes.Stfld && fieldDefinition.IsInitOnly)
            || !RewriteHelper.IsSameType(fieldRef.FieldType, fieldDefinition.FieldType))
            return false;

        instruction.Operand = module.ImportReference(fieldDefinition);

        this.Phrases.Add($"{fieldRef.DeclaringType.Name}.{fieldRef.Name} -> {fieldDefinition.DeclaringType.Name}.{fieldRef.Name} (field now inherited)");
        return this.MarkRewritten();
    }
}
