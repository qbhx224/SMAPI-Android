using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace StardewModdingAPI.AndroidRuntime.Compat.Rewriters;

/// <summary>
/// Runtime reflection compatibility bridge targeted by <see cref="AndroidCompatRewriterPipeline"/>.
/// Resolves known PC-to-Android method signature divergences (NetCollection.Add overload ambiguity,
/// trailing optional parameters, and <see cref="List{T}"/> vs <see cref="IList{T}"/>) and accesses non-public game fields.
/// </summary>
public static class AndroidReflectionBridge
{
    private readonly struct FallbackLookupKey : IEquatable<FallbackLookupKey>
    {
        public readonly Type Owner;
        public readonly string MethodName;
        public readonly Type[] Parameters;
        public readonly bool DeclaredOnly;
        private readonly int Hash;

        public FallbackLookupKey(Type owner, string methodName, Type[] parameters, bool declaredOnly)
        {
            this.Owner = owner;
            this.MethodName = methodName;
            this.Parameters = parameters;
            this.DeclaredOnly = declaredOnly;

            HashCode hc = new();
            hc.Add(owner);
            hc.Add(methodName, StringComparer.Ordinal);
            hc.Add(declaredOnly);
            for (int i = 0; i < parameters.Length; i++)
                hc.Add(parameters[i]);
            this.Hash = hc.ToHashCode();
        }

        public bool Equals(FallbackLookupKey other)
        {
            if (this.Hash != other.Hash
                || this.DeclaredOnly != other.DeclaredOnly
                || this.Owner != other.Owner
                || !string.Equals(this.MethodName, other.MethodName, StringComparison.Ordinal)
                || this.Parameters.Length != other.Parameters.Length)
                return false;

            for (int i = 0; i < this.Parameters.Length; i++)
            {
                if (this.Parameters[i] != other.Parameters[i])
                    return false;
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is FallbackLookupKey other && this.Equals(other);
        public override int GetHashCode() => this.Hash;
    }

    private static readonly ConcurrentDictionary<FallbackLookupKey, MethodInfo?> FallbackCache = new();
    private static readonly ConcurrentDictionary<(Type DeclaringType, string Name, Type FieldType, bool IsStatic), FieldInfo> FieldCache = new();
    private static readonly ConditionalWeakTable<Assembly, string> AssemblyLocations = new();

    /// <summary>Record the original on-disk path for a mod assembly loaded from rewritten bytes in memory.</summary>
    internal static void RegisterAssemblyLocation(Assembly? assembly, string? path)
    {
        if (assembly is not null && !string.IsNullOrWhiteSpace(path))
            AssemblyLocations.AddOrUpdate(assembly, path);
    }

    /// <summary>
    /// Safe replacement for <see cref="Assembly.Location"/> that falls back to the original on-disk mod DLL path
    /// when SMAPI loaded a rewritten assembly from memory via <see cref="Assembly.Load(byte[], byte[])"/>.
    /// </summary>
    public static string GetAssemblyLocation(Assembly? assembly)
    {
        if (assembly is null)
            return string.Empty;

        string location = assembly.Location;
        if (!string.IsNullOrEmpty(location))
            return location;

        return AssemblyLocations.TryGetValue(assembly, out string? registered)
            ? registered
            : string.Empty;
    }

    /// <summary>Read an instance field from rewritten mod code.</summary>
    public static T GetInstanceField<T>(object instance, Type declaringType, string fieldName)
        => (T)GetField<T>(declaringType, fieldName, isStatic: false).GetValue(instance ?? throw new NullReferenceException())!;

    /// <summary>Write an instance field from rewritten mod code.</summary>
    public static void SetInstanceField<T>(object instance, T value, Type declaringType, string fieldName)
        => GetField<T>(declaringType, fieldName, isStatic: false).SetValue(instance ?? throw new NullReferenceException(), value);

    /// <summary>Read a static field from rewritten mod code.</summary>
    public static T GetStaticField<T>(Type declaringType, string fieldName)
        => (T)GetField<T>(declaringType, fieldName, isStatic: true).GetValue(null)!;

    /// <summary>Write a static field from rewritten mod code.</summary>
    public static void SetStaticField<T>(T value, Type declaringType, string fieldName)
        => GetField<T>(declaringType, fieldName, isStatic: true).SetValue(null, value);

    /// <summary>
    /// Create a reflection-backed field getter delegate without emitting a <see cref="System.Reflection.Emit.DynamicMethod"/>.
    /// Avoids Mono (.NET 9 Android) <see cref="FieldAccessException"/> on private game/MonoGame fields (e.g., StardewUI reading <c>SpriteBatch._blendState</c>)
    /// and avoids Mono ARM64 SGen hazards with long-lived dynamic methods.
    /// </summary>
    public static Func<TObject, TValue> CreateFieldGetter<TObject, TValue>(FieldInfo fieldInfo)
    {
        ArgumentNullException.ThrowIfNull(fieldInfo);
        return obj =>
        {
            object? value = fieldInfo.GetValue(obj);
            return value is null ? default! : (TValue)value;
        };
    }

    /// <summary>
    /// Create a reflection-backed instance field setter delegate without emitting a <see cref="System.Reflection.Emit.DynamicMethod"/>.
    /// Avoids Mono (.NET 9 Android) <see cref="FieldAccessException"/> on private game/MonoGame fields.
    /// </summary>
    public static Action<TObject, TValue> CreateFieldSetter<TObject, TValue>(FieldInfo fieldInfo)
    {
        ArgumentNullException.ThrowIfNull(fieldInfo);
        return (obj, value) => fieldInfo.SetValue(obj, value);
    }

    /// <summary>
    /// Create a reflection-backed static field getter delegate without emitting a <see cref="System.Reflection.Emit.DynamicMethod"/>.
    /// </summary>
    public static Func<TValue> CreateStaticFieldGetter<TValue>(FieldInfo fieldInfo)
    {
        ArgumentNullException.ThrowIfNull(fieldInfo);
        return () =>
        {
            object? value = fieldInfo.GetValue(null);
            return value is null ? default! : (TValue)value;
        };
    }

    /// <summary>
    /// Create a reflection-backed static field setter delegate without emitting a <see cref="System.Reflection.Emit.DynamicMethod"/>.
    /// </summary>
    public static Action<TValue> CreateStaticFieldSetter<TValue>(FieldInfo fieldInfo)
    {
        ArgumentNullException.ThrowIfNull(fieldInfo);
        return value => fieldInfo.SetValue(null, value);
    }

    private static FieldInfo GetField<T>(Type declaringType, string fieldName, bool isStatic)
        => FieldCache.GetOrAdd((declaringType, fieldName, typeof(T), isStatic), static key =>
        {
            const BindingFlags visibility = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic;
            BindingFlags flags = visibility | (key.IsStatic ? BindingFlags.Static : BindingFlags.Instance);
            FieldInfo? field = key.DeclaringType.GetField(key.Name, flags);

            if (field?.FieldType != key.FieldType || (!key.IsStatic && key.DeclaringType.IsValueType))
                throw new MissingFieldException(key.DeclaringType.FullName, key.Name);

            return field;
        });

    /// <summary>Safe replacement for <see cref="Type.GetMethod(string)"/> that disambiguates <c>NetCollection&lt;T&gt;.Add</c> on Android.</summary>
    public static MethodInfo? GetMethodByName(Type? type, string name)
    {
        if (type is null)
            return null;

        if (name == "Add"
            && type.IsGenericType
            && type.GetGenericTypeDefinition().FullName == "Netcode.NetCollection`1")
        {
            return type.GetMethod(name, [type.GetGenericArguments()[0]]);
        }

        return type.GetMethod(name);
    }

    /// <summary>Safe replacement for <see cref="Type.GetMethod(string, Type[])"/> that falls back to compatible Android game signatures.</summary>
    public static MethodInfo? GetMethodByNameAndTypes(Type? type, string name, Type[]? types)
    {
        if (type is null)
            return null;
        if (types is null)
            return type.GetMethod(name, types!);

        return type.GetMethod(name, types)
            ?? ResolveCompatibleFallback(type, name, types, generics: null, declaredOnly: false);
    }

    /// <summary>Safe replacement for <see cref="Type.GetMethod(string, BindingFlags, Binder, Type[], ParameterModifier[])"/>.</summary>
    public static MethodInfo? GetMethodByNameFlagsAndTypes(Type? type, string name, BindingFlags bindingAttr, Binder? binder, Type[]? types, ParameterModifier[]? modifiers)
    {
        if (type is null)
            return null;
        if (types is null)
            return type.GetMethod(name, bindingAttr, binder, types!, modifiers);

        return type.GetMethod(name, bindingAttr, binder, types, modifiers)
            ?? ResolveCompatibleFallback(type, name, types, generics: null, declaredOnly: (bindingAttr & BindingFlags.DeclaredOnly) != 0);
    }

    /// <summary>Safe replacement for <see cref="Type.GetConstructor(BindingFlags, Binder, Type[], ParameterModifier[])"/>.</summary>
    public static ConstructorInfo? GetConstructorByFlagsAndTypes(Type? type, BindingFlags bindingAttr, Binder? binder, Type[]? types, ParameterModifier[]? modifiers)
    {
        if (type is null)
            return null;
        if (types is null)
            return type.GetConstructor(bindingAttr, binder, types!, modifiers);

        return type.GetConstructor(bindingAttr, binder, types, modifiers)
            ?? ResolveCompatibleConstructor(type, types);
    }

    /// <summary>Safe replacement for <see cref="AccessTools.Constructor(Type, Type[], bool)"/>.</summary>
    public static ConstructorInfo? Constructor(Type? type, Type[]? parameters = null, bool searchForStatic = false)
    {
        ConstructorInfo? exact = AccessTools.Constructor(type, parameters, searchForStatic);
        if (exact is not null || searchForStatic || type is null || parameters is null)
            return exact;
        return ResolveCompatibleConstructor(type, parameters);
    }

    /// <summary>Safe replacement for <see cref="AccessTools.DeclaredConstructor(Type, Type[], bool)"/>.</summary>
    public static ConstructorInfo? DeclaredConstructor(Type? type, Type[]? parameters = null, bool searchForStatic = false)
    {
        ConstructorInfo? exact = AccessTools.DeclaredConstructor(type, parameters, searchForStatic);
        if (exact is not null || searchForStatic || type is null || parameters is null)
            return exact;
        return ResolveCompatibleConstructor(type, parameters);
    }

    /// <summary>
    /// Safe replacement for <see cref="Type.GetConstructor(Type[])"/> that falls back to a unique Android game
    /// constructor whose leading parameters match <paramref name="types"/> (e.g., <c>CollectionsPage(int,int,int,int,float,float,int)</c>).
    /// </summary>
    public static ConstructorInfo? GetConstructorByTypes(Type? type, Type[]? types)
    {
        if (type is null)
            return null;
        if (types is null)
            return type.GetConstructor(types!);

        return type.GetConstructor(types)
            ?? ResolveCompatibleConstructor(type, types);
    }

    private static ConstructorInfo? ResolveCompatibleConstructor(Type type, Type[] types)
    {
        string? asmName = type.Assembly.GetName().Name;
        if (asmName is not ("StardewValley" or "Stardew Valley"))
            return null;

        ConstructorInfo? optionalMatch = null;
        int optionalMatchCount = 0;
        ConstructorInfo? prefixMatch = null;
        int prefixMatchCount = 0;

        foreach (ConstructorInfo candidate in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            ParameterInfo[] actualParams = candidate.GetParameters();
            if (actualParams.Length <= types.Length)
                continue;

            bool prefixOk = true;
            for (int i = 0; i < types.Length; i++)
            {
                if (!IsCompatibleParameterType(types[i], actualParams[i].ParameterType))
                {
                    prefixOk = false;
                    break;
                }
            }
            if (!prefixOk)
                continue;

            bool trailingAllOptional = true;
            for (int i = types.Length; i < actualParams.Length; i++)
            {
                if (!actualParams[i].IsOptional)
                {
                    trailingAllOptional = false;
                    break;
                }
            }

            if (trailingAllOptional)
            {
                optionalMatch = candidate;
                optionalMatchCount++;
            }

            prefixMatch = candidate;
            prefixMatchCount++;
        }

        if (optionalMatchCount == 1)
            return optionalMatch;
        if (prefixMatchCount == 1)
            return prefixMatch;
        return null;
    }

    /// <summary>Safe replacement for <see cref="AccessTools.DeclaredMethod(Type, string, Type[], Type[])"/>.</summary>
    public static MethodInfo? DeclaredMethod(Type? type, string name, Type[]? parameters = null, Type[]? generics = null)
    {
        return AccessTools.DeclaredMethod(type, name, parameters, generics)
            ?? ResolveCompatibleFallback(type, name, parameters, generics, declaredOnly: true);
    }

    /// <summary>Safe replacement for <see cref="AccessTools.Method(Type, string, Type[], Type[])"/>.</summary>
    public static MethodInfo? Method(Type? type, string name, Type[]? parameters = null, Type[]? generics = null)
    {
        return AccessTools.Method(type, name, parameters, generics)
            ?? ResolveCompatibleFallback(type, name, parameters, generics, declaredOnly: false);
    }

    /// <summary>Resolve an Android-compatible game method fallback when exact reflection/Harmony lookup returns <c>null</c>.</summary>
    internal static MethodInfo? ResolveCompatibleMethod(Type? type, string name, Type[]? parameters, bool declaredOnly)
        => ResolveCompatibleFallback(type, name, parameters, generics: null, declaredOnly);

    private static MethodInfo? ResolveCompatibleFallback(Type? type, string name, Type[]? parameters, Type[]? generics, bool declaredOnly)
    {
        if (type is null || (generics is not null && generics.Length != 0))
            return null;

        string? asmName = type.Assembly.GetName().Name;
        if (asmName is not ("StardewValley" or "Stardew Valley"))
            return null;

        // PC 1.6.9+ renamed CarpenterMenu.setNewActiveBlueprint() to SetNewActiveBlueprint(int / BlueprintEntry).
        if (string.Equals(name, "SetNewActiveBlueprint", StringComparison.Ordinal)
            && string.Equals(type.FullName, "StardewValley.Menus.CarpenterMenu", StringComparison.Ordinal))
        {
            return type.GetMethod(
                "setNewActiveBlueprint",
                BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null
            );
        }

        if (parameters is null)
            return null;

        FallbackLookupKey key = new(type, name, parameters, declaredOnly);
        return FallbackCache.GetOrAdd(key, static k => ScanForCompatibleMethod(k.Owner, k.MethodName, k.Parameters, k.DeclaredOnly));
    }

    private static MethodInfo? ScanForCompatibleMethod(Type startType, string name, Type[] requestedParams, bool declaredOnly)
    {
        const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        for (Type? current = startType; current is not null; current = declaredOnly ? null : current.BaseType)
        {
            MethodInfo? match = null;
            int matchCount = 0;

            foreach (MethodInfo candidate in current.GetMethods(flags))
            {
                if (!string.Equals(candidate.Name, name, StringComparison.Ordinal) || candidate.ContainsGenericParameters)
                    continue;

                ParameterInfo[] actualParams = candidate.GetParameters();
                if (actualParams.Length < requestedParams.Length)
                    continue;

                bool prefixMatches = true;
                bool hasDifference = actualParams.Length > requestedParams.Length;
                for (int i = 0; i < requestedParams.Length; i++)
                {
                    Type actualType = actualParams[i].ParameterType;
                    if (requestedParams[i] != actualType)
                    {
                        if (!IsCompatibleParameterType(requestedParams[i], actualType))
                        {
                            prefixMatches = false;
                            break;
                        }
                        hasDifference = true;
                    }
                }

                if (!prefixMatches || !hasDifference)
                    continue;

                bool trailingAllOptional = true;
                for (int i = requestedParams.Length; i < actualParams.Length; i++)
                {
                    if (!actualParams[i].IsOptional)
                    {
                        trailingAllOptional = false;
                        break;
                    }
                }

                if (!trailingAllOptional)
                    continue;

                match = candidate;
                matchCount++;
                if (matchCount > 1)
                    return null; // ambiguous
            }

            if (matchCount == 1)
                return match;
        }

        return null;
    }

    private static bool IsCompatibleParameterType(Type? requested, Type? actual)
    {
        if (requested == actual)
            return true;

        if (requested is null || actual is null || !requested.IsGenericType || !actual.IsGenericType)
            return false;

        return requested.GetGenericTypeDefinition() == typeof(List<>)
            && actual.GetGenericTypeDefinition() == typeof(IList<>)
            && requested.GetGenericArguments().SequenceEqual(actual.GetGenericArguments());
    }
}
