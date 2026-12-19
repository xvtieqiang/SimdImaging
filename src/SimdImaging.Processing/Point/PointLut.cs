using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing;

/// <summary>
/// Byte-domain fast path for point operators on Rgba8.
/// <para>The LUT is built by running the operator's <b>own</b> row transform through
/// <see cref="Pixels.ReadRowRaw"/> and <see cref="Pixels.WriteRowRaw"/> — the exact same scalar code the
/// normal path uses — so the byte result is identical by construction, not by re-deriving the arithmetic.
/// There is no second implementation to drift.</para>
/// <para>Both paths are row-parallel (architecture.md §6.2): rows are independent, so the worker count
/// cannot change a single output byte.</para>
/// </summary>
internal static class PointLut
{
    // Reused per thread so steady-state managed allocation stays at zero; a byte[]/float[] can be
    // captured by the parallel lambda, whereas a stackalloc Span cannot.
    [ThreadStatic] private static byte[]? _lutBytes;

    /// <summary>Sixteen-bit table, built on first use per thread and reused: 512 KiB.</summary>
    [ThreadStatic] private static ushort[]? _lutShorts;

    /// <summary>
    /// Colour-matrix products, laid out <b>value-major</b>: three records of 256 × 4 floats, where lane
    /// <c>row</c> of <c>records[(input * 256 + v) * 4 + row]</c> is what input byte <c>v</c> on channel
    /// <c>input</c> contributes to output channel <c>row</c>. The padding lane stays zero.
    /// </summary>
    [ThreadStatic] private static float[]? _matrixRecords;

    /// <summary>Test hook: force the scalar path so the vector twin can be compared byte for byte.</summary>
    internal static bool ForceScalarMatrixPack;

    /// <summary>Alpha bytes of four packed pixels, everything else zero (little-endian <c>0xFF000000</c>).</summary>
    private static readonly Vector128<byte> AlphaLanes =
        Vector128.Create(0xFF000000u, 0xFF000000u, 0xFF000000u, 0xFF000000u).AsByte();

    /// <summary>
    /// Vector twin of <see cref="Pixels.ToByte"/>: <c>clamp(v·255 + 0.5, 0, 255)</c> then truncate.
    /// This is the same clamp/convert/narrow sequence already proven byte-identical by RowMathTests
    /// for the unpremultiply writer. Four pixels (16 bytes) are packed per iteration.
    /// </summary>
    private static Vector128<int> ClampBytes(Vector128<float> value, Vector128<float> scale,
        Vector128<float> half, Vector128<float> max, Vector128<float> zero)
    {
        var scaled = value * scale + half;
        return Vector128.ConvertToInt32(Vector128.Max(Vector128.Min(scaled, max), zero));
    }

    /// <summary>
    /// Sixteen-bit twin of <see cref="ApplyRgba8"/>: a 4 × 65536 table of samples.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Built the same constructive way — run the operator's own row transform on one pixel per value and record
    /// what comes back — so there is no second implementation of the arithmetic to drift. That is also why it
    /// is exact: for a per-channel point operator, the table entry <i>is</i> the output.
    /// </para>
    /// <para>
    /// 512 KiB is a lot to build for a small image, so the caller decides: <c>PointOps</c> only routes here when
    /// the image is large enough to amortise it. At 2 MPix the build is about 0.3 ms against ~10 ms of float
    /// work, which is why the crossover sits far below the sizes this is used on.
    /// </para>
    /// </remarks>
    internal static WorkingBuffer ApplyRgba16(PixelView source, IPixelPool? pool, PointOps.RowTransform transform)
    {
        var lut = _lutShorts ??= new ushort[4 * 65536];

        Span<byte> onePixel = stackalloc byte[8];
        Span<float> oneRow = stackalloc float[4];
        Span<byte> oneResult = stackalloc byte[8];

        for (var value = 0; value < 65536; value++)
        {
            var sample = (ushort)value;
            MemoryMarshal.Write(onePixel, in sample);
            MemoryMarshal.Write(onePixel[2..], in sample);
            MemoryMarshal.Write(onePixel[4..], in sample);
            MemoryMarshal.Write(onePixel[6..], in sample);

            Pixels.ReadRowRaw(onePixel, 1, WorkingFormat.Rgba16, oneRow);
            transform(oneRow, 1);
            Pixels.WriteRowRaw(oneRow, 1, WorkingFormat.Rgba16, oneResult);

            lut[value] = MemoryMarshal.Read<ushort>(oneResult);
            lut[65536 + value] = MemoryMarshal.Read<ushort>(oneResult[2..]);
            lut[131072 + value] = MemoryMarshal.Read<ushort>(oneResult[4..]);
            lut[196608 + value] = MemoryMarshal.Read<ushort>(oneResult[6..]);
        }

        var destination = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        ApplyRgba16Into(lut, source, destination.View, 0, source.Height, 0, 0, source.Width, 0);
        return destination;
    }

    internal static void ApplyRgba16Into(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, PointOps.RowTransform transform, int firstOutput, int outputColumns, int destinationX) =>
        ApplyRgba16Into(BuildRgba16Table(transform), source, destination, destinationY, rows, sourceRowOffset,
            firstOutput, outputColumns, destinationX);

    private static void ApplyRgba16Into(ushort[] lut, PixelView source, PixelView destination, int destinationY,
        int rows, int sourceRowOffset, int firstOutput, int outputColumns, int destinationX)
    {
        if (RowParallel.IsInline(outputColumns, rows))
        {
            RowParallel.NoteInline();
            ApplyRgba16Rows(lut, source, destination, destinationY, sourceRowOffset, firstOutput, outputColumns,
                destinationX, 0, rows);
            return;
        }
        ApplyRgba16Parallel(lut, source, destination, destinationY, rows, sourceRowOffset, firstOutput, outputColumns,
            destinationX);
    }

    private static ushort[] BuildRgba16Table(PointOps.RowTransform transform)
    {
        var lut = _lutShorts ??= new ushort[4 * 65536];

        Span<byte> onePixel = stackalloc byte[8];
        Span<float> oneRow = stackalloc float[4];
        Span<byte> oneResult = stackalloc byte[8];

        for (var value = 0; value < 65536; value++)
        {
            var sample = (ushort)value;
            MemoryMarshal.Write(onePixel, in sample);
            MemoryMarshal.Write(onePixel[2..], in sample);
            MemoryMarshal.Write(onePixel[4..], in sample);
            MemoryMarshal.Write(onePixel[6..], in sample);

            Pixels.ReadRowRaw(onePixel, 1, WorkingFormat.Rgba16, oneRow);
            transform(oneRow, 1);
            Pixels.WriteRowRaw(oneRow, 1, WorkingFormat.Rgba16, oneResult);

            lut[value] = MemoryMarshal.Read<ushort>(oneResult);
            lut[65536 + value] = MemoryMarshal.Read<ushort>(oneResult[2..]);
            lut[131072 + value] = MemoryMarshal.Read<ushort>(oneResult[4..]);
            lut[196608 + value] = MemoryMarshal.Read<ushort>(oneResult[6..]);
        }

        return lut;
    }

    private static void ApplyRgba16Parallel(ushort[] lut, PixelView source, PixelView destination, int destinationY,
        int rows, int sourceRowOffset, int firstOutput, int outputColumns, int destinationX)
    {
        RowParallel.For(outputColumns, rows, (start, end) =>
            ApplyRgba16Rows(lut, source, destination, destinationY, sourceRowOffset, firstOutput, outputColumns,
                destinationX, start, end));
    }

    private static void ApplyRgba16Rows(ushort[] lut, PixelView source, PixelView destination, int destinationY,
        int sourceRowOffset, int firstOutput, int outputColumns, int destinationX, int start, int end)
    {
        var bytes = outputColumns * 8;
        var length = outputColumns * 4;
        for (var y = start; y < end; y++)
        {
            var from = MemoryMarshal.Cast<byte, ushort>(
                source.Row(sourceRowOffset + y).Slice(firstOutput * 8, bytes));
            var to = MemoryMarshal.Cast<byte, ushort>(
                destination.Row(destinationY + y).Slice(destinationX * 8, bytes));
            for (var i = 0; i < length; i += 4)
            {
                to[i] = lut[from[i]];
                to[i + 1] = lut[65536 + from[i + 1]];
                to[i + 2] = lut[131072 + from[i + 2]];
                to[i + 3] = lut[196608 + from[i + 3]];
            }
        }
    }

    internal static WorkingBuffer ApplyRgba8(PixelView source, IPixelPool? pool, PointOps.RowTransform transform)
    {
        var lut = BuildRgba8Table(transform);
        var destination = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        ApplyRgba8Into(lut, source, destination.View, 0, source.Height, 0, 0, source.Width, 0);
        return destination;
    }

    internal static void ApplyRgba8Into(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, PointOps.RowTransform transform, int firstOutput, int outputColumns, int destinationX) =>
        ApplyRgba8Into(BuildRgba8Table(transform), source, destination, destinationY, rows, sourceRowOffset,
            firstOutput, outputColumns, destinationX);

    private static void ApplyRgba8Into(byte[] lut, PixelView source, PixelView destination, int destinationY,
        int rows, int sourceRowOffset, int firstOutput, int outputColumns, int destinationX)
    {
        if (RowParallel.IsInline(outputColumns, rows))
        {
            RowParallel.NoteInline();
            ApplyRgba8Rows(lut, source, destination, destinationY, sourceRowOffset, firstOutput, outputColumns,
                destinationX, 0, rows);
            return;
        }
        ApplyRgba8Parallel(lut, source, destination, destinationY, rows, sourceRowOffset, firstOutput, outputColumns,
            destinationX);
    }

    private static byte[] BuildRgba8Table(PointOps.RowTransform transform)
    {
        var lut = _lutBytes ??= new byte[4 * 256];
        FillRgba8Table(lut, transform);
        return lut;
    }

    /// <summary>Builds a private 4 × 256 byte table for a plan step from the operator's own row transform.</summary>
    internal static byte[] BuildByteTable(PointOps.RowTransform transform)
    {
        var table = new byte[4 * 256];
        FillRgba8Table(table, transform);
        return table;
    }

    private static void FillRgba8Table(Span<byte> table, PointOps.RowTransform transform)
    {
        // A per-channel transform accepts an entire ramp. Build the ramp separately from the result so the
        // table can be filled from the encoded row in one pass.
        Span<byte> ramp = stackalloc byte[256 * 4];
        Span<float> samples = stackalloc float[256 * 4];
        Span<byte> encoded = stackalloc byte[256 * 4];
        for (var value = 0; value < 256; value++)
            ramp[4 * value] = ramp[4 * value + 1] = ramp[4 * value + 2] = ramp[4 * value + 3] = (byte)value;
        Pixels.ReadRowRaw(ramp, 256, WorkingFormat.Rgba8, samples);
        transform(samples, 256);
        Pixels.WriteRowRaw(samples, 256, WorkingFormat.Rgba8, encoded);
        for (var value = 0; value < 256; value++)
        {
            table[value] = encoded[4 * value];
            table[256 + value] = encoded[4 * value + 1];
            table[512 + value] = encoded[4 * value + 2];
            table[768 + value] = encoded[4 * value + 3];
        }
    }

    private static void ApplyRgba8Parallel(byte[] lut, PixelView source, PixelView destination, int destinationY,
        int rows, int sourceRowOffset, int firstOutput, int outputColumns, int destinationX)
    {
        RowParallel.For(outputColumns, rows, (start, end) =>
            ApplyRgba8Rows(lut, source, destination, destinationY, sourceRowOffset, firstOutput, outputColumns,
                destinationX, start, end));
    }

    private static void ApplyRgba8Rows(byte[] lut, PixelView source, PixelView destination, int destinationY,
        int sourceRowOffset, int firstOutput, int outputColumns, int destinationX, int start, int end)
    {
        var bytes = outputColumns * 4;
        for (var y = start; y < end; y++)
        {
            var from = source.Row(sourceRowOffset + y).Slice(firstOutput * 4, bytes);
            var to = destination.Row(destinationY + y).Slice(destinationX * 4, bytes);
            for (var i = 0; i < bytes; i += 4)
            {
                to[i] = lut[from[i]];
                to[i + 1] = lut[256 + from[i + 1]];
                to[i + 2] = lut[512 + from[i + 2]];
                to[i + 3] = lut[768 + from[i + 3]];
            }
        }
    }

    /// <summary>
    /// Byte-domain path for a 3×4 colour matrix.
    /// <para>The products are precomputed per byte value and stored <b>value-major</b>: one 16-byte record
    /// per input byte holding that byte's contribution to all three output channels. One pixel therefore
    /// costs three 16-byte loads instead of nine 4-byte loads, and the clamp/pack reads the sum straight out
    /// of the register — no stack staging.</para>
    /// <para>The arithmetic and its order are unchanged (<c>((r + g) + b) + offset</c>, no FMA, no
    /// reassociation), so the byte result is identical by construction; <c>PointLutTests</c> and the
    /// end-to-end parity run hold that to the byte. Storing the nine products coefficient-major is the
    /// shape this replaced: it needed nine dependent scalar loads per pixel and measured 2× slower.</para>
    /// </summary>
    internal static void ApplyMatrixRgba8Into(PixelView source, ReadOnlySpan<float> m, PixelView destination,
        int destinationY, int rows, int sourceOffset, int firstOutput = 0, int outputColumns = 0,
        int destinationX = 0)
    {
        if (outputColumns <= 0) outputColumns = source.Width - firstOutput;
        if (Avx2.IsSupported && !ForceScalarMatrixPack && outputColumns >= 8)
        {
            ApplyMatrix256(source, m, destination, destinationY, rows, sourceOffset, firstOutput, outputColumns,
                destinationX);
            return;
        }
        ApplyMatrixRgba8Fallback(source, m, destination, destinationY, rows, sourceOffset, firstOutput,
            outputColumns, destinationX);
    }

    private static void ApplyMatrixRgba8Fallback(PixelView source, ReadOnlySpan<float> m, PixelView destination,
        int destinationY, int rows, int sourceOffset, int firstOutput, int outputColumns, int destinationX)
    {
        var records = _matrixRecords ??= new float[3 * 256 * 4];
        const float scale = 1f / 255f;
        for (var input = 0; input < 3; input++)
        {
            var c0 = m[input];
            var c1 = m[4 + input];
            var c2 = m[8 + input];
            var recordBase = input * 256 * 4;
            for (var v = 0; v < 256; v++)
            {
                var sample = v * scale;
                var at = recordBase + v * 4;
                records[at] = c0 * sample;
                records[at + 1] = c1 * sample;
                records[at + 2] = c2 * sample;
                records[at + 3] = 0f;
            }
        }

        var offsets = Vector128.Create(m[3], m[7], m[11], 0f);

        if (RowParallel.IsInline(outputColumns, rows))
        {
            RowParallel.NoteInline();
            ApplyMatrixRgba8Rows(source, destination, destinationY, sourceOffset, records, offsets, 0, rows,
                firstOutput, outputColumns, destinationX);
            return;
        }
        ApplyMatrixRgba8Parallel(source, destination, destinationY, rows, sourceOffset, records, offsets,
            firstOutput, outputColumns, destinationX);
    }

    private static void ApplyMatrixRgba8Parallel(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceOffset, float[] records, Vector128<float> offsets, int firstOutput, int outputColumns,
        int destinationX)
    {
        RowParallel.For(outputColumns, rows, (start, end) =>
            ApplyMatrixRgba8Rows(source, destination, destinationY, sourceOffset, records, offsets, start, end,
                firstOutput, outputColumns, destinationX));
    }

    // Grayscale builds three identical matrix rows; the record lanes are then identical too, so the
    // general path already produces the same byte three times. That used to be a separate scalar
    // branch — it is now just the vector path, which is why it no longer needs special-casing.
    private static void ApplyMatrixRgba8Rows(PixelView source, PixelView destination, int destinationY,
        int sourceOffset, float[] records, Vector128<float> offsets, int start, int end, int firstOutput,
        int outputColumns, int destinationX)
    {
        var useVector = Vector128.IsHardwareAccelerated && !ForceScalarMatrixPack;
        var scaleVector = Vector128.Create(255f);
        var halfVector = Vector128.Create(0.5f);
        var maxVector = Vector128.Create(255f);
        var zeroVector = Vector128<float>.Zero;

        for (var y = start; y < end; y++)
        {
            var from = source.Row(sourceOffset + y).Slice(firstOutput * 4, outputColumns * 4);
            var to = destination.Row(destinationY + y).Slice(destinationX * 4, outputColumns * 4);
            var length = outputColumns * 4;
            var i = 0;
            var vectorEnd = useVector ? length - length % 16 : 0;
            for (; i < vectorEnd; i += 16)
            {
                var q0 = ClampBytes(Contribution(from, i, records, offsets),
                    scaleVector, halfVector, maxVector, zeroVector);
                var q1 = ClampBytes(Contribution(from, i + 4, records, offsets),
                    scaleVector, halfVector, maxVector, zeroVector);
                var q2 = ClampBytes(Contribution(from, i + 8, records, offsets),
                    scaleVector, halfVector, maxVector, zeroVector);
                var q3 = ClampBytes(Contribution(from, i + 12, records, offsets),
                    scaleVector, halfVector, maxVector, zeroVector);

                var low = Vector128.Narrow(q0.AsUInt32(), q1.AsUInt32());
                var high = Vector128.Narrow(q2.AsUInt32(), q3.AsUInt32());
                var packed = Vector128.Narrow(low, high);

                // The record padding lane is zero, so alpha comes back with one mask-and-or instead of
                // four byte stores.
                var alpha = Vector128.LoadUnsafe(ref from[i]) & AlphaLanes;
                (packed | alpha).StoreUnsafe(ref to[i]);
            }

            // Scalar twin: tails shorter than 4 pixels, and the non-vector fallback.
            for (; i < length; i += 4)
            {
                var value = Contribution(from, i, records, offsets);
                to[i] = Pixels.ToByte(value.GetElement(0));
                to[i + 1] = Pixels.ToByte(value.GetElement(1));
                to[i + 2] = Pixels.ToByte(value.GetElement(2));
                to[i + 3] = from[i + 3];
            }
        }
    }

    // One lane per packed pixel. The three channels share the same normalized input and
    // accumulate R, G, B, offset in scalar order. Alpha bypasses float conversion entirely.
    private static void ApplyMatrix256(PixelView source, ReadOnlySpan<float> matrix, PixelView destination,
        int destinationY, int rows, int sourceOffset, int firstOutput, int outputColumns, int destinationX)
    {
        var red = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(matrix));
        var green = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(matrix), 4);
        var blue = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(matrix), 8);
        var monochrome = red == green && green == blue;
        if (RowParallel.IsInline(outputColumns, rows))
        {
            RowParallel.NoteInline();
            ApplyMatrix256Rows(source, destination, destinationY, sourceOffset, red, green, blue, monochrome, 0, rows,
                firstOutput, outputColumns, destinationX);
            return;
        }
        ApplyMatrix256Parallel(source, destination, destinationY, rows, sourceOffset, red, green, blue, monochrome,
            firstOutput, outputColumns, destinationX);
    }

    private static void ApplyMatrix256Parallel(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceOffset, Vector128<float> red, Vector128<float> green, Vector128<float> blue, bool monochrome,
        int firstOutput, int outputColumns, int destinationX)
    {
        RowParallel.For(outputColumns, rows, (start, end) =>
            ApplyMatrix256Rows(source, destination, destinationY, sourceOffset, red, green, blue, monochrome,
                start, end, firstOutput, outputColumns, destinationX));
    }

    private static void ApplyMatrix256Rows(PixelView source, PixelView destination, int destinationY, int sourceOffset,
        Vector128<float> red, Vector128<float> green, Vector128<float> blue, bool monochrome, int start, int end,
        int firstOutput, int outputColumns, int destinationX)
    {
        var scale = Vector256.Create(1f / 255f);
        var mask = Vector256.Create(255);
        for (var y = start; y < end; y++)
        {
            var from = source.Row(sourceOffset + y).Slice(firstOutput * 4, outputColumns * 4);
            var to = destination.Row(destinationY + y).Slice(destinationX * 4, outputColumns * 4);
            var length = outputColumns * 4;
            var full = length - (length % Vector256<byte>.Count);
            // The tail reuses the final complete group. Compute it before writing anything: when the
            // source and destination are the same row that overlapping window must still hold the
            // original pixels, or the overlap would be transformed twice.
            var hasTail = full < length;
            var tail = default(Vector256<byte>);
            if (hasTail)
                tail = Matrix256Group(from, length - Vector256<byte>.Count, red, green, blue, mask, scale, monochrome).AsByte();
            for (var at = 0; at < full; at += Vector256<byte>.Count)
                Matrix256Group(from, at, red, green, blue, mask, scale, monochrome).AsByte().StoreUnsafe(ref to[at]);
            if (hasTail)
                tail.StoreUnsafe(ref to[length - Vector256<byte>.Count]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Matrix256Group(Span<byte> from, int at, Vector128<float> red,
        Vector128<float> green, Vector128<float> blue, Vector256<int> mask, Vector256<float> scale, bool monochrome)
    {
        var rgba = Vector256.LoadUnsafe(ref from[at]).AsInt32();
        var r = Avx.ConvertToVector256Single(rgba & mask) * scale;
        var g = Avx.ConvertToVector256Single((rgba >>> 8) & mask) * scale;
        var b = Avx.ConvertToVector256Single((rgba >>> 16) & mask) * scale;
        var c0 = MatrixChannel(red, r, g, b);
        var c1 = monochrome ? c0 : MatrixChannel(green, r, g, b);
        var c2 = monochrome ? c0 : MatrixChannel(blue, r, g, b);
        return c0 | (c1 << 8) | (c2 << 16) | (rgba & Vector256.Create(unchecked((int)0xff000000)));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> MatrixChannel(Vector128<float> coefficients,
        Vector256<float> r, Vector256<float> g, Vector256<float> b)
    {
        var sum = r * Vector256.Create(coefficients.GetElement(0)) + g * Vector256.Create(coefficients.GetElement(1));
        sum += b * Vector256.Create(coefficients.GetElement(2));
        sum += Vector256.Create(coefficients.GetElement(3));
        var scale = Vector256.Create(255f);
        var scaled = sum * scale + Vector256.Create(0.5f);
        return Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Max(scaled, Vector256<float>.Zero), scale));
    }

    /// <summary>
    /// One pixel's three output channels: <c>((r·c, g·c) + b·c) + offset</c>, each channel's contributions
    /// already multiplied out in <paramref name="records"/>. The addition order matches the scalar row
    /// transform exactly.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Contribution(ReadOnlySpan<byte> row, int p, float[] records,
        Vector128<float> offsets)
    {
        var r = Vector128.LoadUnsafe(ref records[row[p] * 4]);
        var g = Vector128.LoadUnsafe(ref records[(256 + row[p + 1]) * 4]);
        var b = Vector128.LoadUnsafe(ref records[(512 + row[p + 2]) * 4]);
        return ((r + g) + b) + offsets;
    }
}
