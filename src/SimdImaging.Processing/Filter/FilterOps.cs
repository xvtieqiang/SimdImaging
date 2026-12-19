using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing;

/// <summary>
/// Spatial filters. The linear ones (box, Gaussian) blur in premultiplied float with a normalized symmetric
/// kernel, so transparent neighbours cannot bleed colour. The order-statistic and gradient filters work on
/// straight alpha: a median is not a linear combination, and premultiplying first would let alpha distort the
/// ordering.
/// </summary>
public static class FilterOps
{
    /// <summary>Diagnostic hook: override the separable band height (0 = default). Used only by the
    /// comparison harness to attribute cost; changing it must never change the output bytes.</summary>
    internal static int BandRowsOverride;

    /// <summary>Output columns sharing one horizontal row ring. The input strip includes both halos.</summary>
    private const int SeparableColumnPixels = 512;

    private static int SeparableStripWidth(int width, int radius) =>
        (int)Math.Min(width, (long)SeparableColumnPixels + 2L * radius);

    /// <summary>A box blur of the given radius; the kernel is <c>1/(2r+1)</c> over 2r+1 taps.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="radius"/> is negative.</exception>
    public static WorkingBuffer BoxBlur(PixelView source, int radius, IPixelPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        if (radius == 0)
            return Geometry.Transforms.Copy(source, pool);

        return Separable(source, BoxKernel(radius), pool);
    }

    internal static float[] BoxKernel(int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        var kernel = new float[checked(radius * 2 + 1)];
        Array.Fill(kernel, 1f / kernel.Length);
        return kernel;
    }

    /// <summary>
    /// A Gaussian blur: <c>exp(-x² / 2σ²)</c> over <c>±ceil(3σ)</c> taps, normalized. Unlike a three-box
    /// approximation this is the real kernel at any sigma.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sigma"/> is not finite and positive.</exception>
    public static WorkingBuffer GaussianBlur(PixelView source, float sigma, IPixelPool? pool = null) =>
        Separable(source, GaussianKernel(sigma), pool);

    internal static float[] GaussianKernel(float sigma)
    {
        if (!(sigma > 0f) || float.IsInfinity(sigma))
            throw new ArgumentOutOfRangeException(nameof(sigma), sigma, "Sigma must be finite and greater than 0.");

        var radius = Math.Max(1, (int)MathF.Ceiling(3f * sigma));
        var kernel = new float[radius * 2 + 1];
        var sum = 0f;
        for (var i = -radius; i <= radius; i++)
        {
            var weight = MathF.Exp(-(i * i) / (2f * sigma * sigma));
            kernel[i + radius] = weight;
            sum += weight;
        }

        for (var i = 0; i < kernel.Length; i++)
            kernel[i] /= sum;

        return kernel;
    }

    /// <summary>Work budget used to choose the scheduling band height.</summary>
    /// <remarks>
    /// Keep the measured band policy when removing the planar round trip. Live scratch is a row ring and
    /// fixed row buffers, accounted by SeparablePlanWorkerScratchBytes; it does not grow with band height.
    /// </remarks>
    private const int BandWorkBudgetBytes = 16 * 1024 * 1024;
    private const int BandWorkBytesPerPixel = 8 * sizeof(float);

    private static int MaxBandRowsForWork(int width) =>
        Math.Max(32, BandWorkBudgetBytes / Math.Max(1, width * BandWorkBytesPerPixel));

    /// <summary>
    /// Active per-worker workspace for the plan adapter: the separable worker's
    /// FloatScratch arrays, stack tiles and kernel. The generic rows×width estimate is insufficient for tiny
    /// windows because the fixed row/vertical buffers do not shrink with the window height.
    /// </summary>
    internal static long SeparablePlanWorkerScratchBytes(int width, int rows, int radius,
        WorkingFormat format, bool sharpen = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        if (radius == 0)
            return 0;

        var stripWidth = SeparableStripWidth(width, radius);
        var total = checked(SeparableRingBytes(Math.Min(SeparableColumnPixels, width), rows, radius) + SeparableTemporaryBytes(stripWidth, radius));

        if (sharpen)
        {
            var combineBytes = format == WorkingFormat.Rgba8 && (long)width * rows >= TwoInputLutFloor
                ? 256L * 256
                : (long)width * 3 * 4 * sizeof(float);
            total = checked(total + combineBytes);
        }

        return total;
    }

    private static int RingHeight(int height, int radius) => Math.Min(height, checked(2 * radius + 1));

    // Vertical taps visit the same column in every row. Skew strides near a multiple of 2 KiB
    // by one cache line so those loads do not compete for the same few cache sets. Keep the
    // function monotone so the widest owner is also a safe bound for clipped strips and tiles.
    private static int RingStride(int width)
    {
        var pixels = width >= 128 ? Math.Max(width, (width & ~127) + 4) : width;
        return checked(pixels * 4);
    }

    internal static long SeparableRingBytes(int width, int height, int radius) =>
        checked((long)RingStride(width) * sizeof(float) * RingHeight(height, radius));

    // The unpacked input row is dead by the time the vertical pass writes its output.
    internal static long SeparableTemporaryBytes(int width, int radius) =>
        checked((long)width * 4 * sizeof(float));

    internal static long SeparablePlanWorkspaceBytes(int width, int rows, int radius, WorkingFormat format,
        bool sharpen = false) =>
        checked((long)width * rows * format.BytesPerPixel()
            + SeparablePlanWorkerScratchBytes(width, rows, radius, format, sharpen));

    /// <summary>Active per-worker scratch of the unsharp-mask adapter. The blur ring and the
    /// combine rows never overlap, so the peak is their maximum rather than their sum.</summary>
    internal static long SharpenPlanWorkerScratchBytes(int width, int height, int rows, int radius,
        WorkingFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        if (radius == 0) return 0;
        var stripWidth = SeparableStripWidth(width, radius);
        var blur = checked(SeparableRingBytes(Math.Min(SeparableColumnPixels, width), rows, radius)
            + SeparableTemporaryBytes(stripWidth, radius));
        var combine = format == WorkingFormat.Rgba8 && (long)width * height >= TwoInputLut.PixelFloor
            ? 0L
            : (long)width * 3 * 4 * sizeof(float);
        return Math.Max(blur, combine);
    }

    /// <summary>The combine table is built once per step and shared by every worker.</summary>
    internal static long SharpenPlanSharedScratchBytes(WorkingFormat format) =>
        format == WorkingFormat.Rgba8 ? TwoInputLut.TableBytes : 0L;

    /// <summary>Glow's frame-lifetime allocations, excluding its worker-private rows and final returned image.</summary>
    internal static long GlowPlanWholeImageScratchBytes(int width, int height, WorkingFormat format)
    {
        var frameBytes = checked((long)width * height * format.BytesPerPixel());
        var tableBytes = format == WorkingFormat.Rgba8 && (long)width * height >= TwoInputLutFloor
            ? 256L * 256
            : 0L;
        return checked((2L * frameBytes) + tableBytes); // threshold highlights + blurred highlights + optional LUT
    }

    /// <summary>Glow's worker-private allocations: separable blur planes plus the highlight and combine rows.</summary>
    internal static long GlowPlanWorkerScratchBytes(int width, int height, WorkingFormat format, float sigma)
    {
        var radius = Math.Max(1, (int)MathF.Ceiling(3f * sigma));
        var blurScratch = SeparablePlanWorkerScratchBytes(width, height, radius, format);
        var highlightRow = (long)width * 4 * sizeof(float);
        var combineRows = format == WorkingFormat.Rgba8 && (long)width * height >= TwoInputLutFloor
            ? 0L
            : 2L * width * 4 * sizeof(float);
        return checked(blurScratch + highlightRow + combineRows);
    }

    internal static long GlowPlanWorkspaceBytes(int width, int height, WorkingFormat format, float sigma) =>
        checked(GlowPlanWholeImageScratchBytes(width, height, format)
            + GlowPlanWorkerScratchBytes(width, height, format, sigma));

    /// <summary>
    /// A worker advances a tap-sized ring over its contiguous rows, one column strip at a time.
    /// Only the owner's outer boundary needs vertical overlap. Horizontal support is read but never emitted.
    /// </summary>
    private static WorkingBuffer Separable(PixelView source, float[] kernel, IPixelPool? pool)
    {
        var destination = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        try
        {
            SeparableInto(source, kernel, destination.View, 0, source.Height, 0);
            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }

    /// <summary>One stage's horizontally filtered rows, owned by its execution lease.</summary>
    internal sealed class SeparableRowState : IDisposable
    {
        internal readonly int RingRows;
        internal readonly float[] Ring;
        internal int FilledThrough = -1;
        internal SeparableRowState(int width, int height, int radius)
        {
            RingRows = RingHeight(height, radius);
            Ring = FloatScratch.Rent(checked(RingStride(width) * RingRows));
        }
        public void Dispose() => FloatScratch.Return(Ring);
    }

    /// <summary>The same row ring for owned results and plan windows; no temporary pixel result is rented.</summary>
    internal static void SeparableInto(PixelView source, float[] kernel, PixelView destination,
        int destinationY, int rows, int sourceRowOffset, SeparableRowState? state = null, int sourceTop = 0, int retainedRows = 0,
        int sourceX = 0, int sourceY = 0, int sourceWidth = 0, int sourceHeight = 0,
        int firstOutput = 0, int outputColumns = 0, int destinationX = 0)
    {
        if (rows == 0) return;
        if (kernel.Length == 1)
        {
            for (var y = 0; y < rows; y++)
                source.Row(sourceRowOffset + y).CopyTo(destination.Row(destinationY + y));
            return;
        }
        var radius = kernel.Length / 2;
        var width = sourceWidth == 0 ? source.Width : sourceWidth;
        var height = sourceHeight == 0 ? source.Height : sourceHeight;
        if (state is not null)
        {
            var row = FloatScratch.Rent(checked(width * 4));
            try
            {
                RunBand(source, destination, kernel, radius, 0, width, firstOutput, outputColumns,
                    sourceRowOffset, sourceRowOffset + rows, state.RingRows, state.Ring, row,
                    sourceX, sourceY, sourceTop, retainedRows, height, destinationY, sourceRowOffset,
                    destinationX, state);
            }
            finally { FloatScratch.Return(row); }
            return;
        }
        SeparableBandsInto(source, kernel, destination, destinationY, rows, sourceRowOffset, sourceTop,
            retainedRows, sourceX, sourceY, width, height, firstOutput, outputColumns, destinationX);
    }

    private static void SeparableBandsInto(PixelView source, float[] kernel, PixelView destination,
        int destinationY, int rows, int sourceRowOffset, int sourceTop, int retainedRows,
        int sourceX, int sourceY, int width, int height, int firstOutput, int outputColumns, int destinationX)
    {
        var radius = kernel.Length / 2;
        if (outputColumns <= 0) outputColumns = width - firstOutput;

        // Band height decides the worker count: 128 rows gave only 4 bands on a 480-row image, so a 16-core
        // machine ran box-blur on 3.8 cores while the oracle used 8.9 (cores 640x480). Scale the band with the
        // image instead of pinning it, floor 32 rows (a band must still amortise the 2xradius halo), ceiling 128.
        // Bands write disjoint output rows and read shared source rows, so this cannot change a byte.
        //
        // Inside a nested scope the split is already made by the caller: `RowParallel.Degree` resolves to 1 there,
        // which turned the expression below into a hard 32-row floor and cut every outer band into two more. That is
        // a second, independent band decision — the caller chose a band height knowing this operator's cost, and
        // splitting it again pays this operator's setup twice for parallelism the caller already provided. One band
        // for the whole window: the rows are still disjoint, so no byte moves.
        var bandRows = BandRowsOverride > 0
            ? BandRowsOverride
            : RowParallel.IsNested
                ? height
                : Math.Clamp(rows / Math.Max(1, RowParallel.Degree * 2), 32,
                    Math.Min(Math.Max(128, radius * 8), MaxBandRowsForWork(width)));
        var bandCount = (rows + bandRows - 1) / bandRows;

        if (RowParallel.IsInlineBands(bandCount))
        {
            // ForBands records one worker on its inline path, nested or not.
            RowParallel.LastWorkerCount = 1;
            SeparableWorker(source, destination, kernel, radius, width, height, rows, bandRows,
                destinationY, sourceRowOffset, sourceTop, retainedRows, sourceX, sourceY, firstOutput,
                outputColumns, destinationX, 0, bandCount);
            return;
        }

        // Each worker reuses one column-sized ring for all its bands and strips. The input strip extends
        // by the horizontal support; only its central output columns are committed. Clamping therefore
        // still occurs at the image edge, and every pixel accumulates the original taps in the same order.
        SeparableParallel(source, destination, kernel, radius, width, height, rows, bandRows,
            destinationY, sourceRowOffset, sourceTop, retainedRows, sourceX, sourceY, firstOutput,
            outputColumns, destinationX, bandCount);
    }

    private static void SeparableParallel(PixelView source, PixelView destination, float[] kernel, int radius,
        int width, int height, int rows, int bandRows, int destinationY, int sourceRowOffset, int sourceTop,
        int retainedRows, int sourceX, int sourceY, int firstOutput, int outputColumns, int destinationX,
        int bandCount)
    {
        RowParallel.ForBands(bandCount, (start, end) =>
            SeparableWorker(source, destination, kernel, radius, width, height, rows, bandRows,
                destinationY, sourceRowOffset, sourceTop, retainedRows, sourceX, sourceY, firstOutput,
                outputColumns, destinationX, start, end));
    }

    private static void SeparableWorker(PixelView source, PixelView destination, float[] kernel, int radius,
        int width, int height, int rows, int bandRows, int destinationY, int sourceRowOffset, int sourceTop,
        int retainedRows, int sourceX, int sourceY, int firstOutput, int outputColumns, int destinationX,
        int start, int end)
    {
        var ringRows = RingHeight(height, radius);
        var stripStride = SeparableStripWidth(width, radius) * 4;
        var scratch = FloatScratch.Rent(checked(ringRows * RingStride(Math.Min(SeparableColumnPixels, width))));
        try
        {
            var row = FloatScratch.Rent(stripStride);
            try
            {
                for (var x = 0; x < outputColumns; x += SeparableColumnPixels)
                {
                    var strip = Math.Min(SeparableColumnPixels, outputColumns - x);
                    var sourceOutputX = firstOutput + x;
                    var left = Math.Max(0, sourceOutputX - radius);
                    var right = (int)Math.Min(width, (long)sourceOutputX + strip + radius);
                    RunBand(source, destination, kernel, radius, left, right - left, sourceOutputX, strip,
                        sourceRowOffset + start * bandRows,
                        sourceRowOffset + (int)Math.Min(rows, (long)end * bandRows),
                        ringRows, scratch, row, sourceX, sourceY, sourceTop, retainedRows, height,
                        destinationY, sourceRowOffset, destinationX + x, null);
                }
            }
            finally { FloatScratch.Return(row); }
        }
        finally { FloatScratch.Return(scratch); }
    }

    private static void RunBand(PixelView source, PixelView destination, float[] kernel, int radius,
        int inputX, int inputWidth, int outputX, int outputWidth, int bandTop, int bandBottom,
        int ringRows, float[] scratch, float[] row, int sourceX, int sourceY, int sourceTop,
        int retainedRows, int height, int destinationY, int sourceRowOffset, int destinationX,
        SeparableRowState? state)
    {
        var width = inputWidth;
        var stride = RingStride(outputWidth);
        var samples = outputWidth * 4;
        var pixelBytes = source.Format.BytesPerPixel();
        var inputByteOffset = (sourceX + inputX) * pixelBytes;
        var outputByteOffset = destinationX * pixelBytes;
        var top = Math.Max(0, bandTop - radius);

        var coordinateOffset = state is null ? 0 : sourceTop;
        var filledThrough = Math.Max(top + coordinateOffset - 1, state?.FilledThrough ?? -1);

        // Once the last new horizontal row has been consumed the same scratch row
        // can hold the vertical result. Only the current tap rows survive a block boundary.
        Span<int> offsets = stackalloc int[kernel.Length];
        for (var y = bandTop; y < bandBottom; y++)
        {
            var through = Math.Min(y + radius, height - 1) + coordinateOffset;
            for (var current = filledThrough + 1; current <= through; current++)
            {
                FillRow(source, row, scratch, kernel, radius, inputX, outputX, width, outputWidth,
                    pixelBytes, inputByteOffset, sourceY, retainedRows, coordinateOffset, ringRows, stride,
                    height, Math.Clamp(current - coordinateOffset, 0, height - 1));
            }
            filledThrough = Math.Max(filledThrough, through);
            for (var k = 0; k < kernel.Length; k++)
                offsets[k] = (Math.Clamp(y + k - radius, 0, height - 1) + coordinateOffset) % ringRows * stride;
            VerticalRing(scratch, offsets, kernel, row.AsSpan(0, samples));
            Pixels.WriteRowUnpremultiplied(row.AsSpan(0, samples),
                outputWidth, source.Format, destination.Row(destinationY + y - sourceRowOffset)
                    .Slice(outputByteOffset, outputWidth * pixelBytes));
        }
        if (state is not null) state.FilledThrough = filledThrough;
    }
    private static void FillRow(PixelView source, float[] row, float[] scratch, float[] kernel, int radius,
        int inputX, int outputX, int inputWidth, int outputWidth, int pixelBytes, int inputByteOffset,
        int sourceY, int retainedRows, int coordinateOffset, int ringRows, int stride, int height, int absoluteRow)
    {
        Pixels.ReadRowPremultiplied(source.Row(sourceY + absoluteRow - retainedRows).Slice(inputByteOffset, inputWidth * pixelBytes),
            inputWidth, source.Format, row);
        // The row stencil accepts the packed channel stride directly. This removes the
        // planar round trip and its eight width-sized scratch planes.
        RowConvolve.Horizontal(row, 0, inputWidth, scratch, (absoluteRow + coordinateOffset) % ringRows * stride,
            kernel, radius, channels: 4, firstPixel: outputX - inputX, pixelCount: outputWidth);
    }

    private static void VerticalRing(float[] ring, ReadOnlySpan<int> offsets, float[] kernel, Span<float> output)
    {
        var x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            ref var first = ref MemoryMarshal.GetArrayDataReference(ring);
            for (; x <= output.Length - 64; x += 64)
            {
                var a0 = Vector256<float>.Zero;
                var a1 = a0; var a2 = a0; var a3 = a0;
                var a4 = a0; var a5 = a0; var a6 = a0; var a7 = a0;
                for (var k = 0; k < kernel.Length; k++)
                {
                    var weight = Vector256.Create(kernel[k]);
                    ref var row = ref Unsafe.Add(ref first, offsets[k] + x);
                    a0 += Vector256.LoadUnsafe(ref row) * weight;
                    a1 += Vector256.LoadUnsafe(ref row, 8) * weight;
                    a2 += Vector256.LoadUnsafe(ref row, 16) * weight;
                    a3 += Vector256.LoadUnsafe(ref row, 24) * weight;
                    a4 += Vector256.LoadUnsafe(ref row, 32) * weight;
                    a5 += Vector256.LoadUnsafe(ref row, 40) * weight;
                    a6 += Vector256.LoadUnsafe(ref row, 48) * weight;
                    a7 += Vector256.LoadUnsafe(ref row, 56) * weight;
                }
                a0.StoreUnsafe(ref output[x]);
                a1.StoreUnsafe(ref output[x + 8]);
                a2.StoreUnsafe(ref output[x + 16]);
                a3.StoreUnsafe(ref output[x + 24]);
                a4.StoreUnsafe(ref output[x + 32]);
                a5.StoreUnsafe(ref output[x + 40]);
                a6.StoreUnsafe(ref output[x + 48]);
                a7.StoreUnsafe(ref output[x + 56]);
            }
            for (; x <= output.Length - 32; x += 32)
            {
                var a = Vector256<float>.Zero;
                var b = Vector256<float>.Zero;
                var c = Vector256<float>.Zero;
                var d = Vector256<float>.Zero;
                for (var k = 0; k < kernel.Length; k++)
                {
                    var weight = Vector256.Create(kernel[k]);
                    ref var row = ref Unsafe.Add(ref first, offsets[k] + x);
                    a += Vector256.LoadUnsafe(ref row) * weight;
                    b += Vector256.LoadUnsafe(ref row, 8) * weight;
                    c += Vector256.LoadUnsafe(ref row, 16) * weight;
                    d += Vector256.LoadUnsafe(ref row, 24) * weight;
                }
                a.StoreUnsafe(ref output[x]);
                b.StoreUnsafe(ref output[x + 8]);
                c.StoreUnsafe(ref output[x + 16]);
                d.StoreUnsafe(ref output[x + 24]);
            }
            for (; x <= output.Length - 8; x += 8)
            {
                var sum = Vector256<float>.Zero;
                for (var k = 0; k < kernel.Length; k++)
                    sum += Vector256.LoadUnsafe(ref Unsafe.Add(ref first, offsets[k] + x)) * Vector256.Create(kernel[k]);
                sum.StoreUnsafe(ref output[x]);
            }
        }
        for (; x < output.Length; x++)
        {
            var sum = 0f;
            for (var k = 0; k < kernel.Length; k++) sum += ring[offsets[k] + x] * kernel[k];
            output[x] = sum;
        }
    }

    /// <summary>
    /// A 3×3 median per channel (alpha included). Edges replicate. The median is an order statistic, so this
    /// works on straight alpha: premultiplying would change the ordering the median is defined on.
    /// </summary>
    public static WorkingBuffer Median3x3(PixelView source, IPixelPool? pool = null)
    {
        var destination = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        Median3x3Into(source, destination.View, 0, source.Height, 0);
        return destination;
    }

    internal static void ApplyInto(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, PointChainTable table, int firstOutput, int outputColumns, int destinationX)
    {
        var bytes = table.Bytes;
        if (RowParallel.IsInline(outputColumns, rows))
        {
            RowParallel.NoteInline();
            ApplyIntoRows(source, destination, destinationY, sourceRowOffset, bytes, 0, rows, firstOutput,
                outputColumns, destinationX);
            return;
        }
        RowParallel.For(outputColumns, rows, (start, end) =>
            ApplyIntoRows(source, destination, destinationY, sourceRowOffset, bytes, start, end, firstOutput,
                outputColumns, destinationX));
    }

    private static void ApplyIntoRows(PixelView source, PixelView destination, int destinationY, int sourceRowOffset,
        byte[] bytes, int start, int end, int firstOutput, int outputColumns, int destinationX)
    {
        var length = outputColumns * 4;
        for (var y = start; y < end; y++)
        {
            var from = source.Row(sourceRowOffset + y).Slice(firstOutput * 4, length);
            var to = destination.Row(destinationY + y).Slice(destinationX * 4, length);
            for (var i = 0; i < length; i += 4)
            {
                to[i] = bytes[from[i]];
                to[i + 1] = bytes[256 + from[i + 1]];
                to[i + 2] = bytes[512 + from[i + 2]];
                to[i + 3] = bytes[768 + from[i + 3]];
            }
        }
    }

    /// <summary>3×3 median into a destination the caller owns.</summary>
    internal static void Median3x3Into(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, int firstOutput = 0, int outputColumns = 0, int destinationX = 0)
    {
        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        if (outputColumns <= 0) outputColumns = width - firstOutput;
        var endX = firstOutput + outputColumns;
        var destinationShift = destinationX - firstOutput;

        // Rgba8 gets a byte-domain kernel: four pixels (16 samples) per compare-exchange instead of one
        // channel. Legal only because the float round trip is the identity on bytes — proved exhaustively by
        // Median3x3Tests.ByteToFloatRoundTrip_IsIdentity_ForEveryByte, not assumed.
        var byteDomain = source.Format == WorkingFormat.Rgba8 && Vector128.IsHardwareAccelerated;

        if (RowParallel.IsInline(width, rows))
        {
            RowParallel.NoteInline();
            Median3x3Rows(source, destination, width, height, stride, sourceRowOffset, destinationY,
                firstOutput, endX, outputColumns, destinationX, destinationShift, byteDomain, 0, rows);
            return;
        }
        Median3x3Parallel(source, destination, width, height, stride, sourceRowOffset, destinationY,
            firstOutput, endX, outputColumns, destinationX, destinationShift, byteDomain, rows);
    }

    private static void Median3x3Parallel(PixelView source, PixelView destination, int width, int height,
        int stride, int sourceRowOffset, int destinationY, int firstOutput, int endX, int outputColumns,
        int destinationX, int destinationShift, bool byteDomain, int rows)
    {
        RowParallel.For(width, rows, (startRow, endRow) => Median3x3Rows(source, destination, width, height,
            stride, sourceRowOffset, destinationY, firstOutput, endX, outputColumns, destinationX,
            destinationShift, byteDomain, startRow, endRow));
    }

    private static void Median3x3Rows(PixelView source, PixelView destination, int width, int height,
        int stride, int sourceRowOffset, int destinationY, int firstOutput, int endX, int outputColumns,
        int destinationX, int destinationShift, bool byteDomain, int startRow, int endRow)
    {
        var start = startRow + sourceRowOffset;
        var end = endRow + sourceRowOffset;

        if (byteDomain)
        {
            for (var y = start; y < end; y++)
                MedianRowBytes(source, destination, width, height, y, destinationY + y - sourceRowOffset,
                    firstOutput, endX, destinationShift);

            return;
        }

        var scratch = FloatScratch.Rent(4 * stride);
        try
        {
            var outputOffset = 3 * stride;
            for (var y = start; y < end; y++)
            {
                for (var dy = -1; dy <= 1; dy++)
                    Pixels.ReadRowRaw(source.Row(Math.Clamp(y + dy, 0, height - 1)), width, source.Format,
                        scratch.AsSpan((dy + 1) * stride, stride));

                for (var x = firstOutput; x < endX; x++)
                {
                    var left = Math.Clamp(x - 1, 0, width - 1) * 4;
                    var centre = x * 4;
                    var right = Math.Clamp(x + 1, 0, width - 1) * 4;

                    for (var c = 0; c < 4; c++)
                    {
                        var a0 = scratch[left + c];
                        var a1 = scratch[centre + c];
                        var a2 = scratch[right + c];
                        var a3 = scratch[stride + left + c];
                        var a4 = scratch[stride + centre + c];
                        var a5 = scratch[stride + right + c];
                        var a6 = scratch[2 * stride + left + c];
                        var a7 = scratch[2 * stride + centre + c];
                        var a8 = scratch[2 * stride + right + c];

                        Median9(ref a0, ref a1, ref a2, ref a3, ref a4, ref a5, ref a6, ref a7, ref a8);
                        scratch[outputOffset + centre + c] = a4;
                    }
                }

                Pixels.WriteRowRaw(scratch.AsSpan(outputOffset + firstOutput * 4, outputColumns * 4), outputColumns,
                    source.Format, destination.Row(destinationY + y - sourceRowOffset)
                        .Slice(destinationX * source.Format.BytesPerPixel(), outputColumns * source.Format.BytesPerPixel()));
            }
        }
        finally
        {
            FloatScratch.Return(scratch);
        }
    }

    /// <summary>
    /// One destination row of the byte-domain 3×3 median. Blocks of four pixels read three 16-byte windows per
    /// source row; the first pixel and the last few fall back to a plain nine-element sort, because a window
    /// load at <c>x-1</c> would run off the row and clamping has to be per pixel there.
    /// </summary>
    private static void MedianRowBytes(PixelView source, PixelView destination, int width, int height, int y,
        int destinationRow, int firstOutput, int endX, int destinationShift)
    {
        var up = source.Row(Math.Clamp(y - 1, 0, height - 1));
        var mid = source.Row(y);
        var down = source.Row(Math.Clamp(y + 1, 0, height - 1));
        var to = destination.Row(destinationRow);
        var shift = destinationShift * 4;

        var x = firstOutput;
        var vectorStart = Math.Max(firstOutput, 1);
        for (; x < vectorStart && x < endX; x++)
            MedianEdgePixelBytes(up, mid, down, to, x, width, shift);

        // A block covers pixels x..x+3 and reads bytes 4x-4 .. 4x+19, so x+5 must stay inside the row.
        for (; x + 4 <= endX && x + 5 <= width; x += 4)
        {
            var centre = x * 4;
            var median = Median9Bytes(
                Vector128.LoadUnsafe(ref Unsafe.AsRef(in up[centre - 4])),
                Vector128.LoadUnsafe(ref Unsafe.AsRef(in up[centre])),
                Vector128.LoadUnsafe(ref Unsafe.AsRef(in up[centre + 4])),
                Vector128.LoadUnsafe(ref Unsafe.AsRef(in mid[centre - 4])),
                Vector128.LoadUnsafe(ref Unsafe.AsRef(in mid[centre])),
                Vector128.LoadUnsafe(ref Unsafe.AsRef(in mid[centre + 4])),
                Vector128.LoadUnsafe(ref Unsafe.AsRef(in down[centre - 4])),
                Vector128.LoadUnsafe(ref Unsafe.AsRef(in down[centre])),
                Vector128.LoadUnsafe(ref Unsafe.AsRef(in down[centre + 4])));

            median.StoreUnsafe(ref to[centre + shift]);
        }

        for (; x < endX; x++)
            MedianEdgePixelBytes(up, mid, down, to, x, width, shift);
    }

    /// <summary>One pixel, nine-element sort. Used for the edges and the row tail.</summary>
    private static void MedianEdgePixelBytes(ReadOnlySpan<byte> up, ReadOnlySpan<byte> mid, ReadOnlySpan<byte> down,
        Span<byte> to, int x, int width, int shift = 0)
    {
        var left = Math.Clamp(x - 1, 0, width - 1) * 4;
        var centre = x * 4;
        var right = Math.Clamp(x + 1, 0, width - 1) * 4;

        Span<byte> window = stackalloc byte[9];   // hoisted: CA2014, a stackalloc inside a loop grows nothing
        for (var c = 0; c < 4; c++)
        {
            window[0] = up[left + c];
            window[1] = up[centre + c];
            window[2] = up[right + c];
            window[3] = mid[left + c];
            window[4] = mid[centre + c];
            window[5] = mid[right + c];
            window[6] = down[left + c];
            window[7] = down[centre + c];
            window[8] = down[right + c];

            window.Sort();
            to[centre + shift + c] = window[4];
        }
    }

    private static void CeBytes(ref Vector128<byte> low, ref Vector128<byte> high)
    {
        var a = low;
        var b = high;
        low = Vector128.Min(a, b);
        high = Vector128.Max(a, b);
    }

    /// <summary>The same 19-compare-exchange network as <see cref="Median9"/>, on sixteen byte lanes at once.</summary>
    private static Vector128<byte> Median9Bytes(Vector128<byte> a0, Vector128<byte> a1, Vector128<byte> a2,
        Vector128<byte> a3, Vector128<byte> a4, Vector128<byte> a5, Vector128<byte> a6, Vector128<byte> a7,
        Vector128<byte> a8)
    {
        CeBytes(ref a1, ref a2);
        CeBytes(ref a4, ref a5);
        CeBytes(ref a7, ref a8);

        CeBytes(ref a0, ref a1);
        CeBytes(ref a3, ref a4);
        CeBytes(ref a6, ref a7);

        CeBytes(ref a1, ref a2);
        CeBytes(ref a4, ref a5);
        CeBytes(ref a7, ref a8);

        CeBytes(ref a0, ref a3);
        CeBytes(ref a5, ref a8);
        CeBytes(ref a4, ref a7);

        CeBytes(ref a3, ref a6);
        CeBytes(ref a1, ref a4);
        CeBytes(ref a2, ref a5);

        CeBytes(ref a4, ref a7);
        CeBytes(ref a4, ref a2);
        CeBytes(ref a6, ref a4);

        CeBytes(ref a4, ref a2);
        return a4;
    }

    /// <summary>
    /// Compare-exchange: smaller into <paramref name="low"/>, larger into <paramref name="high"/>.
    /// <para>Unconditional on purpose. An <c>if (low &gt; high) swap</c> version is still faster on already-sorted
    /// data because the branch predicts perfectly — measured 21 ms on a flat colour chart against 45 ms on a
    /// real photograph for the same size. <c>Min</c>/<c>Max</c> compile to <c>minss</c>/<c>maxss</c>, so the cost
    /// no longer depends on the image.</para>
    /// </summary>
    private static void Ce(ref float low, ref float high)
    {
        var a = low;
        var b = high;
        low = MathF.Min(a, b);
        high = MathF.Max(a, b);
    }

    /// <summary>
    /// Paeth's median-of-nine selection network: 19 compare-exchanges, after which <c>a4</c> holds the median.
    /// Verified against a full sort by <c>Median3x3Tests</c> — a wrong network would silently return the wrong
    /// pixel, so it is not taken on faith.
    /// </summary>
    private static void Median9(ref float a0, ref float a1, ref float a2, ref float a3, ref float a4,
        ref float a5, ref float a6, ref float a7, ref float a8)
    {
        Ce(ref a1, ref a2);
        Ce(ref a4, ref a5);
        Ce(ref a7, ref a8);

        Ce(ref a0, ref a1);
        Ce(ref a3, ref a4);
        Ce(ref a6, ref a7);

        Ce(ref a1, ref a2);
        Ce(ref a4, ref a5);
        Ce(ref a7, ref a8);

        Ce(ref a0, ref a3);
        Ce(ref a5, ref a8);
        Ce(ref a4, ref a7);

        Ce(ref a3, ref a6);
        Ce(ref a1, ref a4);
        Ce(ref a2, ref a5);

        Ce(ref a4, ref a7);
        Ce(ref a4, ref a2);
        Ce(ref a6, ref a4);

        Ce(ref a4, ref a2);
    }

    /// <summary>
    /// Sobel gradient magnitude of the luma, written to RGB with the source alpha. Magnitude is
    /// <c>min(1, √(gx² + gy²) / 4)</c>: the Sobel kernel sums to 4 per axis, so dividing by 4 keeps a full
    /// black/white edge inside [0,1] instead of clipping every strong edge to white.
    /// </summary>
    public static WorkingBuffer Sobel(PixelView source, bool bt709 = false, IPixelPool? pool = null) =>
        Gradient(source, 1f, 2f, 1f, 0.25f, bt709, pool);

    /// <summary>Prewitt gradient magnitude: equal weights instead of Sobel's centre-weighted row.</summary>
    /// <param name="source">The pixels.</param>
    /// <param name="bt709">Use BT.709 luma instead of BT.601.</param>
    /// <param name="pool">Where the destination is rented.</param>
    public static WorkingBuffer Prewitt(PixelView source, bool bt709 = false, IPixelPool? pool = null) =>
        Gradient(source, 1f, 1f, 1f, 1f / 3f, bt709, pool);

    /// <summary>
    /// Scharr gradient magnitude: 3/10/3 weights, which approximate rotational symmetry better than Sobel's 1/2/1.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="bt709">Use BT.709 luma instead of BT.601.</param>
    /// <param name="pool">Where the destination is rented.</param>
    public static WorkingBuffer Scharr(PixelView source, bool bt709 = false, IPixelPool? pool = null) =>
        Gradient(source, 3f, 10f, 3f, 1f / 16f, bt709, pool);

    /// <summary>
    /// The three gradient operators, which differ only in their weights: <paramref name="top"/>,
    /// <paramref name="middle"/> and <paramref name="bottom"/> are the vertical weights of one side, applied mirrored.
    /// </summary>
    private static WorkingBuffer Gradient(PixelView source, float top, float middle, float bottom, float scale,
        bool bt709, IPixelPool? pool)
    {
        var destination = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        GradientInto(source, destination.View, 0, source.Height, 0, top, middle, bottom, scale, bt709);
        return destination;
    }

    /// <summary>
    /// Sobel into a destination the caller owns. <paramref name="source"/> is the window and may carry halo rows
    /// above and below the rows being produced; <paramref name="sourceRowOffset"/> is where those rows start.
    /// </summary>
    /// <remarks>
    /// The banded executor has a destination already — a band of the output image — and the renting form made every
    /// band materialise a whole window-sized intermediate only to copy its middle rows out. At 7680×4320 with three
    /// 3×3 steps that was about four hundred megabytes of window buffers per image, which is what `chainpeak` reads
    /// as "one image costs five".
    /// </remarks>
    internal static void SobelInto(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, bool bt709 = false, int firstOutput = 0, int outputColumns = 0,
        int destinationX = 0) =>
        GradientInto(source, destination, destinationY, rows, sourceRowOffset, 1f, 2f, 1f, 0.25f, bt709,
            firstOutput, outputColumns, destinationX);

    private static void GradientInto(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, float top, float middle, float bottom, float scale, bool bt709,
        int firstOutput = 0, int outputColumns = 0, int destinationX = 0)
    {
        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        if (outputColumns <= 0) outputColumns = width - firstOutput;
        var endX = firstOutput + outputColumns;
        var (lr, lg, lb) = bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);
        var w0 = top;
        var w1 = middle;
        var w2 = bottom;

        // Three things were wrong here, none of them arithmetic:
        //   * the luma of every row was recomputed three times (once per dy), never cached;
        //   * `outputRow` was allocated inside the row loop — 1080 allocations of 7.7 KB per call, ~8 MB of
        //     garbage for one 1080p image;
        //   * the three luma spans were rebuilt inside the per-pixel loop.
        // A per-band ring of three luma rows fixes the first (the value is computed by the same expression on
        // the same input, so it is the same float), and hoisting fixes the other two.
        //
        // Rows produced are [sourceRowOffset, sourceRowOffset + rows). The window already holds the halo above the
        // first one, so the ring is primed from there and no clamping happens inside the image.
        if (RowParallel.IsInline(width, rows))
        {
            RowParallel.NoteInline();
            GradientRows(source, destination, width, height, stride, sourceRowOffset, destinationY,
                firstOutput, endX, outputColumns, destinationX, lr, lg, lb, w0, w1, w2, scale, 0, rows);
            return;
        }
        GradientParallel(source, destination, width, height, stride, sourceRowOffset, destinationY,
            firstOutput, endX, outputColumns, destinationX, lr, lg, lb, w0, w1, w2, scale, rows);
    }

    private static void GradientParallel(PixelView source, PixelView destination, int width, int height,
        int stride, int sourceRowOffset, int destinationY, int firstOutput, int endX, int outputColumns,
        int destinationX, float lr, float lg, float lb, float w0, float w1, float w2, float scale, int rows)
    {
        RowParallel.For(width, rows, (startRow, endRow) => GradientRows(source, destination, width, height,
            stride, sourceRowOffset, destinationY, firstOutput, endX, outputColumns, destinationX, lr, lg, lb,
            w0, w1, w2, scale, startRow, endRow));
    }

    private static void GradientRows(PixelView source, PixelView destination, int width, int height, int stride,
        int sourceRowOffset, int destinationY, int firstOutput, int endX, int outputColumns, int destinationX,
        float lr, float lg, float lb, float w0, float w1, float w2, float scale, int startRow, int endRow)
    {
        var start = startRow + sourceRowOffset;
        var end = endRow + sourceRowOffset;
        var scratch = FloatScratch.Rent(2 * stride + 3 * width);
        try
        {
            var outputBase = stride;
            var lumaBase = 2 * stride;
            var computed = start - 2;

            void EnsureLuma(int y)
            {
                for (var current = computed + 1; current <= y; current++)
                {
                    var clamped = Math.Clamp(current, 0, height - 1);
                    Pixels.ReadRowRaw(source.Row(clamped), width, source.Format, scratch.AsSpan(0, stride));
                    var targetBase = lumaBase + ((current % 3 + 3) % 3 * width);
                    for (var x = 0; x < width; x++)
                    {
                        var o = x * 4;
                        scratch[targetBase + x] = scratch[o] * lr + scratch[o + 1] * lg + scratch[o + 2] * lb;
                    }
                }

                computed = Math.Max(computed, y);
            }

            for (var y = start; y < end; y++)
            {
                EnsureLuma(y + 1);

                var topBase = lumaBase + ((y - 1) % 3 + 3) % 3 * width;
                var middleBase = lumaBase + (y % 3) * width;
                var bottomBase = lumaBase + ((y + 1) % 3) * width;

                Pixels.ReadRowRaw(source.Row(y), width, source.Format, scratch.AsSpan(0, stride));

                for (var x = firstOutput; x < endX; x++)
                {
                    var left = Math.Clamp(x - 1, 0, width - 1);
                    var right = Math.Clamp(x + 1, 0, width - 1);

                    var gx = ((w0 * scratch[topBase + right]) + (w1 * scratch[middleBase + right]) + (w2 * scratch[bottomBase + right]))
                             - ((w0 * scratch[topBase + left]) + (w1 * scratch[middleBase + left]) + (w2 * scratch[bottomBase + left]));
                    var gy = ((w0 * scratch[bottomBase + left]) + (w1 * scratch[bottomBase + x]) + (w2 * scratch[bottomBase + right]))
                             - ((w0 * scratch[topBase + left]) + (w1 * scratch[topBase + x]) + (w2 * scratch[topBase + right]));

                    var magnitude = MathF.Sqrt((gx * gx) + (gy * gy)) * scale;
                    if (magnitude > 1f)
                        magnitude = 1f;

                    var o = outputBase + x * 4;
                    scratch[o] = magnitude;
                    scratch[o + 1] = magnitude;
                    scratch[o + 2] = magnitude;
                    scratch[o + 3] = scratch[x * 4 + 3];
                }

                Pixels.WriteRowRaw(scratch.AsSpan(outputBase + firstOutput * 4, outputColumns * 4), outputColumns,
                    source.Format, destination.Row(destinationY + y - sourceRowOffset)
                        .Slice(destinationX * source.Format.BytesPerPixel(), outputColumns * source.Format.BytesPerPixel()));
            }
        }
        finally
        {
            FloatScratch.Return(scratch);
        }
    }

    /// <summary>3×3 erosion (per-channel minimum). Shrinks bright regions and opaque coverage.</summary>
    public static WorkingBuffer Erode3x3(PixelView source, IPixelPool? pool = null) =>
        Morph3x3(source, minimum: true, pool);

    /// <summary>Erosion into a destination the caller owns.</summary>
    internal static void Erode3x3Into(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, int firstOutput = 0, int outputColumns = 0, int destinationX = 0) =>
        Morph3x3Into(source, destination, destinationY, rows, sourceRowOffset, minimum: true, firstOutput,
            outputColumns, destinationX);

    /// <summary>3×3 dilation (per-channel maximum).</summary>
    public static WorkingBuffer Dilate3x3(PixelView source, IPixelPool? pool = null) =>
        Morph3x3(source, minimum: false, pool);

    /// <summary>Dilation into a destination the caller owns.</summary>
    internal static void Dilate3x3Into(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, int firstOutput = 0, int outputColumns = 0, int destinationX = 0) =>
        Morph3x3Into(source, destination, destinationY, rows, sourceRowOffset, minimum: false, firstOutput,
            outputColumns, destinationX);

    /// <summary>Erosion then dilation: removes small bright specks.</summary>
    public static WorkingBuffer Open3x3(PixelView source, IPixelPool? pool = null)
    {
        using var eroded = Morph3x3(source, minimum: true, null);
        return Morph3x3(eroded.View, minimum: false, pool);
    }

    /// <summary>Dilation then erosion: fills small dark holes.</summary>
    public static WorkingBuffer Close3x3(PixelView source, IPixelPool? pool = null)
    {
        using var dilated = Morph3x3(source, minimum: false, null);
        return Morph3x3(dilated.View, minimum: true, pool);
    }

    /// <summary>
    /// Separable 3×3 minimum/maximum. Vertical neighbours are produced by a rolling buffer of three
    /// horizontal rows, so memory is <c>3 × row</c> instead of a full float image.
    /// </summary>
    private static WorkingBuffer Morph3x3(PixelView source, bool minimum, IPixelPool? pool)
    {
        var destination = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        Morph3x3Into(source, destination.View, 0, source.Height, 0, minimum);
        return destination;
    }

    /// <summary>3×3 erosion or dilation into a destination the caller owns.</summary>
    internal static void Morph3x3Into(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, bool minimum, int firstOutput = 0, int outputColumns = 0, int destinationX = 0)
    {
        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        if (outputColumns <= 0) outputColumns = width - firstOutput;
        var outputOffset = firstOutput * 4;
        var outputSamples = outputColumns * 4;

        // One contiguous block, three row offsets into it: a jagged float[3][] would add a pointer chase
        // per tap and three allocations per call for no benefit.
        if (RowParallel.IsInline(width, rows))
        {
            RowParallel.NoteInline();
            Morph3x3Rows(source, destination, width, height, stride, sourceRowOffset, destinationY,
                outputOffset, outputSamples, outputColumns, destinationX, minimum, 0, rows);
            return;
        }
        Morph3x3Parallel(source, destination, width, height, stride, sourceRowOffset, destinationY,
            outputOffset, outputSamples, outputColumns, destinationX, minimum, rows);
    }

    private static void Morph3x3Parallel(PixelView source, PixelView destination, int width, int height,
        int stride, int sourceRowOffset, int destinationY, int outputOffset, int outputSamples,
        int outputColumns, int destinationX, bool minimum, int rows)
    {
        RowParallel.For(width, rows, (startRow, endRow) => Morph3x3Rows(source, destination, width, height,
            stride, sourceRowOffset, destinationY, outputOffset, outputSamples, outputColumns, destinationX,
            minimum, startRow, endRow));
    }

    private static void Morph3x3Rows(PixelView source, PixelView destination, int width, int height, int stride,
        int sourceRowOffset, int destinationY, int outputOffset, int outputSamples, int outputColumns,
        int destinationX, bool minimum, int startRow, int endRow)
    {
        var scratch = FloatScratch.Rent(5 * stride);
        try
        {
            var inputBase = 3 * stride;
            var outputBase = 4 * stride;
            var computed = sourceRowOffset + startRow - 2;

            void EnsureRow(int y)
            {
                for (var current = computed + 1; current <= y; current++)
                {
                    Pixels.ReadRowRaw(source.Row(Math.Clamp(current, 0, height - 1)), width, source.Format,
                        scratch.AsSpan(inputBase, stride));
                    var targetOffset = ((current % 3) + 3) % 3 * stride;
                    for (var x = 0; x < width; x++)
                    {
                        var left = Math.Clamp(x - 1, 0, width - 1) * 4;
                        var centre = x * 4;
                        var right = Math.Clamp(x + 1, 0, width - 1) * 4;
                        for (var c = 0; c < 4; c++)
                        {
                            var a = scratch[inputBase + left + c];
                            var b = scratch[inputBase + centre + c];
                            var d = scratch[inputBase + right + c];
                            scratch[targetOffset + centre + c] = minimum
                                ? Math.Min(a, Math.Min(b, d))
                                : Math.Max(a, Math.Max(b, d));
                        }
                    }

                    computed = current;
                }
            }

            for (var y = sourceRowOffset + startRow; y < sourceRowOffset + endRow; y++)
            {
                EnsureRow(Math.Min(y + 1, height - 1));
                var topOffset = (Math.Max(y - 1, 0) % 3) * stride;
                var middleOffset = (y % 3) * stride;
                var bottomOffset = (Math.Min(y + 1, height - 1) % 3) * stride;

                for (var i = outputOffset; i < outputOffset + outputSamples; i++)
                {
                    var a = scratch[topOffset + i];
                    var b = scratch[middleOffset + i];
                    var d = scratch[bottomOffset + i];
                    scratch[outputBase + i] = minimum ? Math.Min(a, Math.Min(b, d)) : Math.Max(a, Math.Max(b, d));
                }

                Pixels.WriteRowRaw(scratch.AsSpan(outputBase + outputOffset, outputSamples), outputColumns,
                    source.Format, destination.Row(destinationY + y - sourceRowOffset)
                        .Slice(destinationX * source.Format.BytesPerPixel(), outputColumns * source.Format.BytesPerPixel()));
            }
        }
        finally
        {
            FloatScratch.Return(scratch);
        }
    }

    /// <summary>
    /// Bilateral filter: a spatial Gaussian multiplied by a range Gaussian, so pixels only average with
    /// neighbours of similar colour and edges survive. The range kernel is a 512-entry lookup over squared
    /// RGBA distance — the exponential is evaluated once per table slot, not once per tap.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="radius">Window radius in pixels (&gt; 0).</param>
    /// <param name="sigmaSpace">Spatial sigma; 0 derives <c>radius / 2</c>.</param>
    /// <param name="sigmaRange">Colour sigma, in [0,1] sample units.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException">The radius or a sigma is not positive.</exception>
    public static WorkingBuffer Bilateral(PixelView source, int radius = 2, float sigmaSpace = 0f,
        float sigmaRange = 0.1f, IPixelPool? pool = null)
    {
        if (radius <= 0)
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "Radius must be positive.");
        if (!(sigmaRange > 0f) || float.IsInfinity(sigmaRange))
            throw new ArgumentOutOfRangeException(nameof(sigmaRange), sigmaRange, "sigmaRange must be finite and positive.");

        if (sigmaSpace <= 0f)
            sigmaSpace = radius / 2f;
        if (!float.IsFinite(sigmaSpace))
            throw new ArgumentOutOfRangeException(nameof(sigmaSpace), sigmaSpace, "sigmaSpace must be finite.");

        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        var window = radius * 2 + 1;

        var spatial = new float[window * window];
        var spatialScale = 1f / (2f * sigmaSpace * sigmaSpace);
        for (var dy = -radius; dy <= radius; dy++)
        {
            for (var dx = -radius; dx <= radius; dx++)
                spatial[(dy + radius) * window + dx + radius] = MathF.Exp(-(dx * dx + dy * dy) * spatialScale);
        }

        const int RangeLutSize = 512;
        var range = new float[RangeLutSize];
        var rangeScale = (RangeLutSize - 1) / 4f;       // squared RGBA distance lies in [0, 4]
        for (var i = 0; i < RangeLutSize; i++)
        {
            var distanceSquared = i / rangeScale;
            range[i] = MathF.Exp(-distanceSquared / (2f * sigmaRange * sigmaRange));
        }

        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);
        var view = destination.View;

        // Same shape as OilPaint: the ring of source rows is a cache, so each band keeps its own and the
        // per-pixel arithmetic is untouched. Both were fully serial before — 412 ms on a real 1080p photo.
        RowParallel.For(width, height, (start, end) =>
        {
        var rows = new float[window][];
        for (var i = 0; i < window; i++)
            rows[i] = new float[stride];

        var computed = start - 1;
        var output = new float[stride];

        void EnsureRow(int y)
        {
            for (var current = computed + 1; current <= y; current++)
                Pixels.ReadRowRaw(source.Row(current), width, source.Format, rows[current % window]);
            computed = Math.Max(computed, y);
        }

        for (var y = start; y < end; y++)
        {
            EnsureRow(Math.Min(y + radius, height - 1));

            for (var x = 0; x < width; x++)
            {
                var centre = x * 4;
                var centreRow = rows[y % window];
                var centreR = centreRow[centre];
                var centreG = centreRow[centre + 1];
                var centreB = centreRow[centre + 2];
                var centreA = centreRow[centre + 3];

                float sumR = 0, sumG = 0, sumB = 0, sumA = 0, sumW = 0;

                for (var dy = -radius; dy <= radius; dy++)
                {
                    var sy = Math.Clamp(y + dy, 0, height - 1);
                    var row = rows[sy % window];
                    var spatialRow = (dy + radius) * window;

                    for (var dx = -radius; dx <= radius; dx++)
                    {
                        var sx = Math.Clamp(x + dx, 0, width - 1) * 4;
                        var r = row[sx];
                        var g = row[sx + 1];
                        var b = row[sx + 2];
                        var a = row[sx + 3];

                        var dr = r - centreR;
                        var dg = g - centreG;
                        var db = b - centreB;
                        var da = a - centreA;
                        var distanceSquared = dr * dr + dg * dg + db * db + da * da;
                        var index = (int)(distanceSquared * rangeScale);
                        if (index >= RangeLutSize)
                            index = RangeLutSize - 1;

                        var weight = spatial[spatialRow + dx + radius] * range[index];
                        sumR += r * weight;
                        sumG += g * weight;
                        sumB += b * weight;
                        sumA += a * weight;
                        sumW += weight;
                    }
                }

                var inverse = 1f / sumW;
                output[centre] = sumR * inverse;
                output[centre + 1] = sumG * inverse;
                output[centre + 2] = sumB * inverse;
                output[centre + 3] = sumA * inverse;
            }

            Pixels.WriteRowRaw(output, width, source.Format, view.Row(y));
        }
        });

        return destination;
    }

    /// <summary>
    /// Bordered convolution over a band window, using the window's position in the image to place the border.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The standalone <see cref="Convolve"/> maps taps against the view it was given, which is correct only when that
    /// view is the whole image. In a band, Mirror and Wrap must still reflect or wrap about the image edge, so the
    /// mapping has to happen in image coordinates and then come back to window coordinates; that is what
    /// <paramref name="context"/> supplies.
    /// </para>
    /// <para>
    /// The window is converted to floats once per call rather than through a row ring: Wrap can map a tap to the far
    /// side of the image, so the rows a pixel touches are not a contiguous band and a small ring cannot hold them.
    /// The cost is the window, which is what the executor already sizes.
    /// </para>
    /// </remarks>
    /// <param name="window">The band window, already widened by the halo and clamped to the image.</param>
    /// <param name="context">Where that window sits in the image.</param>
    /// <param name="kernel">Weights, row-major, <c>(2r+1)²</c> of them.</param>
    /// <param name="radius">Kernel radius.</param>
    /// <param name="border">How to read outside the image.</param>
    /// <param name="bias">Added after the sum, in sample units.</param>
    /// <param name="constantValue">Value used by <see cref="BorderMode.Constant"/>.</param>
    /// <param name="pool">Where the destination is rented.</param>
    public static WorkingBuffer ConvolveBanded(PixelView window, BandContext context, PixelView full,
        ReadOnlySpan<float> kernel, int radius, BorderMode border, float bias = 0f, float constantValue = 0f,
        IPixelPool? pool = null)
    {
        var width = window.Width;
        var height = window.Height;
        var stride = width * 4;
        var side = (radius * 2) + 1;
        var sum = new float[stride];
        var destination = WorkingBuffer.Rent(width, height, window.Format, pool);

        // Wrap reads rows from the opposite edge, which the window only holds by accident. Rather than mixing two
        // sources — which produced a two-level disagreement the first time — every tap comes from the full view and
        // the row cache keeps it to one decode per row. Clamp, Mirror and Constant stay on the window, which is
        // always enough for them.
        var fromFull = border == BorderMode.Wrap;
        var plane = fromFull ? null : new float[height * stride];
        var rowCache = new float[full.Width * 4];
        var cachedRow = -1;
        var row = new float[stride];

        if (plane is not null)
        {
            for (var y = 0; y < height; y++)
            {
                Pixels.ReadRowRaw(window.Row(y), width, window.Format, row);
                row.CopyTo(plane, y * stride);
            }
        }

        for (var y = 0; y < height; y++)
        {
            Array.Clear(sum);
            var imageY = context.OriginY + y;

            for (var tapY = -radius; tapY <= radius; tapY++)
            {
                var wantedImageY = Map(imageY + tapY, context.ImageHeight, border);
                var kernelRow = (tapY + radius) * side;
                var rowOffset = -1;

                if (wantedImageY >= 0)
                {
                    if (fromFull)
                    {
                        if (cachedRow != wantedImageY)
                        {
                            Pixels.ReadRowRaw(full.Row(wantedImageY), full.Width, full.Format, rowCache);
                            cachedRow = wantedImageY;
                        }
                    }
                    else
                    {
                        rowOffset = (wantedImageY - context.OriginY) * stride;
                    }
                }

                for (var tapX = -radius; tapX <= radius; tapX++)
                {
                    var weight = kernel[kernelRow + tapX + radius];
                    if (weight == 0f)
                        continue;

                    for (var x = 0; x < width; x++)
                    {
                        var wantedImageX = Map(context.OriginX + x + tapX, context.ImageWidth, border);
                        var o = x * 4;

                        if (wantedImageX < 0 || wantedImageY < 0)
                        {
                            sum[o] += weight * constantValue;
                            sum[o + 1] += weight * constantValue;
                            sum[o + 2] += weight * constantValue;
                            continue;
                        }

                        if (fromFull)
                        {
                            var i = wantedImageX * 4;
                            sum[o] += weight * rowCache[i];
                            sum[o + 1] += weight * rowCache[i + 1];
                            sum[o + 2] += weight * rowCache[i + 2];
                            continue;
                        }

                        // A tap can leave the window only on a halo row or column, which the adapter discards.
                        var columnOffset = wantedImageX - context.OriginX;
                        if (rowOffset < 0 || rowOffset + stride > plane!.Length
                            || columnOffset < 0 || columnOffset >= width)
                        {
                            continue;
                        }

                        var p = rowOffset + (columnOffset * 4);
                        sum[o] += weight * plane[p];
                        sum[o + 1] += weight * plane[p + 1];
                        sum[o + 2] += weight * plane[p + 2];
                    }
                }
            }

            for (var x = 0; x < width; x++)
            {
                var o = x * 4;
                sum[o] += bias;
                sum[o + 1] += bias;
                sum[o + 2] += bias;
            }

            // Alpha is copied, never convolved: the source row is the same row this output row will produce.
            Pixels.ReadRowRaw(window.Row(y), width, window.Format, row);
            for (var x = 0; x < width; x++)
                sum[(x * 4) + 3] = row[(x * 4) + 3];

            Pixels.WriteRowRaw(sum, width, window.Format, destination.View.Row(y));
        }

        return destination;
    }

    /// <summary>
    /// Collapses several per-channel point transforms into one 256-entry-per-channel table and applies it in a single
    /// pass over the image.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why tables and not fused arithmetic.</b> Fusing five transforms into one loop was tried first: it removed
    /// four of five memory round trips and measured 33.1 ms at 1080p against 11.9 ms for the chain run operator by
    /// operator. The fusion replaced per-pixel <i>lookups</i> with per-pixel <i>arithmetic</i>, and that trade loses.
    /// Collapsing the tables keeps the lookup and removes the passes: 5 tables and 5 passes become 1 and 1.
    /// </para>
    /// <para>
    /// <b>Why it is exact.</b> The table is built by walking the transforms over each of the 256 code values, applying
    /// the same <c>ToByte</c> rounding between steps that the individual operators apply when they write. Composed
    /// this way the table is the sequential result for every possible input byte, not an approximation of it.
    /// </para>
    /// <para>
    /// <b>What it refuses.</b> A transform that mixes channels — sepia, grayscale, hue rotation — has no per-channel
    /// table: baking it would sample only the grey axis and return the wrong colour for everything else. Chains
    /// containing one are refused rather than silently degraded, and so are formats other than 8-bit, where the
    /// per-operator rounding rules differ.
    /// </para>
    /// </remarks>
    /// <param name="source">The pixels.</param>
    /// <param name="transforms">The transforms, applied in order.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentException"><paramref name="transforms"/> is empty.</exception>
    /// <exception cref="NotSupportedException">The format is not 8-bit, or a transform mixes channels.</exception>
    public static WorkingBuffer PointChain(PixelView source, ReadOnlySpan<PointOps.RowTransform> transforms,
        IPixelPool? pool = null) =>
        Apply(source, PointChainTable.Create(transforms.ToArray()), pool);

    /// <summary>Applies a pre-built chain table.</summary>
    /// <param name="source">The pixels; 8-bit.</param>
    /// <param name="table">The table, which may be reused across images and threads.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="NotSupportedException">The format is not <see cref="WorkingFormat.Rgba8"/>.</exception>
    public static WorkingBuffer Apply(PixelView source, PointChainTable table, IPixelPool? pool = null)
    {
        if (source.Format != WorkingFormat.Rgba8)
            throw new NotSupportedException("PointChain is 8-bit only; chain the operators individually otherwise.");

        var bytes = table.Bytes;
        var width = source.Width;
        var height = source.Height;
        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);

        RowParallel.For(width, height, (start, end) =>
        {
            for (var y = start; y < end; y++)
            {
                var from = source.Row(y);
                var to = destination.View.Row(y);
                for (var i = 0; i < width * 4; i += 4)
                {
                    to[i] = bytes[from[i]];
                    to[i + 1] = bytes[256 + from[i + 1]];
                    to[i + 2] = bytes[512 + from[i + 2]];
                    to[i + 3] = bytes[768 + from[i + 3]];
                }
            }
        });

        return destination;
    }

    /// <summary>
    /// Whether a transform's output channel depends only on the same input channel. Probed rather than declared: a
    /// declaration can be wrong, and the failure would be a wrong colour rather than an error.
    /// </summary>
    internal static bool IsPerChannel(PointOps.RowTransform transform)
    {
        Span<float> first = stackalloc float[4];
        Span<float> second = stackalloc float[4];

        foreach (var level in (ReadOnlySpan<float>)[0f, 0.5f, 1f])
        {
            for (var c = 0; c < 4; c++)
            {
                // Two rows that agree on channel c and disagree everywhere else: if the outputs agree on c, the
                // transform does not read the other channels.
                first.Clear();
                second.Clear();
                first[c] = level;
                second[c] = level;
                for (var other = 0; other < 4; other++)
                {
                    if (other != c)
                        second[other] = 1f - level;
                }

                transform(first, 1);
                transform(second, 1);
                if (first[c] != second[c])
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The composed table: channel-major, 256 entries each, built by running the whole chain over every input byte
    /// with the operators' own rounding between steps.
    /// </summary>
    internal static byte[] BuildChainTable(PointOps.RowTransform[] chain)
    {
        var table = new byte[4 * 256];
        Span<float> row = stackalloc float[4];

        for (var c = 0; c < 4; c++)
        {
            for (var value = 0; value < 256; value++)
            {
                row.Clear();
                row[c] = value * (1f / 255f);

                for (var i = 0; i < chain.Length; i++)
                {
                    chain[i](row, 1);

                    // Multiply by the reciprocal, exactly as Pixels.ReadRowRaw does when it decodes a byte. Dividing
                    // by 255f instead is one ulp different for some values and the difference reaches the output as a
                    // whole level.
                    for (var s = 0; s < 4; s++)
                        row[s] = Pixels.ToByte(row[s]) * (1f / 255f);
                }

                table[(c * 256) + value] = Pixels.ToByte(row[c]);
            }
        }

        return table;
    }

    /// <summary>
    /// Median over a square window of odd side <c>2r+1</c>. All four channels are median-filtered, alpha included —
    /// that is what <see cref="Median3x3"/> does, and the two paths are required to agree byte for byte.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a histogram and not a sort.</b> The first version of this sorted every window from scratch and cost
    /// <c>O(n² log n)</c> per pixel: 5×5 measured 1.2 s at 1080p and 9×9 measured 12.4 s, which is why radius above
    /// two was refused. That ceiling was the algorithm's, not the operator's. Huang's sliding histogram keeps one
    /// 256-bin count per window column and one total, updates 2·(2r+1) bins per step, and moves the median pointer
    /// only as far as the update moved it — <c>O(r)</c> per pixel with no per-pixel clear.
    /// </para>
    /// <para>
    /// <b>Exactness.</b> Binning is exact for <see cref="WorkingFormat.Rgba8"/> because there are exactly 256 code
    /// values; the histogram path therefore returns the same bytes as sorting, and a test holds it to the sort path
    /// byte for byte. Wider formats keep the sort: a 16-bit histogram would need 65 536 bins per column, which is
    /// 256 KiB per window column and slower than the sort it replaces.
    /// </para>
    /// </remarks>
    /// <param name="source">The pixels.</param>
    /// <param name="radius">Window radius: 1 is 3×3 (the fast path), 2 is 5×5, and so on.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException">The radius is not positive, or above 8.</exception>
    public static WorkingBuffer Median(PixelView source, int radius = 1, IPixelPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        if (radius > 8)
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "Radius above 8 is not supported.");

        if (radius == 1)
            return Median3x3(source, pool);

        return source.Format == WorkingFormat.Rgba8
            ? MedianBytes(source, radius, pool)
            : MedianFloats(source, radius, pool);
    }

    /// <summary>Sliding-histogram median for 8-bit input, one channel at a time.</summary>
    private static WorkingBuffer MedianBytes(PixelView source, int radius, IPixelPool? pool)
    {
        var width = source.Width;
        var height = source.Height;
        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);
        var view = destination.View;
        var side = (radius * 2) + 1;

        RowParallel.For(width, height, (start, end) =>
        {
            var span = side;
            var columnHistograms = new int[span * 256];
            var histogram = new int[256];
            var output = new byte[width * 4];
            var threshold = (side * side) / 2;

            var stride = width * 4;
            var windowRows = new byte[span * stride];
            for (var y = start; y < end; y++)
            {
                // Copy the window's rows once per output row. Calling `source.Row()` per sample was the remaining
                // cost after the median pointer: it is a bounds check and a slice, and the histogram path touches
                // 2·(2r+1) samples per pixel per channel. Copying 2r+1 rows per output row is 5×7.7 KiB at 1080p.
                for (var dy = -radius; dy <= radius; dy++)
                {
                    source.Row(Math.Clamp(y + dy, 0, height - 1))
                        .CopyTo(windowRows.AsSpan((dy + radius) * stride, stride));
                }

                Array.Clear(columnHistograms);
                Array.Clear(histogram);

                for (var column = 0; column < span; column++)
                {
                    var x = Math.Clamp(column - radius, 0, width - 1);
                    for (var dy = -radius; dy <= radius; dy++)
                    {
                        var value = windowRows[((dy + radius) * stride) + (x * 4)];
                        columnHistograms[(column * 256) + value]++;
                        histogram[value]++;
                    }
                }

                var median = MedianFromHistogram(histogram, threshold, out var below);
                for (var x = 0; x < width; x++)
                {
                    // The histogram above tracks channel 0 only; the other three are rebuilt below, one channel at a
                    // time, because a shared 256-bin histogram would not fit the median pointer logic.
                    output[(x * 4) + 0] = (byte)median;

                    var leaving = Math.Clamp(x - radius, 0, width - 1);
                    var entering = Math.Clamp(x + radius + 1, 0, width - 1);
                    SlideColumn(columnHistograms, histogram, span, leaving, entering, width, windowRows, stride,
                        radius, 0, ref median, ref below, threshold);
                }

                for (var channel = 1; channel < 4; channel++)
                {
                    Array.Clear(columnHistograms);
                    Array.Clear(histogram);

                    for (var column = 0; column < span; column++)
                    {
                        var x = Math.Clamp(column - radius, 0, width - 1);
                        for (var dy = -radius; dy <= radius; dy++)
                        {
                            var value = windowRows[((dy + radius) * stride) + (x * 4) + channel];
                            columnHistograms[(column * 256) + value]++;
                            histogram[value]++;
                        }
                    }

                    var channelMedian = MedianFromHistogram(histogram, threshold, out var channelBelow);
                    for (var x = 0; x < width; x++)
                    {
                        output[(x * 4) + channel] = (byte)channelMedian;

                        var leaving = Math.Clamp(x - radius, 0, width - 1);
                        var entering = Math.Clamp(x + radius + 1, 0, width - 1);
                        SlideColumn(columnHistograms, histogram, span, leaving, entering, width, windowRows, stride,
                            radius, channel, ref channelMedian, ref channelBelow, threshold);
                    }
                }

                output.AsSpan().CopyTo(view.Row(y));
            }
        });

        return destination;
    }

    /// <summary>
    /// Removes the leaving column's samples, adds the entering column's, and moves the median pointer only as far as
    /// the change moved it. Re-scanning all 256 bins per pixel was the remaining cost after the histogram replaced
    /// the sort: 5×5 measured 216 ms at 1080p with the scan and 1.2 s with the sort.
    /// </summary>
    private static void SlideColumn(int[] columnHistograms, int[] histogram, int span, int leaving, int entering,
        int width, byte[] windowRows, int stride, int radius, int channel,
        ref int median, ref int below, int threshold)
    {
        var slot = leaving % span;
        for (var dy = -radius; dy <= radius; dy++)
        {
            var value = windowRows[((dy + radius) * stride) + (leaving * 4) + channel];
            columnHistograms[(slot * 256) + value]--;
            histogram[value]--;
            if (value < median)
                below--;
        }

        slot = entering % span;
        for (var dy = -radius; dy <= radius; dy++)
        {
            var value = windowRows[((dy + radius) * stride) + (entering * 4) + channel];
            columnHistograms[(slot * 256) + value]++;
            histogram[value]++;
            if (value < median)
                below++;
        }

        while (below > threshold && median > 0)
        {
            median--;
            below -= histogram[median];
        }

        while (below + histogram[median] <= threshold && median < 255)
        {
            below += histogram[median];
            median++;
        }
    }

    /// <summary>The value at rank <paramref name="threshold"/> in the histogram, plus how many samples are below it.</summary>
    private static int MedianFromHistogram(int[] histogram, int threshold, out int below)
    {
        below = 0;
        for (var value = 0; value < 256; value++)
        {
            if (below + histogram[value] > threshold)
                return value;

            below += histogram[value];
        }

        return 255;
    }

    /// <summary>Sort-based median for formats wider than 8 bits, where a 256-bin histogram would not be exact.</summary>
    private static WorkingBuffer MedianFloats(PixelView source, int radius, IPixelPool? pool)
    {
        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        var ringRows = (radius * 2) + 1;
        var samples = ringRows * ringRows;
        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);
        var view = destination.View;
        try
        {
            // Per worker: the ring and its load markers are the operator's state, and bands would race on them.
            RowParallel.For(width, height, (start, end) =>
            {
            var ring = FloatScratch.Rent(ringRows * stride);
            var loaded = new int[ringRows];
            Array.Fill(loaded, -1);
            var row = FloatScratch.Rent(stride);
            var output = FloatScratch.Rent(stride);
            var window = FloatScratch.Rent(samples);
            try
            {
            for (var y = start; y < end; y++)
            {
                for (var tap = -radius; tap <= radius; tap++)
                {
                    var wanted = Math.Clamp(y + tap, 0, height - 1);
                    var slot = wanted % ringRows;
                    if (loaded[slot] == wanted)
                        continue;

                    Pixels.ReadRowRaw(source.Row(wanted), width, source.Format, row);
                    // Explicit length: a pooled buffer can be longer than the stride it was asked for, and CopyTo
                    // would move the whole array into the ring.
                    row.AsSpan(0, stride).CopyTo(ring.AsSpan(slot * stride));
                    loaded[slot] = wanted;
                }

                for (var x = 0; x < width; x++)
                {
                    for (var c = 0; c < 4; c++)
                    {
                        var filled = 0;
                        for (var tapY = -radius; tapY <= radius; tapY++)
                        {
                            var wanted = Math.Clamp(y + tapY, 0, height - 1);
                            var offset = (wanted % ringRows) * stride;
                            for (var tapX = -radius; tapX <= radius; tapX++)
                            {
                                var sourceX = Math.Clamp(x + tapX, 0, width - 1);
                                window[filled++] = ring[offset + (sourceX * 4) + c];
                            }
                        }

                        output[(x * 4) + c] = Middle(window, samples);
                    }
                }

                Pixels.WriteRowRaw(output, width, source.Format, view.Row(y));
            }
            }
            finally
            {
                FloatScratch.Return(ring);
                FloatScratch.Return(row);
                FloatScratch.Return(output);
                FloatScratch.Return(window);
            }
            });

            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }

    /// <summary>Median of the buffer's first <paramref name="count"/> values, by insertion sort in place.</summary>
    /// <summary>
    /// The median of an odd-length window, by quickselect rather than a full sort.
    /// </summary>
    /// <remarks>
    /// The window is always <c>(2r+1)²</c>, which is odd, so the median is the single element at rank
    /// <c>count / 2</c> — a value, not an average of two. Any correct selection returns exactly what the insertion
    /// sort returned, so the bytes cannot move; only the comparisons do. At radius 3 that is 49 samples per channel
    /// per pixel, and the sort was O(k²) of them.
    /// </remarks>
    private static float Middle(float[] values, int count)
    {
        var target = count / 2;
        var left = 0;
        var right = count - 1;

        while (left < right)
        {
            // Hoare partition around the middle element. Strict comparisons on both sides keep runs of equal
            // samples converging instead of spinning.
            var pivot = values[(left + right) >> 1];
            var i = left;
            var j = right;
            while (i <= j)
            {
                while (values[i] < pivot)
                    i++;

                while (values[j] > pivot)
                    j--;

                if (i <= j)
                {
                    (values[i], values[j]) = (values[j], values[i]);
                    i++;
                    j--;
                }
            }

            if (target <= j)
                right = j;
            else if (target >= i)
                left = i;
            else
                break;
        }

        return values[target];
    }

    /// <summary>
    /// Pixels below which a two-input table is not worth building.
    /// </summary>
    /// <remarks>
    /// Same device as <c>PointOps.Lut16PixelFloor</c> — a 65,536-entry table whose build must beat the work it
    /// replaces — but the numbers differ by 9x because this one fills inline instead of invoking a transform per
    /// entry: 0.16–0.26 ms against that one's 2.3 ms.
    /// <para>
    /// The crossover is build ÷ per-pixel saving, which lands between 4K and 43K pixels depending on whether the
    /// image is above the parallel gate. That spread is wider than a timing on a shared machine can resolve, so
    /// the constant is not tuned to it: it takes <see cref="RowParallel.MinWorkPixels"/>, the engine's existing
    /// boundary for "worth spending a fixed cost to go faster". One boundary in the engine, not two, and it sits
    /// above the crossover rather than on it.
    /// </para>
    /// </remarks>
    private const long TwoInputLutFloor = RowParallel.MinWorkPixels;

    /// <summary>The sharpen combine for 8-bit input: <c>round((s + amount·(s − b))·255)</c>, as a table.</summary>
    /// <remarks>
    /// The table is handed in as a <see cref="Lazy{T}"/> so it survives across the bands of one step; building it
    /// here would repeat the 64 KiB allocation for every band, which measured 1554 KiB on a 17-band 1080p sharpen.
    /// </remarks>
    private static void CombineRgba8(PixelView source, PixelView destination, Lazy<byte[]> table)
        // The combine reads and writes the same row, so the destination is also the "other" input.
        => TwoInputLut.Apply(table.Value, source, destination, destination);

    /// <summary>
    /// Separable-or-not 2D convolution with an arbitrary odd kernel and a selectable border mode.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The general path: a ring of <c>2r+1</c> converted rows, then a per-pixel accumulation over the taps. Alpha is
    /// copied through untouched, as in <see cref="Convolve3x3"/>, because a kernel is defined on colour, not on
    /// coverage. <see cref="Convolve3x3"/> stays the faster route for the common case and must produce the same
    /// bytes as this one with a 3×3 kernel and <see cref="BorderMode.Clamp"/>; a test holds the two together.
    /// </para>
    /// <para>
    /// Not separable: a separable implementation would need the kernel's rank structure decided at call time, and
    /// for the radii this exists for (5×5 through 15×15) the extra pass costs more than it saves.
    /// </para>
    /// </remarks>
    /// <param name="source">The pixels.</param>
    /// <param name="kernel">Weights, row-major, <c>(2r+1)²</c> of them.</param>
    /// <param name="radius">Kernel radius; the kernel side is <c>2×radius+1</c>.</param>
    /// <param name="border">How to read outside the image.</param>
    /// <param name="bias">Added after the sum, in sample units.</param>
    /// <param name="constantValue">Sample value used by <see cref="BorderMode.Constant"/>.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException">The radius is negative.</exception>
    /// <exception cref="ArgumentException">The kernel length is not <c>(2r+1)²</c>.</exception>
    public static WorkingBuffer Convolve(PixelView source, ReadOnlySpan<float> kernel, int radius,
        BorderMode border = BorderMode.Clamp, float bias = 0f, float constantValue = 0f, IPixelPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        var side = (radius * 2) + 1;
        if (kernel.Length != side * side)
            throw new ArgumentException($"A {(side)}×{(side)} kernel needs {side * side} weights.", nameof(kernel));

        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        var rows = side;
        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);

        // Wrap needs rows that are `height - 2r` apart at once, so the ring of 2r+1 rows cannot hold them: it would
        // hand back the row that used to live in that slot. Those taps are read straight from the source instead.
        var wraps = border == BorderMode.Wrap;

        // A span cannot be captured by the worker lambda; the kernel is tiny, so a copy per call is nothing.
        var weights = kernel.ToArray();

        RowParallel.For(width, height, (start, end) =>
        {
            var ring = new float[rows * stride];
            var loaded = new int[rows];
            Array.Fill(loaded, -1);
            var row = new float[stride];
            var sum = new float[stride];
            var wrapRow = new float[stride];
            var wrapCached = -1;

            for (var y = start; y < end; y++)
            {
                // Fill the ring once per row, and read the outgoing row's alpha once: doing either inside the x
                // loop converts each row `width` times, which is the mistake that made exposure fusion 159x slower.
                for (var tapY = -radius; tapY <= radius; tapY++)
                {
                    var wanted = Map(y + tapY, height, border);
                    if (wanted < 0 || wraps)
                        continue;

                    var slot = wanted % rows;
                    if (loaded[slot] == wanted)
                        continue;

                    Pixels.ReadRowRaw(source.Row(wanted), width, source.Format, row);
                    row.CopyTo(ring, slot * stride);
                    loaded[slot] = wanted;
                }

                Pixels.ReadRowRaw(source.Row(y), width, source.Format, row);
                Array.Clear(sum);

                for (var tapY = -radius; tapY <= radius; tapY++)
                {
                    var wanted = Map(y + tapY, height, border);
                    var baseOffset = wanted < 0 || wraps ? -1 : (wanted % rows) * stride;
                    var kernelRow = (tapY + radius) * side;

                    if (wraps && wanted >= 0 && wrapCached != wanted)
                    {
                        Pixels.ReadRowRaw(source.Row(wanted), width, source.Format, wrapRow);
                        wrapCached = wanted;
                    }

                    for (var tapX = -radius; tapX <= radius; tapX++)
                    {
                        var weight = weights[kernelRow + tapX + radius];
                        if (weight == 0f)
                            continue;

                        // The clamped columns, kept as the original expression so the edges cannot drift.
                        void Edge(int x)
                        {
                            var sourceX = Map(x + tapX, width, border);
                            var o = x * 4;
                            for (var c = 0; c < 3; c++)
                            {
                                var sample = sourceX < 0
                                    ? constantValue
                                    : ring[baseOffset + (sourceX * 4) + c];
                                sum[o + c] += weight * sample;
                            }
                        }

                        if (wraps)
                        {
                            // Every tap wraps to a different column, so this path keeps the per-pixel Map.
                            for (var x = 0; x < width; x++)
                            {
                                var sourceX = Map(x + tapX, width, border);
                                var o = x * 4;
                                for (var c = 0; c < 3; c++)
                                {
                                    var sample = sourceX < 0
                                        ? constantValue
                                        : wrapRow[(sourceX * 4) + c];
                                    sum[o + c] += weight * sample;
                                }
                            }
                        }
                        else if (baseOffset < 0)
                        {
                            // Outside the image on every column: one value for the whole row.
                            var contribution = weight * constantValue;
                            for (var x = 0; x < width; x++)
                            {
                                var o = x * 4;
                                sum[o] += contribution;
                                sum[o + 1] += contribution;
                                sum[o + 2] += contribution;
                            }
                        }
                        else
                        {
                            // Interior columns need no clamp and no branch. The ternary used to sit inside the tap
                            // loop, so every tap of every pixel paid it — the same mistake HorizontalRow records.
                            // Tap order and per-pixel order are unchanged, so the bytes cannot move.
                            var first = Math.Max(0, -tapX);
                            var last = Math.Min(width, width - tapX);
                            for (var x = 0; x < first; x++)
                                Edge(x);
                            for (var x = first; x < last; x++)
                            {
                                var o = x * 4;
                                var s = baseOffset + ((x + tapX) * 4);
                                sum[o] += weight * ring[s];
                                sum[o + 1] += weight * ring[s + 1];
                                sum[o + 2] += weight * ring[s + 2];
                            }
                            for (var x = last; x < width; x++)
                                Edge(x);
                        }
                    }
                }

                for (var x = 0; x < width; x++)
                {
                    var o = x * 4;
                    sum[o] += bias;
                    sum[o + 1] += bias;
                    sum[o + 2] += bias;
                    sum[o + 3] = row[o + 3];
                }

                Pixels.WriteRowRaw(sum, width, source.Format, destination.View.Row(y));
            }
        });

        return destination;
    }

    /// <summary>Maps an out-of-range coordinate to a real one, or to −1 for <see cref="BorderMode.Constant"/>.</summary>
    private static int Map(int value, int length, BorderMode border)
    {
        if (value >= 0 && value < length)
            return value;

        return border switch
        {
            BorderMode.Clamp => Math.Clamp(value, 0, length - 1),
            BorderMode.Mirror => Mirror(value, length),
            BorderMode.Wrap => ((value % length) + length) % length,
            _ => -1,
        };
    }

    private static int Mirror(int value, int length)
    {
        // Reflect about the edge pixel: ... 2,1,0,1,2 ...
        var period = (length * 2) - 2;
        if (period <= 0)
            return 0;

        var folded = ((value % period) + period) % period;
        return folded < length ? folded : period - folded;
    }

    /// <summary>
    /// Erosion or dilation with a square window of odd side <c>2r+1</c>, per channel, alpha included.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Separable, so the square window is a horizontal pass followed by a vertical one. Rather than write the vertical
    /// pass as a second implementation with its own indexing — which is where strided reads and off-by-ones live —
    /// the image is transposed, the same row routine runs again, and the result is transposed back. One kernel to
    /// verify instead of two, and the transpose already exists for seam carving.
    /// </para>
    /// <para>
    /// Each pass is a monotonic deque: indices whose values increase (or decrease) along the row, with the expired
    /// front dropped and the dominated back popped. A pixel costs O(1) amortised whatever the radius, which is why
    /// 15×15 costs about what 3×3 does rather than 225 comparisons.
    /// </para>
    /// <para>
    /// Exact: min and max select, they do not compute, so the answer is the value the window contains. The test
    /// compares against a naive window scan byte for byte.
    /// </para>
    /// <para>
    /// Memory: two extra frames (the horizontal result and the transpose) beyond the destination, declared through
    /// <c>PlanStep.Scratch</c> where it is used in a plan.
    /// </para>
    /// </remarks>
    /// <param name="source">The pixels.</param>
    /// <param name="radius">Window radius; 1 is 3×3.</param>
    /// <param name="minimum">True to erode (minimum), false to dilate (maximum).</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException">The radius is not positive.</exception>
    public static WorkingBuffer Morph(PixelView source, int radius, bool minimum, IPixelPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);

        if (radius == 1)
            return Morph3x3(source, minimum, pool);

        using var horizontal = SlideRows(source, radius, minimum, pool);
        using var transposed = Orientation.Transpose(horizontal.View, anti: false, pool);
        using var vertical = SlideRows(transposed.View, radius, minimum, pool);
        return Orientation.Transpose(vertical.View, anti: false, pool);
    }

    /// <summary>
    /// Opening, closing, top-hat or black-hat: the four morphology combinations, each built from the two primitives.
    /// </summary>
    /// <remarks>
    /// Composition rather than a fourth algorithm: opening is erosion then dilation, closing the reverse, and the two
    /// hats are differences between the source and one of those. Every step is exact integer selection or a clamped
    /// subtraction, so the result equals doing it by hand with <see cref="Morph"/>.
    /// </remarks>
    /// <param name="source">The pixels.</param>
    /// <param name="radius">Window radius; 1 is 3×3.</param>
    /// <param name="kind">Which combination.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException">The radius is not positive, or the kind is not a combination.</exception>
    public static WorkingBuffer MorphCombine(PixelView source, int radius, Morphology kind, IPixelPool? pool = null)
    {
        switch (kind)
        {
            case Morphology.Open:
            {
                using var eroded = Morph(source, radius, true, null);
                return Morph(eroded.View, radius, false, pool);
            }

            case Morphology.Close:
            {
                using var dilated = Morph(source, radius, false, null);
                return Morph(dilated.View, radius, true, pool);
            }

            case Morphology.TopHat:
            {
                using var opened = MorphCombine(source, radius, Morphology.Open, null);
                return Difference(source, opened.View, subtractOpened: true, pool);
            }

            case Morphology.BlackHat:
            {
                using var closed = MorphCombine(source, radius, Morphology.Close, null);
                return Difference(source, closed.View, subtractOpened: false, pool);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a morphology combination.");
        }
    }

    /// <summary>Scratch for the 3×3 direct-write median adapter. The output belongs to the executor.</summary>
    internal static long Median3x3PlanScratchBytes(int width, WorkingFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        if (format == WorkingFormat.Rgba8 && Vector128.IsHardwareAccelerated)
            return 0;

        // One three-row float block and one output float row per worker.
        return checked(4L * width * 4 * sizeof(float));
    }

    /// <summary>Scratch for the direct-write gradient adapters (Sobel/Prewitt/Scharr). GradientInto
    /// has one outer and one per-worker luma ring, plus input and output float rows.</summary>
    internal static long GradientPlanScratchBytes(int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        // Two packed rows plus the three-row luma ring, all heap arrays in GradientRows.
        return checked(11L * width * sizeof(float));
    }

    /// <summary>Scratch for the direct-write 3×3 morphology adapters.</summary>
    internal static long Morph3x3PlanScratchBytes(int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        return checked(5L * width * 4 * sizeof(float));
    }

    /// <summary>Scratch for the separable 3×3 convolution adapter.</summary>
    internal static long Convolve3x3PlanScratchBytes(int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        // Three input rows plus one output row, and the nine-weight copy made per call.
        return checked((4L * width * 4 * sizeof(float)) + (9L * sizeof(float)));
    }

    /// <summary>Per-worker arrays used by Laplacian's luma-ring implementation.</summary>
    internal static long LaplacianPlanScratchBytes(int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        return checked(11L * width * sizeof(float));
    }

    /// <summary>Per-worker row-ring scratch plus the generated kernel arrays used by GaussianSharpen's
    /// two-dimensional convolution. The result window is counted by the Neighborhood adapter.</summary>
    internal static long GaussianSharpenPlanScratchBytes(int width, int rows, int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        var side = checked(2 * radius + 1);
        var stride = checked((long)width * 4);
        var workerRows = checked((long)(side + 2) * stride * sizeof(float));
        var kernel = checked(((long)side + ((long)side * side)) * sizeof(float));
        return checked(workerRows + kernel);
    }

    /// <summary>Per-worker arrays used by the row-shift AverageOffsets family (MotionBlur/BokehBlur).</summary>
    internal static long AverageOffsetsPlanScratchBytes(int width, int maxDy, int offsetCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegative(maxDy);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(offsetCount);
        var windowRows = checked(2 * maxDy + 1);
        var stride = checked((long)width * 4);
        return checked(((long)(windowRows + 2) * stride * sizeof(float))
            + ((long)offsetCount * 2 * sizeof(int)));
    }

    /// <summary>Additional scratch used by ConvolveBanded beyond its full float window plane.</summary>
    internal static long ConvolveBandedPlanScratchBytes(int width, int rows, int kernelWeights)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegative(kernelWeights);
        // Full float window plane + sum row + row-cache + current row + copied kernel.
        return checked(((long)rows * width * 16)
            + (3L * width * 4 * sizeof(float))
            + ((long)kernelWeights * sizeof(float)));
    }

    /// <summary>Per-worker scratch for the oil-paint ring and its histogram state. The result band is
    /// accounted separately by the Neighborhood adapter.</summary>
    internal static long OilPaintPlanScratchBytes(int width, int radius, int levels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(levels);
        var window = checked(2 * radius + 1);
        var windowPixels = checked((long)window * width);
        var rgbaFloats = checked(windowPixels * 4 * sizeof(float));
        var packedFloats = checked(windowPixels * sizeof(float));
        var bins = windowPixels;
        var output = checked((long)width * 4 * sizeof(float));
        var histogram = checked(4L * levels * sizeof(int));
        var bases = checked((long)window * sizeof(int));
        return checked(rgbaFloats + packedFloats + bins + output + histogram + bases);
    }

    /// <summary>Per-worker row ring and lookup tables used by bilateral filtering. The result band is accounted
    /// separately by the Neighborhood adapter.</summary>
    internal static long BilateralPlanScratchBytes(int width, int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        var window = checked(2 * radius + 1);
        var stride = checked((long)width * 4);
        var rowRing = checked((long)window * stride * sizeof(float));
        var output = checked(stride * sizeof(float));
        var spatial = checked((long)window * window * sizeof(float));
        const long rangeTableBytes = 512L * sizeof(float);
        return checked(rowRing + output + spatial + rangeTableBytes);
    }

    /// <summary>Per-worker scratch for the plan adapter's median result. The returned band buffer is
    /// accounted separately by <see cref="PlanOps.Neighborhood"/>.</summary>
    internal static long MedianPlanScratchBytes(int width, WorkingFormat format, int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        var side = checked(2 * radius + 1);
        var stride = checked((long)width * 4);

        if (radius == 1)
            return checked(4L * stride * sizeof(float));

        if (format == WorkingFormat.Rgba8)
        {
            // Sliding histogram: side × 256 column counts, one 256-bin histogram, one output byte row
            // and side source rows in the worker's byte window.
            return checked(((long)side * 256 * sizeof(int))
                + (256L * sizeof(int))
                + (stride * sizeof(byte))
                + ((long)side * stride * sizeof(byte)));
        }

        // Wider formats use a float ring, row + output buffers, a side² sort window and row load markers.
        return checked(((long)side * stride * sizeof(float))
            + ((long)2 * stride * sizeof(float))
            + ((long)side * side * sizeof(float))
            + ((long)side * sizeof(int)));
    }

    /// <summary>
    /// Temporary workspace for a morphology plan step. Radius one uses the streaming 3×3 kernel; larger radii
    /// compose two sliding passes and two transposes, so four full window buffers can be simultaneously live.
    /// Opening/closing retains the first morphology result while the second runs.
    /// </summary>
    internal static long MorphPlanWorkspaceBytes(int width, int rows, WorkingFormat format, int radius,
        Morphology kind)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);

        var bytesPerPixel = format.BytesPerPixel();
        var frameBytes = checked((long)width * rows * bytesPerPixel);
        var strideFloats = checked((long)width * 4);

        long primitiveScratch;
        if (radius == 1)
        {
            // Morph3x3Into: three cached source rows, one source row and one output row, all float RGBA.
            primitiveScratch = checked(5L * strideFloats * sizeof(float));
        }
        else
        {
            var window = checked((radius * 2) + 1);
            static long SlideScratchFloats(int rowWidth, int window, int radius)
            {
                var paddedWidth = checked(rowWidth + (radius * 2));
                var blocks = checked(((paddedWidth + window - 1) / window) * window);
                // SlideRows: row + output (4W each), and padded/prefix/suffix (4*blocks each).
                return checked((8L * rowWidth) + (12L * blocks));
            }

            // Morph transposes between passes: the second SlideRows sees the original band height as its row width.
            var floats = Math.Max(SlideScratchFloats(width, window, radius),
                SlideScratchFloats(rows, window, radius));
            primitiveScratch = checked(floats * sizeof(float));
        }

        var primitivePeak = radius == 1
            ? checked(frameBytes + primitiveScratch)
            : checked((4L * frameBytes) + primitiveScratch);

        if (kind is Morphology.Erode or Morphology.Dilate)
            return primitivePeak;

        // Open/Close keep the first morphology result while the second morphology runs. TopHat/BlackHat
        // subsequently hold the opened/closed result and Difference's destination plus three float rows.
        var combinedPeak = radius == 1
            ? checked((2L * frameBytes) + primitiveScratch)
            : checked((5L * frameBytes) + primitiveScratch);
        // Difference allocates exactly three float RGBA rows per active worker (left, right and output).
        // strideFloats is already width * 4, so multiplying it by 12 counted four times the live row arrays.
        var differencePeak = checked((2L * frameBytes) + (3L * strideFloats * sizeof(float)));
        return Math.Max(combinedPeak, differencePeak);
    }

    /// <summary>Per-channel clamped difference: source − opened, or closed − source.</summary>
    private static WorkingBuffer Difference(PixelView source, PixelView other, bool subtractOpened, IPixelPool? pool)
    {
        var width = source.Width;
        var destination = WorkingBuffer.Rent(width, source.Height, source.Format, pool);

        RowParallel.For(width, source.Height, (start, end) =>
        {
            var left = new float[width * 4];
            var right = new float[width * 4];
            var output = new float[width * 4];

            for (var y = start; y < end; y++)
            {
                Pixels.ReadRowRaw(source.Row(y), width, source.Format, left);
                Pixels.ReadRowRaw(other.Row(y), width, source.Format, right);

                for (var i = 0; i < width * 4; i += 4)
                {
                    for (var c = 0; c < 3; c++)
                    {
                        output[i + c] = subtractOpened
                            ? MathF.Max(0f, left[i + c] - right[i + c])
                            : MathF.Max(0f, right[i + c] - left[i + c]);
                    }

                    output[i + 3] = left[i + 3];
                }

                Pixels.WriteRowRaw(output, width, source.Format, destination.View.Row(y));
            }
        });

        return destination;
    }

    /// <summary>
    /// One separable pass: sliding minimum or maximum along each row, edges replicated, by van Herk and Gil-Werman.
    /// </summary>
    /// <remarks>
    /// The row is padded to a whole number of windows, then two sweeps are enough: a prefix running within each
    /// block and a suffix running back through it. The answer for a window is the combination of the suffix that
    /// starts in it and the prefix that ends in it — O(1) per pixel, no queue, no branches inside the pixel loop.
    /// A monotonic deque does the same job and was tried first; it was four times as long and wrong in six places.
    /// </remarks>
    private static WorkingBuffer SlideRows(PixelView source, int radius, bool minimum, IPixelPool? pool)
    {
        var width = source.Width;
        var height = source.Height;
        var window = (radius * 2) + 1;
        var paddedWidth = width + (radius * 2);
        var blocks = ((paddedWidth + window - 1) / window) * window;
        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);

        RowParallel.For(width, height, (start, end) =>
        {
            var row = new float[width * 4];
            var padded = new float[blocks * 4];
            var prefix = new float[blocks * 4];
            var suffix = new float[blocks * 4];
            var output = new float[width * 4];

            for (var y = start; y < end; y++)
            {
                Pixels.ReadRowRaw(source.Row(y), width, source.Format, row);

                // Replicate the edges, then keep replicating to fill the last partial block.
                for (var x = 0; x < blocks; x++)
                {
                    var from = Math.Clamp(x - radius, 0, width - 1);
                    for (var c = 0; c < 4; c++)
                        padded[(x * 4) + c] = row[(from * 4) + c];
                }

                for (var block = 0; block < blocks; block += window)
                {
                    for (var c = 0; c < 4; c++)
                    {
                        var running = padded[(block * 4) + c];
                        for (var k = 0; k < window; k++)
                        {
                            var value = padded[((block + k) * 4) + c];
                            running = minimum ? MathF.Min(running, value) : MathF.Max(running, value);
                            prefix[((block + k) * 4) + c] = running;
                        }

                        running = padded[((block + window - 1) * 4) + c];
                        for (var k = window - 1; k >= 0; k--)
                        {
                            var value = padded[((block + k) * 4) + c];
                            running = minimum ? MathF.Min(running, value) : MathF.Max(running, value);
                            suffix[((block + k) * 4) + c] = running;
                        }
                    }
                }

                for (var x = 0; x < width; x++)
                {
                    var tail = x + window - 1;
                    for (var c = 0; c < 4; c++)
                    {
                        var left = suffix[(x * 4) + c];
                        var right = prefix[(tail * 4) + c];
                        output[(x * 4) + c] = minimum ? MathF.Min(left, right) : MathF.Max(left, right);
                    }
                }

                Pixels.WriteRowRaw(output, width, source.Format, destination.View.Row(y));
            }
        });

        return destination;
    }

    /// <summary>
    /// Laplacian of the luma, absolute value: the second derivative, so a ramp reads zero and an edge reads a peak.
    /// </summary>
    /// <remarks>
    /// The 3×3 kernel is <c>[0 1 0; 1 −4 1; 0 1 0]</c> applied to BT.601 (or BT.709) luma; the result is <c>|∇²L|</c>
    /// with no scaling, so a unit step edge reads 1.0 after clamping. Edges replicate. There is a naive reference in
    /// the tests, and the two are compared byte for byte — a signed kernel is exactly where an off-by-one in the
    /// absolute value would hide.
    /// </remarks>
    /// <param name="source">The pixels.</param>
    /// <param name="bt709">Use BT.709 luma instead of BT.601.</param>
    /// <param name="pool">Where the destination is rented.</param>
    public static WorkingBuffer Laplacian(PixelView source, bool bt709 = false, IPixelPool? pool = null)
    {
        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        var (lr, lg, lb) = bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);

        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);
        var view = destination.View;

        RowParallel.For(width, height, (start, end) =>
        {
            var row = new float[stride];
            var outputRow = new float[stride];
            var luma = new float[3 * width];
            var computed = start - 2;

            void EnsureLuma(int y)
            {
                for (var current = computed + 1; current <= y; current++)
                {
                    var clamped = Math.Clamp(current, 0, height - 1);
                    Pixels.ReadRowRaw(source.Row(clamped), width, source.Format, row);
                    var target = luma.AsSpan((current % 3 + 3) % 3 * width, width);
                    for (var x = 0; x < width; x++)
                    {
                        var o = x * 4;
                        target[x] = (row[o] * lr) + (row[o + 1] * lg) + (row[o + 2] * lb);
                    }
                }

                computed = Math.Max(computed, y);
            }

            for (var y = start; y < end; y++)
            {
                EnsureLuma(y + 1);

                var top = luma.AsSpan(((y - 1) % 3 + 3) % 3 * width, width);
                var middle = luma.AsSpan((y % 3) * width, width);
                var bottom = luma.AsSpan(((y + 1) % 3) * width, width);

                Pixels.ReadRowRaw(source.Row(y), width, source.Format, row);

                for (var x = 0; x < width; x++)
                {
                    var left = Math.Clamp(x - 1, 0, width - 1);
                    var right = Math.Clamp(x + 1, 0, width - 1);

                    var value = (4f * middle[x]) - (middle[left] + middle[right] + top[x] + bottom[x]);
                    var magnitude = MathF.Abs(value);
                    if (magnitude > 1f)
                        magnitude = 1f;

                    var o = x * 4;
                    outputRow[o] = magnitude;
                    outputRow[o + 1] = magnitude;
                    outputRow[o + 2] = magnitude;
                    outputRow[o + 3] = row[o + 3];
                }

                Pixels.WriteRowRaw(outputRow, width, source.Format, view.Row(y));
            }
        });

        return destination;
    }

    /// <summary>
    /// 3×3 convolution on the colour channels; alpha is preserved. Edges replicate. The kernel is applied to
    /// straight colour (a sharpen or emboss kernel is defined on values, not on premultiplied coverage).
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="kernel">Nine weights, row-major.</param>
    /// <param name="bias">Added after the convolution, in sample units (0.5 = half range).</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentException">The kernel is not nine values.</exception>
    public static WorkingBuffer Convolve3x3(PixelView source, ReadOnlySpan<float> kernel, float bias = 0f,
        IPixelPool? pool = null)
    {
        var destination = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        Convolve3x3Into(source, destination.View, 0, source.Height, 0, kernel, bias);
        return destination;
    }

    /// <summary>
    /// A 3×3 convolution into a destination the caller owns. <paramref name="source"/> is the window, which may
    /// carry a halo row above and below; <paramref name="sourceRowOffset"/> is where the produced rows start.
    /// </summary>
    internal static void Convolve3x3Into(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, ReadOnlySpan<float> kernel, float bias, int firstOutput = 0, int outputColumns = 0,
        int destinationX = 0)
    {
        if (kernel.Length != 9)
            throw new ArgumentException("A 3×3 kernel needs nine weights.", nameof(kernel));

        var weights = kernel.ToArray();
        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        if (outputColumns <= 0) outputColumns = width - firstOutput;
        var endX = firstOutput + outputColumns;

        // Parallel over rows when called on the whole image; from inside a band the outer loop has the machine
        // saturated and RowParallel runs this inline. Each worker needs its own three-row ring and cursor.
        if (RowParallel.IsInline(width, rows))
        {
            RowParallel.NoteInline();
            Convolve3x3Rows(source, destination, width, height, stride, sourceRowOffset, destinationY,
                firstOutput, endX, outputColumns, destinationX, weights, bias, 0, rows);
            return;
        }
        Convolve3x3Parallel(source, destination, width, height, stride, sourceRowOffset, destinationY,
            firstOutput, endX, outputColumns, destinationX, weights, bias, rows);
    }

    private static void Convolve3x3Parallel(PixelView source, PixelView destination, int width, int height,
        int stride, int sourceRowOffset, int destinationY, int firstOutput, int endX, int outputColumns,
        int destinationX, float[] weights, float bias, int rows)
    {
        RowParallel.For(width, rows, (startRow, endRow) => Convolve3x3Rows(source, destination, width, height,
            stride, sourceRowOffset, destinationY, firstOutput, endX, outputColumns, destinationX, weights, bias,
            startRow, endRow));
    }

    private static void Convolve3x3Rows(PixelView source, PixelView destination, int width, int height, int stride,
        int sourceRowOffset, int destinationY, int firstOutput, int endX, int outputColumns, int destinationX,
        float[] weights, float bias, int startRow, int endRow)
    {
        var scratch = FloatScratch.Rent(4 * stride);
        try
        {
            var outputBase = 3 * stride;
            var computed = sourceRowOffset + startRow - 2;

            void EnsureRow(int y)
            {
                for (var current = computed + 1; current <= y; current++)
                    Pixels.ReadRowRaw(source.Row(Math.Clamp(current, 0, height - 1)), width, source.Format,
                        scratch.AsSpan((current % 3 + 3) % 3 * stride, stride));
                computed = Math.Max(computed, y);
            }

            for (var y = sourceRowOffset + startRow; y < sourceRowOffset + endRow; y++)
            {
                EnsureRow(Math.Min(y + 1, height - 1));
                var top = (Math.Max(y - 1, 0) % 3) * stride;
                var middle = (y % 3) * stride;
                var bottom = (Math.Min(y + 1, height - 1) % 3) * stride;

                for (var x = firstOutput; x < endX; x++)
                {
                    var left = Math.Clamp(x - 1, 0, width - 1) * 4;
                    var centre = x * 4;
                    var right = Math.Clamp(x + 1, 0, width - 1) * 4;

                    for (var c = 0; c < 3; c++)
                    {
                        var sum = weights[0] * scratch[top + left + c] + weights[1] * scratch[top + centre + c] + weights[2] * scratch[top + right + c]
                                  + weights[3] * scratch[middle + left + c] + weights[4] * scratch[middle + centre + c] + weights[5] * scratch[middle + right + c]
                                  + weights[6] * scratch[bottom + left + c] + weights[7] * scratch[bottom + centre + c] + weights[8] * scratch[bottom + right + c];
                        scratch[outputBase + centre + c] = sum + bias;
                    }

                    scratch[outputBase + centre + 3] = scratch[middle + centre + 3];
                }

                Pixels.WriteRowRaw(scratch.AsSpan(outputBase + firstOutput * 4, outputColumns * 4), outputColumns,
                    source.Format, destination.Row(destinationY + y - sourceRowOffset)
                        .Slice(destinationX * source.Format.BytesPerPixel(), outputColumns * source.Format.BytesPerPixel()));
            }
        }
        finally
        {
            FloatScratch.Return(scratch);
        }
    }

    /// <summary>Emboss: a relief kernel with a mid-grey offset, so flat areas become grey and edges stand out.</summary>
    /// <param name="source">The pixels.</param>
    /// <param name="strength">Multiplier on the kernel; 1 is the classic relief.</param>
    /// <param name="pool">Where the destination is rented.</param>
    public static WorkingBuffer Emboss(PixelView source, float strength = 1f, IPixelPool? pool = null)
    {
        var destination = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        EmbossInto(source, destination.View, 0, source.Height, 0, strength);
        return destination;
    }

    /// <summary>Emboss into a destination the caller owns; see <see cref="Convolve3x3Into"/> for the window rules.</summary>
    internal static void EmbossInto(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, float strength = 1f, int firstOutput = 0, int outputColumns = 0,
        int destinationX = 0)
    {
        // Sum zero (flat areas go to the bias) with a diagonal gradient.
        Span<float> kernel = stackalloc float[9]
        {
            -2f * strength, -1f * strength, 0f,
            -1f * strength, 0f, 1f * strength,
            0f, 1f * strength, 2f * strength,
        };

        Convolve3x3Into(source, destination, destinationY, rows, sourceRowOffset, kernel, 0.5f,
            firstOutput, outputColumns, destinationX);
    }

    /// <summary>
    /// Unsharp mask: <c>src + amount · (src - blur(src))</c>. Alpha comes from the source, not from the
    /// difference, so sharpening cannot change coverage.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="amount">Strength; 0.5 is a typical web default.</param>
    /// <param name="sigma">Blur sigma used to build the mask.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sigma"/> is not finite and positive.</exception>
    public static WorkingBuffer Sharpen(PixelView source, float amount = 0.5f, float sigma = 1f,
        IPixelPool? pool = null) =>
        SharpenWithTable(source, amount, sigma, TwoInputLut.SharpenTable(amount), pool);

    /// <summary>
    /// The same operator with the combine table supplied, so a banded caller can build it once for the whole step
    /// instead of once per band. <see cref="PlanOps"/> passes a table it owns; the public overload builds one per
    /// call, which is right for a single whole-image run.
    /// </summary>
    internal static WorkingBuffer SharpenWithTable(PixelView source, float amount, float sigma,
        Lazy<byte[]> table, IPixelPool? pool)
    {
        // The blurred frame becomes the destination: the combine reads and writes the same row, one pixel at a
        // time, so writing it back in place costs no extra frame. It used to rent a second full-size buffer for
        // the result — at 7680x4320 that is 126.6 MiB for nothing.
        var destination = GaussianBlur(source, sigma, pool);

        // Byte-domain combine for Rgba8. The float path converts both rows to floats and back for a three-term
        // lerp, which at 1920x1080 cost more than the blur it follows: 13.7 ms of the operator's 24.3. A 64K table
        // over (source byte, blurred byte) computes the identical expression — same float ops, same rounding — so
        // the output bytes cannot move.
        if (TwoInputLut.Applies(source, destination.View))
        {
            CombineRgba8(source, destination.View, table);
            return destination;
        }

        var width = source.Width;
        var stride = width * 4;
        var height = source.Height;

        // Rows are independent, so this loop is the whole cost left after the blur: at 1920x1080 the combine ran
        // on one thread for 100 ms while the blur took 26.
        if (RowParallel.IsInline(width, height))
        {
            RowParallel.NoteInline();
            SharpenRows(source, destination.View, amount, 0, height);
            return destination;
        }
        SharpenParallel(source, destination.View, amount, width, height);

        return destination;
    }

    private static void SharpenParallel(PixelView source, PixelView destination, float amount, int width, int height)
    {
        RowParallel.For(width, height,
            (start, end) => SharpenRows(source, destination, amount, start, end));
    }

    /// <summary>Writes sharpen's output rows straight into the destination: blur the window rows into the
    /// destination, then combine with the original source rows in place. The blur uses the execution lease's
    /// float scratch instead of a band-sized temporary buffer, and the 64 KiB combine table is used when it was
    /// prepared for a large image even if a narrow owner window is below the table floor.</summary>
    internal static void SharpenInto(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceOffset, float amount, Lazy<byte[]> table, float[] kernel,
        int firstOutput = 0, int outputColumns = 0, int destinationX = 0)
    {
        if (rows == 0) return;
        if (outputColumns <= 0) outputColumns = source.Width - firstOutput;
        SeparableInto(source, kernel, destination, destinationY, rows, sourceOffset, null, 0, 0, 0, 0,
            source.Width, source.Height, firstOutput, outputColumns, destinationX);
        if (source.Format == WorkingFormat.Rgba8 && destination.Format == WorkingFormat.Rgba8 &&
            (table.IsValueCreated || (long)source.Width * source.Height >= TwoInputLut.PixelFloor))
        {
            TwoInputLut.ApplyColumns(table.Value, source, sourceOffset, firstOutput, destination, destinationY,
                destinationX, rows, outputColumns);
            return;
        }
        SharpenRowsColumns(source, sourceOffset, firstOutput, destination, destinationY, destinationX, rows,
            outputColumns, amount);
    }

    private static void SharpenRowsColumns(PixelView source, int sourceY, int firstOutput, PixelView destination,
        int destinationY, int destinationX, int rows, int outputColumns, float amount)
    {
        var stride = outputColumns * 4;
        var pixelBytes = source.Format.BytesPerPixel();
        var scratch = FloatScratch.Rent(3 * stride);
        try
        {
            var sourceRow = scratch.AsSpan(0, stride);
            var blurredRow = scratch.AsSpan(stride, stride);
            var output = scratch.AsSpan(2 * stride, stride);
            for (var y = 0; y < rows; y++)
            {
                var srcRow = source.Row(sourceY + y).Slice(firstOutput * pixelBytes, outputColumns * pixelBytes);
                var dstRow = destination.Row(destinationY + y).Slice(destinationX * pixelBytes, outputColumns * pixelBytes);
                Pixels.ReadRowRaw(srcRow, outputColumns, source.Format, sourceRow);
                Pixels.ReadRowRaw(dstRow, outputColumns, destination.Format, blurredRow);
                for (var i = 0; i < stride; i += 4)
                {
                    output[i] = sourceRow[i] + amount * (sourceRow[i] - blurredRow[i]);
                    output[i + 1] = sourceRow[i + 1] + amount * (sourceRow[i + 1] - blurredRow[i + 1]);
                    output[i + 2] = sourceRow[i + 2] + amount * (sourceRow[i + 2] - blurredRow[i + 2]);
                    output[i + 3] = sourceRow[i + 3];
                }
                Pixels.WriteRowRaw(output, outputColumns, destination.Format, dstRow);
            }
        }
        finally
        {
            FloatScratch.Return(scratch);
        }
    }

    private static void SharpenRows(PixelView source, PixelView blurred, float amount, int start, int end)
    {
        var width = source.Width;
        var stride = width * 4;
        var scratch = FloatScratch.Rent(3 * stride);
        try
        {
            var sourceRow = scratch.AsSpan(0, stride);
            var blurredRow = scratch.AsSpan(stride, stride);
            var output = scratch.AsSpan(2 * stride, stride);
            for (var y = start; y < end; y++)
            {
                Pixels.ReadRowRaw(source.Row(y), width, source.Format, sourceRow);
                Pixels.ReadRowRaw(blurred.Row(y), width, source.Format, blurredRow);

                for (var i = 0; i < stride; i += 4)
                {
                    output[i] = sourceRow[i] + amount * (sourceRow[i] - blurredRow[i]);
                    output[i + 1] = sourceRow[i + 1] + amount * (sourceRow[i + 1] - blurredRow[i + 1]);
                    output[i + 2] = sourceRow[i + 2] + amount * (sourceRow[i + 2] - blurredRow[i + 2]);
                    output[i + 3] = sourceRow[i + 3];
                }

                Pixels.WriteRowRaw(output, width, source.Format, blurred.Row(y));
            }
        }
        finally
        {
            FloatScratch.Return(scratch);
        }
    }

    /// <summary>
    /// Gaussian sharpen as a single convolution: a negative Gaussian shell around a boosted centre,
    /// <c>(1 + amount)·δ − amount·g</c>. Algebraically the same operator as <see cref="Sharpen"/>, but the two
    /// kernels are combined first, so edges are clamped once instead of twice and the pass count is one.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="amount">Strength; 0 is identity.</param>
    /// <param name="sigma">Sigma of the Gaussian shell.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sigma"/> is not finite and positive.</exception>
    public static WorkingBuffer GaussianSharpen(PixelView source, float amount = 0.5f, float sigma = 1f,
        IPixelPool? pool = null)
    {
        if (!(sigma > 0f) || float.IsInfinity(sigma))
            throw new ArgumentOutOfRangeException(nameof(sigma), sigma, "Sigma must be finite and greater than 0.");

        var radius = Math.Max(1, (int)MathF.Ceiling(3f * sigma));
        var side = radius * 2 + 1;

        var gaussian = new float[side];
        var sum = 0f;
        for (var i = -radius; i <= radius; i++)
        {
            var weight = MathF.Exp(-(i * i) / (2f * sigma * sigma));
            gaussian[i + radius] = weight;
            sum += weight;
        }

        for (var i = 0; i < side; i++)
            gaussian[i] /= sum;

        var kernel = new float[side * side];
        for (var ky = 0; ky < side; ky++)
        {
            for (var kx = 0; kx < side; kx++)
                kernel[ky * side + kx] = -amount * gaussian[ky] * gaussian[kx];
        }

        // The centre tap carries the impulse that the negative shell is subtracted from; the kernel sums to
        // one, so a flat region comes back unchanged.
        kernel[radius * side + radius] = 1f + amount - amount * gaussian[radius] * gaussian[radius];

        return Convolve2D(source, kernel, radius, pool);
    }

    /// <summary>
    /// Full 2-D convolution in premultiplied space with replicated edges. Alpha is copied from the centre
    /// pixel rather than filtered: a negative lobe would otherwise make coverage go negative and clamp to a
    /// translucent halo.
    /// </summary>
    private static WorkingBuffer Convolve2D(PixelView source, float[] kernel, int radius, IPixelPool? pool)
    {
        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        var side = radius * 2 + 1;

        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);
        var view = destination.View;

        // Row bands, each with its own ring of source rows. This is the shared path behind GaussianSharpen,
        // emboss and every other 2D kernel, and it was serial: sharpen on a real 1080p photo took 282 ms,
        // almost all of it in one core stepping 81 taps per pixel.
        RowParallel.For(width, height, (start, end) =>
        {
        // FloatScratch, not `new`: the audit caught these three per worker per call (81 taps at 1080p is
        // 311 KB, bokeh r6 is 449 KB, times 16 workers, every call). FloatScratch is thread-local and reuses
        // the buffer, which is the whole point of it existing. Every region read below is written first —
        // `rows` by EnsureRow up to `computed`, `acc` by Array.Clear, `output` completely.
        var rows = FloatScratch.Rent(side * stride);
        var output = FloatScratch.Rent(stride);
        var acc = FloatScratch.Rent(stride);
        var computed = start - 1;

        void EnsureRow(int y)
        {
            for (var current = computed + 1; current <= y; current++)
            {
                Pixels.ReadRowPremultiplied(source.Row(current), width, source.Format,
                    rows.AsSpan((current % side) * stride, stride));
            }

            computed = Math.Max(computed, y);
        }

        try
        {
        EnsureRow(Math.Min(start + radius, height - 1));
        for (var y = start; y < end; y++)
        {
            EnsureRow(Math.Min(y + radius, height - 1));
            var centre = rows.AsSpan((y % side) * stride, stride);

            // Shifted-row accumulation, same as the bokeh path: a tap is one shift for the whole row, so the
            // row clamp is hoisted to one per tap and the horizontal shift becomes a vector multiply-add of
            // eight floats. Taps are still visited in ky-major / kx-minor order, so every lane sees the same
            // additions in the same order and the result is bit-identical.
            Array.Clear(acc, 0, stride);

            for (var ky = 0; ky < side; ky++)
            {
                var sy = Math.Clamp(y + ky - radius, 0, height - 1);
                var src = rows.AsSpan((sy % side) * stride, stride);
                var kernelRow = ky * side;

                for (var kx = 0; kx < side; kx++)
                {
                    var weight = kernel[kernelRow + kx];
                    var shift = (kx - radius) * 4;
                    var lo = Math.Max(0, shift);
                    var hi = Math.Min(stride, stride + shift);
                    var j = lo;

                    var wv = Vector256.Create(weight);
                    for (; j + 8 <= hi; j += 8)
                    {
                        var a = Vector256.LoadUnsafe(ref acc[j]);
                        var b = Vector256.LoadUnsafe(ref src[j - shift]);
                        (a + b * wv).StoreUnsafe(ref acc[j]);
                    }

                    for (; j < hi; j++)
                        acc[j] += src[j - shift] * weight;
                }
            }

            // Alpha is carried through untouched, exactly as before — the accumulator also summed the alpha
            // lane, so it has to be overwritten from the centre row rather than written out.
            for (var j = 0; j < stride; j++)
                output[j] = acc[j];
            for (var x = 0; x < width; x++)
                output[x * 4 + 3] = centre[x * 4 + 3];

            // Pixels within `radius` of either side had clamped taps, which the shifted adds skipped.
            for (var x = 0; x < width; x++)
            {
                if (x >= radius && x + radius <= width - 1)
                    continue;

                float sumR = 0f, sumG = 0f, sumB = 0f;
                for (var ky = 0; ky < side; ky++)
                {
                    var sy = Math.Clamp(y + ky - radius, 0, height - 1);
                    var row = rows.AsSpan((sy % side) * stride, stride);
                    var kernelRow = ky * side;
                    for (var kx = 0; kx < side; kx++)
                    {
                        var weight = kernel[kernelRow + kx];
                        var sx = Math.Clamp(x + kx - radius, 0, width - 1) * 4;
                        sumR += weight * row[sx];
                        sumG += weight * row[sx + 1];
                        sumB += weight * row[sx + 2];
                    }
                }

                var offset = x * 4;
                output[offset] = sumR;
                output[offset + 1] = sumG;
                output[offset + 2] = sumB;
            }

            Pixels.WriteRowUnpremultiplied(output, width, source.Format, view.Row(y));
        }
        }
        finally
        {
            FloatScratch.Return(rows);
            FloatScratch.Return(output);
            FloatScratch.Return(acc);
        }
        });

        return destination;
    }

    /// <summary>
    /// Motion blur: averages samples along a line at <paramref name="angleDegrees"/>. Sampling is nearest
    /// (no resampling filter), which is what a real shutter smear looks like at this scale.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="length">Number of samples along the line; 1 is a no-op.</param>
    /// <param name="angleDegrees">0 = horizontal, 90 = vertical.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is not positive.</exception>
    public static WorkingBuffer MotionBlur(PixelView source, int length = 9, float angleDegrees = 0f,
        IPixelPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        if (length == 1)
            return Geometry.Transforms.Copy(source, pool);

        var radians = angleDegrees * MathF.PI / 180f;
        var dx = MathF.Cos(radians);
        var dy = MathF.Sin(radians);
        var half = (length - 1) / 2f;

        var offsets = new (int Dx, int Dy)[length];
        for (var i = 0; i < length; i++)
        {
            var t = i - half;
            offsets[i] = ((int)MathF.Round(t * dx), (int)MathF.Round(t * dy));
        }

        return AverageOffsets(source, offsets, pool);
    }

    /// <summary>
    /// Bokeh blur: averages every pixel inside a disc of <paramref name="radius"/>, the shape a wide-open
    /// aperture produces. Unlike a box blur the corners of the bounding square are excluded.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="radius"/> is not positive.</exception>
    public static WorkingBuffer BokehBlur(PixelView source, int radius = 4, IPixelPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);

        var offsets = new List<(int Dx, int Dy)>((2 * radius + 1) * (2 * radius + 1));
        var squared = radius * radius;
        for (var dy = -radius; dy <= radius; dy++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                if (dx * dx + dy * dy <= squared)
                    offsets.Add((dx, dy));
            }
        }

        return AverageOffsets(source, CollectionsMarshal.AsSpan(offsets), pool);
    }

    /// <summary>
    /// Pixelates: each <paramref name="blockSize"/> square becomes its own average. Averaging happens in
    /// premultiplied space so a transparent pixel cannot drag the block's colour toward black; the block is
    /// then written flat, which is what makes the mosaic look blocky rather than blurred.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="blockSize">Edge length of a block, in pixels; 1 is a copy.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="blockSize"/> is not positive.</exception>
    public static WorkingBuffer Pixelate(PixelView source, int blockSize, IPixelPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        if (blockSize == 1)
            return Geometry.Transforms.Copy(source, pool);

        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        var columns = (width + blockSize - 1) / blockSize;

        if (source.Format == WorkingFormat.Rgba8)
            return PixelateRgba8(source, blockSize, pool);

        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);
        var view = destination.View;

        // Two things made this 6x slower than the oracle (14.56 ms against 2.26 ms at 1080p):
        //
        //   * `column = x / blockSize` in the inner loop — one integer division per pixel, two million of
        //     them. Walking block-major removes it, and each accumulator still sees its samples in the same
        //     row-major order, so every sum is bit-identical.
        //   * the whole thing ran on one thread. Block rows are independent, so bands cannot change a byte.
        var blockRows = (height + blockSize - 1) / blockSize;
        try
        {
        RowParallel.ForBands(blockRows, (firstBand, lastBand) =>
        {
            // Rented, not allocated: one set per worker per call, and at 1920 px that was ~1 MiB of float
            // scratch per call (measured: 1007 KiB/op against the oracle's 35). The contents are cleared below
            // over the range actually used, so a larger rented buffer is harmless. Protect the first rent too:
            // subsequent rent failures must not strand earlier buffers in the shared pool.
            float[]? sums = null;
            float[]? row = null;
            float[]? output = null;
            try
            {
                sums = ArrayPool<float>.Shared.Rent(columns * 4);
                row = ArrayPool<float>.Shared.Rent(stride);
                output = ArrayPool<float>.Shared.Rent(stride);
                for (var band = firstBand; band < lastBand; band++)
            {
                var top = band * blockSize;
                var bottom = Math.Min(top + blockSize, height);
                var count = bottom - top;
                Array.Clear(sums, 0, columns * 4);

                for (var y = top; y < bottom; y++)
                {
                    Pixels.ReadRowPremultiplied(source.Row(y), width, source.Format, row);
                    var x = 0;
                    for (var column = 0; column < columns; column++)
                    {
                        var columnEnd = Math.Min(x + blockSize, width);
                        var source4 = column * 4;
                        for (; x < columnEnd; x++)
                        {
                            var offset = x * 4;
                            sums[source4] += row[offset];
                            sums[source4 + 1] += row[offset + 1];
                            sums[source4 + 2] += row[offset + 2];
                            sums[source4 + 3] += row[offset + 3];
                        }
                    }
                }

                Array.Clear(output, 0, stride);
                for (var column = 0; column < columns; column++)
                {
                    var source4 = column * 4;
                    var alphaSum = sums[source4 + 3];
                    var inverse = alphaSum > 0f ? 1f / alphaSum : 0f;
                    var r = sums[source4] * inverse;
                    var g = sums[source4 + 1] * inverse;
                    var b = sums[source4 + 2] * inverse;
                    var a = alphaSum / count;

                    var start = column * blockSize;
                    var endColumn = Math.Min(start + blockSize, width);
                    for (var x = start; x < endColumn; x++)
                    {
                        var offset = x * 4;
                        output[offset] = r;
                        output[offset + 1] = g;
                        output[offset + 2] = b;
                        output[offset + 3] = a;
                    }
                }

                for (var y = top; y < bottom; y++)
                    Pixels.WriteRowRaw(output, width, source.Format, view.Row(y));
            }
            }
            finally
            {
                if (output is not null) ArrayPool<float>.Shared.Return(output);
                if (row is not null) ArrayPool<float>.Shared.Return(row);
                if (sums is not null) ArrayPool<float>.Shared.Return(sums);
            }
            });
            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Rgba8 fast path: integers all the way. The generic path converts every row to float, un-premultiplies,
    /// averages, then converts back — two full-row float passes per block row plus a divide per pixel. A block
    /// only needs a sum, so this accumulates <c>c × a</c> in <c>long</c>, divides twice per block, and writes the
    /// block back as one 32-bit value per pixel. No float, no per-pixel division.
    /// </summary>
    /// <remarks>
    /// Alpha is averaged over the block's <em>area</em>. The generic path divides by the block height, which is
    /// only correct when every sample is 0 or 255; a uniform alpha of 128 has to come back as 128.
    /// </remarks>
    private static WorkingBuffer PixelateRgba8(PixelView source, int blockSize, IPixelPool? pool)
    {
        var width = source.Width;
        var height = source.Height;
        var columns = (width + blockSize - 1) / blockSize;
        var blockRows = (height + blockSize - 1) / blockSize;

        var destination = WorkingBuffer.Rent(width, height, WorkingFormat.Rgba8, pool);
        var view = destination.View;

        try
        {
        RowParallel.ForBands(blockRows, (firstBand, lastBand) =>
        {
            var sums = ArrayPool<long>.Shared.Rent(columns * 4);
            try
            {
                for (var band = firstBand; band < lastBand; band++)
                {
                    var top = band * blockSize;
                    var bottom = Math.Min(top + blockSize, height);
                    var rows = bottom - top;
                    Array.Clear(sums, 0, columns * 4);

                    for (var y = top; y < bottom; y++)
                    {
                        var row = source.Row(y);
                        var x = 0;
                        for (var column = 0; column < columns; column++)
                        {
                            var end = Math.Min(x + blockSize, width);
                            var at = column * 4;
                            for (; x < end; x++)
                            {
                                // One 32-bit read instead of four byte reads, unpacked in the same byte order, so
                                // the sums are bit-identical. Measured 1.14x on this pass at 640x360
                                // (`pixelate-ablate`, three runs of seven interleaved rounds). A vector fill of the
                                // block value was tried and lost 12%: at twelve pixels a block the vector path
                                // covers three stores per row and pays the tail branch.
                                var pixel = Unsafe.ReadUnaligned<uint>(ref row[x * 4]);
                                var a = pixel >> 24;
                                sums[at] += (pixel & 0xFF) * a;
                                sums[at + 1] += ((pixel >> 8) & 0xFF) * a;
                                sums[at + 2] += ((pixel >> 16) & 0xFF) * a;
                                sums[at + 3] += a;
                            }
                        }
                    }

                    for (var column = 0; column < columns; column++)
                    {
                        var at = column * 4;
                        var alphaSum = sums[at + 3];
                        var start = column * blockSize;
                        var end = Math.Min(start + blockSize, width);
                        var area = (long)(end - start) * rows;

                        uint r = 0, g = 0, b = 0;
                        if (alphaSum > 0)
                        {
                            // Round-half-up. It cannot be bit-identical to the float path this replaced: when a
                            // block mean lands exactly on x.5 the float path's own error decides the direction, so
                            // about 1% of pixels come out one LSB apart (measured, see known-gaps). Using
                            // (2·sum + d) / (2·d) instead was tried and changed nothing — the difference is the
                            // float error, not odd/even parity.
                            var half = alphaSum / 2;
                            r = (uint)((sums[at] + half) / alphaSum);
                            g = (uint)((sums[at + 1] + half) / alphaSum);
                            b = (uint)((sums[at + 2] + half) / alphaSum);
                        }

                        var a8 = (uint)((alphaSum + (area / 2)) / area);
                        var packed = r | (g << 8) | (b << 16) | (a8 << 24);

                        for (var y = top; y < bottom; y++)
                        {
                            var row = view.Row(y);
                            for (var x = start; x < end; x++)
                                Unsafe.WriteUnaligned(ref row[x * 4], packed);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<long>.Shared.Return(sums);
            }
            });
            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Radial darkening: nothing at the centre, full <paramref name="strength"/> from <paramref name="radius"/>
    /// out to the corners, smoothstep in between. Distances are normalised by the half-diagonal, so the
    /// falloff is independent of the aspect ratio.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="radius">Where the falloff starts, as a fraction of the half-diagonal (0..1).</param>
    /// <param name="strength">How far the corners are darkened, 0..1.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException">The radius or strength is outside 0..1.</exception>
    public static WorkingBuffer Vignette(PixelView source, float radius = 0.75f, float strength = 1f,
        IPixelPool? pool = null)
    {
        if (!(radius > 0f) || radius > 1f)
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "Radius must be in (0, 1].");
        if (!(strength >= 0f) || strength > 1f)
            throw new ArgumentOutOfRangeException(nameof(strength), strength, "Strength must be in [0, 1].");

        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        var centreX = width * 0.5f;
        var centreY = height * 0.5f;
        var halfDiagonal = MathF.Sqrt(centreX * centreX + centreY * centreY);
        var span = MathF.Max(1f - radius, 1e-6f);

        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);

        RowParallel.For(width, height, (start, end) =>
        {
        var row = FloatScratch.Rent(stride);
        try
        {
        for (var y = start; y < end; y++)
        {
            Pixels.ReadRowRaw(source.Row(y), width, source.Format, row);
            var dy = (y + 0.5f - centreY) / halfDiagonal;

            for (var x = 0; x < width; x++)
            {
                var dx = (x + 0.5f - centreX) / halfDiagonal;
                var distance = MathF.Sqrt(dx * dx + dy * dy);
                var t = Math.Clamp((distance - radius) / span, 0f, 1f);
                var shade = 1f - strength * (t * t * (3f - 2f * t));

                var offset = x * 4;
                row[offset] *= shade;
                row[offset + 1] *= shade;
                row[offset + 2] *= shade;
            }

            Pixels.WriteRowRaw(row, width, source.Format, destination.View.Row(y));
        }
        }
        finally
        {
            FloatScratch.Return(row);
        }
        });

        return destination;
    }

    /// <summary>
    /// Glow: extract everything brighter than <paramref name="threshold"/>, blur it, add it back. The mask is
    /// built with alpha so the blur spreads a soft halo instead of a hard-edged copy of the highlights.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="threshold">Luma above which a pixel contributes, 0..1.</param>
    /// <param name="sigma">Blur sigma of the halo.</param>
    /// <param name="amount">How much of the halo is added.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException">The threshold is outside 0..1, sigma is not positive, or
    /// the amount is negative.</exception>
    public static WorkingBuffer Glow(PixelView source, float threshold = 0.7f, float sigma = 8f, float amount = 0.6f,
        IPixelPool? pool = null)
    {
        if (!(threshold >= 0f) || threshold > 1f)
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "Threshold must be in [0, 1].");
        if (!(sigma > 0f) || float.IsInfinity(sigma))
            throw new ArgumentOutOfRangeException(nameof(sigma), sigma, "Sigma must be finite and greater than 0.");
        ArgumentOutOfRangeException.ThrowIfNegative(amount);

        var width = source.Width;
        var stride = width * 4;
        using var highlights = WorkingBuffer.Rent(width, source.Height, source.Format, null);

        RowParallel.For(width, source.Height, (start, end) =>
        {
        var row = FloatScratch.Rent(stride);
        try
        {
        for (var y = start; y < end; y++)
        {
            Pixels.ReadRowRaw(source.Row(y), width, source.Format, row);
            for (var x = 0; x < width; x++)
            {
                var offset = x * 4;
                var luma = 0.299f * row[offset] + 0.587f * row[offset + 1] + 0.114f * row[offset + 2];
                if (luma > threshold)
                {
                    row[offset + 3] = 1f;
                }
                else
                {
                    row[offset] = 0f;
                    row[offset + 1] = 0f;
                    row[offset + 2] = 0f;
                    row[offset + 3] = 0f;
                }
            }

            Pixels.WriteRowRaw(row, width, source.Format, highlights.View.Row(y));
        }
        }
        finally
        {
            FloatScratch.Return(row);
        }
        });

        using var halo = GaussianBlur(highlights.View, sigma, null);

        var destination = WorkingBuffer.Rent(width, source.Height, source.Format, pool);

        // Same shape as the sharpen combine: two rows in, one clamped sum out. A 64K table over the two byte
        // samples computes the identical expression, so the round trip through floats buys nothing.
        if (TwoInputLut.Applies(source, halo.View))
        {
            TwoInputLut.Apply(TwoInputLut.GlowTable(amount).Value, source, halo.View, destination.View);
            return destination;
        }

        RowParallel.For(width, source.Height, (start, end) =>
        {
        var row = FloatScratch.Rent(stride);
        var glowRow = FloatScratch.Rent(stride);
        try
        {
        for (var y = start; y < end; y++)
        {
            Pixels.ReadRowRaw(source.Row(y), width, source.Format, row);
            Pixels.ReadRowRaw(halo.View.Row(y), width, source.Format, glowRow);

            for (var x = 0; x < width; x++)
            {
                var offset = x * 4;
                row[offset] = Math.Clamp(row[offset] + glowRow[offset] * amount, 0f, 1f);
                row[offset + 1] = Math.Clamp(row[offset + 1] + glowRow[offset + 1] * amount, 0f, 1f);
                row[offset + 2] = Math.Clamp(row[offset + 2] + glowRow[offset + 2] * amount, 0f, 1f);
            }

            Pixels.WriteRowRaw(row, width, source.Format, destination.View.Row(y));
        }
        }
        finally
        {
            FloatScratch.Return(row);
            FloatScratch.Return(glowRow);
        }
        });

        return destination;
    }

    /// <summary>Uniform average over a set of integer offsets, in premultiplied space, edges replicated.</summary>
    private static WorkingBuffer AverageOffsets(PixelView source, ReadOnlySpan<(int Dx, int Dy)> offsets,
        IPixelPool? pool)
    {
        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;

        // A ReadOnlySpan cannot be captured by a lambda, so the offset list is copied once. It is a few
        // hundred tuples, against 2 M pixels of work.
        var offsetList = offsets.ToArray();

        var maxDy = 0;
        var maxDx = 0;
        foreach (var offset in offsetList)
        {
            maxDy = Math.Max(maxDy, Math.Abs(offset.Dy));
            maxDx = Math.Max(maxDx, Math.Abs(offset.Dx));
        }

        var window = maxDy * 2 + 1;
        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);
        var view = destination.View;

        // Same treatment as Convolve2D: the ring is a row cache, so each band keeps its own and the per-pixel
        // sum is untouched. Bokeh is the heaviest operator in the library (a disc of 169 taps at radius 6) and
        // was running on one core: 533 ms on a real 1080p photo.
        RowParallel.For(width, height, (start, end) =>
        {
        var rows = FloatScratch.Rent(window * stride);
        var output = FloatScratch.Rent(stride);
        var acc = FloatScratch.Rent(stride);
        var computed = start - 1;

        void EnsureRow(int y)
        {
            for (var current = computed + 1; current <= y; current++)
            {
                Pixels.ReadRowPremultiplied(source.Row(current), width, source.Format,
                    rows.AsSpan((current % window) * stride, stride));
            }

            computed = Math.Max(computed, y);
        }

        try
        {
        EnsureRow(Math.Min(start + maxDy, height - 1));
        for (var y = start; y < end; y++)
        {
            EnsureRow(Math.Min(y + maxDy, height - 1));

            // Shifted-row accumulation instead of per-pixel taps. Every tap is the same shift for the whole
            // row, so the row clamp is hoisted to one per tap (not one per pixel per tap) and the horizontal
            // shift becomes a plain vector add eight floats at a time. Each lane still visits the taps in
            // offsetList order, so the sum — and therefore the byte — is unchanged.
            Array.Clear(acc, 0, stride);

            foreach (var (dx, dy) in offsetList)
            {
                var sy = Math.Clamp(y + dy, 0, height - 1);
                var src = rows.AsSpan((sy % window) * stride, stride);
                var shift = dx * 4;

                // acc[j] += src[j - shift]; only the j where the source stays inside the row.
                var lo = Math.Max(0, shift);
                var hi = Math.Min(stride, stride + shift);
                var j = lo;
                for (; j + 8 <= hi; j += 8)
                {
                    var a = Vector256.LoadUnsafe(ref acc[j]);
                    var b = Vector256.LoadUnsafe(ref src[j - shift]);
                    (a + b).StoreUnsafe(ref acc[j]);
                }

                for (; j < hi; j++)
                    acc[j] += src[j - shift];
            }

            // Unpremultiplied write happens later, so this stays premultiplied: exactly what the old code
            // stored in `output` before WriteRowUnpremultiplied.
            var scale = 1f / offsetList.Length;
            for (var j = 0; j < stride; j++)
                output[j] = acc[j] * scale;

            // Pixels within maxDx of either side had at least one tap clamped, which the shifted adds above
            // deliberately skipped. They are a fraction of a percent of the row; recompute them exactly.
            for (var x = 0; x < width; x++)
            {
                if (x >= maxDx && x + maxDx <= width - 1)
                    continue;

                float sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                foreach (var (dx, dy) in offsetList)
                {
                    var sy = Math.Clamp(y + dy, 0, height - 1);
                    var sx = Math.Clamp(x + dx, 0, width - 1);
                    var index = (sy % window) * stride + sx * 4;
                    sumR += rows[index];
                    sumG += rows[index + 1];
                    sumB += rows[index + 2];
                    sumA += rows[index + 3];
                }

                var o = x * 4;
                output[o] = sumR * scale;
                output[o + 1] = sumG * scale;
                output[o + 2] = sumB * scale;
                output[o + 3] = sumA * scale;
            }

            Pixels.WriteRowUnpremultiplied(output, width, source.Format, view.Row(y));
        }
        }
        finally
        {
            FloatScratch.Return(rows);
            FloatScratch.Return(output);
            FloatScratch.Return(acc);
        }
        });

        return destination;
    }

}
