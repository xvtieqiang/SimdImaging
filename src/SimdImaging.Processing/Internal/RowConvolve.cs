using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SimdImaging.Processing;

/// <summary>
/// The one-dimensional stencil every separable pass in this library runs: a row of planar or packed floats convolved
/// with a fixed symmetric kernel, horizontally or vertically. Gaussian blur, box blur, Richardson–Lucy and
/// seam carving all reach it, which is why it lives here rather than inside any of them — the four operators
/// share a kernel, so they must share its shape or the fastest of them silently becomes the only fast one.
/// <para>
/// <b>Shape.</b> A single accumulator makes the taps a serial chain: each <c>+=</c> waits four cycles for the
/// previous one, so a 7-tap kernel is nothing but latency. Four independent accumulators over four adjacent
/// vector groups overlap almost completely — measured 1.87 → 1.06 ns/pixel on a σ3 horizontal pass and
/// 14.36 → 5.77 on resampling, byte-identical both times. Two output pixels packed into one wider accumulator
/// was tried and is <i>slower</i> (17.36 ns): joining two loads costs more than the chain it removes.
/// </para>
/// <para>
/// <b>Determinism.</b> The vector axis is pixels, every lane sums its taps in ascending index order, and
/// nothing is reduced across lanes. A lane's addition sequence is therefore character-for-character the
/// scalar twin's — the tiers agree byte for byte, not within a tolerance. Blocking by four only changes which
/// lane group is in flight, never the order within one.
/// </para>
/// <para>
/// <b>Interior only.</b> A lane group loads <c>row[x + k .. x + k + 7]</c> as if every lane shared one offset.
/// The moment a lane needs its index clamped that shortcut reads a neighbour's samples, so the first and last
/// <c>radius</c> samples go through <see cref="Sample"/> — the same rule, and the same bug when it was
/// missed (an earlier cut differed on 1.1% of samples).
/// </para>
/// </summary>
internal static class RowConvolve
{
    /// <summary>Test hook: forces the scalar twin so a test can compare the tiers on real data.</summary>
    internal static bool ForceScalar;

    /// <summary>
    /// Test hook: takes the <see cref="Vector512{T}"/> path even when the hardware has no AVX-512. Not a
    /// benchmark trick — it is the only way to check the fourth tier's bytes on a machine that cannot execute
    /// it. <c>Vector512&lt;T&gt;</c> is a software-implemented 64-byte struct, so arithmetic and bytes can be
    /// compared here; the throughput cannot.
    /// </summary>
    internal static bool ForceVector512;

    /// <summary>
    /// Whether the 512-bit path may run. Some server SKUs clock down under AVX-512 and are slower with it, so
    /// the tier is switchable at process start: <c>SIMDIMAGING_DISABLE_AVX512=1</c>. Read once, so a benchmark
    /// cannot change the answer half way through a run.
    /// </summary>
    private static readonly bool Avx512Allowed =
        Environment.GetEnvironmentVariable("SIMDIMAGING_DISABLE_AVX512") is not "1";

    // The environment switch turns the real-hardware path off; ForceVector512 is a test hook and outranks it,
    // or the equivalence tests could not run on a machine whose environment happens to disable the tier.
    internal static bool Use512 =>
        !ForceScalar && (ForceVector512 || (Avx512Allowed && Vector512.IsHardwareAccelerated));

    /// <summary>Whether the 256-bit path will run: hardware present, not forced scalar, and 512 did not win.</summary>
    internal static bool Use256 => !ForceScalar && !Use512 && Vector256.IsHardwareAccelerated;

    /// <summary>
    /// Horizontal pass over one planar row: <paramref name="destination"/> receives <paramref name="width"/>
    /// filtered samples starting at <paramref name="destinationRow"/>, reading <paramref name="source"/> from
    /// <paramref name="sourceRow"/>. Indices outside the row are clamped, which is edge replication.
    /// </summary>
    /// <param name="source">Plane holding the input row.</param>
    /// <param name="sourceRow">Index of the input row's first sample.</param>
    /// <param name="width">Pixels per row; each pixel has the specified number of channels.</param>
    /// <param name="destination">
    /// Plane receiving the output row. May be the same array as <paramref name="source"/> as long as the two
    /// row ranges do not overlap; every read for a block happens before that block's store.
    /// </param>
    /// <param name="destinationRow">Index of the output row's first sample.</param>
    /// <param name="kernel">Odd-length symmetric taps, ascending.</param>
    /// <param name="radius">Half the kernel length.</param>
    /// <param name="channels">Samples per pixel: one for planar data, four for packed RGBA.</param>
    /// <param name="firstPixel">First output column, relative to the supplied input row.</param>
    /// <param name="pixelCount">Number of output pixels packed at destinationRow. Omit for a full row.</param>
    internal static void Horizontal(float[] source, int sourceRow, int width, float[] destination,
        int destinationRow, float[] kernel, int radius, int channels = 1, int firstPixel = 0, int? pixelCount = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        var count = pixelCount ?? width;
        ArgumentOutOfRangeException.ThrowIfNegative(firstPixel);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        if ((long)firstPixel + count > width) throw new ArgumentOutOfRangeException(nameof(pixelCount));
        var first = checked(firstPixel * channels);
        var limit = checked((firstPixel + count) * channels);
        width = checked(width * channels);
        var support = checked(radius * channels);
        ValidateHorizontal(source, sourceRow, width, destination, destinationRow, limit - first, kernel, radius);
        // Index taps in the original source row. Only the requested output interval occupies the ring.
        destinationRow -= first;
        ref var sourceRef = ref MemoryMarshal.GetArrayDataReference(source);
        ref var destinationRef = ref MemoryMarshal.GetArrayDataReference(destination);

        if (Use512)
        {
            Horizontal512(source, sourceRow, width, destination, destinationRow, kernel, radius, channels, first, limit);
            return;
        }

        if (!Use256)
        {
            if (!ForceScalar && Vector128.IsHardwareAccelerated)
            {
                Horizontal128(source, sourceRow, width, destination, destinationRow, kernel, radius, channels, first, limit);
                return;
            }
            for (var x = first; x < limit; x++)
                destination[destinationRow + x] = Sample(source, sourceRow, width, x, kernel, radius, channels);
            return;
        }

        // Bounded by BOTH the radius and the width. Bounding by the radius alone runs past the row whenever
        // radius >= width (an 11-px image at σ5 gives radius 15), and because FloatScratch may hand back a
        // buffer larger than requested, that overrun either throws or writes into the next plane depending on
        // pool state — the intermittent failure this bound exists to prevent.
        var x4 = first;
        var prefix = Math.Min(support, limit);
        var interiorEnd = Math.Min(width - support, limit);
        if (channels == 4)
            for (; x4 < prefix; x4 += 4)
                PackedEdge(source, sourceRow, width, x4, kernel, radius).StoreUnsafe(ref destination[destinationRow + x4]);
        for (; x4 < prefix; x4++)
            destination[destinationRow + x4] = Sample(source, sourceRow, width, x4, kernel, radius, channels);

        for (; x4 + 63 < interiorEnd; x4 += 64)
        {
            var a0 = Vector256<float>.Zero;
            var a1 = Vector256<float>.Zero;
            var a2 = Vector256<float>.Zero;
            var a3 = Vector256<float>.Zero;
            var a4 = Vector256<float>.Zero;
            var a5 = Vector256<float>.Zero;
            var a6 = Vector256<float>.Zero;
            var a7 = Vector256<float>.Zero;
            for (var k = -radius; k <= radius; k++)
            {
                var weight = Vector256.Create(kernel[k + radius]);
                ref var tap = ref Unsafe.Add(ref sourceRef, sourceRow + x4 + k * channels);
                a0 += Vector256.LoadUnsafe(ref tap) * weight;
                a1 += Vector256.LoadUnsafe(ref tap, 8) * weight;
                a2 += Vector256.LoadUnsafe(ref tap, 16) * weight;
                a3 += Vector256.LoadUnsafe(ref tap, 24) * weight;
                a4 += Vector256.LoadUnsafe(ref tap, 32) * weight;
                a5 += Vector256.LoadUnsafe(ref tap, 40) * weight;
                a6 += Vector256.LoadUnsafe(ref tap, 48) * weight;
                a7 += Vector256.LoadUnsafe(ref tap, 56) * weight;
            }
            a0.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4));
            a1.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 8));
            a2.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 16));
            a3.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 24));
            a4.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 32));
            a5.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 40));
            a6.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 48));
            a7.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 56));
        }

        for (; x4 + 31 < interiorEnd; x4 += 32)
        {
            var a0 = Vector256<float>.Zero;
            var a1 = Vector256<float>.Zero;
            var a2 = Vector256<float>.Zero;
            var a3 = Vector256<float>.Zero;
            for (var k = -radius; k <= radius; k++)
            {
                var weight = Vector256.Create(kernel[k + radius]);
                a0 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + k * channels)) * weight;
                a1 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + 8 + k * channels)) * weight;
                a2 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + 16 + k * channels)) * weight;
                a3 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + 24 + k * channels)) * weight;
            }

            a0.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4));
            a1.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 8));
            a2.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 16));
            a3.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 24));
        }

        for (; x4 + 7 < interiorEnd; x4 += 8)
        {
            var sum = Vector256<float>.Zero;
            for (var k = -radius; k <= radius; k++)
                sum += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + k * channels)) * Vector256.Create(kernel[k + radius]);
            sum.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4));
        }

        if (channels == 4)
            for (; x4 < limit; x4 += 4)
                PackedEdge(source, sourceRow, width, x4, kernel, radius).StoreUnsafe(ref destination[destinationRow + x4]);
        for (; x4 < limit; x4++)
            destination[destinationRow + x4] = Sample(source, sourceRow, width, x4, kernel, radius, channels);
    }

    /// <summary>
    /// Sixteen lanes per group, four groups in flight. Identical arithmetic to the 256 path per lane, so the
    /// bytes match; the interior rule is the same one.
    /// </summary>
    private static void Horizontal512(float[] source, int sourceRow, int width, float[] destination,
        int destinationRow, float[] kernel, int radius, int channels, int first, int limit)
    {
        var support = radius * channels;
        ref var sourceRef = ref MemoryMarshal.GetArrayDataReference(source);
        ref var destinationRef = ref MemoryMarshal.GetArrayDataReference(destination);
        var x4 = first;
        var prefix = Math.Min(support, limit);
        var interiorEnd = Math.Min(width - support, limit);
        for (; x4 < prefix; x4++)
            destination[destinationRow + x4] = Sample(source, sourceRow, width, x4, kernel, radius, channels);

        for (; x4 + 63 < interiorEnd; x4 += 64)
        {
            var a0 = Vector512<float>.Zero;
            var a1 = Vector512<float>.Zero;
            var a2 = Vector512<float>.Zero;
            var a3 = Vector512<float>.Zero;
            for (var k = -radius; k <= radius; k++)
            {
                var weight = Vector512.Create(kernel[k + radius]);
                a0 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + k * channels)) * weight;
                a1 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + 16 + k * channels)) * weight;
                a2 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + 32 + k * channels)) * weight;
                a3 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + 48 + k * channels)) * weight;
            }

            a0.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4));
            a1.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 16));
            a2.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 32));
            a3.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 48));
        }

        for (; x4 + 15 < interiorEnd; x4 += 16)
        {
            var sum = Vector512<float>.Zero;
            for (var k = -radius; k <= radius; k++)
                sum += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + k * channels)) * Vector512.Create(kernel[k + radius]);
            sum.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4));
        }

        for (; x4 < limit; x4++)
            destination[destinationRow + x4] = Sample(source, sourceRow, width, x4, kernel, radius, channels);
    }

    private static void Horizontal128(float[] source, int sourceRow, int width, float[] destination,
        int destinationRow, float[] kernel, int radius, int channels, int first, int limit)
    {
        var support = radius * channels;
        ref var sourceRef = ref MemoryMarshal.GetArrayDataReference(source);
        ref var destinationRef = ref MemoryMarshal.GetArrayDataReference(destination);
        var x4 = first;
        var prefix = Math.Min(support, limit);
        var interiorEnd = Math.Min(width - support, limit);
        for (; x4 < prefix; x4++)
            destination[destinationRow + x4] = Sample(source, sourceRow, width, x4, kernel, radius, channels);

        for (; x4 + 15 < interiorEnd; x4 += 16)
        {
            var a0 = Vector128<float>.Zero;
            var a1 = Vector128<float>.Zero;
            var a2 = Vector128<float>.Zero;
            var a3 = Vector128<float>.Zero;
            for (var k = -radius; k <= radius; k++)
            {
                var weight = Vector128.Create(kernel[k + radius]);
                a0 += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + k * channels)) * weight;
                a1 += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + 4 + k * channels)) * weight;
                a2 += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + 8 + k * channels)) * weight;
                a3 += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + 12 + k * channels)) * weight;
            }

            a0.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4));
            a1.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 4));
            a2.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 8));
            a3.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4 + 12));
        }

        for (; x4 + 3 < interiorEnd; x4 += 4)
        {
            var sum = Vector128<float>.Zero;
            for (var k = -radius; k <= radius; k++)
                sum += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + x4 + k * channels)) * Vector128.Create(kernel[k + radius]);
            sum.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x4));
        }

        for (; x4 < limit; x4++)
            destination[destinationRow + x4] = Sample(source, sourceRow, width, x4, kernel, radius, channels);
    }

    /// <summary>
    /// The contract every caller of <see cref="Horizontal"/> has to satisfy, checked once per row rather than
    /// discovered as a wrong picture or an over-read. Three of the four operators reach this kernel, so a
    /// mismatch between a kernel and its radius is a defect in one place with four symptoms.
    /// <para>
    /// The row bounds matter because the vector paths load <c>source[sourceRow + x + k ..]</c> through
    /// <c>LoadUnsafe</c>. Validate the complete row once before forming unchecked vector references; the
    /// interior loops also reserve the full spatial support for every lane. A scratch buffer larger than
    /// requested can otherwise hide an over-read by making it land in the next plane.
    /// </para>
    /// </summary>
    private static void ValidateHorizontal(float[] source, int sourceRow, int width, float[] destination,
        int destinationRow, int written, float[] kernel, int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        if (kernel.Length != 2 * radius + 1)
            throw new ArgumentException(
                $"A radius of {radius} needs {2 * radius + 1} taps, not {kernel.Length}.", nameof(kernel));
        if (sourceRow < 0 || (long)sourceRow + width > source.Length)
            throw new ArgumentOutOfRangeException(nameof(sourceRow),
                $"Row {sourceRow} of width {width} does not fit a plane of {source.Length} samples.");
        if (destinationRow < 0 || (long)destinationRow + written > destination.Length)
            throw new ArgumentOutOfRangeException(nameof(destinationRow),
                $"Row {destinationRow} of width {written} does not fit a plane of {destination.Length} samples.");

        // Documented precondition, not a runtime rule: an overlapping pair still produces a deterministic
        // result, just not the one the caller meant. A block reads before it stores, but the next block reads
        // the previous block's output once the radius exceeds the block width.
        Debug.Assert(!ReferenceEquals(source, destination)
                     || sourceRow + width <= destinationRow || destinationRow + written <= sourceRow,
            "RowConvolve.Horizontal: overlapping source and destination rows make a later block read its own output.");
    }

    /// <summary>
    /// The same contract for <see cref="Vertical"/>, which reads <c>kernel.Length</c> whole rows and clamps
    /// nothing: the caller's scratch is expected to hold replicated rows for the band's halo. A kernel longer
    /// than the rows that are there reads into the neighbouring plane rather than failing.
    /// </summary>
    private static void ValidateVertical(float[] source, int sourceRow, int width, float[] destination,
        int destinationRow, float[] kernel)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        if (kernel.Length == 0 || (kernel.Length & 1) == 0)
            throw new ArgumentException(
                $"A symmetric kernel has an odd, non-zero tap count, not {kernel.Length}.", nameof(kernel));
        if (sourceRow < 0 || sourceRow + (long)kernel.Length * width > source.Length)
            throw new ArgumentOutOfRangeException(nameof(sourceRow),
                $"{kernel.Length} tap rows of width {width} from row {sourceRow} do not fit a plane of {source.Length} samples.");
        if (destinationRow < 0 || destinationRow + width > destination.Length)
            throw new ArgumentOutOfRangeException(nameof(destinationRow),
                $"Row {destinationRow} of width {width} does not fit a plane of {destination.Length} samples.");
    }

    /// <summary>
    /// Vertical pass: every tap is a whole row of the plane, one <paramref name="width"/> apart. No clamping
    /// here — the caller's scratch already holds replicated rows for the band's halo, which is what makes the
    /// banded result identical to the whole-image one.
    /// </summary>
    /// <param name="source">Plane holding the tap rows.</param>
    /// <param name="sourceRow">Index of the first tap row.</param>
    /// <param name="width">Samples per row, and therefore the row stride.</param>
    /// <param name="destination">Plane receiving the output row.</param>
    /// <param name="destinationRow">Index of the output row's first sample.</param>
    /// <param name="kernel">Odd-length symmetric taps, ascending.</param>
    internal static void Vertical(float[] source, int sourceRow, int width, float[] destination,
        int destinationRow, float[] kernel)
    {
        ValidateVertical(source, sourceRow, width, destination, destinationRow, kernel);
        ref var sourceRef = ref MemoryMarshal.GetArrayDataReference(source);
        ref var destinationRef = ref MemoryMarshal.GetArrayDataReference(destination);
        var taps = kernel.Length;

        if (Use512)
        {
            var x16 = 0;
            for (; x16 + 63 < width; x16 += 64)
            {
                var a0 = Vector512<float>.Zero;
                var a1 = Vector512<float>.Zero;
                var a2 = Vector512<float>.Zero;
                var a3 = Vector512<float>.Zero;
                for (var k = 0; k < taps; k++)
                {
                    var weight = Vector512.Create(kernel[k]);
                    var row = sourceRow + k * width + x16;
                    a0 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, row)) * weight;
                    a1 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, row + 16)) * weight;
                    a2 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, row + 32)) * weight;
                    a3 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, row + 48)) * weight;
                }

                a0.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x16));
                a1.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x16 + 16));
                a2.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x16 + 32));
                a3.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x16 + 48));
            }

            for (; x16 + 15 < width; x16 += 16)
            {
                var sum = Vector512<float>.Zero;
                for (var k = 0; k < taps; k++)
                    sum += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + k * width + x16)) * Vector512.Create(kernel[k]);
                sum.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x16));
            }

            for (; x16 < width; x16++)
            {
                var sum = 0f;
                for (var k = 0; k < taps; k++)
                    sum += source[sourceRow + k * width + x16] * kernel[k];
                destination[destinationRow + x16] = sum;
            }

            return;
        }

        if (!Use256)
        {
            for (var x = 0; x < width; x++)
            {
                var sum = 0f;
                for (var k = 0; k < taps; k++)
                    sum += source[sourceRow + k * width + x] * kernel[k];
                destination[destinationRow + x] = sum;
            }

            return;
        }

        var x8 = 0;
        for (; x8 + 31 < width; x8 += 32)
        {
            var a0 = Vector256<float>.Zero;
            var a1 = Vector256<float>.Zero;
            var a2 = Vector256<float>.Zero;
            var a3 = Vector256<float>.Zero;
            for (var k = 0; k < taps; k++)
            {
                var weight = Vector256.Create(kernel[k]);
                var row = sourceRow + k * width + x8;
                a0 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, row)) * weight;
                a1 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, row + 8)) * weight;
                a2 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, row + 16)) * weight;
                a3 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, row + 24)) * weight;
            }

            a0.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x8));
            a1.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x8 + 8));
            a2.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x8 + 16));
            a3.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x8 + 24));
        }

        for (; x8 + 7 < width; x8 += 8)
        {
            var sum = Vector256<float>.Zero;
            for (var k = 0; k < taps; k++)
                sum += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sourceRow + k * width + x8)) * Vector256.Create(kernel[k]);
            sum.StoreUnsafe(ref Unsafe.Add(ref destinationRef, destinationRow + x8));
        }

        for (; x8 < width; x8++)
        {
            var sum = 0f;
            for (var k = 0; k < taps; k++)
                sum += source[sourceRow + k * width + x8] * kernel[k];
            destination[destinationRow + x8] = sum;
        }
    }

    // Clamp one pixel index for all four lanes. Column owners encounter these edges much
    // more often than a whole row, including strips narrower than the kernel itself.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> PackedEdge(float[] source, int row, int width, int x, float[] kernel, int radius)
    {
        var sum = Vector128<float>.Zero;
        for (var k = -radius; k <= radius; k++)
        {
            var offset = Math.Clamp(x + k * 4, 0, width - 4);
            sum += Vector128.LoadUnsafe(ref source[row + offset]) * Vector128.Create(kernel[k + radius]);
        }
        return sum;
    }

    /// <summary>One output sample of the scalar twin; taps ascending, indices clamped.</summary>
    private static float Sample(float[] source, int row, int width, int x, float[] kernel, int radius, int channels)
    {
        var sum = 0f;
        var channel = x % channels;
        var last = width - channels + channel;
        for (var k = -radius; k <= radius; k++)
            sum += source[row + Math.Clamp(x + k * channels, channel, last)] * kernel[k + radius];
        return sum;
    }
}
