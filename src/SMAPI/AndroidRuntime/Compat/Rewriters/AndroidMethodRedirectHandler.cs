#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Framework.ModLoading.Framework;
using StardewModdingAPI.Internal;

namespace StardewModdingAPI.AndroidRuntime.Compat.Rewriters;

/// <summary>
/// Table-driven CIL instruction handler that redirects desktop PC method calls to Android-compatible
/// static shims or runs custom per-type call transforms.
/// </summary>
internal sealed class AndroidMethodRedirectHandler : BaseInstructionHandler
{
    /// <summary>Custom transform invoked for every call targeting a registered declaring type.</summary>
    internal delegate bool CallTransform(MethodReference method, ModuleDefinition module, ILProcessor cil, Instruction instruction);

    private readonly Dictionary<string, MethodInfo> methodRedirects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CallTransform> typeTransforms = new(StringComparer.Ordinal);

    public AndroidMethodRedirectHandler()
        : base("Android method compatibility redirect")
    {
    }

    /// <summary>Redirect an exact Cecil method signature to a static adapter method.</summary>
    public AndroidMethodRedirectHandler RedirectMethod(string pcMethodFullName, MethodInfo staticAdapter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pcMethodFullName);
        ArgumentNullException.ThrowIfNull(staticAdapter);
        this.methodRedirects[pcMethodFullName] = staticAdapter;
        return this;
    }

    /// <summary>Register a custom transform for calls whose declaring type matches <paramref name="declaringTypeFullName"/>.</summary>
    public AndroidMethodRedirectHandler TransformCallsOnType(string declaringTypeFullName, CallTransform transform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(declaringTypeFullName);
        ArgumentNullException.ThrowIfNull(transform);
        this.typeTransforms[declaringTypeFullName] = transform;
        return this;
    }

    /// <inheritdoc />
    public override bool Handle(ModuleDefinition module, ILProcessor cil, Instruction instruction)
    {
        MethodReference? targetMethod = RewriteHelper.AsMethodReference(instruction);
        if (targetMethod is null || instruction.OpCode.Code is not (Code.Call or Code.Callvirt or Code.Newobj)
            || (instruction.OpCode == OpCodes.Callvirt && !targetMethod.HasThis)
            || RewriteHelper.HasCallPrefix(instruction, Code.Constrained))
            return false;

        string fullName = targetMethod.FullName;
        try
        {
            if (targetMethod.DeclaringType is { FullName: { } declaringTypeName }
                && this.typeTransforms.TryGetValue(declaringTypeName, out CallTransform? transform)
                && transform(targetMethod, module, cil, instruction))
            {
                this.Phrases.Add($"Android compat redirect: {fullName}");
                return this.MarkRewritten();
            }

            if (instruction.OpCode.Code == Code.Newobj || targetMethod.Name is ".ctor" or ".cctor")
                return false;

            if (!this.methodRedirects.TryGetValue(fullName, out MethodInfo? adapter))
                return false;

            MethodReference imported = module.ImportReference(adapter);
            if (!RewriteHelper.HasStaticAdapterSignature(targetMethod, imported))
                return false;

            instruction.OpCode = OpCodes.Call;
            instruction.Operand = imported;

            this.Phrases.Add($"Android compat redirect: {fullName}");
            return this.MarkRewritten();
        }
        catch (Exception ex)
        {
            SCore.Instance?.SMAPIMonitor?.Log(ex.GetLogSummary(), LogLevel.Error);
            return false;
        }
    }
}
#endif
