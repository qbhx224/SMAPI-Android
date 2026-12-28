#if SMAPI_FOR_ANDROID
using System;
using System.Buffers;
using System.ComponentModel;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Design;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SkiaSharp;
using StardewModdingAPI.AndroidRuntime.Runtime;

namespace StardewModdingAPI.AndroidRuntime.Compat.Shims;

/// <summary>Adapts desktop <see cref="Texture2D"/> pixel read/copy semantics for Android power-of-two padded textures.</summary>
[HarmonyPatch]
public static class Texture2DCompat
{
    /// <summary>Bounded buffer pool (up to 4M pixels = 16 MB/buffer) to avoid LOH churn during texture reads/copies.</summary>
    private static readonly ArrayPool<Color> PixelPool = ArrayPool<Color>.Create(maxArrayLength: 4 * 1024 * 1024, maxArraysPerBucket: 2);

    private static readonly FieldInfo? WidthField = AccessTools.Field(typeof(Texture2D), "width");
    private static readonly FieldInfo? HeightField = AccessTools.Field(typeof(Texture2D), "height");
    private static readonly Action<Texture2D, int>? SetActualWidth = FastFieldAccessor.CreatePropertySetter<Texture2D, int>("ActualWidth");
    private static readonly Action<Texture2D, int>? SetActualHeight = FastFieldAccessor.CreatePropertySetter<Texture2D, int>("ActualHeight");
    private static readonly Func<Texture2D, float>? GetTexelWidth = FastFieldAccessor.CreatePropertyGetter<Texture2D, float>("TexelWidth");
    private static readonly Action<Texture2D, float>? SetTexelWidth = FastFieldAccessor.CreatePropertySetter<Texture2D, float>("TexelWidth");
    private static readonly Func<Texture2D, float>? GetTexelHeight = FastFieldAccessor.CreatePropertyGetter<Texture2D, float>("TexelHeight");
    private static readonly Action<Texture2D, float>? SetTexelHeight = FastFieldAccessor.CreatePropertySetter<Texture2D, float>("TexelHeight");

    internal static readonly MethodInfo ReadColorDataMethod = AccessTools.Method(typeof(Texture2DCompat), nameof(ReadColorData));
    internal static readonly MethodInfo ReadColorDataRangeMethod = AccessTools.Method(typeof(Texture2DCompat), nameof(ReadColorDataRange));

    internal static void CopyRows<T>(ReadOnlySpan<T> source, Span<T> destination, int srcStride, int dstWidth, int dstHeight)
    {
        if (dstWidth < 0 || dstHeight < 0 || srcStride < dstWidth)
            throw new ArgumentException($"Invalid pixel crop dimensions: srcStride={srcStride}, dst={dstWidth}x{dstHeight}.");

        if (dstWidth == 0 || dstHeight == 0)
            return;

        long requiredSource = (long)srcStride * dstHeight;
        long requiredDest = (long)dstWidth * dstHeight;
        if (source.Length < requiredSource || destination.Length < requiredDest)
            throw new ArgumentException($"Buffer too small for pixel crop: srcLen={source.Length} (need {requiredSource}), dstLen={destination.Length} (need {requiredDest}).");

        if (srcStride == dstWidth)
        {
            source.Slice(0, (int)requiredDest).CopyTo(destination);
            return;
        }

        for (int y = 0; y < dstHeight; y++)
            source.Slice(y * srcStride, dstWidth).CopyTo(destination.Slice(y * dstWidth, dstWidth));
    }

    public static void ReadColorData(this Texture2D texture, Color[] data)
    {
        if (texture.ActualWidth == texture.Width && texture.ActualHeight == texture.Height)
        {
            texture.GetData(data);
            return;
        }

        ArgumentNullException.ThrowIfNull(data);

        int actualCount = checked(texture.ActualWidth * texture.ActualHeight);
        int logicalCount = checked(texture.Width * texture.Height);
        Color[] scratch = PixelPool.Rent(actualCount);
        try
        {
            texture.GetData(scratch, 0, actualCount);
            CopyRows<Color>(
                source: scratch.AsSpan(0, actualCount),
                destination: data.AsSpan(0, logicalCount),
                srcStride: texture.ActualWidth,
                dstWidth: texture.Width,
                dstHeight: texture.Height
            );
        }
        finally
        {
            PixelPool.Return(scratch);
        }
    }

    public static void ReadColorDataRange(this Texture2D texture, Color[] data, int startIndex, int elementCount)
    {
        if (texture.ActualWidth == texture.Width && texture.ActualHeight == texture.Height)
        {
            texture.GetData(data, startIndex, elementCount);
            return;
        }

        ArgumentNullException.ThrowIfNull(data);
        if (startIndex < 0 || elementCount < 0 || startIndex > data.Length - elementCount)
            throw new ArgumentException($"Invalid destination pixel range: startIndex={startIndex}, elementCount={elementCount}, dataLength={data.Length}.");

        if (elementCount == 0)
            return;

        int logicalCount = checked(texture.Width * texture.Height);
        if (elementCount > logicalCount)
        {
            texture.GetData(data, startIndex, elementCount);
            return;
        }

        int actualCount = checked(texture.ActualWidth * texture.ActualHeight);
        Color[] scratch = PixelPool.Rent(actualCount);
        try
        {
            texture.GetData(scratch, 0, actualCount);
            if (elementCount == logicalCount)
            {
                CopyRows<Color>(
                    source: scratch.AsSpan(0, actualCount),
                    destination: data.AsSpan(startIndex, elementCount),
                    srcStride: texture.ActualWidth,
                    dstWidth: texture.Width,
                    dstHeight: texture.Height
                );
            }
            else
            {
                int remaining = elementCount;
                int dstOffset = startIndex;
                for (int y = 0; y < texture.Height && remaining > 0; y++)
                {
                    int take = Math.Min(texture.Width, remaining);
                    scratch.AsSpan(y * texture.ActualWidth, take).CopyTo(data.AsSpan(dstOffset, take));
                    dstOffset += take;
                    remaining -= take;
                }
            }
        }
        finally
        {
            PixelPool.Return(scratch);
        }
    }

    internal static bool TryRewriteCall(MethodReference method, ModuleDefinition module, ILProcessor cil, Instruction instruction)
    {
        if (method is GenericInstanceMethod generic
            && generic.HasThis
            && generic.Name == "GetData"
            && generic.DeclaringType.FullName == typeof(Texture2D).FullName
            && generic.GenericArguments.Count == 1
            && generic.GenericArguments[0].FullName == typeof(Color).FullName
            && generic.ReturnType.FullName == "System.Void"
            && (generic.Parameters.Count == 1 || generic.Parameters.Count == 3)
            && generic.Parameters[0].ParameterType is ArrayType { IsVector: true, ElementType: GenericParameter { Type: GenericParameterType.Method, Position: 0 } })
        {
            if (generic.Parameters.Count == 1)
            {
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = module.ImportReference(ReadColorDataMethod);
                return true;
            }

            if (generic.Parameters[1].ParameterType.FullName == "System.Int32"
                && generic.Parameters[2].ParameterType.FullName == "System.Int32")
            {
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = module.ImportReference(ReadColorDataRangeMethod);
                return true;
            }
        }

        switch (method.FullName)
        {
            case "System.Void Microsoft.Xna.Framework.Graphics.Texture2D::GetData<Microsoft.Xna.Framework.Color>(!!0[])":
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = module.ImportReference(ReadColorDataMethod);
                return true;

            case "System.Void Microsoft.Xna.Framework.Graphics.Texture2D::GetData<Microsoft.Xna.Framework.Color>(!!0[],System.Int32,System.Int32)":
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = module.ImportReference(ReadColorDataRangeMethod);
                return true;

            default:
                return false;
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Texture2D), nameof(Texture2D.CopyFromTexture))]
    private static bool PrefixCopyFromTexture(Texture2D __instance, Texture2D other)
    {
        if (WidthField is null || HeightField is null
            || SetActualWidth is null || SetActualHeight is null
            || GetTexelWidth is null || SetTexelWidth is null || GetTexelHeight is null || SetTexelHeight is null)
            return true;

        int actualCount = checked(other.ActualWidth * other.ActualHeight);
        Color[] scratch = PixelPool.Rent(actualCount);
        try
        {
            other.GetData(scratch, 0, actualCount);

            WidthField.SetValue(__instance, other.Width);
            HeightField.SetValue(__instance, other.Height);
            SetActualWidth(__instance, other.ActualWidth);
            SetActualHeight(__instance, other.ActualHeight);
            SetTexelWidth(__instance, GetTexelWidth(other));
            SetTexelHeight(__instance, GetTexelHeight(other));

            __instance.SetData(scratch, 0, actualCount);
        }
        finally
        {
            PixelPool.Return(scratch);
        }

        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Texture2D), "GetColorData")]
    private static bool PrefixGetColorData(ref Color[] __result, Texture2D __instance)
    {
        if (__instance.Format == SurfaceFormat.Color)
        {
            Color[] pixels = new Color[checked(__instance.ActualWidth * __instance.ActualHeight)];
            __instance.GetData(pixels);
            __result = pixels;
            return false;
        }

        return true;
    }
}

/// <summary>Bridges legacy SkiaSharp surface creation overloads to <see cref="SKImageInfo"/>.</summary>
public static class SkiaSharpCompat
{
    public static SKSurface CreateSurface(int width, int height, SKColorType colorType, SKAlphaType alphaType)
        => SKSurface.Create(new SKImageInfo(width, height, colorType, alphaType));

    public static SKSurface CreateSurfaceWithProps(int width, int height, SKColorType colorType, SKAlphaType alphaType, SKSurfaceProperties props)
        => SKSurface.Create(new SKImageInfo(width, height, colorType, alphaType), props);
}

/// <summary>Registers MonoGame vector <see cref="TypeConverter"/> attributes missing under Android trimming.</summary>
internal static class VectorTypeConverterCompat
{
    public static void Register()
    {
        TypeDescriptor.AddAttributes(typeof(Vector2), new TypeConverterAttribute(typeof(Vector2TypeConverter)));
        TypeDescriptor.AddAttributes(typeof(Vector3), new TypeConverterAttribute(typeof(Vector3TypeConverter)));
        TypeDescriptor.AddAttributes(typeof(Vector4), new TypeConverterAttribute(typeof(Vector4TypeConverter)));
    }
}
#endif
