using Sdcb.SimdCodecs.Gif;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// <see cref="Image.CopyTo"/> is the outbound half of the native-surface boundary. These tests pin the same
/// three properties the import tests do: the plane's own offset and row stride are respected, the row writer's
/// fixed colour/depth mapping is the only mapping used, and a loss or an unwritable lease is refused before a
/// pixel is touched.
/// </summary>
public class SurfaceExportTests
{
    private static ImageDescriptor Packed(
        int width, int height, PixelFormatDescriptor format, int rowStride = 0, int pixelStride = 0) =>
        new(width, height, ImageLayout.Packed, format,
            [new PlaneDescriptor(PlaneRole.Color, format, width, height,
                rowStride: rowStride, pixelStride: pixelStride)],
            MediaColorInfo.AssumedSrgb);

    private static PixelSurface SurfaceOf(ImageDescriptor descriptor, byte[] bytes, bool writable = true) =>
        PixelSurface.Create(descriptor,
            writable
                ? PixelLease.Borrow((Memory<byte>)bytes)
                : PixelLease.Borrow((ReadOnlyMemory<byte>)bytes));

    [Fact]
    public void Rgba8_RoundTripsThroughTheWritersSurface()
    {
        using var image = Image.Create(9, 7, WorkingFormat.Rgba8);
        for (var i = 0; i < image.WritablePixels.Length; i++)
            image.WritablePixels[i] = (byte)(i * 37 + 11);
        var expected = image.WritablePixels.ToArray();

        var bytes = new byte[expected.Length];
        using var surface = SurfaceOf(Packed(9, 7, PixelFormatDescriptor.Rgba8), bytes);
        image.CopyTo(surface).IsLossless.ShouldBeTrue();
        bytes.ShouldBe(expected);

        using var imported = Image.FromSurface(surface);
        imported.WritablePixels.ToArray().ShouldBe(expected);
    }

    [Theory]
    [InlineData(ComponentOrder.Bgra, ColorModel.Rgb, true, 4, new byte[] { 30, 20, 10, 40 })]
    [InlineData(ComponentOrder.Rgb, ColorModel.Rgb, false, 3, new byte[] { 10, 20, 30 })]
    [InlineData(ComponentOrder.Gray, ColorModel.Gray, false, 1, new byte[] { 18 })]
    public void LayoutChangesFollowTheSameRowWriterAsTheBufferCopy(
        ComponentOrder order, ColorModel model, bool alpha, int bytesPerPixel, byte[] expected)
    {
        using var image = Image.Create(1, 1, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        pixels[0] = 10; pixels[1] = 20; pixels[2] = 30; pixels[3] = 40;

        var format = new PixelFormatDescriptor(
            model, order, SampleType.UInt8, 8, 8,
            alpha: alpha ? AlphaSemantics.Straight : AlphaSemantics.None);
        var bytes = new byte[bytesPerPixel];
        using var surface = SurfaceOf(Packed(1, 1, format), bytes);
        image.CopyTo(surface);

        bytes.ShouldBe(expected);
    }

    [Theory]
    [InlineData(ComponentOrder.GrayAlpha, 8, new byte[] { 18, 40 })]
    [InlineData(ComponentOrder.Bgr, 16, new byte[] { 30, 30, 20, 20, 10, 10 })]
    [InlineData(ComponentOrder.Bgra, 16, new byte[] { 30, 30, 20, 20, 10, 10, 40, 40 })]
    public void LayoutsThatOnlyTheImporterKnew_AreWritableToo(
        ComponentOrder order, int containerBits, byte[] expected)
    {
        // GrayAlpha, 16-bit Bgr and 16-bit Bgra were readable but not writable, so "import → export → import is
        // byte-for-byte" did not hold for exactly those three layouts. The bytes here are built from the pixel
        // the test writes, so a permutation that is wrong in both directions cannot hide itself.
        using var image = Image.Create(1, 1, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        pixels[0] = 10; pixels[1] = 20; pixels[2] = 30; pixels[3] = 40;

        var model = order == ComponentOrder.GrayAlpha ? ColorModel.Gray : ColorModel.Rgb;
        var alpha = order is ComponentOrder.GrayAlpha or ComponentOrder.Bgra;
        var format = new PixelFormatDescriptor(model, order,
            containerBits == 8 ? SampleType.UInt8 : SampleType.UInt16, containerBits, containerBits,
            alpha: alpha ? AlphaSemantics.Straight : AlphaSemantics.None);

        var bytes = new byte[expected.Length];
        using var surface = SurfaceOf(Packed(1, 1, format), bytes);
        image.CopyTo(surface).IsLossless.ShouldBeTrue();
        bytes.ShouldBe(expected);

        // Read it back at the surface's own depth and write it out again: the second export must reproduce the
        // first byte for byte, which is what "the loop is closed" means.
        using var imported = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Format = containerBits == 16 ? WorkingFormat.Rgba16 : WorkingFormat.Rgba8,
        });
        var again = new byte[expected.Length];
        using var second = SurfaceOf(Packed(1, 1, format), again);
        imported.CopyTo(second).IsLossless.ShouldBeTrue();
        again.ShouldBe(expected);
    }

    [Fact]
    public void PaddedRowStride_LeavesThePaddingAlone()
    {
        const int width = 3, height = 2, rowStride = width * 4 + 7;
        using var image = Image.Create(width, height, WorkingFormat.Rgba8);
        for (var i = 0; i < image.WritablePixels.Length; i++)
            image.WritablePixels[i] = (byte)(i * 19 + 3);
        var expected = image.WritablePixels.ToArray();

        var bytes = new byte[rowStride * height];
        Array.Fill(bytes, (byte)0xEE);
        using var surface = SurfaceOf(Packed(width, height, PixelFormatDescriptor.Rgba8, rowStride: rowStride),
            bytes);
        image.CopyTo(surface);

        for (var y = 0; y < height; y++)
        {
            bytes.AsSpan(y * rowStride, width * 4).ToArray()
                .ShouldBe(expected.AsSpan(y * width * 4, width * 4).ToArray());
            for (var x = width * 4; x < rowStride; x++)
                bytes[y * rowStride + x].ShouldBe((byte)0xEE);
        }

        using var imported = Image.FromSurface(surface);
        imported.WritablePixels.ToArray().ShouldBe(expected);
    }

    [Fact]
    public void SixteenBitToEightBit_NeedsPermissionAndReportsTheLoss()
    {
        using var image = Image.Create(1, 1, WorkingFormat.Rgba16);
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(image.WritablePixels);
        samples[0] = 0x1234; samples[1] = 0x5678; samples[2] = 0x9ABC; samples[3] = 0xFEDC;

        var bytes = new byte[4];
        using var surface = SurfaceOf(Packed(1, 1, PixelFormatDescriptor.Rgba8), bytes);
        Should.Throw<ConversionNotAllowedException>(() => image.CopyTo(surface))
            .Loss.Kind.ShouldBe(ConversionLossKind.BitDepth);

        var report = image.CopyTo(surface, ConversionPolicy.AllowBitDepthReduction);
        bytes.ShouldBe(new byte[] { 0x12, 0x56, 0x9A, 0xFE });
        report.Losses.Count.ShouldBe(1);
        report.Losses[0].From.ShouldBe(16);
        report.Losses[0].To.ShouldBe(8);
    }

    [Fact]
    public void ReadOnlyLease_IsRefusedBeforeWriting()
    {
        using var image = Image.Create(2, 2, WorkingFormat.Rgba8);
        var bytes = new byte[2 * 2 * 4];
        Array.Fill(bytes, (byte)0x5A);
        using var surface = SurfaceOf(Packed(2, 2, PixelFormatDescriptor.Rgba8), bytes, writable: false);

        Should.Throw<InvalidOperationException>(() => image.CopyTo(surface));
        bytes.All(b => b == 0x5A).ShouldBeTrue();
    }

    [Fact]
    public void DisposedSurface_IsRefused()
    {
        using var image = Image.Create(2, 2, WorkingFormat.Rgba8);
        var surface = SurfaceOf(Packed(2, 2, PixelFormatDescriptor.Rgba8), new byte[16]);
        surface.Dispose();

        Should.Throw<ObjectDisposedException>(() => image.CopyTo(surface));
    }

    [Fact]
    public void PlanarDestinationWithAnAlphaPlane_IsRefusedRatherThanDropped()
    {
        // Planar YCbCr is writable, but a fourth plane is not: the working core has no YCbCr alpha, and
        // writing three planes into a surface that declares four would silently turn it opaque.
        using var image = Image.Create(2, 2, WorkingFormat.Rgba8);
        var luma = PixelFormatDescriptor.YCbCr(8);
        var color = new MediaColorInfo(
            ColorSignalling.Signalled, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
            MediaMatrixCoefficients.Bt709, fullRange: true, MediaChromaLocation.Left);
        using var planar = SurfaceOf(
            new ImageDescriptor(2, 2, ImageLayout.Planar, luma,
                [
                    new PlaneDescriptor(PlaneRole.Luma, luma, 2, 2),
                    new PlaneDescriptor(PlaneRole.ChromaCb, luma, 1, 1, offset: 4, subsamplingX: 2, subsamplingY: 2),
                    new PlaneDescriptor(PlaneRole.ChromaCr, luma, 1, 1, offset: 5, subsamplingX: 2, subsamplingY: 2),
                    new PlaneDescriptor(PlaneRole.Alpha, luma, 2, 2, offset: 6),
                ],
                color),
            new byte[10]);
        Should.Throw<NotSupportedException>(() => image.CopyTo(planar));
    }

    [Theory]
    [InlineData(BitAlignment.LeastSignificant, new ushort[] { 1023, 514, 0, 1023 })]
    [InlineData(BitAlignment.MostSignificant, new ushort[] { 65472, 32896, 0, 65472 })]
    public void TenBitDestination_MapsTheFullRangeValueIntoItsValidBits(
        BitAlignment alignment, ushort[] expected)
    {
        // 255 -> 1023 and 128 -> 514 in a 10-bit LSB container; MSB alignment keeps the value in the top bits,
        // so 255 becomes 0xFFC0 and 128 (0x8080) keeps its high 10 bits.
        using var image = Image.Create(1, 1, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        pixels[0] = 255; pixels[1] = 128; pixels[2] = 0; pixels[3] = 255;

        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt16, 16, 10,
            alignment, AlphaSemantics.Straight);
        var bytes = new byte[8];
        using var surface = SurfaceOf(Packed(1, 1, format), bytes);

        var report = image.CopyTo(surface);

        report.IsLossless.ShouldBeTrue("8-bit samples fit in ten bits; nothing is given up");
        var written = new ushort[4];
        for (var i = 0; i < 4; i++)
            written[i] = BitConverter.ToUInt16(bytes, i * 2);
        written.ShouldBe(expected);
    }

    [Fact]
    public void SixteenBitIntoTenBits_NeedsBitDepthPermission_AndReportsTheReduction()
    {
        using var image = Image.Create(1, 1, WorkingFormat.Rgba16);
        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt16, 16, 10,
            alpha: AlphaSemantics.Straight);
        using var surface = SurfaceOf(Packed(1, 1, format), new byte[8]);

        Should.Throw<ConversionNotAllowedException>(() => image.CopyTo(surface));

        var report = image.CopyTo(surface, ConversionPolicy.AllowBitDepthReduction);
        report.Contains(ConversionLossKind.BitDepth).ShouldBeTrue();
        report.Losses.ShouldHaveSingleItem().From.ShouldBe(16);
        report.Losses[0].To.ShouldBe(10);
    }

    [Fact]
    public void CopyTo_WritesTheRequestedFrame()
    {
        // A multi-frame image used to be writable only at frame 0, which made the export boundary useless for
        // anything but the first frame.
        using var image = Image.Load(AnimatedGif());
        image.FrameCount.ShouldBe(2);

        var bytes = new byte[4 * 4 * 4];
        using var surface = SurfaceOf(Packed(4, 4, PixelFormatDescriptor.Rgba8), bytes);

        image.CopyTo(surface, frameIndex: 1, ConversionPolicy.Strict);

        var expected = image.Frames[1].Pixels.View.Span.ToArray();
        bytes.ShouldBe(expected);
        bytes[0].ShouldBeLessThan((byte)80);   // frame 1 is blue, frame 0 is red

        Should.Throw<ArgumentOutOfRangeException>(
            () => image.CopyTo(surface, frameIndex: 2, ConversionPolicy.Strict));
    }

    private static byte[] AnimatedGif()
    {
        var red = new byte[4 * 4 * 4];
        var blue = new byte[4 * 4 * 4];
        for (var i = 0; i < red.Length; i += 4)
        {
            red[i] = 220; red[i + 1] = 30; red[i + 2] = 30; red[i + 3] = 255;
            blue[i] = 30; blue[i + 1] = 30; blue[i + 2] = 220; blue[i + 3] = 255;
        }

        return GifEncoder.EncodeAnimation(
            [
                new GifAnimationFrame(red, TimeSpan.FromMilliseconds(100)),
                new GifAnimationFrame(blue, TimeSpan.FromMilliseconds(200)),
            ], 4, 4, 4);
    }

    [Fact]
    public void DifferentGeometry_IsRefused()
    {
        using var image = Image.Create(4, 3, WorkingFormat.Rgba8);
        using var surface = SurfaceOf(Packed(3, 4, PixelFormatDescriptor.Rgba8), new byte[3 * 4 * 4]);

        Should.Throw<ArgumentException>(() => image.CopyTo(surface));
    }
}
