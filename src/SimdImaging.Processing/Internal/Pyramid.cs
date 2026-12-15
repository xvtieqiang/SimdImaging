using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SimdImaging.Processing.Internal;

/// <summary>
/// Burt–Adcock analysis and synthesis over one float plane. Taps remain in their original order in every
/// lane: vectorisation changes the number of independent pixels, never the arithmetic of one pixel.
/// </summary>
internal static class Pyramid
{
    internal static bool ForceScalar;

    public static int DownsampledLength(int length) => (length + 1) / 2;

    public static void Downsample(ReadOnlySpan<float> source, int sw, int sh,
        Span<float> destination, int dw, int dh, Span<float> scratch)
    {
        for (var y = 0; y < sh; y++)
        {
            var row = source.Slice(y * sw, sw);
            var line = scratch.Slice(y * dw, dw);
            var x = 0;
            if (x < dw) line[x++] = ReduceSample(row, 0);
            // Each strided load reads the unused odd sample after its last even sample as well.
            // Keep that entire load within the row; clamped borders stay on the scalar path.
            if (!ForceScalar && Avx2.IsSupported)
            {
                for (; x <= dw - 8 && 2 * x <= sw - 18; x += 8)
                {
                    var c = 2 * x;
                    var value = Vector256.Create(0.0625f) * Decimate256(row, c - 2)
                        + Vector256.Create(0.25f) * Decimate256(row, c - 1)
                        + Vector256.Create(0.375f) * Decimate256(row, c)
                        + Vector256.Create(0.25f) * Decimate256(row, c + 1)
                        + Vector256.Create(0.0625f) * Decimate256(row, c + 2);
                    value.StoreUnsafe(ref line[x]);
                }
            }
            if (!ForceScalar && Sse.IsSupported)
            {
                for (; x <= dw - 4 && 2 * x <= sw - 10; x += 4)
                {
                    var c = 2 * x;
                    var value = Vector128.Create(0.0625f) * Decimate128(row, c - 2)
                        + Vector128.Create(0.25f) * Decimate128(row, c - 1)
                        + Vector128.Create(0.375f) * Decimate128(row, c)
                        + Vector128.Create(0.25f) * Decimate128(row, c + 1)
                        + Vector128.Create(0.0625f) * Decimate128(row, c + 2);
                    value.StoreUnsafe(ref line[x]);
                }
            }
            for (; x < dw; x++) line[x] = ReduceSample(row, x);
        }

        for (var y = 0; y < dh; y++)
        {
            var c = 2 * y;
            var a = scratch.Slice(Math.Max(0, c - 2) * dw, dw);
            var b = scratch.Slice(Math.Max(0, c - 1) * dw, dw);
            var d = scratch.Slice(c * dw, dw);
            var e = scratch.Slice(Math.Min(sh - 1, c + 1) * dw, dw);
            var f = scratch.Slice(Math.Min(sh - 1, c + 2) * dw, dw);
            var target = destination.Slice(y * dw, dw);
            var x = 0;
            if (!ForceScalar && Vector256.IsHardwareAccelerated)
            {
                for (; x <= dw - 8; x += 8)
                {
                    var value = Vector256.Create(0.0625f) * Vector256.LoadUnsafe(ref a[x])
                        + Vector256.Create(0.25f) * Vector256.LoadUnsafe(ref b[x])
                        + Vector256.Create(0.375f) * Vector256.LoadUnsafe(ref d[x])
                        + Vector256.Create(0.25f) * Vector256.LoadUnsafe(ref e[x])
                        + Vector256.Create(0.0625f) * Vector256.LoadUnsafe(ref f[x]);
                    value.StoreUnsafe(ref target[x]);
                }
            }
            else if (!ForceScalar && Vector128.IsHardwareAccelerated)
            {
                for (; x <= dw - 4; x += 4)
                {
                    var value = Vector128.Create(0.0625f) * Vector128.LoadUnsafe(ref a[x])
                        + Vector128.Create(0.25f) * Vector128.LoadUnsafe(ref b[x])
                        + Vector128.Create(0.375f) * Vector128.LoadUnsafe(ref d[x])
                        + Vector128.Create(0.25f) * Vector128.LoadUnsafe(ref e[x])
                        + Vector128.Create(0.0625f) * Vector128.LoadUnsafe(ref f[x]);
                    value.StoreUnsafe(ref target[x]);
                }
            }
            for (; x < dw; x++)
                target[x] = 0.0625f * a[x] + 0.25f * b[x] + 0.375f * d[x] + 0.25f * e[x] + 0.0625f * f[x];
        }
    }

    public static void Upsample(ReadOnlySpan<float> source, int sw, int sh,
        Span<float> destination, int tw, int th, Span<float> scratch)
    {
        for (var y = 0; y < sh; y++)
        {
            var row = source.Slice(y * sw, sw);
            var line = scratch.Slice(y * tw, tw);
            var x = 0;
            for (; x < Math.Min(2, tw); x++) line[x] = ExpandSample(row, x);
            if (!ForceScalar && Avx2.IsSupported)
            {
                for (; x <= tw - 16 && (x >> 1) <= sw - 9; x += 16)
                {
                    var j = x >> 1;
                    var a = Vector256.LoadUnsafe(in row[j - 1]);
                    var b = Vector256.LoadUnsafe(in row[j]);
                    var c = Vector256.LoadUnsafe(in row[j + 1]);
                    var even = Vector256.Create(0.125f) * a + Vector256.Create(0.75f) * b
                        + Vector256.Create(0.125f) * c;
                    var odd = Vector256.Create(0.5f) * b + Vector256.Create(0.5f) * c;
                    var low = Avx.UnpackLow(even, odd);
                    var high = Avx.UnpackHigh(even, odd);
                    Avx.Permute2x128(low, high, 0x20).StoreUnsafe(ref line[x]);
                    Avx.Permute2x128(low, high, 0x31).StoreUnsafe(ref line[x + 8]);
                }
            }
            if (!ForceScalar && Sse.IsSupported)
            {
                for (; x <= tw - 8 && (x >> 1) <= sw - 5; x += 8)
                {
                    var j = x >> 1;
                    var a = Vector128.LoadUnsafe(in row[j - 1]);
                    var b = Vector128.LoadUnsafe(in row[j]);
                    var c = Vector128.LoadUnsafe(in row[j + 1]);
                    var even = Vector128.Create(0.125f) * a + Vector128.Create(0.75f) * b
                        + Vector128.Create(0.125f) * c;
                    var odd = Vector128.Create(0.5f) * b + Vector128.Create(0.5f) * c;
                    Sse.UnpackLow(even, odd).StoreUnsafe(ref line[x]);
                    Sse.UnpackHigh(even, odd).StoreUnsafe(ref line[x + 4]);
                }
            }
            for (; x < tw; x++) line[x] = ExpandSample(row, x);
        }

        for (var y = 0; y < th; y++)
        {
            var j = y >> 1;
            var centre = scratch.Slice(Math.Min(sh - 1, j) * tw, tw);
            var below = scratch.Slice(Math.Min(sh - 1, j + 1) * tw, tw);
            var target = destination.Slice(y * tw, tw);
            if ((y & 1) == 0)
                ExpandEven(scratch.Slice(Math.Max(0, j - 1) * tw, tw), centre, below, target);
            else
                ExpandOdd(centre, below, target);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ReduceSample(ReadOnlySpan<float> row, int x)
    {
        var c = 2 * x;
        return 0.0625f * row[Math.Max(0, c - 2)] + 0.25f * row[Math.Max(0, c - 1)]
            + 0.375f * row[c] + 0.25f * row[Math.Min(row.Length - 1, c + 1)]
            + 0.0625f * row[Math.Min(row.Length - 1, c + 2)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Decimate256(ReadOnlySpan<float> row, int start)
    {
        var pairs = Avx.Shuffle(Vector256.LoadUnsafe(in row[start]),
            Vector256.LoadUnsafe(in row[start + 8]), 0x88);
        return Avx2.PermuteVar8x32(pairs, Vector256.Create(0, 1, 4, 5, 2, 3, 6, 7));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Decimate128(ReadOnlySpan<float> row, int start) =>
        Sse.Shuffle(Vector128.LoadUnsafe(in row[start]), Vector128.LoadUnsafe(in row[start + 4]), 0x88);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ExpandSample(ReadOnlySpan<float> row, int x)
    {
        var j = x >> 1;
        return (x & 1) == 0
            ? 0.125f * row[Math.Max(0, j - 1)] + 0.75f * row[Math.Min(row.Length - 1, j)]
                + 0.125f * row[Math.Min(row.Length - 1, j + 1)]
            : 0.5f * row[Math.Min(row.Length - 1, j)] + 0.5f * row[Math.Min(row.Length - 1, j + 1)];
    }

    private static void ExpandEven(ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> c,
        Span<float> target)
    {
        var x = 0;
        if (!ForceScalar && Vector256.IsHardwareAccelerated)
            for (; x <= target.Length - 8; x += 8)
                (Vector256.Create(0.125f) * Vector256.LoadUnsafe(in a[x])
                    + Vector256.Create(0.75f) * Vector256.LoadUnsafe(in b[x])
                    + Vector256.Create(0.125f) * Vector256.LoadUnsafe(in c[x])).StoreUnsafe(ref target[x]);
        else if (!ForceScalar && Vector128.IsHardwareAccelerated)
            for (; x <= target.Length - 4; x += 4)
                (Vector128.Create(0.125f) * Vector128.LoadUnsafe(in a[x])
                    + Vector128.Create(0.75f) * Vector128.LoadUnsafe(in b[x])
                    + Vector128.Create(0.125f) * Vector128.LoadUnsafe(in c[x])).StoreUnsafe(ref target[x]);
        for (; x < target.Length; x++)
            target[x] = 0.125f * a[x] + 0.75f * b[x] + 0.125f * c[x];
    }

    private static void ExpandOdd(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> target)
    {
        var x = 0;
        if (!ForceScalar && Vector256.IsHardwareAccelerated)
            for (; x <= target.Length - 8; x += 8)
                (Vector256.Create(0.5f) * Vector256.LoadUnsafe(in a[x])
                    + Vector256.Create(0.5f) * Vector256.LoadUnsafe(in b[x])).StoreUnsafe(ref target[x]);
        else if (!ForceScalar && Vector128.IsHardwareAccelerated)
            for (; x <= target.Length - 4; x += 4)
                (Vector128.Create(0.5f) * Vector128.LoadUnsafe(in a[x])
                    + Vector128.Create(0.5f) * Vector128.LoadUnsafe(in b[x])).StoreUnsafe(ref target[x]);
        for (; x < target.Length; x++)
            target[x] = 0.5f * a[x] + 0.5f * b[x];
    }
}
