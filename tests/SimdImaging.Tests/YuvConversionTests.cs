using System.Runtime.InteropServices;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Color;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

/// <summary>
/// YCbCr to RGB is the one conversion where a mistake still looks like a photograph. These tests pin the two
/// properties that make it checkable: known colours land on their analytic values, and a matrix the
/// implementation does not know is refused instead of silently replaced by a different one.
/// </summary>
public class YuvConversionTests
{
    private static YuvLayout Layout(
        int width, int height, int sx = 1, int sy = 1, int bitDepth = 8,
        MediaMatrixCoefficients matrix = MediaMatrixCoefficients.Bt709, bool fullRange = false) =>
        new(width, height, (width + sx - 1) / sx, (height + sy - 1) / sy, sx, sy, bitDepth, matrix, fullRange,
            MediaChromaLocation.Left);

    private static (ushort[] Y, ushort[] Cb, ushort[] Cr) Flat(
        int width, int height, int sx, int sy, ushort luma, ushort chroma)
    {
        var y = new ushort[width * height];
        Array.Fill(y, luma);
        var c = new ushort[((width + sx - 1) / sx) * ((height + sy - 1) / sy)];
        Array.Fill(c, chroma);
        return (y, c, (ushort[])c.Clone());
    }

    [Fact]
    public void LimitedRangeWhite_MapsToFullWhite()
    {
        // 8-bit limited: Y=235 is white, chroma 128 is neutral.
        var (y, cb, cr) = Flat(4, 4, 1, 1, 235, 128);
        using var buffer = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        YuvConversion.ToRgba(y, cb, cr, Layout(4, 4), buffer.View, ConversionPolicy.BestEffort);

        var pixels = buffer.View.Span;
        for (var i = 0; i < 4 * 4; i++)
        {
            pixels[i * 4].ShouldBeInRange((byte)253, (byte)255);
            pixels[i * 4 + 1].ShouldBeInRange((byte)253, (byte)255);
            pixels[i * 4 + 2].ShouldBeInRange((byte)253, (byte)255);
            pixels[i * 4 + 3].ShouldBe((byte)255);
        }
    }

    [Fact]
    public void LimitedRangeBlack_MapsToZero()
    {
        var (y, cb, cr) = Flat(4, 4, 1, 1, 16, 128);
        using var buffer = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        YuvConversion.ToRgba(y, cb, cr, Layout(4, 4), buffer.View, ConversionPolicy.BestEffort);

        buffer.View.Span[0].ShouldBeInRange((byte)0, (byte)2);
    }

    [Fact]
    public void FullRangeWhite_MapsToFullWhite()
    {
        var (y, cb, cr) = Flat(4, 4, 1, 1, 255, 128);
        using var buffer = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        YuvConversion.ToRgba(y, cb, cr, Layout(4, 4, fullRange: true), buffer.View, ConversionPolicy.BestEffort);

        buffer.View.Span[0].ShouldBe((byte)255);
    }

    [Fact]
    public void SubsampledChroma_IsBroadcastOverItsCoveredPixels()
    {
        var (y, cb, cr) = Flat(4, 4, 2, 2, 235, 128);
        using var buffer = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        var report = YuvConversion.ToRgba(y, cb, cr, Layout(4, 4, 2, 2), buffer.View, ConversionPolicy.BestEffort);

        // Every pixel sees the same neutral chroma, so the whole 4x4 block is white.
        for (var i = 0; i < 16; i++)
            buffer.View.Span[i * 4].ShouldBeInRange((byte)253, (byte)255);
        report.Contains(ConversionLossKind.ChromaResample).ShouldBeTrue();
    }

    [Fact]
    public void UnimplementedMatrix_IsRefusedRatherThanSubstituted()
    {
        var (y, cb, cr) = Flat(2, 2, 1, 1, 128, 128);
        using var buffer = WorkingBuffer.Rent(2, 2, WorkingFormat.Rgba8);

        Should.Throw<NotSupportedException>(() => YuvConversion.ToRgba(
            y, cb, cr, Layout(2, 2, matrix: MediaMatrixCoefficients.Unspecified), buffer.View,
            ConversionPolicy.BestEffort));
    }

    [Fact]
    public void Bt2020Ncl_UsesItsOwnLumaCoefficients_NotBt709s()
    {
        // H.273 table 4: BT.2020 non-constant luminance is Kr 0.2627 / Kb 0.0593. Sharing BT.709's pair
        // (0.2126 / 0.0722) still produces a plausible photograph, so the values are pinned here: a
        // full-range black with the largest red difference is pure red, and the two matrices put it
        // 13 codes apart at 8 bits. Measured on the CICP 9-16-9 corpus sample, the wrong pair leaves
        // 0.35/255 of mean disagreement with the codec's own RGBA decode.
        var (y, cb, cr) = Flat(2, 2, 1, 1, 0, 128);
        Array.Fill(cr, (ushort)255);

        using var bt2020 = WorkingBuffer.Rent(2, 2, WorkingFormat.Rgba8);
        using var bt709 = WorkingBuffer.Rent(2, 2, WorkingFormat.Rgba8);
        YuvConversion.ToRgba(y, cb, cr,
            Layout(2, 2, matrix: MediaMatrixCoefficients.Bt2020Ncl, fullRange: true),
            bt2020.View, ConversionPolicy.BestEffort);
        YuvConversion.ToRgba(y, cb, cr,
            Layout(2, 2, matrix: MediaMatrixCoefficients.Bt709, fullRange: true),
            bt709.View, ConversionPolicy.BestEffort);

        var v = (255 - 128) / 255.0;
        var red2020 = (byte)Math.Round(2 * (1 - 0.2627) * v * 255);
        var red709 = (byte)Math.Round(2 * (1 - 0.2126) * v * 255);
        red2020.ShouldBe((byte)187);
        red709.ShouldBe((byte)200);

        bt2020.View.Span[0].ShouldBe(red2020);
        bt2020.View.Span[1].ShouldBe((byte)0);
        bt2020.View.Span[2].ShouldBe((byte)0);
        bt709.View.Span[0].ShouldBe(red709);
    }

    [Fact]
    public void ConstantLuminanceMatrix_IsRefusedRatherThanReconstructedAsNonConstant()
    {
        // BT.2020 CL codes chroma against a different transfer; the NCL formula would produce a picture
        // that looks right and is not. There is no CL inverse in this library, so the honest answer is no.
        var (y, cb, cr) = Flat(2, 2, 1, 1, 128, 128);
        using var buffer = WorkingBuffer.Rent(2, 2, WorkingFormat.Rgba8);

        Should.Throw<NotSupportedException>(() => YuvConversion.ToRgba(
            y, cb, cr, Layout(2, 2, matrix: MediaMatrixCoefficients.Bt2020Cl), buffer.View,
            ConversionPolicy.BestEffort));
    }

    [Fact]
    public void UnstatedMatrix_UnderExplicitAuthorisation_AssumesBt601AndRecordsIt()
    {
        var (y, cb, cr) = Flat(4, 4, 1, 1, 140, 132);
        using var assumed = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        using var stated = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);

        var report = YuvConversion.ToRgba(
            y, cb, cr, Layout(4, 4, matrix: MediaMatrixCoefficients.Unspecified), assumed.View,
            ConversionPolicy.BestEffort | ConversionPolicy.AllowUnknownColor);
        YuvConversion.ToRgba(
            y, cb, cr, Layout(4, 4, matrix: MediaMatrixCoefficients.Smpte170M), stated.View,
            ConversionPolicy.BestEffort);

        report.Contains(ConversionLossKind.ColorAssumption).ShouldBeTrue();
        assumed.View.Span.SequenceEqual(stated.View.Span).ShouldBeTrue(
            "the calibrated assumption must produce exactly the bytes of an explicitly stated BT.601 source");
    }

    [Fact]
    public void NarrowingToEightBits_IsALossThePolicyMustAuthorise()
    {
        var (y, cb, cr) = Flat(2, 2, 1, 1, 940, 512);
        using var buffer = WorkingBuffer.Rent(2, 2, WorkingFormat.Rgba8);

        Should.Throw<ConversionNotAllowedException>(() => YuvConversion.ToRgba(
            y, cb, cr, Layout(2, 2, bitDepth: 10, fullRange: true), buffer.View, ConversionPolicy.Strict));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwelveBitLimitedRange_UsesTheFourBitHeadroom(bool fullRange)
    {
        // A 12-bit limited-range code is the 8-bit one shifted left by four, not the 8-bit value itself.
        // Using 8-bit constants here would put white at 235/4095 and the image would look almost black.
        var white = fullRange ? (ushort)4095 : (ushort)(235 << 4);
        var black = fullRange ? (ushort)0 : (ushort)(16 << 4);
        var neutral = fullRange ? (ushort)2048 : (ushort)(128 << 4);
        using var buffer = WorkingBuffer.Rent(2, 1, WorkingFormat.Rgba8);

        var (wy, cb, cr) = Flat(2, 1, 1, 1, white, neutral);
        YuvConversion.ToRgba(wy, cb, cr, Layout(2, 1, bitDepth: 12, fullRange: fullRange), buffer.View,
            ConversionPolicy.BestEffort);
        buffer.View.Span[0].ShouldBeInRange((byte)253, (byte)255);

        var (by, _, _) = Flat(2, 1, 1, 1, black, neutral);
        YuvConversion.ToRgba(by, cb, cr, Layout(2, 1, bitDepth: 12, fullRange: fullRange), buffer.View,
            ConversionPolicy.BestEffort);
        buffer.View.Span[0].ShouldBeInRange((byte)0, (byte)2);
    }

    [Fact]
    public void LimitedRange_IsRecordedEvenWhenAllowed()
    {
        var (y, cb, cr) = Flat(2, 2, 1, 1, 126, 128);
        using var buffer = WorkingBuffer.Rent(2, 2, WorkingFormat.Rgba8);
        var report = YuvConversion.ToRgba(y, cb, cr, Layout(2, 2), buffer.View, ConversionPolicy.BestEffort);

        report.Contains(ConversionLossKind.Range).ShouldBeTrue();
        report.IsLossless.ShouldBeFalse();
    }

    /// <summary>
    /// A decoder's planes are usually padded: the row stride is wider than the row. Converting them in place is
    /// only safe if the padding is never read as pixels, so the padded layout must produce the exact bytes of
    /// the tight one — same arithmetic, same losses.
    /// </summary>
    [Theory]
    [InlineData(1, 1, 8, false)]
    [InlineData(2, 2, 8, false)]
    [InlineData(2, 2, 10, true)]
    [InlineData(2, 1, 10, false)]
    [InlineData(2, 2, 12, false)]
    [InlineData(2, 1, 12, true)]
    public void StridedPlanes_ProduceTheSameBytesAsTightPlanes(int sx, int sy, int bitDepth, bool fullRange)
    {
        const int width = 9;
        const int height = 6;
        var chromaWidth = (width + sx - 1) / sx;
        var chromaHeight = (height + sy - 1) / sy;
        var max = (1 << bitDepth) - 1;
        var lumaStride = width + 3;
        var chromaStride = chromaWidth + 2;

        var y = Pattern(width * height, max, 11);
        var cb = Pattern(chromaWidth * chromaHeight, max, 23);
        var cr = Pattern(chromaWidth * chromaHeight, max, 37);

        var tightLayout = new YuvLayout(
            width, height, chromaWidth, chromaHeight, sx, sy, bitDepth,
            MediaMatrixCoefficients.Bt709, fullRange, MediaChromaLocation.Left);
        var stridedLayout = new YuvLayout(
            width, height, chromaWidth, chromaHeight, sx, sy, bitDepth,
            MediaMatrixCoefficients.Bt709, fullRange, MediaChromaLocation.Left,
            lumaRowStride: lumaStride, chromaRowStride: chromaStride);

        using var expected = WorkingBuffer.Rent(width, height, WorkingFormat.Rgba8);
        using var actual = WorkingBuffer.Rent(width, height, WorkingFormat.Rgba8);

        var expectedReport = YuvConversion.ToRgba(
            y, cb, cr, tightLayout, expected.View, ConversionPolicy.BestEffort);
        var actualReport = YuvConversion.ToRgba(
            Padded(y, width, height, lumaStride, (ushort)max),
            Padded(cb, chromaWidth, chromaHeight, chromaStride, (ushort)max),
            Padded(cr, chromaWidth, chromaHeight, chromaStride, (ushort)max),
            stridedLayout, actual.View, ConversionPolicy.BestEffort);

        actual.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue(
            "stride padding must never be read as pixels");
        actualReport.ToString().ShouldBe(expectedReport.ToString());
    }

    [Fact]
    public void LumaStrideSmallerThanTheRow_IsRejected()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new YuvLayout(
            4, 4, 4, 4, 1, 1, 8, MediaMatrixCoefficients.Bt709, true, MediaChromaLocation.Left,
            lumaRowStride: 3, chromaRowStride: 0));
    }

    [Fact]
    public void ChromaStrideSmallerThanTheRow_IsRejected()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new YuvLayout(
            8, 4, 4, 2, 2, 2, 8, MediaMatrixCoefficients.Bt709, true, MediaChromaLocation.Left,
            lumaRowStride: 0, chromaRowStride: 3));
    }

    [Fact]
    public void SpanShorterThanTheStridedRows_IsRejected()
    {
        // (height - 1) * stride + width = 3 * 6 + 4 = 22 samples; one fewer must be refused.
        var layout = new YuvLayout(
            4, 4, 4, 4, 1, 1, 8, MediaMatrixCoefficients.Bt709, true, MediaChromaLocation.Left,
            lumaRowStride: 6, chromaRowStride: 0);
        using var buffer = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);

        Should.Throw<ArgumentException>(() => YuvConversion.ToRgba(
            new ushort[21], new ushort[16], new ushort[16], layout, buffer.View, ConversionPolicy.BestEffort))
            .Message.ShouldContain("needs 22 samples");
    }

    /// <summary>
    /// The import boundary takes the surface's own plane offsets and strides, so a padded decoder plane converts
    /// where it lies. This is the P4 native path: no copy into a tight buffer before the matrix runs.
    /// </summary>
    [Fact]
    public void PaddedSurface_ConvertsInPlaceToTheSameBytesAsATightOne()
    {
        const int width = 6;
        const int height = 4;
        const int chromaWidth = 3;
        const int chromaHeight = 2;
        const int lumaStrideBytes = (width + 2) * 2;
        const int chromaStrideBytes = (chromaWidth + 1) * 2;
        var format = new PixelFormatDescriptor(ColorModel.YCbCr, ComponentOrder.Gray, SampleType.UInt16, 16, 8);
        var lumaBytes = (long)lumaStrideBytes * height;
        var chromaBytes = (long)chromaStrideBytes * chromaHeight;
        var lease = PixelLease.Own(new ArrayPixelPool().Rent((int)(lumaBytes + 2 * chromaBytes)));

        using var surface = PixelSurface.Create(
            new ImageDescriptor(
                width, height, ImageLayout.Planar, format,
                [
                    new PlaneDescriptor(PlaneRole.Luma, format, width, height, rowStride: lumaStrideBytes),
                    new PlaneDescriptor(PlaneRole.ChromaCb, format, chromaWidth, chromaHeight,
                        offset: lumaBytes, rowStride: chromaStrideBytes, subsamplingX: 2, subsamplingY: 2),
                    new PlaneDescriptor(PlaneRole.ChromaCr, format, chromaWidth, chromaHeight,
                        offset: lumaBytes + chromaBytes, rowStride: chromaStrideBytes,
                        subsamplingX: 2, subsamplingY: 2),
                ],
                new MediaColorInfo(
                    ColorSignalling.Signalled, MediaColorPrimaries.Unspecified, SampleTransferCurve.Srgb,
                    MediaMatrixCoefficients.Bt709, fullRange: true, MediaChromaLocation.Left)),
            lease);

        var samples = MemoryMarshal.Cast<byte, ushort>(lease.WritableMemory.Span);
        var y = Pattern(width * height, 255, 5);
        var cb = Pattern(chromaWidth * chromaHeight, 255, 7);
        var cr = Pattern(chromaWidth * chromaHeight, 255, 9);
        WritePadded(samples, 0, y, width, height, lumaStrideBytes / 2);
        WritePadded(samples, (int)(lumaBytes / 2), cb, chromaWidth, chromaHeight, chromaStrideBytes / 2);
        WritePadded(samples, (int)((lumaBytes + chromaBytes) / 2), cr, chromaWidth, chromaHeight,
            chromaStrideBytes / 2);

        using var imported = ImageImporter.ToBuffer(
            surface, WorkingFormat.Rgba8, null, ConversionPolicy.BestEffort, out var report);
        using var expected = WorkingBuffer.Rent(width, height, WorkingFormat.Rgba8);
        var expectedReport = YuvConversion.ToRgba(
            y, cb, cr,
            new YuvLayout(width, height, chromaWidth, chromaHeight, 2, 2, 8,
                MediaMatrixCoefficients.Bt709, fullRange: true, MediaChromaLocation.Left),
            expected.View, ConversionPolicy.BestEffort);

        imported.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        report.ToString().ShouldBe(expectedReport.ToString());
    }

    [Theory]
    [InlineData(1, 1, 8, false)]
    [InlineData(2, 2, 8, false)]
    [InlineData(2, 1, 8, true)]
    [InlineData(1, 1, 10, false)]
    [InlineData(2, 2, 10, true)]
    [InlineData(1, 1, 12, false)]
    [InlineData(2, 2, 16, true)]
    public void VectorPath_MatchesItsScalarTwin(int sx, int sy, int bitDepth, bool fullRange)
    {
        // The vector path is a width, not a second formula: four pixels per lane group must produce the bytes
        // the scalar twin produces, because that twin is what an SSE2 machine and the AOT baseline execute.
        var maxValue = (1 << bitDepth) - 1;
        var policy = ConversionPolicy.BestEffort;

        foreach (var width in new[] { 4, 5, 7, 16, 33 })
        {
            const int height = 6;
            var chromaWidth = (width + sx - 1) / sx;
            var chromaHeight = (height + sy - 1) / sy;
            var y = Pattern(width * height, maxValue, 3);
            var cb = Pattern(chromaWidth * chromaHeight, maxValue, 5);
            var cr = Pattern(chromaWidth * chromaHeight, maxValue, 7);
            var layout = Layout(width, height, sx, sy, bitDepth, MediaMatrixCoefficients.Bt709, fullRange);

            foreach (var format in new[] { WorkingFormat.Rgba8, WorkingFormat.Rgba16 })
            {
                using var vector = WorkingBuffer.Rent(width, height, format);
                using var scalar = WorkingBuffer.Rent(width, height, format);

                try
                {
                    YuvConversion.ForceScalar = false;
                    YuvConversion.ToRgba(y, cb, cr, layout, vector.View, policy);

                    YuvConversion.ForceScalar = true;
                    YuvConversion.ToRgba(y, cb, cr, layout, scalar.View, policy);
                }
                finally
                {
                    YuvConversion.ForceScalar = false;
                }

                vector.View.Span.SequenceEqual(scalar.View.Span).ShouldBeTrue(
                    $"{sx}x{sy} {bitDepth}-bit full={fullRange} {width}x{height} {format}: the vector path and the " +
                    "scalar twin must produce the same bytes, not merely similar ones");
            }
        }
    }

    [Theory]
    [InlineData(2, 2, 0, 1)]   // NV12: Cb first in the pair
    [InlineData(2, 2, 1, 0)]   // NV21
    [InlineData(1, 1, 0, 1)]   // interleaved 4:4:4
    public void VectorPath_MatchesItsScalarTwin_OnInterleavedChroma(int sx, int sy, int cbOffset, int crOffset)
    {
        var policy = ConversionPolicy.BestEffort;

        foreach (var width in new[] { 4, 7, 16 })
        {
            const int height = 4;
            var chromaWidth = (width + sx - 1) / sx;
            var chromaHeight = (height + sy - 1) / sy;
            var y = Pattern(width * height, 255, 11);
            var pairs = Pattern(chromaWidth * chromaHeight * 2, 255, 13);
            var layout = new YuvLayout(
                width, height, chromaWidth, chromaHeight, sx, sy, 8,
                MediaMatrixCoefficients.Bt709, fullRange: false, MediaChromaLocation.Left,
                lumaRowStride: 0, chromaRowStride: 0,
                chromaComponentStride: 2, cbOffset: cbOffset, crOffset: crOffset);

            using var vector = WorkingBuffer.Rent(width, height, WorkingFormat.Rgba8);
            using var scalar = WorkingBuffer.Rent(width, height, WorkingFormat.Rgba8);

            try
            {
                YuvConversion.ForceScalar = false;
                YuvConversion.ToRgba(y, pairs, pairs, layout, vector.View, policy);

                YuvConversion.ForceScalar = true;
                YuvConversion.ToRgba(y, pairs, pairs, layout, scalar.View, policy);
            }
            finally
            {
                YuvConversion.ForceScalar = false;
            }

            vector.View.Span.SequenceEqual(scalar.View.Span).ShouldBeTrue(
                $"{sx}x{sy} interleaved cb={cbOffset} cr={crOffset} {width}x{height}: vector and scalar disagree");
        }
    }

    [Fact]
    public void VectorPath_MatchesItsScalarTwin_AcrossRowBands()
    {
        // 80 K pixels is above RowParallel's floor, so this is the only case that runs the split — the small
        // geometries above would pass even if the row ranges were wrong.
        const int width = 400;
        const int height = 200;
        const int chromaWidth = width / 2;
        const int chromaHeight = height / 2;

        var y = Pattern(width * height, 255, 17);
        var cb = Pattern(chromaWidth * chromaHeight, 255, 19);
        var cr = Pattern(chromaWidth * chromaHeight, 255, 23);
        var layout = Layout(width, height, 2, 2);
        var policy = ConversionPolicy.BestEffort;

        using var vector = WorkingBuffer.Rent(width, height, WorkingFormat.Rgba8);
        using var scalar = WorkingBuffer.Rent(width, height, WorkingFormat.Rgba8);

        try
        {
            YuvConversion.ForceScalar = false;
            YuvConversion.ToRgba(y, cb, cr, layout, vector.View, policy);
            var workers = RowParallel.LastWorkerCount;

            YuvConversion.ForceScalar = true;
            YuvConversion.ToRgba(y, cb, cr, layout, scalar.View, policy);

            if (Environment.ProcessorCount > 1)
                workers.ShouldBeGreaterThan(1, "the row split did not run, so this test proves nothing");

            vector.View.Span.SequenceEqual(scalar.View.Span).ShouldBeTrue(
                $"the row split changed the bytes ({workers} workers)");
        }
        finally
        {
            YuvConversion.ForceScalar = false;
        }
    }

    private static ushort[] Pattern(int count, int maxValue, int seed)
    {
        var values = new ushort[count];
        var state = (uint)seed;
        for (var i = 0; i < count; i++)
        {
            state = state * 1664525u + 1013904223u;
            values[i] = (ushort)((state >> 16) % (uint)(maxValue + 1));
        }

        return values;
    }

    private static ushort[] Padded(ushort[] tight, int width, int height, int stride, ushort padding)
    {
        var values = new ushort[stride * height];
        Array.Fill(values, padding);
        WritePadded(values, 0, tight, width, height, stride);
        return values;
    }

    private static void WritePadded(Span<ushort> destination, int offset, ushort[] rows, int width, int height,
        int stride)
    {
        for (var row = 0; row < height; row++)
            rows.AsSpan(row * width, width).CopyTo(destination[(offset + row * stride)..]);
    }
}
