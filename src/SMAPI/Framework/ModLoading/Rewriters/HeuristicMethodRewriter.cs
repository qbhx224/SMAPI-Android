using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;
using StardewModdingAPI.Framework.ModLoading.Framework;

namespace StardewModdingAPI.Framework.ModLoading.Rewriters;

/// <summary>Automatically fix references to methods that had extra optional parameters added.</summary>
internal class HeuristicMethodRewriter : BaseInstructionHandler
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
    public HeuristicMethodRewriter(ISet<string> rewriteReferencesToAssemblies)
        : base(defaultPhrase: "methods with missing parameters") // ignored since we specify phrases
    {
        this.RewriteReferencesToAssemblies = rewriteReferencesToAssemblies;
    }

    /// <inheritdoc />
    public override bool Handle(ModuleDefinition module, ILProcessor cil, Instruction instruction)
    {
        // get method ref
        MethodReference? methodRef = RewriteHelper.AsMethodReference(instruction);
        if (methodRef is null || !this.ShouldValidate(methodRef.DeclaringType)
            || methodRef is MethodSpecification || methodRef.HasGenericParameters
            || methodRef.DeclaringType is GenericInstanceType || methodRef.DeclaringType.HasGenericParameters
            || methodRef.ExplicitThis || methodRef.CallingConvention != MethodCallingConvention.Default
            || (instruction.OpCode == OpCodes.Callvirt && !methodRef.HasThis)
            || (instruction.OpCode == OpCodes.Newobj && (!methodRef.HasThis || methodRef.Name != ".ctor")))
            return false;

        // skip if not broken
        if (methodRef.Resolve() != null)
            return false;

        // get type
        TypeDefinition? type = methodRef.DeclaringType.Resolve();
        if (type == null)
            return false;

        // get method definition
        int firstMissingIndex = methodRef.Parameters.Count;
        MethodDefinition? method = null;
        foreach (MethodDefinition match in type.Methods)
        {
            if (match.Name != methodRef.Name
                || match.HasThis != methodRef.HasThis
                || match.ExplicitThis != methodRef.ExplicitThis
                || match.CallingConvention != methodRef.CallingConvention
                || match.HasGenericParameters
                || !RewriteHelper.IsSameType(match.ReturnType, methodRef.ReturnType)
                || !(match.IsPublic || (match.IsConstructor && (match.IsFamily || match.IsFamilyOrAssembly)
                    && instruction.OpCode == OpCodes.Call && cil.Body.Method.DeclaringType.BaseType?.FullName == type.FullName))
                || firstMissingIndex >= match.Parameters.Count
                || !RewriteHelper.ParametersMatch(methodRef, match)
                || !this.RemainingParametersAreOptional(match.Parameters, startAt: firstMissingIndex))
                continue;

            if (method is not null)
                return false;

            method = match;
        }
        if (method is null)
            return false;

        List<Instruction> loads = new();
        List<VariableDefinition> locals = new();
        for (int i = firstMissingIndex; i < method.Parameters.Count; i++)
        {
            if (!RewriteHelper.TryLoadDefault(module, method.Parameters[i], loads, locals))
                return false;
        }

        foreach (VariableDefinition local in locals)
            cil.Body.Variables.Add(local);

        instruction.Operand = module.ImportReference(method);
        RewriteHelper.InsertCallArguments(cil, instruction, loads);

        this.Phrases.Add($"{methodRef.DeclaringType.Name}.{methodRef.Name} (added missing optional parameters)");
        return this.MarkRewritten();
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

    /// <summary>Get whether all parameters starting from the given index are marked optional.</summary>
    /// <param name="parameters">The parameters to check.</param>
    /// <param name="startAt">The index of the first parameter to check.</param>
    private bool RemainingParametersAreOptional(Collection<ParameterDefinition> parameters, int startAt)
    {
        for (int i = startAt; i < parameters.Count; i++)
        {
            if (!parameters[i].IsOptional)
                return false;
        }

        return true;
    }
}
