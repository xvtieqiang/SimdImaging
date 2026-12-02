using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// YCbCr export is the inverse of the import path: same matrix, same range, same chroma geometry. A round trip
/// must return the picture up to one quantisation step, which is what makes the export usable for feeding a
/// video pipeline rather than only for writing files.
/// </summary>
public class YuvExportTests
{
    private static MediaColorInfo Color(bool fullRange) => new(
        ColorSignalling.Signalled, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
        MediaMatrixCoefficients.Bt709, fullRange);

    private static Image Gradient(int width, int height)
    {
        var image = Image.Create(width, height, WorkingFormat.Rgba8);
        var span = image.WritablePixels;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                span[i] = (byte)(x * 255 / Math.Max(1, width - 1));
                span[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                span[i + 2] = (byte)((x + y) * 255 / Math.Max(1, width + height - 2));
                span[i + 3] = 255;
            }
        }

        return image;
    }

    private static PixelSurface Planar(
        int width, int height, int bits, bool fullRange, int sx, int sy, byte[] bytes)
    {
        var format = PixelFormatDescriptor.YCbCr(bits);
        var chromaWidth = width / sx;
        var chromaHeight = height / sy;
        var lumaBytes = width * height * (bits > 8 ? 2 : 1);
        var chromaBytes = chromaWidth * chromaHeight * (bits > 8 ? 2 : 1);
        return PixelSurface.Create(
            new ImageDescriptor(width, height, ImageLayout.Planar, format,
                [
                    new PlaneDescriptor(PlaneRole.Luma, format, width, height),
                    new PlaneDescriptor(PlaneRole.ChromaCb, format, chromaWidth, chromaHeight,
                        offset: lumaBytes, subsamplingX: sx, subsamplingY: sy),
                    new PlaneDescriptor(PlaneRole.ChromaCr, format, chromaWidth, chromaHeight,
                        offset: lumaBytes + chromaBytes, subsamplingX: sx, subsamplingY: sy),
                ],
                Color(fullRange)),
            PixelLease.Borrow((Memory<byte>)bytes));
    }

    private static PixelSurface SemiPlanar(
        int width, int height, int bits, bool fullRange, bool cbFirst, byte[] bytes)
    {
        var format = PixelFormatDescriptor.YCbCr(bits);
        var interleaved = new PixelFormatDescriptor(
            ColorModel.YCbCr, cbFirst ? ComponentOrder.CbCr : ComponentOrder.CrCb,
            bits > 8 ? SampleType.UInt16 : SampleType.UInt8, bits > 8 ? 16 : 8, bits);
        var chromaWidth = width / 2;
        var chromaHeight = height / 2;
        var lumaBytes = width * height * (bits > 8 ? 2 : 1);
        return PixelSurface.Create(
            new ImageDescriptor(width, height, ImageLayout.SemiPlanar, format,
                [
                    new PlaneDescriptor(PlaneRole.Luma, format, width, height),
                    new PlaneDescriptor(PlaneRole.ChromaCb, interleaved, chromaWidth, chromaHeight,
                        offset: lumaBytes, subsamplingX: 2, subsamplingY: 2),
                ],
                Color(fullRange)),
            PixelLease.Borrow((Memory<byte>)bytes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Planar444_RoundTripsWithinOneStep(bool fullRange)
    {
        const int width = 32;
        const int height = 24;
        using var image = Gradient(width, height);
        var original = image.WritablePixels.ToArray();

        var bytes = new byte[width * height * 3];
        using var surface = Planar(width, height, bits: 8, fullRange, sx: 1, sy: 1, bytes);
        var report = image.CopyTo(surface);

        report.Contains(ConversionLossKind.ChromaResample).ShouldBeFalse();
        report.Contains(ConversionLossKind.BitDepth).ShouldBeFalse();
        if (!fullRange)
            report.Contains(ConversionLossKind.Range).ShouldBeTrue();

        using var back = Image.FromSurface(surface);
        AssertClose(original, back.WritablePixels.ToArray(), tolerance: 2, "4:4:4 round trip");
    }

    [Fact]
    public void Planar420_RoundTripsOnASmoothImage()
    {
        // 4:2:0 throws away three of every four chroma samples, so the tolerance is the subsampling error on a
        // smooth ramp, not the quantisation error: edges would legitimately be worse, and that is why this test
        // uses a gradient.
        const int width = 32;
        const int height = 24;
        using var image = Gradient(width, height);
        var original = image.WritablePixels.ToArray();

        var bytes = new byte[width * height + 2 * (width / 2) * (height / 2)];
        using var surface = Planar(width, height, bits: 8, fullRange: true, sx: 2, sy: 2, bytes);

        image.CopyTo(surface, ConversionPolicy.AllowChromaResample)
            .Contains(ConversionLossKind.ChromaResample).ShouldBeTrue();

        using var back = Image.FromSurface(surface,
            new SurfaceImportOptions { Conversion = ConversionPolicy.AllowChromaResample });
        // One chroma sample covers four pixels, so a step in chroma moves RGB by several units even on a ramp:
        // the bound is the subsampling error, not the quantisation error.
        AssertClose(original, back.WritablePixels.ToArray(), tolerance: 12, "4:2:0 round trip");
    }

    [Fact]
    public void SubsampledExport_WithoutPermission_IsRefused()
    {
        using var image = Gradient(8, 8);
        var bytes = new byte[8 * 8 + 2 * 4 * 4];
        using var surface = Planar(8, 8, bits: 8, fullRange: true, sx: 2, sy: 2, bytes);

        Should.Throw<ConversionNotAllowedException>(() => image.CopyTo(surface));
    }

    [Fact]
    public void SixteenBitPlanar_RoundTripsThroughTwoByteSamples()
    {
        const int width = 16;
        const int height = 12;
        using var image = Image.Create(width, height, WorkingFormat.Rgba16);
        var span = image.WritablePixels;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 8;
                Write16(span, i, (ushort)(x * 65535 / (width - 1)));
                Write16(span, i + 2, (ushort)(y * 65535 / (height - 1)));
                Write16(span, i + 4, (ushort)((x + y) * 65535 / (width + height - 2)));
                Write16(span, i + 6, ushort.MaxValue);
            }
        }

        var bytes = new byte[width * height * 3 * 2];
        using var surface = Planar(width, height, bits: 16, fullRange: true, sx: 1, sy: 1, bytes);

        image.CopyTo(surface).IsLossless.ShouldBeTrue();

        using var back = Image.FromSurface(surface, new SurfaceImportOptions { Format = WorkingFormat.Rgba16 });
        var actual = back.WritablePixels;
        for (var i = 0; i < actual.Length; i += 2)
        {
            var expectedSample = (ushort)(span[i] | (span[i + 1] << 8));
            var actualSample = (ushort)(actual[i] | (actual[i + 1] << 8));
            Math.Abs(expectedSample - actualSample).ShouldBeLessThanOrEqualTo(2,
                $"16-bit round trip: sample {i / 2} differs by {Math.Abs(expectedSample - actualSample)}");
        }

        static void Write16(Span<byte> span, int offset, ushort value)
        {
            span[offset] = (byte)value;
            span[offset + 1] = (byte)(value >> 8);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Nv12Export_MatchesThePlanarExport(bool cbFirst)
    {
        // NV12 and I420 are the same samples in two layouts; an export that disagrees between them has an
        // interleaving bug, not a rounding difference.
        const int width = 16;
        const int height = 8;
        using var image = Gradient(width, height);

        var planarBytes = new byte[width * height + 2 * (width / 2) * (height / 2)];
        using var planar = Planar(width, height, bits: 8, fullRange: true, sx: 2, sy: 2, planarBytes);
        image.CopyTo(planar, ConversionPolicy.AllowChromaResample);

        var semiBytes = new byte[width * height + 2 * (width / 2) * (height / 2)];
        using var semi = SemiPlanar(width, height, bits: 8, fullRange: true, cbFirst, semiBytes);
        image.CopyTo(semi, ConversionPolicy.AllowChromaResample);

        using var fromPlanar = Image.FromSurface(planar,
            new SurfaceImportOptions { Conversion = ConversionPolicy.AllowChromaResample });
        using var fromSemi = Image.FromSurface(semi,
            new SurfaceImportOptions { Conversion = ConversionPolicy.AllowChromaResample });

        fromSemi.WritablePixels.ToArray().ShouldBe(fromPlanar.WritablePixels.ToArray());

        // And the interleaving is Cb, Cr in that order for NV12.
        var lumaBytes = width * height;
        if (cbFirst)
            semiBytes[lumaBytes].ShouldBe(planarBytes[lumaBytes]);
        else
            semiBytes[lumaBytes].ShouldBe(planarBytes[lumaBytes + (width / 2) * (height / 2)]);
    }

    private static void AssertClose(byte[] expected, byte[] actual, int tolerance, string what)
    {
        actual.Length.ShouldBe(expected.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            if (i % 4 == 3)
                continue;   // alpha is always 255 here
            var diff = Math.Abs(expected[i] - actual[i]);
            diff.ShouldBeLessThanOrEqualTo(tolerance, $"{what}: byte {i} differs by {diff}");
        }
    }
}
