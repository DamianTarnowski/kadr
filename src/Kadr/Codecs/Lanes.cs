using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Kadr.Codecs;

/// <summary>The few vector operations codecs need that .NET has only per processor. Every one gives the same result everywhere.</summary>
internal static class Lanes
{
    /// <summary>
    /// For methods with loops over pixels. .NET would run a slow version of them first and replace it only after a while, so the first dozen photos of a
    /// program would take three times as long. This asks for the final version at once. That one is made without knowing what the program does most, so
    /// small methods called in a loop have to ask to be inlined.
    /// </summary>
#if FOR_BROWSER
    public const MethodImplOptions Hot = 0; // the compiler for WebAssembly leaves out methods that ask for it, and they would be interpreted
#else
    public const MethodImplOptions Hot = MethodImplOptions.AggressiveOptimization;
#endif

    /// <summary>Sixteen numbers as bytes, with what does not fit cut to 0 or 255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Pack(Vector128<short> low, Vector128<short> high)
    {
        if (Sse2.IsSupported) return Sse2.PackUnsignedSaturate(low, high);
        if (AdvSimd.IsSupported) return AdvSimd.ExtractNarrowingSaturateUnsignedUpper(AdvSimd.ExtractNarrowingSaturateUnsignedLower(low), high);
        var most = Vector128.Create((short)255);
        return Vector128.Narrow(Vector128.Min(Vector128.Max(low, default), most).AsUInt16(), Vector128.Min(Vector128.Max(high, default), most).AsUInt16());
    }

    /// <summary>Eight numbers with half the bits. For those that fit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Pack(Vector128<int> low, Vector128<int> high) => Sse2.IsSupported ? Sse2.PackSignedSaturate(low, high) : Vector128.Narrow(low, high);

    /// <summary>Eight numbers with half the bits. What does not fit is cut to the nearest that does.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Cut(Vector128<int> low, Vector128<int> high)
    {
        if (Sse2.IsSupported) return Sse2.PackSignedSaturate(low, high);
        if (AdvSimd.IsSupported) return AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(low), high);
        var most = Vector128.Create((int)short.MaxValue);
        return Vector128.Narrow(Vector128.Min(Vector128.Max(low, ~most), most), Vector128.Min(Vector128.Max(high, ~most), most));
    }

    /// <summary>The upper half of each product. Not for -32,768.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> MultiplyHigh(Vector128<short> values, short by)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyHigh(values, Vector128.Create(by));
        if (AdvSimd.IsSupported) return AdvSimd.MultiplyDoublingSaturateHigh(values, Vector128.Create(by)) >> 1;
        var (low, high) = Vector128.Widen(values);
        return Vector128.Narrow(low * by >> 16, high * by >> 16);
    }

    /// <inheritdoc cref="MultiplyHigh(Vector128{short}, short)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> MultiplyHigh(Vector128<ushort> values, ushort by)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyHigh(values, Vector128.Create(by));
        if (AdvSimd.Arm64.IsSupported)
        {
            var factor = Vector128.Create(by);
            return AdvSimd.Arm64.UnzipOdd(AdvSimd.MultiplyWideningLower(values.GetLower(), factor.GetLower()).AsUInt16(), AdvSimd.MultiplyWideningUpper(values, factor).AsUInt16());
        }
        var (low, high) = Vector128.Widen(values);
        return Vector128.Narrow(low * by >> 16, high * by >> 16);
    }

    /// <summary>Each product divided by 32,768 and rounded. Not for -32,768.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> MultiplyHighRounded(Vector128<short> values, short by)
    {
        if (Ssse3.IsSupported) return Ssse3.MultiplyHighRoundScale(values, Vector128.Create(by));
        if (AdvSimd.IsSupported) return AdvSimd.MultiplyRoundedDoublingSaturateHigh(values, Vector128.Create(by));
        var (low, high) = Vector128.Widen(values);
        var half = Vector128.Create(1 << 14);
        return Vector128.Narrow(low * by + half >> 15, high * by + half >> 15);
    }

    /// <summary>The products of both, added two by two.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> SumPairs(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyAddAdjacent(a, b);
        if (AdvSimd.Arm64.IsSupported) return AdvSimd.Arm64.AddPairwise(AdvSimd.MultiplyWideningLower(a.GetLower(), b.GetLower()), AdvSimd.MultiplyWideningUpper(a, b));
        var (left, right) = (a.AsInt32(), b.AsInt32());
        return (left << 16 >> 16) * (right << 16 >> 16) + (left >> 16) * (right >> 16);
    }

    /// <summary>Bytes added up in four parts. How they are divided differs; what counts is the total.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> SumBytes(Vector128<byte> values)
    {
        if (Sse2.IsSupported) return Sse2.SumAbsoluteDifferences(values, Vector128<byte>.Zero).AsInt32();
        if (AdvSimd.IsSupported) return AdvSimd.AddPairwiseWidening(AdvSimd.AddPairwiseWidening(values)).AsInt32();
        var two = (values.AsUInt32() & Vector128.Create(0x00FF00FFu)) + (values.AsUInt32() >>> 8 & Vector128.Create(0x00FF00FFu));
        return ((two & Vector128.Create(0xFFFFu)) + (two >>> 16)).AsInt32();
    }

    /// <summary>How far apart the first four bytes of both are, in total, as the first number. For those with nothing but zeros after them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> Apart(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.IsSupported ? Sse2.SumAbsoluteDifferences(a, b).AsInt32() : SumBytes(Vector128.Max(a, b) - Vector128.Min(a, b));

    /// <summary>The middle between the bytes of both, rounded down.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Middle(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.Average(a, b) - ((a ^ b) & Vector128<byte>.One); // it rounds up
        if (AdvSimd.IsSupported) return AdvSimd.FusedAddHalving(a, b);
        return (a & b) + ((a ^ b) >>> 1);
    }

    /// <summary>The first halves of both, taking turns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Low(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b)
        : (Vector128.WidenLower(a) | Vector128.WidenLower(b) << 8).AsByte();

    /// <inheritdoc cref="Low(Vector128{byte}, Vector128{byte})"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Low(Vector128<short> a, Vector128<short> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b)
        : (Vector128.WidenLower(a.AsUInt16()) | Vector128.WidenLower(b.AsUInt16()) << 16).AsInt16();

    /// <inheritdoc cref="Low(Vector128{byte}, Vector128{byte})"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> Low(Vector128<int> a, Vector128<int> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b)
        : (Vector128.WidenLower(a.AsUInt32()) | Vector128.WidenLower(b.AsUInt32()) << 32).AsInt32();

    /// <inheritdoc cref="Low(Vector128{byte}, Vector128{byte})"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> Low(Vector128<long> a, Vector128<long> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b) : Vector128.Create(a.GetLower(), b.GetLower());

    /// <summary>The second halves of both, taking turns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> High(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b)
        : (Vector128.WidenUpper(a) | Vector128.WidenUpper(b) << 8).AsByte();

    /// <inheritdoc cref="High(Vector128{byte}, Vector128{byte})"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> High(Vector128<short> a, Vector128<short> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b)
        : (Vector128.WidenUpper(a.AsUInt16()) | Vector128.WidenUpper(b.AsUInt16()) << 16).AsInt16();

    /// <inheritdoc cref="High(Vector128{byte}, Vector128{byte})"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> High(Vector128<int> a, Vector128<int> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b)
        : (Vector128.WidenUpper(a.AsUInt32()) | Vector128.WidenUpper(b.AsUInt32()) << 32).AsInt32();

    /// <inheritdoc cref="High(Vector128{byte}, Vector128{byte})"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> High(Vector128<long> a, Vector128<long> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b) : Vector128.Create(a.GetUpper(), b.GetUpper());
}
