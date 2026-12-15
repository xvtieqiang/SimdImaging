using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Color;

/// <summary>
/// The geometry and colour of a planar YCbCr surface, as the decoder reported it. Kept separate from
/// <see cref="ImageDescriptor"/> because the conversion needs the numbers, not the memory.
/// <para>
/// Row strides are counted in samples, not bytes, because that is the unit the conversion indexes with. A
/// stride of zero means tight; a larger stride lets a decoder's padded planes convert in place, with no copy
/// into a tight buffer first.
/// </para>
/// </summary>
public readonly struct YuvLayout
{
    /// <summary>Creates a layout whose planes are tight.</summary>
    public YuvLayout(
        int width, int height, int chromaWidth, int chromaHeight,
        int chromaSubsamplingX, int chromaSubsamplingY, int bitDepth,
        MediaMatrixCoefficients matrix, bool fullRange, MediaChromaLocation chroma)
        : this(width, height, chromaWidth, chromaHeight, chromaSubsamplingX, chromaSubsamplingY, bitDepth,
            matrix, fullRange, chroma, 0, 0)
    {
    }

    /// <summary>Creates a layout whose planes may be padded.</summary>
    /// <param name="lumaRowStride">Samples between the start of consecutive luma rows; zero means
    /// <paramref name="width"/>.</param>
    /// <param name="chromaRowStride">Samples between the start of consecutive chroma rows; zero means
    /// <paramref name="chromaWidth"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">A stride is smaller than the row it carries.</exception>
    public YuvLayout(
        int width, int height, int chromaWidth, int chromaHeight,
        int chromaSubsamplingX, int chromaSubsamplingY, int bitDepth,
        MediaMatrixCoefficients matrix, bool fullRange, MediaChromaLocation chroma,
        int lumaRowStride, int chromaRowStride)
        : this(width, height, chromaWidth, chromaHeight, chromaSubsamplingX, chromaSubsamplingY, bitDepth,
            matrix, fullRange, chroma, lumaRowStride, chromaRowStride, 1, 0, 0)
    {
    }

    /// <summary>Creates a layout that may also interleave Cb and Cr in one chroma plane.</summary>
    /// <param name="chromaRowStride">Rows between chroma rows, counted in component pairs: for a semi-planar
    /// plane this is pairs, for a planar one it is samples.</param>
    /// <param name="chromaComponentStride">Distance between consecutive samples of the same chroma component:
    /// 1 for planar, 2 for an interleaved CbCr / CrCb pair, 4 for a packed 4:2:2 group (Y Cb Y Cr).</param>
    /// <param name="cbOffset">Index of Cb inside the first pair.</param>
    /// <param name="crOffset">Index of Cr inside the first pair.</param>
    /// <exception cref="ArgumentOutOfRangeException">A stride or offset is out of range.</exception>
    public YuvLayout(
        int width, int height, int chromaWidth, int chromaHeight,
        int chromaSubsamplingX, int chromaSubsamplingY, int bitDepth,
        MediaMatrixCoefficients matrix, bool fullRange, MediaChromaLocation chroma,
        int lumaRowStride, int chromaRowStride,
        int chromaComponentStride, int cbOffset, int crOffset)
        : this(width, height, chromaWidth, chromaHeight, chromaSubsamplingX, chromaSubsamplingY, bitDepth,
            matrix, fullRange, chroma, lumaRowStride, chromaRowStride, chromaComponentStride, cbOffset, crOffset,
            lumaComponentStride: 1, lumaOffset: 0)
    {
    }

    /// <summary>Creates a layout whose luma samples are interleaved with the chroma groups.</summary>
    /// <param name="lumaComponentStride">Distance between consecutive luma samples of one row: 1 when luma has
    /// its own plane, 2 for a packed 4:2:2 group.</param>
    /// <param name="lumaOffset">Index of the row's first luma sample: 0 for YUY2, 1 for UYVY.</param>
    /// <exception cref="ArgumentOutOfRangeException">A stride or offset is out of range.</exception>
    public YuvLayout(
        int width, int height, int chromaWidth, int chromaHeight,
        int chromaSubsamplingX, int chromaSubsamplingY, int bitDepth,
        MediaMatrixCoefficients matrix, bool fullRange, MediaChromaLocation chroma,
        int lumaRowStride, int chromaRowStride,
        int chromaComponentStride, int cbOffset, int crOffset,
        int lumaComponentStride, int lumaOffset,
        int cbRowStride = 0, int crRowStride = 0,
        BitAlignment alignment = BitAlignment.LeastSignificant,
        SampleEndianness endianness = SampleEndianness.LittleEndian,
        int containerBits = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chromaWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chromaHeight);
        if (chromaSubsamplingX is not (1 or 2) || chromaSubsamplingY is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(chromaSubsamplingX),
                "Only 4:4:4, 4:2:2 and 4:2:0 are supported by this conversion.");
        if (chromaWidth != (width + chromaSubsamplingX - 1) / chromaSubsamplingX
            || chromaHeight != (height + chromaSubsamplingY - 1) / chromaSubsamplingY)
            throw new ArgumentException("Chroma dimensions must be the ceiling-divided luma dimensions.", nameof(chromaWidth));
        if (bitDepth is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(bitDepth), bitDepth, "Bit depth must be 1..16.");
        if (containerBits == 0) containerBits = bitDepth <= 8 ? 8 : 16;
        if (containerBits is not (8 or 16) || bitDepth > containerBits)
            throw new ArgumentOutOfRangeException(nameof(containerBits), containerBits,
                "YCbCr samples use an 8- or 16-bit container at least as wide as the valid depth.");
        if (containerBits == 8 && (alignment != BitAlignment.LeastSignificant
            || endianness != SampleEndianness.LittleEndian))
            throw new ArgumentException("8-bit samples are always least-significant and little-endian.");
        if (bitDepth == containerBits && alignment != BitAlignment.LeastSignificant)
            throw new ArgumentException("A full-width sample cannot be most-significant aligned.", nameof(alignment));
        if (chroma is MediaChromaLocation.Center or MediaChromaLocation.Top or MediaChromaLocation.Bottom)
            throw new NotSupportedException(
                $"Chroma siting {chroma} needs filtered phase-aware upsampling; nearest conversion supports Left and TopLeft.");
        ArgumentOutOfRangeException.ThrowIfNegative(lumaRowStride);
        ArgumentOutOfRangeException.ThrowIfNegative(chromaRowStride);
        ArgumentOutOfRangeException.ThrowIfNegative(cbRowStride);
        ArgumentOutOfRangeException.ThrowIfNegative(crRowStride);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lumaComponentStride);
        ArgumentOutOfRangeException.ThrowIfNegative(lumaOffset);
        if (chromaComponentStride is not (1 or 2 or 4))
            throw new ArgumentOutOfRangeException(nameof(chromaComponentStride), chromaComponentStride,
                "Chroma components are in separate planes (1), interleaved as a pair (2), or one pair per " +
                "packed 4:2:2 group (4).");
        if (cbOffset < 0 || cbOffset >= chromaComponentStride
            || crOffset < 0 || crOffset >= chromaComponentStride)
            throw new ArgumentOutOfRangeException(nameof(cbOffset),
                $"An offset must lie inside one chroma pair of {chromaComponentStride} samples.");
        if (chromaComponentStride > 1 && cbOffset == crOffset)
            throw new ArgumentOutOfRangeException(nameof(crOffset),
                "In an interleaved chroma pair Cb and Cr must occupy different positions.");
        if (lumaRowStride != 0 && lumaRowStride < width)
            throw new ArgumentOutOfRangeException(nameof(lumaRowStride), lumaRowStride,
                $"A luma row is {width} samples wide; a smaller stride would overlap rows.");
        var effectiveLumaStride = lumaRowStride == 0 ? width : lumaRowStride;
        if ((long)lumaOffset + (long)(width - 1) * lumaComponentStride >= effectiveLumaStride)
            throw new ArgumentOutOfRangeException(nameof(lumaComponentStride), lumaComponentStride,
                $"The last luma sample of a {width}-sample row at offset {lumaOffset} does not fit a " +
                $"{effectiveLumaStride}-sample row stride.");
        if (chromaRowStride != 0 && chromaRowStride < chromaWidth)
            throw new ArgumentOutOfRangeException(nameof(chromaRowStride), chromaRowStride,
                $"A chroma row is {chromaWidth} samples wide; a smaller stride would overlap rows.");

        var effectiveChromaStride = chromaRowStride == 0 ? chromaWidth : chromaRowStride;
        var effectiveCbStride = cbRowStride == 0 ? effectiveChromaStride : cbRowStride;
        var effectiveCrStride = crRowStride == 0 ? effectiveChromaStride : crRowStride;
        if (effectiveCbStride < chromaWidth || effectiveCrStride < chromaWidth)
            throw new ArgumentOutOfRangeException(nameof(cbRowStride), "A chroma stride cannot be smaller than its row.");

        Width = width;
        Height = height;
        ChromaWidth = chromaWidth;
        ChromaHeight = chromaHeight;
        ChromaSubsamplingX = chromaSubsamplingX;
        ChromaSubsamplingY = chromaSubsamplingY;
        BitDepth = bitDepth;
        Matrix = matrix;
        FullRange = fullRange;
        Chroma = chroma;
        LumaRowStride = lumaRowStride == 0 ? width : lumaRowStride;
        ChromaRowStride = chromaRowStride == 0 ? chromaWidth : chromaRowStride;
        CbRowStride = effectiveCbStride;
        CrRowStride = effectiveCrStride;
        ChromaComponentStride = chromaComponentStride;
        CbOffset = cbOffset;
        CrOffset = crOffset;
        LumaComponentStride = lumaComponentStride;
        LumaOffset = lumaOffset;
        Alignment = alignment;
        Endianness = endianness;
        ContainerBits = containerBits;
    }

    /// <summary>Luma width.</summary>
    public int Width { get; }

    /// <summary>Luma height.</summary>
    public int Height { get; }

    /// <summary>Chroma width.</summary>
    public int ChromaWidth { get; }

    /// <summary>Chroma height.</summary>
    public int ChromaHeight { get; }

    /// <summary>Horizontal chroma subsampling: 1 for 4:4:4, 2 for 4:2:0 and 4:2:2.</summary>
    public int ChromaSubsamplingX { get; }

    /// <summary>Vertical chroma subsampling: 1 for 4:4:4 and 4:2:2, 2 for 4:2:0.</summary>
    public int ChromaSubsamplingY { get; }

    /// <summary>Valid bits per sample; samples are carried in 16-bit words.</summary>
    public int BitDepth { get; }

    /// <summary>YCbCr matrix coefficients.</summary>
    public MediaMatrixCoefficients Matrix { get; }

    /// <summary>True for full range, false for the video range.</summary>
    public bool FullRange { get; }

    /// <summary>Chroma siting.</summary>
    public MediaChromaLocation Chroma { get; }

    /// <summary>Samples between the start of consecutive luma rows. At least <see cref="Width"/>.</summary>
    public int LumaRowStride { get; }

    /// <summary>Samples between the start of consecutive chroma rows. At least <see cref="ChromaWidth"/>.</summary>
    public int ChromaRowStride { get; }

    /// <summary>Samples between Cb rows. It may differ from <see cref="CrRowStride"/> for planar input.</summary>
    public int CbRowStride { get; }

    /// <summary>Samples between Cr rows. It may differ from <see cref="CbRowStride"/> for planar input.</summary>
    public int CrRowStride { get; }

    /// <summary>Where valid bits sit in each sample container.</summary>
    public BitAlignment Alignment { get; }

    /// <summary>Byte order of each sample container.</summary>
    public SampleEndianness Endianness { get; }

    /// <summary>Bits occupied by each sample container.</summary>
    public int ContainerBits { get; }

    /// <summary>Samples a luma plane needs: the last row's payload included, trailing padding excluded.</summary>
    public long RequiredLumaSamples =>
        (long)LumaRowStride * (Height - 1) + (long)(Width - 1) * LumaComponentStride + LumaOffset + 1;

    /// <summary>Samples a chroma plane needs, by the same rule as <see cref="RequiredLumaSamples"/>.</summary>
    public long RequiredChromaSamples => Math.Max(
        (long)CbRowStride * (ChromaHeight - 1) + ChromaWidth,
        (long)CrRowStride * (ChromaHeight - 1) + ChromaWidth);

    /// <summary>Distance in samples between two samples of the same chroma component: 1 for planar, 2 for a
    /// semi-planar interleaved pair, 4 for a packed 4:2:2 group.</summary>
    public int ChromaComponentStride { get; }

    /// <summary>Position of Cb inside the first chroma pair; zero for a planar layout.</summary>
    public int CbOffset { get; }

    /// <summary>Position of Cr inside the first chroma pair; zero for a planar layout.</summary>
    public int CrOffset { get; }

    /// <summary>Distance in samples between consecutive luma samples of one row: 1 when luma has its own plane,
    /// 2 when it shares a packed 4:2:2 group with the chroma pair.</summary>
    public int LumaComponentStride { get; }

    /// <summary>Position of the row's first luma sample: 0 for YUY2, 1 for UYVY, 0 when luma has its own plane.</summary>
    public int LumaOffset { get; }

    private long ChromaSpanSamples(int offset, int rowStride) =>
        (long)rowStride * (ChromaHeight - 1) * ChromaComponentStride
        + (ChromaWidth - 1) * ChromaComponentStride + offset + 1;

    /// <summary>Length the Cb view must have; equal to <see cref="RequiredChromaSamples"/> when planar.</summary>
    public long RequiredCbSamples => ChromaSpanSamples(CbOffset, CbRowStride);

    /// <summary>Length the Cr view must have; one more than <see cref="RequiredCbSamples"/> for NV12/NV21.</summary>
    public long RequiredCrSamples => ChromaSpanSamples(CrOffset, CrRowStride);

    /// <summary>True when chroma carries less resolution than luma.</summary>
    public bool IsSubsampled => ChromaSubsamplingX != 1 || ChromaSubsamplingY != 1;
}

/// <summary>
/// YCbCr to RGB, by the H.273 matrix the source declared.
/// <para>
/// The conversion refuses a matrix it does not implement rather than falling back to BT.709: a wrong matrix
/// produces a plausible-looking image with the wrong colours, which is the failure this contract exists to
/// prevent. Chroma is upsampled nearest-neighbour and the report records it, because upsampling cannot restore
/// chroma resolution that was never stored.
/// </para>
/// <para>
/// <b>Arithmetic.</b> Scalar double, four pixels per <c>Vector256&lt;double&gt;</c> lane group, and the two
/// paths evaluate the same expression tree in the same order — no reciprocal hoisting, no fused multiply-add,
/// no reassociation, nothing reduced across lanes. IEEE-754 double arithmetic is exact per operation, so a
/// lane's result is bit-for-bit the scalar result; the vector path is a width, not a second formula. That is
/// why the tier matrix can be checked by comparing bytes instead of tolerances.
/// </para>
/// </summary>
public static class YuvConversion
{
    /// <summary>
    /// Test hook: forces the scalar twin. It is also the path a machine without AVX2 executes, so it is live
    /// code rather than a benchmark-only branch.
    /// </summary>
    internal static bool ForceScalar;

    /// <summary>Converts planar YCbCr into an RGBA working buffer.</summary>
    /// <param name="y">Luma samples, row-major. Padded rows are addressed by <see cref="YuvLayout.LumaRowStride"/>.</param>
    /// <param name="cb">Blue-difference chroma, row-major. Padded rows are addressed by
    /// <see cref="YuvLayout.ChromaRowStride"/>.</param>
    /// <param name="cr">Red-difference chroma, same size as <paramref name="cb"/>.</param>
    /// <param name="layout">Geometry and colour as the decoder reported them.</param>
    /// <param name="destination">The working buffer to fill; must be Rgba8 or Rgba16.</param>
    /// <param name="policy">What the caller authorised losing.</param>
    /// <returns>What the conversion gave up.</returns>
    /// <exception cref="NotSupportedException">The matrix is not one this implementation applies.</exception>
    /// <exception cref="ArgumentException">A plane is too short for the layout.</exception>
    /// <exception cref="ConversionNotAllowedException">The conversion would lose something the policy does not
    /// authorise.</exception>
    public static ConversionReport ToRgba(
        ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> cb, ReadOnlySpan<ushort> cr,
        in YuvLayout layout, PixelView destination, ConversionPolicy policy)
    {
        if (destination.Format is not (WorkingFormat.Rgba8 or WorkingFormat.Rgba16))
            throw new ArgumentException("YCbCr converts to Rgba8 or Rgba16.", nameof(destination));
        if (y.Length < layout.RequiredLumaSamples)
            throw new ArgumentException($"The luma plane needs {layout.RequiredLumaSamples} samples.", nameof(y));
        if (cb.Length < layout.RequiredCbSamples)
            throw new ArgumentException($"The Cb view needs {layout.RequiredCbSamples} samples.", nameof(cb));
        if (cr.Length < layout.RequiredCrSamples)
            throw new ArgumentException($"The Cr view needs {layout.RequiredCrSamples} samples.", nameof(cr));
        if (layout.Width > destination.Width || layout.Height > destination.Height)
            throw new ArgumentException("The destination is smaller than the luma plane.", nameof(destination));

        var losses = new List<ConversionLoss>(4);
        var (kr, kb) = ResolveMatrix(layout.Matrix, policy, losses);

        if (layout.IsSubsampled)
        {
            Require(policy, ConversionPolicy.AllowChromaResample,
                new ConversionLoss(ConversionLossKind.ChromaResample,
                    layout.ChromaSubsamplingX * layout.ChromaSubsamplingY, 1,
                    $"{layout.ChromaSubsamplingX}x{layout.ChromaSubsamplingY} chroma upsampled to 4:4:4"));
            losses.Add(new ConversionLoss(ConversionLossKind.ChromaResample,
                layout.ChromaSubsamplingX * layout.ChromaSubsamplingY, 1,
                $"chroma upsampled {layout.ChromaSubsamplingX}x{layout.ChromaSubsamplingY} to 4:4:4"));
        }

        if (!layout.FullRange)
        {
            losses.Add(new ConversionLoss(ConversionLossKind.Range, 0, 1,
                $"limited range ({layout.BitDepth} bit) expanded to full"));
        }

        if (destination.Format == WorkingFormat.Rgba8 && layout.BitDepth > 8)
        {
            Require(policy, ConversionPolicy.AllowBitDepthReduction,
                new ConversionLoss(ConversionLossKind.BitDepth, layout.BitDepth, 8, "samples narrowed to 8 bits"));
            losses.Add(new ConversionLoss(ConversionLossKind.BitDepth, layout.BitDepth, 8, "samples narrowed to 8 bits"));
        }

        var tone = new RangeMap(layout, destination.Format == WorkingFormat.Rgba8);
        var useVector = !ForceScalar && Vector256.IsHardwareAccelerated && layout.Width >= 4
            && layout.Alignment == BitAlignment.LeastSignificant
            && layout.Endianness == SampleEndianness.LittleEndian;

        if (layout.Height > 1)
            ConvertRows(y, cb, cr, layout, destination, kr, kb, tone, useVector);
        else
            ConvertRange(y, cb, cr, layout, destination, kr, kb, tone, useVector, 0, layout.Height);

        return new ConversionReport(losses);
    }

    /// <summary>
    /// Splits the rows across workers, because a frame pump's consumer is one thread and the conversion was the
    /// last serial stage in it. Rows are independent, so the split cannot change a byte; <c>RowParallel.For</c>
    /// runs the body inline when the caller is already inside a band and below 64 K pixels.
    /// </summary>
    /// <remarks>
    /// The three planes are pinned for exactly the length of the synchronous loop and re-wrapped inside the body:
    /// <see cref="ReadOnlySpan{T}"/> cannot be captured by the delegate, and nothing outlives the loop, so no
    /// pointer escapes this method.
    /// </remarks>
    private static unsafe void ConvertRows(
        ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> cb, ReadOnlySpan<ushort> cr,
        in YuvLayout layout, PixelView destination, double kr, double kb, in RangeMap tone, bool useVector)
    {
        fixed (ushort* yp = y)
        fixed (ushort* cbp = cb)
        fixed (ushort* crp = cr)
        {
            var yLength = y.Length;
            var cbLength = cb.Length;
            var crLength = cr.Length;
            var geometry = layout;
            var toneMap = tone;
            // The compiler refuses to capture a `fixed` local in a lambda; a plain address value is fine, and
            // the pin above still owns the lifetime.
            var yAddress = (nint)yp;
            var cbAddress = (nint)cbp;
            var crAddress = (nint)crp;

            RowParallel.For(layout.Width, layout.Height, (start, end) => ConvertRange(
                new ReadOnlySpan<ushort>((ushort*)yAddress, yLength),
                new ReadOnlySpan<ushort>((ushort*)cbAddress, cbLength),
                new ReadOnlySpan<ushort>((ushort*)crAddress, crLength),
                geometry, destination, kr, kb, toneMap, useVector, start, end));
        }
    }

    private static void ConvertRange(
        ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> cb, ReadOnlySpan<ushort> cr,
        in YuvLayout layout, PixelView destination, double kr, double kb, in RangeMap tone, bool useVector,
        int rowStart, int rowEnd)
    {
        if (useVector)
            ToRgbaVector(y, cb, cr, layout, destination, kr, kb, tone, rowStart, rowEnd);
        else
            ToRgbaScalar(y, cb, cr, layout, destination, kr, kb, tone, rowStart, rowEnd);
    }

    /// <summary>The sample range and output width, resolved once per conversion.</summary>
    private readonly struct RangeMap
    {
        internal RangeMap(in YuvLayout layout, bool toBytes)
        {
            var maxValue = (1 << layout.BitDepth) - 1;
            LumaOffset = layout.FullRange ? 0.0 : 16 << (layout.BitDepth - 8);
            LumaScale = layout.FullRange ? (double)maxValue : 219 << (layout.BitDepth - 8);
            ChromaCenter = layout.FullRange ? 1 << (layout.BitDepth - 1) : 128 << (layout.BitDepth - 8);
            ChromaScale = layout.FullRange ? (double)maxValue : 224 << (layout.BitDepth - 8);
            ToBytes = toBytes;
            MaxOut = toBytes ? 255 : 65535;
        }

        internal double LumaOffset { get; }

        internal double LumaScale { get; }

        /// <summary>Integer, because the scalar path subtracts it from a <c>ushort</c> in int arithmetic.</summary>
        internal int ChromaCenter { get; }

        internal double ChromaScale { get; }

        internal bool ToBytes { get; }

        internal int MaxOut { get; }
    }

    private static void ToRgbaScalar(
        ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> cb, ReadOnlySpan<ushort> cr,
        in YuvLayout layout, PixelView destination, double kr, double kb, in RangeMap tone,
        int rowStart, int rowEnd)
    {
        for (var row = rowStart; row < rowEnd; row++)
        {
            var destinationRow = destination.Row(row);
            var lumaRow = row * layout.LumaRowStride;
            var chromaY = row / layout.ChromaSubsamplingY;
            var chromaRowCb = chromaY * layout.CbRowStride * layout.ChromaComponentStride;
            var chromaRowCr = chromaY * layout.CrRowStride * layout.ChromaComponentStride;

            for (var x = 0; x < layout.Width; x++)
                ConvertPixel(y, cb, cr, lumaRow, chromaRowCb, chromaRowCr, x, layout, kr, kb, tone, destinationRow);
        }
    }

    /// <summary>
    /// Four pixels per iteration. Every lane evaluates exactly what <see cref="ConvertPixel"/> evaluates, so the
    /// two produce the same bytes; the tail of a row whose width is not a multiple of four goes through
    /// <see cref="ConvertPixel"/> itself rather than a second copy of the formula.
    /// </summary>
    private static void ToRgbaVector(
        ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> cb, ReadOnlySpan<ushort> cr,
        in YuvLayout layout, PixelView destination, double kr, double kb, in RangeMap tone,
        int rowStart, int rowEnd)
    {
        var sx = layout.ChromaSubsamplingX;
        var sy = layout.ChromaSubsamplingY;
        var stride = layout.ChromaComponentStride;

        var vLumaOffset = Vector256.Create(tone.LumaOffset);
        var vLumaScale = Vector256.Create(tone.LumaScale);
        var vChromaCenter = Vector256.Create((double)tone.ChromaCenter);
        var vChromaScale = Vector256.Create(tone.ChromaScale);
        var vMaxOut = Vector256.Create((double)tone.MaxOut);
        var vRv = Vector256.Create(2 * (1 - kr));
        var vBv = Vector256.Create(2 * (1 - kb));
        var vKr = Vector256.Create(kr);
        var vKb = Vector256.Create(kb);
        var vKg = Vector256.Create(1 - kr - kb);
        var vZero = Vector128<int>.Zero;
        var vMaxOutInt = Vector128.Create(tone.MaxOut);

        Span<int> rs = stackalloc int[4];
        Span<int> gs = stackalloc int[4];
        Span<int> bs = stackalloc int[4];

        for (var row = rowStart; row < rowEnd; row++)
        {
            var destinationRow = destination.Row(row);
            var lumaRow = row * layout.LumaRowStride;
            var chromaRowCb = row / sy * layout.CbRowStride * stride;
            var chromaRowCr = row / sy * layout.CrRowStride * stride;

            var x = 0;
            for (; x + 4 <= layout.Width; x += 4)
            {
                var lumaIndex = lumaRow + x * layout.LumaComponentStride + layout.LumaOffset;
                // A strided luma read takes eight consecutive samples to fill four lanes, so the last group of
                // a packed row can reach one sample past the plane. The scalar tail reads it instead.
                if (layout.LumaComponentStride != 1 && lumaIndex + 8 > y.Length)
                    break;

                var luma = Vector256.Divide(
                    Vector256.Subtract(Load4(y, lumaIndex, layout.LumaComponentStride), vLumaOffset), vLumaScale);
                var u = Vector256.Divide(
                    Vector256.Subtract(LoadChroma(cb, chromaRowCb, x, sx, stride, layout.CbOffset), vChromaCenter),
                    vChromaScale);
                var v = Vector256.Divide(
                    Vector256.Subtract(LoadChroma(cr, chromaRowCr, x, sx, stride, layout.CrOffset), vChromaCenter),
                    vChromaScale);

                var r = Vector256.Add(luma, Vector256.Multiply(vRv, v));
                var b = Vector256.Add(luma, Vector256.Multiply(vBv, u));
                var g = Vector256.Divide(
                    Vector256.Subtract(
                        Vector256.Subtract(luma, Vector256.Multiply(vKr, r)),
                        Vector256.Multiply(vKb, b)),
                    vKg);

                Quantize(Vector256.Multiply(r, vMaxOut), vZero, vMaxOutInt, rs);
                Quantize(Vector256.Multiply(g, vMaxOut), vZero, vMaxOutInt, gs);
                Quantize(Vector256.Multiply(b, vMaxOut), vZero, vMaxOutInt, bs);

                var offset = x * (tone.ToBytes ? 4 : 8);
                if (tone.ToBytes)
                {
                    for (var k = 0; k < 4; k++)
                    {
                        var o = offset + k * 4;
                        destinationRow[o] = (byte)rs[k];
                        destinationRow[o + 1] = (byte)gs[k];
                        destinationRow[o + 2] = (byte)bs[k];
                        destinationRow[o + 3] = 255;
                    }
                }
                else
                {
                    for (var k = 0; k < 4; k++)
                    {
                        var o = offset + k * 8;
                        WriteUInt16(destinationRow, o, (ushort)rs[k]);
                        WriteUInt16(destinationRow, o + 2, (ushort)gs[k]);
                        WriteUInt16(destinationRow, o + 4, (ushort)bs[k]);
                        WriteUInt16(destinationRow, o + 6, 65535);
                    }
                }
            }

            for (; x < layout.Width; x++)
                ConvertPixel(y, cb, cr, lumaRow, chromaRowCb, chromaRowCr, x, layout, kr, kb, tone, destinationRow);
        }
    }

    /// <summary>One pixel, the formula both paths answer to.</summary>
    private static void ConvertPixel(
        ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> cb, ReadOnlySpan<ushort> cr,
        int lumaRow, int chromaRowCb, int chromaRowCr, int x, in YuvLayout layout, double kr, double kb,
        in RangeMap tone, Span<byte> destinationRow)
    {
        var luma = (ReadSample(y, lumaRow + x * layout.LumaComponentStride + layout.LumaOffset, layout) - tone.LumaOffset)
            / tone.LumaScale;
        var chromaIndexCb = chromaRowCb
            + x / layout.ChromaSubsamplingX * layout.ChromaComponentStride;
        var chromaIndexCr = chromaRowCr
            + x / layout.ChromaSubsamplingX * layout.ChromaComponentStride;
        var u = (ReadSample(cb, chromaIndexCb + layout.CbOffset, layout) - tone.ChromaCenter) / tone.ChromaScale;
        var v = (ReadSample(cr, chromaIndexCr + layout.CrOffset, layout) - tone.ChromaCenter) / tone.ChromaScale;

        var r = luma + 2 * (1 - kr) * v;
        var b = luma + 2 * (1 - kb) * u;
        var g = (luma - kr * r - kb * b) / (1 - kr - kb);

        var offset = x * (tone.ToBytes ? 4 : 8);
        if (tone.ToBytes)
        {
            destinationRow[offset] = Quantize8(r, tone.MaxOut);
            destinationRow[offset + 1] = Quantize8(g, tone.MaxOut);
            destinationRow[offset + 2] = Quantize8(b, tone.MaxOut);
            destinationRow[offset + 3] = 255;
        }
        else
        {
            Write16(destinationRow, offset, r, tone.MaxOut);
            Write16(destinationRow, offset + 2, g, tone.MaxOut);
            Write16(destinationRow, offset + 4, b, tone.MaxOut);
            Write16(destinationRow, offset + 6, 1f, tone.MaxOut);
        }
    }

    /// <summary>Four consecutive luma samples as doubles. The two widening steps are exact: a 16-bit integer
    /// becomes a double without a rounding step, so the vector and scalar paths start from the same value.</summary>
    private static Vector256<double> Load4(ReadOnlySpan<ushort> plane, int index) =>
        ToDoubles(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(plane), (nuint)index));

    /// <summary>
    /// Four luma samples <paramref name="stride"/> apart. A stride of two is the packed 4:2:2 case: eight
    /// consecutive samples hold the four lanes, so the gather is a lane selection — no arithmetic moves.
    /// </summary>
    private static Vector256<double> Load4(ReadOnlySpan<ushort> plane, int index, int stride)
    {
        if (stride == 1)
            return Load4(plane, index);

        var eight = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(plane), (nuint)index);
        var lanes = Vector128.Shuffle(eight, Vector128.Create((ushort)0, 2, 4, 6, 0, 0, 0, 0));
        return ToDoubles(lanes);
    }

    /// <summary>The low four 16-bit samples as four doubles, widened twice so no rounding step is introduced.</summary>
    private static Vector256<double> ToDoubles(Vector128<ushort> samples)
    {
        var (low, high) = Vector128.Widen(Vector128.WidenLower(samples));
        return Vector256.ConvertToDouble(Vector256.Create(low, high).AsInt64());
    }

    /// <summary>
    /// The four chroma samples covering pixels <paramref name="x"/>..<paramref name="x"/>+3, in pixel order.
    /// A subsampled plane repeats a sample across the pixels it covers, which is the nearest-neighbour rule the
    /// scalar path applies one pixel at a time.
    /// </summary>
    private static Vector256<double> LoadChroma(
        ReadOnlySpan<ushort> plane, int chromaRow, int x, int sx, int stride, int offset)
    {
        var index = chromaRow + x / sx * stride + offset;
        if (sx == 1 && stride == 1)
            return Load4(plane, index);

        if (sx == 1)
        {
            // Interleaved 4:4:4: every other sample belongs to the other component.
            return Vector256.Create(
                (double)plane[index], (double)plane[index + 2],
                (double)plane[index + 4], (double)plane[index + 6]);
        }

        var first = (double)plane[index];
        var second = (double)plane[index + stride];
        return Vector256.Create(first, first, second, second);
    }

    /// <summary>
    /// Round to nearest-even, then clamp — the scalar path's order, because the two must agree on a value that
    /// lands exactly on a half.
    /// </summary>
    /// <remarks>
    /// <c>Avx.ConvertToVector128Int32</c> rounds with the current MXCSR mode, which is round-to-nearest-even, the
    /// same rule <see cref="Math.Round(double)"/> applies. It is reachable only from the vector path, which is
    /// entered only when <c>Vector256.IsHardwareAccelerated</c> holds, so AVX is present by construction.
    /// </remarks>
    private static void Quantize(
        Vector256<double> scaled, Vector128<int> zero, Vector128<int> maxOut, Span<int> lanes) =>
        Vector128.Max(Vector128.Min(Avx.ConvertToVector128Int32(scaled), maxOut), zero)
            .StoreUnsafe(ref lanes[0]);

    private static void WriteUInt16(Span<byte> row, int offset, ushort sample)
    {
        row[offset] = (byte)sample;
        row[offset + 1] = (byte)(sample >> 8);
    }

    /// <summary>
    /// Converts an RGBA working buffer into planar YCbCr — the inverse of <see cref="ToRgba"/>.
    /// </summary>
    /// <remarks>
    /// The same H.273 matrix, range and chroma geometry the import path reads are the ones written here, which
    /// is what makes a round trip meaningful: exporting to the layout the source declared and importing it back
    /// must return the same picture up to the rounding of one quantisation step.
    /// <para>
    /// Chroma is averaged over each subsampling block before quantisation. Nearest-neighbour downsampling would
    /// match the import path's nearest upsampling more cheaply, but it aliases: a 2x2 block would keep one
    /// sample and throw three away, and the error would land on edges where chroma changes fastest.
    /// </para>
    /// </remarks>
    /// <param name="source">The RGBA working buffer; Rgba8 or Rgba16.</param>
    /// <param name="layout">Geometry, depth, matrix and range to write.</param>
    /// <param name="y">Luma destination, addressed by <see cref="YuvLayout.LumaRowStride"/>.</param>
    /// <param name="cb">Cb destination, addressed by <see cref="YuvLayout.ChromaRowStride"/>.</param>
    /// <param name="cr">Cr destination; the same span as <paramref name="cb"/> for NV12/NV21.</param>
    /// <param name="policy">What the caller authorises losing.</param>
    /// <returns>What the conversion gave up.</returns>
    /// <exception cref="ArgumentException">The destination is smaller than the layout, or the source format is
    /// not Rgba8/Rgba16.</exception>
    /// <exception cref="NotSupportedException">The matrix is not one this implementation applies.</exception>
    /// <exception cref="ConversionNotAllowedException">The conversion would lose something the policy does not
    /// authorise.</exception>
    public static ConversionReport FromRgba(
        PixelView source, in YuvLayout layout, Span<byte> y, Span<byte> cb, Span<byte> cr,
        ConversionPolicy policy)
    {
        if (source.Format is not (WorkingFormat.Rgba8 or WorkingFormat.Rgba16))
            throw new ArgumentException("Only Rgba8 or Rgba16 can be written as YCbCr.", nameof(source));
        if (layout.Width > source.Width || layout.Height > source.Height)
            throw new ArgumentException("The source is smaller than the luma plane.", nameof(source));

        var sampleBytes = layout.ContainerBits / 8;
        if (y.Length < layout.RequiredLumaSamples * sampleBytes)
            throw new ArgumentException($"The luma plane needs {layout.RequiredLumaSamples * sampleBytes} B.", nameof(y));
        if (cb.Length < layout.RequiredCbSamples * sampleBytes)
            throw new ArgumentException($"The Cb plane needs {layout.RequiredCbSamples * sampleBytes} B.", nameof(cb));
        if (cr.Length < layout.RequiredCrSamples * sampleBytes)
            throw new ArgumentException($"The Cr plane needs {layout.RequiredCrSamples * sampleBytes} B.", nameof(cr));

        var losses = new List<ConversionLoss>(4);
        var (kr, kb) = ResolveMatrix(layout.Matrix, policy, losses);
        var kg = 1 - kr - kb;

        if (layout.IsSubsampled)
        {
            Require(policy, ConversionPolicy.AllowChromaResample,
                new ConversionLoss(ConversionLossKind.ChromaResample, 1,
                    layout.ChromaSubsamplingX * layout.ChromaSubsamplingY,
                    $"chroma downsampled 4:4:4 to {layout.ChromaSubsamplingX}x{layout.ChromaSubsamplingY}"));
            losses.Add(new ConversionLoss(ConversionLossKind.ChromaResample, 1,
                layout.ChromaSubsamplingX * layout.ChromaSubsamplingY,
                $"chroma downsampled {layout.ChromaSubsamplingX}x{layout.ChromaSubsamplingY}"));
        }

        if (!layout.FullRange)
        {
            losses.Add(new ConversionLoss(ConversionLossKind.Range, 1, 0,
                $"full range packed into limited range ({layout.BitDepth} bit)"));
        }

        var sourceBits = source.Format == WorkingFormat.Rgba16 ? 16 : 8;
        if (sourceBits > layout.BitDepth)
        {
            var loss = new ConversionLoss(ConversionLossKind.BitDepth, sourceBits, layout.BitDepth,
                $"{sourceBits}-bit samples narrowed to {layout.BitDepth} bits");
            Require(policy, ConversionPolicy.AllowBitDepthReduction, loss);
            losses.Add(loss);
        }

        var maxValue = (1 << layout.BitDepth) - 1;
        var lumaOffset = layout.FullRange ? 0.0 : 16 << (layout.BitDepth - 8);
        var lumaScale = layout.FullRange ? (double)maxValue : 219 << (layout.BitDepth - 8);
        var chromaCenter = layout.FullRange ? 1 << (layout.BitDepth - 1) : 128 << (layout.BitDepth - 8);
        var chromaScale = layout.FullRange ? (double)maxValue : 224 << (layout.BitDepth - 8);
        var maxIn = source.Format == WorkingFormat.Rgba8 ? 255.0 : 65535.0;
        var pixelBytes = source.Format == WorkingFormat.Rgba8 ? 4 : 8;
        var sx = layout.ChromaSubsamplingX;
        var sy = layout.ChromaSubsamplingY;

        // Luma first: every pixel gets one sample, no averaging. The component stride and offset are the same
        // two numbers the read path uses, so a packed 4:2:2 group is written where the reader will look for it.
        for (var row = 0; row < layout.Height; row++)
        {
            var sourceRow = source.Row(row);
            var lumaRow = row * layout.LumaRowStride + layout.LumaOffset;
            for (var x = 0; x < layout.Width; x++)
            {
                var (r, g, b) = ReadPixel(sourceRow, x, pixelBytes, maxIn);
                var value = kr * r + kg * g + kb * b;
                WriteSample(y, (lumaRow + x * layout.LumaComponentStride) * sampleBytes,
                    value * lumaScale + lumaOffset, maxValue, sampleBytes, layout);
            }
        }

        // Chroma: one sample per block, averaged over the block the import path will replicate back.
        for (var cy = 0; cy < layout.ChromaHeight; cy++)
        {
            for (var cx = 0; cx < layout.ChromaWidth; cx++)
            {
                double sumU = 0, sumV = 0;
                var count = 0;
                for (var dy = 0; dy < sy; dy++)
                {
                    var row = cy * sy + dy;
                    if (row >= layout.Height)
                        continue;
                    var sourceRow = source.Row(row);
                    for (var dx = 0; dx < sx; dx++)
                    {
                        var x = cx * sx + dx;
                        if (x >= layout.Width)
                            continue;
                        var (r, g, b) = ReadPixel(sourceRow, x, pixelBytes, maxIn);
                        var value = kr * r + kg * g + kb * b;
                        sumU += (b - value) / (2 * (1 - kb));
                        sumV += (r - value) / (2 * (1 - kr));
                        count++;
                    }
                }

                var cbBlock = (cy * layout.CbRowStride + cx) * layout.ChromaComponentStride;
                var crBlock = (cy * layout.CrRowStride + cx) * layout.ChromaComponentStride;
                WriteSample(cb, (cbBlock + layout.CbOffset) * sampleBytes,
                    sumU / count * chromaScale + chromaCenter, maxValue, sampleBytes, layout);
                WriteSample(cr, (crBlock + layout.CrOffset) * sampleBytes,
                    sumV / count * chromaScale + chromaCenter, maxValue, sampleBytes, layout);
            }
        }

        return new ConversionReport(losses);
    }

    private static (double R, double G, double B) ReadPixel(
        ReadOnlySpan<byte> row, int x, int pixelBytes, double maxIn)
    {
        var offset = x * pixelBytes;
        if (pixelBytes == 4)
            return (row[offset] / maxIn, row[offset + 1] / maxIn, row[offset + 2] / maxIn);

        return (ReadUInt16(row, offset) / maxIn, ReadUInt16(row, offset + 2) / maxIn,
            ReadUInt16(row, offset + 4) / maxIn);
    }

    private static double ReadUInt16(ReadOnlySpan<byte> row, int offset) =>
        BitConverter.IsLittleEndian
            ? row[offset] | (row[offset + 1] << 8)
            : (row[offset] << 8) | row[offset + 1];

    private static void WriteSample(Span<byte> plane, int offset, double value, int maxValue, int sampleBytes,
        in YuvLayout layout)
    {
        var sample = (int)Math.Round(value);
        sample = sample < 0 ? 0 : sample > maxValue ? maxValue : sample;
        if (layout.Alignment == BitAlignment.MostSignificant)
            sample <<= layout.ContainerBits - layout.BitDepth;
        if (sampleBytes == 1)
        {
            plane[offset] = (byte)sample;
        }
        else if (layout.Endianness == SampleEndianness.LittleEndian)
        {
            plane[offset] = (byte)sample;
            plane[offset + 1] = (byte)(sample >> 8);
        }
        else
        {
            plane[offset] = (byte)(sample >> 8);
            plane[offset + 1] = (byte)sample;
        }
    }

    private static void Require(ConversionPolicy policy, ConversionPolicy required, ConversionLoss loss)
    {
        if ((policy & required) == 0)
            throw new ConversionNotAllowedException(loss, policy);
    }

    private static byte Quantize8(double value, double maxOut) =>
        (byte)Math.Clamp((int)Math.Round(value * maxOut), 0, (int)maxOut);

    private static void Write16(Span<byte> row, int offset, double value, double maxOut)
    {
        var sample = (ushort)Math.Clamp((int)Math.Round(value * maxOut), 0, (int)maxOut);
        row[offset] = (byte)sample;
        row[offset + 1] = (byte)(sample >> 8);
    }

    private static int ReadSample(ReadOnlySpan<ushort> plane, int index, in YuvLayout layout)
    {
        var value = plane[index];
        if (layout.Endianness == SampleEndianness.BigEndian)
            value = (ushort)((value >> 8) | (value << 8));
        if (layout.Alignment == BitAlignment.MostSignificant)
            value >>= layout.ContainerBits - layout.BitDepth;
        return value;
    }

    /// <summary>The H.273 luma coefficients for a stated matrix, or a refusal.</summary>
    /// <exception cref="NotSupportedException">The matrix is not implemented.</exception>
    private static (double Kr, double Kb) Coefficients(MediaMatrixCoefficients matrix) => matrix switch
    {
        MediaMatrixCoefficients.Bt709 => (0.2126, 0.0722),
        MediaMatrixCoefficients.Smpte170M or MediaMatrixCoefficients.Bt470BG => (0.299, 0.114),
        MediaMatrixCoefficients.Fcc => (0.30, 0.11),
        MediaMatrixCoefficients.Smpte240M => (0.212, 0.087),
        // H.273 table 4: 9 and 10 share the same luma coefficients; constant luminance changes how the
        // chroma was coded, not the weights. Grouping 9 with BT.709 leaves a real colour error — on the
        // 10-bit limited-range CICP 9-16-9 corpus sample the mean disagreement with the codec's own RGBA
        // decode is 0.35/255 under 709 and 0.001/255 under these values.
        MediaMatrixCoefficients.Bt2020Ncl => (0.2627, 0.0593),
        // Constant luminance is a different reconstruction, not a different pair of weights: the chroma
        // was coded against the CL transfer. The non-constant-luminance formula on CL content gives
        // plausible pixels with the wrong colours, so it is refused rather than approximated.
        MediaMatrixCoefficients.Bt2020Cl => throw new NotSupportedException(
            "BT.2020 constant luminance is not reconstructed; its chroma was coded against the constant-" +
            "luminance transfer and the non-constant formula would only look right. Convert upstream."),
        _ => throw new NotSupportedException(
            $"The {matrix} matrix is not implemented. Refusing rather than applying a different one, which would " +
            "produce plausible pixels with the wrong colours."),
    };

    /// <summary>Resolves the matrix, treating "not stated" as an assumption the caller must authorise.</summary>
    /// <remarks>
    /// An unstated matrix cannot be inferred from the samples: the same bytes under BT.601 and BT.709 produce
    /// different colours, and both look plausible. So the code refuses by default and, when the caller opts in
    /// with <see cref="ConversionPolicy.AllowUnknownColor"/>, assumes BT.601 and records the assumption as a
    /// loss. The flag exists precisely so this decision is visible rather than buried in a decoder default.
    /// <para>
    /// BT.601 is a measurement, not a convention chosen for convenience: with the codec's own AVIF planar
    /// decoder, five unstated-matrix files at 540p, 720p and 4K (4:2:0 and 4:4:4) reproduce the codec's RGBA
    /// bytes exactly under BT.601, while BT.709 leaves a mean error of 2.5/255. See known-gaps.md.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">The matrix is stated but not implemented, or is unstated and the
    /// caller did not authorise an assumption.</exception>
    private static (double Kr, double Kb) ResolveMatrix(
        MediaMatrixCoefficients matrix, ConversionPolicy policy, List<ConversionLoss> losses)
    {
        if (matrix != MediaMatrixCoefficients.Unspecified)
            return Coefficients(matrix);

        if ((policy & ConversionPolicy.AllowUnknownColor) == 0)
            throw new NotSupportedException(
                "The source did not state a YCbCr matrix. AllowUnknownColor authorises assuming BT.601 and " +
                "records the assumption; refusing is the default because several matrices fit the same bytes.");

        losses.Add(new ConversionLoss(ConversionLossKind.ColorAssumption, 0, (int)MediaMatrixCoefficients.Smpte170M,
            "unstated YCbCr matrix assumed to be BT.601"));
        return Coefficients(MediaMatrixCoefficients.Smpte170M);
    }
}
