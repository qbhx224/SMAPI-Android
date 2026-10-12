using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace StardewModdingAPI.Mobile.Compat;

/// <summary>
/// Runtime reflection compatibility bridge targeted by <see cref="AndroidCompatRewriterPipeline"/>.
/// Resolves known PC-to-Android method signature divergences (NetCollection.Add overload ambiguity,
/// trailing optional parameters, and <see cref="List{T}"/> vs <see cref="IList{T}"/>) with memoized caching.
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

    private static MethodInfo? ResolveCompatibleFallback(Type? type, string name, Type[]? parameters, Type[]? generics, bool declaredOnly)
    {
        if (type is null || parameters is null || (generics is not null && generics.Length != 0))
            return null;

        string? asmName = type.Assembly.GetName().Name;
        if (asmName is not ("StardewValley" or "Stardew Valley"))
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
