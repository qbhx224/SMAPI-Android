using System;
using System.Reflection;
using HarmonyLib;

namespace StardewModdingAPI.AndroidRuntime.Runtime;

/// <summary>
/// Helpers for caching non-public member accessors on Android without DynamicMethod IL emission
/// (avoiding Mono .NET 9 ARM64 SGen worker crashes on long-lived DynamicMethod descriptors).
/// Prefer .NET 9 <c>[UnsafeAccessor]</c> for compile-time-known types; use these helpers for
/// dynamically resolved internal types and non-public properties via <c>Delegate.CreateDelegate</c>.
/// </summary>
internal static class FastFieldAccessor
{
    /// <summary>Create a zero-boxing getter delegate for an instance field.</summary>
    internal static Func<TOwner, TValue>? CreateFieldGetter<TOwner, TValue>(string fieldName)
        where TOwner : class
    {
        return CreateFieldGetter<TOwner, TValue>(typeof(TOwner), fieldName);
    }

    /// <summary>Create a zero-boxing getter delegate for an instance field declared on <paramref name="searchType"/> or its base types.</summary>
    internal static Func<TOwner, TValue>? CreateFieldGetter<TOwner, TValue>(Type searchType, string fieldName)
        where TOwner : class
    {
        FieldInfo? field = AccessTools.Field(searchType, fieldName);
        if (field is null || field.IsStatic || field.FieldType != typeof(TValue))
            return null;

        return instance => (TValue)field.GetValue(instance)!;
    }

    /// <summary>Create a zero-boxing setter delegate for an instance field.</summary>
    internal static Action<TOwner, TValue>? CreateFieldSetter<TOwner, TValue>(string fieldName)
        where TOwner : class
    {
        return CreateFieldSetter<TOwner, TValue>(typeof(TOwner), fieldName);
    }

    /// <summary>Create a zero-boxing setter delegate for an instance field declared on <paramref name="searchType"/> or its base types.</summary>
    internal static Action<TOwner, TValue>? CreateFieldSetter<TOwner, TValue>(Type searchType, string fieldName)
        where TOwner : class
    {
        FieldInfo? field = AccessTools.Field(searchType, fieldName);
        if (field is null || field.IsStatic || field.FieldType != typeof(TValue))
            return null;

        return (instance, value) => field.SetValue(instance, value);
    }

    /// <summary>Create a zero-boxing getter delegate for an instance property (including non-public getters).</summary>
    internal static Func<TOwner, TValue>? CreatePropertyGetter<TOwner, TValue>(string propertyName)
        where TOwner : class
    {
        PropertyInfo? prop = AccessTools.Property(typeof(TOwner), propertyName);
        MethodInfo? getter = prop?.GetGetMethod(nonPublic: true);
        if (prop is null || getter is null || getter.IsStatic || prop.PropertyType != typeof(TValue))
            return null;

        try
        {
            return (Func<TOwner, TValue>)Delegate.CreateDelegate(typeof(Func<TOwner, TValue>), getter);
        }
        catch
        {
            return instance => (TValue)prop.GetValue(instance)!;
        }
    }

    /// <summary>Create a zero-boxing setter delegate for an instance property (including non-public setters).</summary>
    internal static Action<TOwner, TValue>? CreatePropertySetter<TOwner, TValue>(string propertyName)
        where TOwner : class
    {
        PropertyInfo? prop = AccessTools.Property(typeof(TOwner), propertyName);
        MethodInfo? setter = prop?.GetSetMethod(nonPublic: true);
        if (prop is null || setter is null || setter.IsStatic || prop.PropertyType != typeof(TValue))
            return null;

        try
        {
            return (Action<TOwner, TValue>)Delegate.CreateDelegate(typeof(Action<TOwner, TValue>), setter);
        }
        catch
        {
            return (instance, value) => prop.SetValue(instance, value);
        }
    }
}
