using System;
using System.Buffers;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using StardewModdingAPI.Mobile.Runtime;

namespace StardewModdingAPI.Mobile.Facade;

[HarmonyPatch]
public static class Texture2DRewriter
{
    /// <summary>Bounded pool (up to 4M pixels = 16 MB per buffer) to avoid repeated LOH allocations during texture copies.</summary>
    private static readonly ArrayPool<Color> CopyBuffers = ArrayPool<Color>.Create(maxArrayLength: 4 * 1024 * 1024, maxArraysPerBucket: 2);

    private static readonly FieldInfo? WidthField = AccessTools.Field(typeof(Texture2D), "width");
    private static readonly FieldInfo? HeightField = AccessTools.Field(typeof(Texture2D), "height");
    private static readonly Action<Texture2D, int>? SetActualWidth = FastFieldAccessor.CreatePropertySetter<Texture2D, int>("ActualWidth");
    private static readonly Action<Texture2D, int>? SetActualHeight = FastFieldAccessor.CreatePropertySetter<Texture2D, int>("ActualHeight");
    private static readonly Func<Texture2D, float>? GetTexelWidth = FastFieldAccessor.CreatePropertyGetter<Texture2D, float>("TexelWidth");
    private static readonly Action<Texture2D, float>? SetTexelWidth = FastFieldAccessor.CreatePropertySetter<Texture2D, float>("TexelWidth");
    private static readonly Func<Texture2D, float>? GetTexelHeight = FastFieldAccessor.CreatePropertyGetter<Texture2D, float>("TexelHeight");
    private static readonly Action<Texture2D, float>? SetTexelHeight = FastFieldAccessor.CreatePropertySetter<Texture2D, float>("TexelHeight");

    public static readonly MethodInfo Fix_GetData_MethodInfo = AccessTools.Method(typeof(Texture2DRewriter), nameof(Fix_GetDataForPC));
    public static readonly MethodInfo Fix_GetDataRange_MethodInfo = AccessTools.Method(typeof(Texture2DRewriter), nameof(Fix_GetDataRangeForPC));

    /// <summary>
    /// Copy a <paramref name="dstWidth"/> x <paramref name="dstHeight"/> logical pixel region from a
    /// row-major source buffer whose row stride is <paramref name="srcStride"/> (Android power-of-two padding).
    /// </summary>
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

    public static void Fix_GetDataForPC(this Texture2D texture, Color[] data)
    {
        if (texture.ActualWidth == texture.Width && texture.ActualHeight == texture.Height)
        {
            texture.GetData(data);
            return;
        }

        ArgumentNullException.ThrowIfNull(data);

        int actualCount = checked(texture.ActualWidth * texture.ActualHeight);
        int logicalCount = checked(texture.Width * texture.Height);
        Color[] scratch = CopyBuffers.Rent(actualCount);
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
            CopyBuffers.Return(scratch);
        }
    }

    public static void Fix_GetDataRangeForPC(this Texture2D texture, Color[] data, int startIndex, int elementCount)
    {
        int logicalCount = checked(texture.Width * texture.Height);
        if ((texture.ActualWidth == texture.Width && texture.ActualHeight == texture.Height) || elementCount != logicalCount)
        {
            texture.GetData(data, startIndex, elementCount);
            return;
        }

        ArgumentNullException.ThrowIfNull(data);
        if (startIndex < 0 || elementCount < 0 || startIndex > data.Length - elementCount)
            throw new ArgumentException($"Invalid destination pixel range: startIndex={startIndex}, elementCount={elementCount}, dataLength={data.Length}.");

        int actualCount = checked(texture.ActualWidth * texture.ActualHeight);
        Color[] scratch = CopyBuffers.Rent(actualCount);
        try
        {
            texture.GetData(scratch, 0, actualCount);
            CopyRows<Color>(
                source: scratch.AsSpan(0, actualCount),
                destination: data.AsSpan(startIndex, elementCount),
                srcStride: texture.ActualWidth,
                dstWidth: texture.Width,
                dstHeight: texture.Height
            );
        }
        finally
        {
            CopyBuffers.Return(scratch);
        }
    }

    public static bool RewriterCallback(
        MapMethodWithCallback mapMethod,
        MethodReference method,
        ModuleDefinition module,
        ILProcessor cil,
        Instruction instruction)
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
                instruction.Operand = module.ImportReference(Fix_GetData_MethodInfo);
                return true;
            }

            if (generic.Parameters[1].ParameterType.FullName == "System.Int32"
                && generic.Parameters[2].ParameterType.FullName == "System.Int32")
            {
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = module.ImportReference(Fix_GetDataRange_MethodInfo);
                return true;
            }
        }

        switch (method.FullName)
        {
            case "System.Void Microsoft.Xna.Framework.Graphics.Texture2D::GetData<Microsoft.Xna.Framework.Color>(!!0[])":
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = module.ImportReference(Fix_GetData_MethodInfo);
                return true;

            case "System.Void Microsoft.Xna.Framework.Graphics.Texture2D::GetData<Microsoft.Xna.Framework.Color>(!!0[],System.Int32,System.Int32)":
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = module.ImportReference(Fix_GetDataRange_MethodInfo);
                return true;

            default:
                return false;
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Texture2D), nameof(Texture2D.CopyFromTexture))]
    private static bool FixCopyFromTexture(Texture2D __instance, Texture2D other)
    {
        if (WidthField is null || HeightField is null
            || SetActualWidth is null || SetActualHeight is null
            || GetTexelWidth is null || SetTexelWidth is null || GetTexelHeight is null || SetTexelHeight is null)
            return true;

        int actualCount = checked(other.ActualWidth * other.ActualHeight);
        Color[] scratch = CopyBuffers.Rent(actualCount);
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
            CopyBuffers.Return(scratch);
        }

        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Texture2D), "GetColorData")]
    private static bool Fix_GetColorData(ref Color[] __result, Texture2D __instance)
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
