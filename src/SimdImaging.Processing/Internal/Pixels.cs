using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SimdImaging.Abstractions;

namespace SimdImaging.Processing.Internal;

/// <summary>Row-level sample access: the only place that knows how a <see cref="WorkingFormat"/> maps to floats.
/// Everything above works in premultiplied RGBA floats, in [0,1] for integer formats.</summary>
internal static class Pixels
{
    public const int MaxCode8 = 255;
    public const int MaxCode16 = 65535;

    public static float MaxCode(WorkingFormat format) => format switch
    {
        WorkingFormat.Rgba8 => MaxCode8,
        WorkingFormat.Rgba16 => MaxCode16,
        _ => 1f,
    };

    /// <summary>Reads a row as floats, straight (unassociated) alpha.</summary>
    public static void ReadRowRaw(ReadOnlySpan<byte> row, int width, WorkingFormat format, Span<float> destination)
    {
        switch (format)
        {
            case WorkingFormat.Rgba8:
                if (Vector128.IsHardwareAccelerated)
                {
                    ReadRowRawRgba8Vector(row, width, destination);
                    break;
                }

                for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 4)
                {
                    destination[d] = row[s] * (1f / MaxCode8);
                    destination[d + 1] = row[s + 1] * (1f / MaxCode8);
                    destination[d + 2] = row[s + 2] * (1f / MaxCode8);
                    destination[d + 3] = row[s + 3] * (1f / MaxCode8);
                }
                break;

            case WorkingFormat.Rgba16:
            {
                // Eight samples at a time: widen the codes to int32 (exact — they are at most 65535), convert to
                // float (exact below 2^24), then the same multiply by 1/65535 the scalar body does.
                var samples = MemoryMarshal.Cast<byte, ushort>(row);
                var count = width * 4;
                var i = 0;

                if (Vector256.IsHardwareAccelerated && !ForceScalarWrite)
                {
                    var scale = Vector256.Create(1f / MaxCode16);
                    for (; i + 8 <= count; i += 8)
                    {
                        var (low, high) = Vector128.Widen(
                            Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(samples), (nuint)i));
                        var codes = Vector256.Create(low, high).AsInt32();
                        (Vector256.ConvertToSingle(codes) * scale).StoreUnsafe(ref destination[i]);
                    }
                }

                for (; i < count; i++)
                    destination[i] = samples[i] * (1f / MaxCode16);

                break;
            }

            default:
            {
                var samples = MemoryMarshal.Cast<byte, float>(row);
                samples[..(width * 4)].CopyTo(destination);
                break;
            }
        }
    }

    /// <summary>Rgba8 raw decode without the premultiply step used by linear filters.</summary>
    private static void ReadRowRawRgba8Vector(ReadOnlySpan<byte> row, int width, Span<float> destination)
    {
        var scale = Vector128.Create(1f / MaxCode8);
        var x = 0;
        for (; x + 4 <= width; x += 4)
        {
            var packed = Vector128.LoadUnsafe(ref Unsafe.AsRef(in row[x * 4]));
            var (low, high) = Vector128.Widen(packed);
            var (r0, r1) = Vector128.Widen(low);
            var (r2, r3) = Vector128.Widen(high);
            (Vector128.ConvertToSingle(r0.AsInt32()) * scale).StoreUnsafe(ref destination[(x + 0) * 4]);
            (Vector128.ConvertToSingle(r1.AsInt32()) * scale).StoreUnsafe(ref destination[(x + 1) * 4]);
            (Vector128.ConvertToSingle(r2.AsInt32()) * scale).StoreUnsafe(ref destination[(x + 2) * 4]);
            (Vector128.ConvertToSingle(r3.AsInt32()) * scale).StoreUnsafe(ref destination[(x + 3) * 4]);
        }

        for (; x < width; x++)
        {
            var s = x * 4;
            var d = s;
            destination[d] = row[s] * (1f / MaxCode8);
            destination[d + 1] = row[s + 1] * (1f / MaxCode8);
            destination[d + 2] = row[s + 2] * (1f / MaxCode8);
            destination[d + 3] = row[s + 3] * (1f / MaxCode8);
        }
    }

    /// <summary>Reads a row as floats with colour multiplied by alpha — what every filter must see, or a
    /// transparent neighbourhood bleeds its colour into the result.</summary>
    public static void ReadRowPremultiplied(ReadOnlySpan<byte> row, int width, WorkingFormat format, Span<float> destination)
    {
        if (format == WorkingFormat.Rgba8 && Vector128.IsHardwareAccelerated)
        {
            ReadRowPremultipliedRgba8Vector(row, width, destination);
            return;
        }

        if ((format == WorkingFormat.Rgba16 || format == WorkingFormat.Rgba32F)
            && !ForceScalarWrite && Vector256.IsHardwareAccelerated)
        {
            ReadRowRaw(row, width, format, destination);
            PremultiplyRowVector(destination, width);
            return;
        }

        ReadRowPremultipliedScalar(row, width, format, destination);
    }

    private static void PremultiplyRowVector(Span<float> values, int width)
    {
        var count = width * 4;
        var i = 0;
        ref var first = ref MemoryMarshal.GetReference(values);
        for (; i + 8 <= count; i += 8)
        {
            var v = Vector256.LoadUnsafe(ref first, (nuint)i);
            var alpha = Avx.Permute(v, 0xff);
            Avx.Blend(v * alpha, v, 0x88).StoreUnsafe(ref first, (nuint)i);
        }
        for (; i < count; i += 4)
        {
            var alpha = values[i + 3];
            values[i] *= alpha;
            values[i + 1] *= alpha;
            values[i + 2] *= alpha;
        }
    }

    /// <summary>The scalar twin: the reference every vector tier must reproduce byte for byte.</summary>
    internal static void ReadRowPremultipliedScalar(ReadOnlySpan<byte> row, int width, WorkingFormat format, Span<float> destination)
    {
        ReadRowRaw(row, width, format, destination);
        for (var i = 0; i < width * 4; i += 4)
        {
            var alpha = destination[i + 3];
            destination[i] *= alpha;
            destination[i + 1] *= alpha;
            destination[i + 2] *= alpha;
        }
    }

    /// <summary>
    /// Four pixels per iteration: 16 bytes → two ushort vectors → four uint vectors → four float vectors,
    /// then each pixel's alpha is broadcast over its RGB lanes. Storing the alpha lane unmultiplied keeps the
    /// result identical to the scalar twin (multiplying lane 3 would square it).
    /// </summary>
    internal static void ReadRowPremultipliedRgba8Vector(ReadOnlySpan<byte> row, int width, Span<float> destination)
    {
        var scale = Vector128.Create(1f / MaxCode8);
        var x = 0;
        if (Avx2.IsSupported)
        {
            var scale8 = Vector256.Create(1f / MaxCode8);
            var alphaMask = Vector256.Create(0xFF000000FF000000UL, 0xFF000000FF000000UL,
                0xFF000000FF000000UL, 0xFF000000FF000000UL).AsByte();
            // Opaque rows (alpha == 1 after scaling) are the common photograph case and need no
            // premultiply multiply or blend: x * 1f is the same float. Check eight pixels at a time.
            for (; x + 8 <= width; x += 8)
            {
                var at = x * 4;
                var first = Vector128.LoadUnsafe(ref Unsafe.AsRef(in row[at]));
                var second = Vector128.LoadUnsafe(ref Unsafe.AsRef(in row[at + 16]));
                var packed = Vector256.Create(first, second);
                var lo0 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(first)) * scale8;
                var hi0 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(
                    Sse2.ShiftRightLogical128BitLane(first, 8))) * scale8;
                var lo1 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(second)) * scale8;
                var hi1 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(
                    Sse2.ShiftRightLogical128BitLane(second, 8))) * scale8;
                if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(packed, alphaMask), alphaMask)) == -1)
                {
                    lo0.StoreUnsafe(ref destination[at]);
                    hi0.StoreUnsafe(ref destination[at + 8]);
                    lo1.StoreUnsafe(ref destination[at + 16]);
                    hi1.StoreUnsafe(ref destination[at + 24]);
                }
                else
                {
                    StorePremultipliedPair(lo0, destination, at);
                    StorePremultipliedPair(hi0, destination, at + 8);
                    StorePremultipliedPair(lo1, destination, at + 16);
                    StorePremultipliedPair(hi1, destination, at + 24);
                }
            }
            for (; x + 4 <= width; x += 4)
            {
                var at = x * 4;
                var packed = Vector128.LoadUnsafe(ref Unsafe.AsRef(in row[at]));
                var lo = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(packed)) * scale8;
                var hi = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(
                    Sse2.ShiftRightLogical128BitLane(packed, 8))) * scale8;
                Avx.Blend(lo * Avx.Permute(lo, 0xff), lo, 0x88).StoreUnsafe(ref destination[at]);
                Avx.Blend(hi * Avx.Permute(hi, 0xff), hi, 0x88).StoreUnsafe(ref destination[at + 8]);
            }
        }
        for (; x + 4 <= width; x += 4)
        {
            var packed = Vector128.LoadUnsafe(ref Unsafe.AsRef(in row[x * 4]));
            var (low, high) = Vector128.Widen(packed);       // 8 + 8 ushort channels
            var (r0, r1) = Vector128.Widen(low);             // 4 + 4 uint channels
            var (r2, r3) = Vector128.Widen(high);

            var p0 = Vector128.ConvertToSingle(r0.AsInt32()) * scale;
            var p1 = Vector128.ConvertToSingle(r1.AsInt32()) * scale;
            var p2 = Vector128.ConvertToSingle(r2.AsInt32()) * scale;
            var p3 = Vector128.ConvertToSingle(r3.AsInt32()) * scale;

            var sourceOffset = x * 4;
            if (row[sourceOffset + 3] == MaxCode8 && row[sourceOffset + 7] == MaxCode8
                && row[sourceOffset + 11] == MaxCode8 && row[sourceOffset + 15] == MaxCode8)
            {
                p0.StoreUnsafe(ref destination[(x + 0) * 4]);
                p1.StoreUnsafe(ref destination[(x + 1) * 4]);
                p2.StoreUnsafe(ref destination[(x + 2) * 4]);
                p3.StoreUnsafe(ref destination[(x + 3) * 4]);
            }
            else
            {
                StorePremultiplied(p0, destination, (x + 0) * 4);
                StorePremultiplied(p1, destination, (x + 1) * 4);
                StorePremultiplied(p2, destination, (x + 2) * 4);
                StorePremultiplied(p3, destination, (x + 3) * 4);
            }
        }

        for (; x < width; x++)
        {
            var s = x * 4;
            var d = x * 4;
            var a = row[s + 3] * (1f / MaxCode8);
            destination[d] = row[s] * (1f / MaxCode8) * a;
            destination[d + 1] = row[s + 1] * (1f / MaxCode8) * a;
            destination[d + 2] = row[s + 2] * (1f / MaxCode8) * a;
            destination[d + 3] = a;
        }
    }

    private static void StorePremultipliedPair(Vector256<float> pair, Span<float> destination, int offset) =>
        Avx.Blend(pair * Avx.Permute(pair, 0xff), pair, 0x88).StoreUnsafe(ref destination[offset]);

    private static void StorePremultiplied(Vector128<float> pixel, Span<float> destination, int offset)
    {
        var alpha = Vector128.Create(pixel.GetElement(3));
        var product = pixel * alpha;
        product = product.WithElement(3, pixel.GetElement(3));
        product.StoreUnsafe(ref destination[offset]);
    }

    /// <summary>Writes floats as samples, straight alpha, clamping and rounding to the format's range.</summary>
    public static void WriteRowRaw(ReadOnlySpan<float> source, int width, WorkingFormat format, Span<byte> row)
    {
        switch (format)
        {
            case WorkingFormat.Rgba8:
                if (!ForceScalarWrite && Vector128.IsHardwareAccelerated)
                {
                    WriteRowRawRgba8Vector(source, width, row);
                    break;
                }

                for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 4)
                {
                    row[d] = ToByte(source[s]);
                    row[d + 1] = ToByte(source[s + 1]);
                    row[d + 2] = ToByte(source[s + 2]);
                    row[d + 3] = ToByte(source[s + 3]);
                }
                break;

            case WorkingFormat.Rgba16:
            {
                // The scalar body is `value * 65535 + 0.5`, clamped to [0, 65535], truncated. The vector body keeps
                // that order exactly; Max(v, 0) also turns a NaN into 0, which is what the x64 conversion of NaN
                // does in the scalar path.
                var samples = MemoryMarshal.Cast<byte, ushort>(row);
                var count = width * 4;
                var i = 0;

                if (Vector256.IsHardwareAccelerated && !ForceScalarWrite)
                {
                    var scale = Vector256.Create((float)MaxCode16);
                    var half = Vector256.Create(0.5f);
                    var zero = Vector256<float>.Zero;
                    var ceiling = Vector256.Create((float)MaxCode16);
                    for (; i + 8 <= count; i += 8)
                    {
                        var scaled = (Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(source), (nuint)i) * scale) + half;
                        var clamped = Vector256.Min(Vector256.Max(scaled, zero), ceiling);
                        var codes = Vector256.ConvertToInt32(clamped);
                        var packed = Vector128.Narrow(codes.GetLower().AsUInt32(), codes.GetUpper().AsUInt32());
                        packed.StoreUnsafe(ref MemoryMarshal.GetReference(samples), (nuint)i);
                    }
                }

                for (; i < count; i++)
                    samples[i] = ToUInt16(source[i]);

                break;
            }

            default:
            {
                var samples = MemoryMarshal.Cast<byte, float>(row);
                for (var i = 0; i < width * 4; i++)
                    samples[i] = source[i];
                break;
            }
        }
    }

    /// <summary>Rgba8 raw encode for an opaque resize path; no reciprocal alpha is needed.</summary>
    private static void WriteRowRawRgba8Vector(ReadOnlySpan<float> source, int width, Span<byte> row)
    {
        var zero = Vector128<float>.Zero;
        var scale = Vector128.Create((float)MaxCode8);
        var half = Vector128.Create(0.5f);
        var ceiling = Vector128.Create((float)MaxCode8);
        var x = 0;
        for (; x + 4 <= width; x += 4)
        {
            var offset = x * 4;
            var p0 = EncodeRawPixel(Vector128.LoadUnsafe(ref Unsafe.AsRef(in source[offset])), zero, scale, half, ceiling);
            var p1 = EncodeRawPixel(Vector128.LoadUnsafe(ref Unsafe.AsRef(in source[offset + 4])), zero, scale, half, ceiling);
            var p2 = EncodeRawPixel(Vector128.LoadUnsafe(ref Unsafe.AsRef(in source[offset + 8])), zero, scale, half, ceiling);
            var p3 = EncodeRawPixel(Vector128.LoadUnsafe(ref Unsafe.AsRef(in source[offset + 12])), zero, scale, half, ceiling);
            var low = Vector128.Narrow(p0.AsUInt32(), p1.AsUInt32());
            var high = Vector128.Narrow(p2.AsUInt32(), p3.AsUInt32());
            Vector128.Narrow(low, high).StoreUnsafe(ref row[offset]);
        }

        for (; x < width; x++)
        {
            var offset = x * 4;
            row[offset] = ToByte(source[offset]);
            row[offset + 1] = ToByte(source[offset + 1]);
            row[offset + 2] = ToByte(source[offset + 2]);
            row[offset + 3] = ToByte(source[offset + 3]);
        }
    }

    private static Vector128<int> EncodeRawPixel(Vector128<float> pixel, Vector128<float> zero,
        Vector128<float> scale, Vector128<float> half, Vector128<float> ceiling)
    {
        var scaled = pixel * scale + half;
        var clamped = Vector128.Max(Vector128.Min(scaled, ceiling), zero);
        return Vector128.ConvertToInt32(clamped);
    }

    internal static bool IsOpaqueRgba8(PixelView source)
    {
        if (source.Format != WorkingFormat.Rgba8)
            return false;

        for (var y = 0; y < source.Height; y++)
        {
            var row = source.Row(y);
            for (var i = 3; i < row.Length; i += 4)
                if (row[i] != MaxCode8)
                    return false;
        }

        return true;
    }

    /// <summary>Writes premultiplied floats after dividing the colour back out; <c>a == 0</c> writes 0.</summary>
    /// <summary>Test hook: forces the scalar twin so a test can compare the two paths on real data.</summary>
    internal static bool ForceScalarWrite;
    internal static bool CanWriteRgba8Fused => !ForceScalarWrite && Avx2.IsSupported && Vector256.IsHardwareAccelerated;

    public static void WriteRowUnpremultiplied(ReadOnlySpan<float> source, int width, WorkingFormat format, Span<byte> row)
    {
        if (format == WorkingFormat.Rgba8 && !ForceScalarWrite && Vector128.IsHardwareAccelerated)
        {
            WriteRowUnpremultipliedRgba8Vector(source, width, row);
            return;
        }

        if ((format == WorkingFormat.Rgba16 || format == WorkingFormat.Rgba32F)
            && !ForceScalarWrite && Vector256.IsHardwareAccelerated)
        {
            WriteRowUnpremultipliedWideVector(source, width, format, row);
            return;
        }

        WriteRowUnpremultipliedScalar(source, width, format, row);
    }

    private static void WriteRowUnpremultipliedWideVector(ReadOnlySpan<float> source, int width,
        WorkingFormat format, Span<byte> row)
    {
        var count = width * 4;
        var zero = Vector256<float>.Zero;
        var one = Vector256.Create(1f);
        var i = 0;
        ref var src = ref MemoryMarshal.GetReference(source);
        if (format == WorkingFormat.Rgba16)
        {
            var samples = MemoryMarshal.Cast<byte, ushort>(row);
            ref var dst = ref MemoryMarshal.GetReference(samples);
            var scale = Vector256.Create((float)MaxCode16);
            var half = Vector256.Create(0.5f);
            var ceiling = Vector256.Create((float)MaxCode16);
            for (; i + 8 <= count; i += 8)
            {
                var v = Vector256.LoadUnsafe(ref src, (nuint)i);
                var alpha = Avx.Permute(v, 0xff);
                var inverse = Vector256.ConditionalSelect(Vector256.GreaterThan(alpha, zero), one / alpha, zero);
                var straight = Avx.Blend(v * inverse, v, 0x88);
                var scaled = (straight * scale) + half;
                var clamped = Vector256.Min(Vector256.Max(scaled, zero), ceiling);
                var codes = Vector256.ConvertToInt32(clamped);
                var packed = Vector128.Narrow(codes.GetLower().AsUInt32(), codes.GetUpper().AsUInt32());
                packed.StoreUnsafe(ref dst, (nuint)i);
            }
        }
        else
        {
            var samples = MemoryMarshal.Cast<byte, float>(row);
            ref var dst = ref MemoryMarshal.GetReference(samples);
            for (; i + 8 <= count; i += 8)
            {
                var v = Vector256.LoadUnsafe(ref src, (nuint)i);
                var alpha = Avx.Permute(v, 0xff);
                var inverse = Vector256.ConditionalSelect(Vector256.GreaterThan(alpha, zero), one / alpha, zero);
                Avx.Blend(v * inverse, v, 0x88).StoreUnsafe(ref dst, (nuint)i);
            }
        }

        Span<float> single = stackalloc float[4];
        for (; i < count; i += 4)
        {
            var alpha = source[i + 3];
            var inverse = alpha > 0f ? 1f / alpha : 0f;
            single[0] = source[i] * inverse;
            single[1] = source[i + 1] * inverse;
            single[2] = source[i + 2] * inverse;
            single[3] = alpha;
            WritePixel(single, format, row, i);
        }
    }

    /// <summary>The scalar twin: divide, then <c>round(v·255)</c> with a clamp.</summary>
    internal static void WriteRowUnpremultipliedScalar(ReadOnlySpan<float> source, int width, WorkingFormat format, Span<byte> row)
    {
        Span<float> straight = stackalloc float[4];
        for (var x = 0; x < width; x++)
        {
            var offset = x * 4;
            var alpha = source[offset + 3];
            var inverse = alpha > 0f ? 1f / alpha : 0f;
            straight[0] = source[offset] * inverse;
            straight[1] = source[offset + 1] * inverse;
            straight[2] = source[offset + 2] * inverse;
            straight[3] = alpha;
            WritePixel(straight, format, row, offset);
        }
    }

    /// <summary>
    /// Four pixels per iteration. The alpha lane is restored from the source after the reciprocal multiply —
    /// dividing it would normalise alpha to 1 and write 255 for every non-zero alpha.
    /// </summary>
    internal static void StoreRgba8FourPixels(Vector256<float> first, Vector256<float> second,
        Span<byte> row, int byteOffset)
    {
        var lo = EncodePair(first);
        var hi = EncodePair(second);
        var words = Avx2.PackSignedSaturate(lo, hi);
        words = Avx2.Permute4x64(words.AsInt64(), 0xd8).AsInt16();
        Sse2.PackUnsignedSaturate(words.GetLower(), words.GetUpper()).StoreUnsafe(ref row[byteOffset]);
    }

    internal static void WriteRowUnpremultipliedRgba8Vector(ReadOnlySpan<float> source, int width, Span<byte> row)
    {
        var zero = Vector128<float>.Zero;
        var one = Vector128.Create(1f);
        var scale = Vector128.Create((float)MaxCode8);
        var half = Vector128.Create(0.5f);
        var ceiling = Vector128.Create((float)MaxCode8);

        var x = 0;
        if (Avx2.IsSupported)
        {
            var ones = Vector256.Create(1f);
            for (; x + 4 <= width; x += 4)
            {
                var at = x * 4;
                var first = Vector256.LoadUnsafe(ref Unsafe.AsRef(in source[at]));
                var second = Vector256.LoadUnsafe(ref Unsafe.AsRef(in source[at + 8]));
                var opaque = (Avx.MoveMask(Avx.CompareEqual(first, ones)) & 0x88) == 0x88
                    && (Avx.MoveMask(Avx.CompareEqual(second, ones)) & 0x88) == 0x88;
                var lo = opaque ? EncodePairOpaque(first) : EncodePair(first);
                var hi = opaque ? EncodePairOpaque(second) : EncodePair(second);
                var words = Avx2.PackSignedSaturate(lo, hi);
                // Pack operates in independent 128-bit lanes: [0,2,1,3] -> [0,1,2,3].
                words = Avx2.Permute4x64(words.AsInt64(), 0xd8).AsInt16();
                Sse2.PackUnsignedSaturate(words.GetLower(), words.GetUpper()).StoreUnsafe(ref row[at]);
            }
        }
        for (; x + 4 <= width; x += 4)
        {
            var offset = x * 4;
            var p0 = Vector128.LoadUnsafe(ref Unsafe.AsRef(in source[offset]));
            var p1 = Vector128.LoadUnsafe(ref Unsafe.AsRef(in source[offset + 4]));
            var p2 = Vector128.LoadUnsafe(ref Unsafe.AsRef(in source[offset + 8]));
            var p3 = Vector128.LoadUnsafe(ref Unsafe.AsRef(in source[offset + 12]));

            var opaque = p0.GetElement(3) == 1f && p1.GetElement(3) == 1f
                && p2.GetElement(3) == 1f && p3.GetElement(3) == 1f;
            var i0 = opaque ? EncodeRawPixel(p0, zero, scale, half, ceiling)
                : EncodePixel(p0, zero, one, scale, half, ceiling);
            var i1 = opaque ? EncodeRawPixel(p1, zero, scale, half, ceiling)
                : EncodePixel(p1, zero, one, scale, half, ceiling);
            var i2 = opaque ? EncodeRawPixel(p2, zero, scale, half, ceiling)
                : EncodePixel(p2, zero, one, scale, half, ceiling);
            var i3 = opaque ? EncodeRawPixel(p3, zero, scale, half, ceiling)
                : EncodePixel(p3, zero, one, scale, half, ceiling);

            var low = Vector128.Narrow(i0.AsUInt32(), i1.AsUInt32());    // 8 ushorts: pixels 0-1
            var high = Vector128.Narrow(i2.AsUInt32(), i3.AsUInt32());   // 8 ushorts: pixels 2-3
            Vector128.Narrow(low, high).StoreUnsafe(ref row[offset]);
        }

        for (; x < width; x++)
        {
            var offset = x * 4;
            var alpha = source[offset + 3];
            var inverse = alpha > 0f ? 1f / alpha : 0f;
            row[offset] = ToByte(source[offset] * inverse);
            row[offset + 1] = ToByte(source[offset + 1] * inverse);
            row[offset + 2] = ToByte(source[offset + 2] * inverse);
            row[offset + 3] = ToByte(alpha);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> EncodePairOpaque(Vector256<float> pixels)
    {
        var zero = Vector256<float>.Zero;
        var scale = Vector256.Create((float)MaxCode8);
        var scaled = pixels * scale + Vector256.Create(0.5f);
        return Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Max(scaled, zero), scale));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> EncodePair(Vector256<float> pixels)
    {
        var alpha = Avx.Permute(pixels, 0xff);
        var zero = Vector256<float>.Zero;
        var inverse = Vector256.GreaterThan(alpha, zero) & (Vector256.Create(1f) / alpha);
        var straight = Avx.Blend(pixels * inverse, pixels, 0x88);
        var scale = Vector256.Create((float)MaxCode8);
        var scaled = straight * scale + Vector256.Create(0.5f);
        return Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Max(scaled, zero), scale));
    }

    private static Vector128<int> EncodePixel(Vector128<float> pixel, Vector128<float> zero, Vector128<float> one,
        Vector128<float> scale, Vector128<float> half, Vector128<float> ceiling)
    {
        var alpha = Vector128.Create(pixel.GetElement(3));
        // alpha <= 0, not alpha == 0: a Lanczos overshoot makes a filtered alpha negative, and dividing a
        // negative colour by a negative alpha would flip the sign into a bright pixel. The scalar twin
        // guards with `alpha > 0`, so this must match it exactly.
        var nonPositive = Vector128.LessThanOrEqual(alpha, zero);
        var inverse = Vector128.ConditionalSelect(nonPositive, zero, one / alpha);
        var straight = pixel * inverse;
        straight = straight.WithElement(3, pixel.GetElement(3));

        var scaled = straight * scale + half;
        var clamped = Vector128.Max(Vector128.Min(scaled, ceiling), zero);
        return Vector128.ConvertToInt32(clamped);
    }

    private static void WritePixel(ReadOnlySpan<float> pixel, WorkingFormat format, Span<byte> row, int pixelOffset)
    {
        switch (format)
        {
            case WorkingFormat.Rgba8:
                row[pixelOffset] = ToByte(pixel[0]);
                row[pixelOffset + 1] = ToByte(pixel[1]);
                row[pixelOffset + 2] = ToByte(pixel[2]);
                row[pixelOffset + 3] = ToByte(pixel[3]);
                break;

            case WorkingFormat.Rgba16:
            {
                var samples = MemoryMarshal.Cast<byte, ushort>(row);
                samples[pixelOffset] = ToUInt16(pixel[0]);
                samples[pixelOffset + 1] = ToUInt16(pixel[1]);
                samples[pixelOffset + 2] = ToUInt16(pixel[2]);
                samples[pixelOffset + 3] = ToUInt16(pixel[3]);
                break;
            }

            default:
            {
                var samples = MemoryMarshal.Cast<byte, float>(row);
                samples[pixelOffset] = pixel[0];
                samples[pixelOffset + 1] = pixel[1];
                samples[pixelOffset + 2] = pixel[2];
                samples[pixelOffset + 3] = pixel[3];
                break;
            }
        }
    }

    internal static byte ToByte(float value)
    {
        var scaled = value * MaxCode8 + 0.5f;
        if (scaled <= 0f) return 0;
        if (scaled >= MaxCode8) return MaxCode8;
        return (byte)scaled;
    }

    internal static ushort ToUInt16(float value)
    {
        var scaled = value * MaxCode16 + 0.5f;
        if (scaled <= 0f) return 0;
        if (scaled >= MaxCode16) return MaxCode16;
        return (ushort)scaled;
    }
}
