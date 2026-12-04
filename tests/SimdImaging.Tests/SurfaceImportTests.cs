using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// <see cref="Image.FromSurface"/> is the only way pixels that did not come from a file reach an operator. These
/// tests pin what the boundary promises: every supported packed layout reads through the plane's own offset,
/// stride and pixel stride; depth follows one rule rather than a per-call guess; the loss policy gates a
/// narrowing and the report still records it; and the descriptor's orientation and density survive into
/// <see cref="Image.Info"/> instead of being dropped at the door.
/// </summary>
public class SurfaceImportTests
{
    private static ImageDescriptor Packed(
        int width, int height, PixelFormatDescriptor format, int rowStride = 0, int pixelStride = 0) =>
        new(width, height, ImageLayout.Packed, format,
            [new PlaneDescriptor(PlaneRole.Color, format, width, height,
                rowStride: rowStride, pixelStride: pixelStride)],
            MediaColorInfo.AssumedSrgb);

    private static PixelSurface SurfaceOf(ImageDescriptor descriptor, byte[] bytes) =>
        PixelSurface.Create(descriptor, PixelLease.Borrow((Memory<byte>)bytes));

    private static void Fill(Span<byte> pixels)
    {
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(i * 37 + 11);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rgba8Surface_RoundTripsTheWorkingBytes(bool bigEndian16)
    {
        // 8-bit has no byte order, so the flag selects the 16-bit half of the round trip instead: a source
        // written to a 16-bit surface and read back must return the bytes it started with.
        using var source = Image.Create(9, 7, WorkingFormat.Rgba8);
        Fill(source.WritablePixels);
        var expected = source.WritablePixels.ToArray();

        var format = bigEndian16 ? PixelFormatDescriptor.Rgba16 : PixelFormatDescriptor.Rgba8;
        var bytes = new byte[source.Width * source.Height * format.BytesPerPixel];
        source[0].Pixels.TryCopyTo(bytes, 0, format).ShouldBeTrue();

        using var surface = SurfaceOf(Packed(source.Width, source.Height, format), bytes);
        using var imported = Image.FromSurface(surface, new SurfaceImportOptions
        {
            // A 16-bit surface narrowed to Rgba8 is a declared loss; the round trip is still exact because
            // the write path stretched by ×257 and the read path keeps the high byte.
            Conversion = bigEndian16 ? ConversionPolicy.AllowBitDepthReduction : ConversionPolicy.Strict,
        });

        imported.Format.ShouldBe(WorkingFormat.Rgba8);
        imported.Width.ShouldBe(9);
        imported.Height.ShouldBe(7);
        imported.WritablePixels.ToArray().ShouldBe(expected);
    }

    [Fact]
    public void Bgra8Surface_SwizzlesBackToRgba()
    {
        using var source = Image.Create(5, 3, WorkingFormat.Rgba8);
        Fill(source.WritablePixels);
        var expected = source.WritablePixels.ToArray();

        var bgra = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Bgra, SampleType.UInt8, 8, 8, alpha: AlphaSemantics.Straight);
        var bytes = new byte[source.Width * source.Height * 4];
        source[0].Pixels.TryCopyTo(bytes, 0, bgra).ShouldBeTrue();

        using var surface = SurfaceOf(Packed(source.Width, source.Height, bgra), bytes);
        using var imported = Image.FromSurface(surface);

        imported.WritablePixels.ToArray().ShouldBe(expected);
    }

    [Theory]
    [InlineData(ComponentOrder.Rgba, 8)]
    [InlineData(ComponentOrder.Rgba, 16)]
    [InlineData(ComponentOrder.Bgra, 8)]
    [InlineData(ComponentOrder.Bgra, 16)]
    public void FourComponentOrders_ReadBackTheBytesTheirLayoutNames(ComponentOrder order, int containerBits)
    {
        // Each (order, depth) pair has its own row loop, and a wrong permutation there produces a plausible image
        // rather than an exception. The bytes are built here by hand from the pixels the test wants back, so a
        // matching mistake on the write side cannot hide one on the read side.
        using var expected = Image.Create(6, 4, WorkingFormat.Rgba8);
        Fill(expected.WritablePixels);
        var pixels = expected.WritablePixels.ToArray();

        var componentBytes = containerBits / 8;
        var swapped = order == ComponentOrder.Bgra;
        var bytes = new byte[pixels.Length / 4 * 4 * componentBytes];
        for (var p = 0; p < pixels.Length / 4; p++)
        {
            for (var c = 0; c < 4; c++)
            {
                var from = swapped && c < 3 ? 2 - c : c;
                var value = pixels[p * 4 + from];
                var to = p * 4 * componentBytes + c * componentBytes;
                bytes[to] = value;
                if (componentBytes == 2)
                    bytes[to + 1] = value;   // 8 -> 16 is x257, so both bytes of the sample are the input byte.
            }
        }

        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, order,
            componentBytes == 1 ? SampleType.UInt8 : SampleType.UInt16,
            containerBits, containerBits, alpha: AlphaSemantics.Straight);

        using var surface = SurfaceOf(Packed(expected.Width, expected.Height, format), bytes);
        using var imported = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Conversion = componentBytes == 2 ? ConversionPolicy.AllowBitDepthReduction : ConversionPolicy.Strict,
        });

        imported.WritablePixels.ToArray().ShouldBe(pixels);
    }

    [Theory]
    [InlineData(ComponentOrder.Rgba)]
    [InlineData(ComponentOrder.Bgra)]
    public void EightBitSurface_WidensToRgba16ByX257(ComponentOrder order)
    {
        using var expected = Image.Create(5, 3, WorkingFormat.Rgba8);
        Fill(expected.WritablePixels);
        var pixels = expected.WritablePixels.ToArray();

        var swapped = order == ComponentOrder.Bgra;
        var bytes = new byte[pixels.Length];
        for (var p = 0; p < pixels.Length / 4; p++)
        {
            for (var c = 0; c < 4; c++)
                bytes[p * 4 + c] = pixels[p * 4 + (swapped && c < 3 ? 2 - c : c)];
        }

        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, order, SampleType.UInt8, 8, 8, alpha: AlphaSemantics.Straight);

        using var surface = SurfaceOf(Packed(expected.Width, expected.Height, format), bytes);
        using var imported = Image.FromSurface(surface, new SurfaceImportOptions { Format = WorkingFormat.Rgba16 });

        imported.Format.ShouldBe(WorkingFormat.Rgba16);
        var wide = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(imported.WritablePixels);
        for (var i = 0; i < pixels.Length; i++)
            wide[i].ShouldBe((ushort)(pixels[i] * 257));
    }

    [Fact]
    public void Rgb8Surface_GainsOpaqueAlphaInsteadOfInventingOne()
    {
        using var source = Image.Create(4, 2, WorkingFormat.Rgba8);
        Fill(source.WritablePixels);

        var rgb = new PixelFormatDescriptor(ColorModel.Rgb, ComponentOrder.Rgb, SampleType.UInt8, 8, 8);
        var bytes = new byte[source.Width * source.Height * 3];
        source[0].Pixels.TryCopyTo(bytes, 0, rgb).ShouldBeTrue();

        using var surface = SurfaceOf(Packed(source.Width, source.Height, rgb), bytes);
        using var imported = Image.FromSurface(surface);

        var pixels = imported.WritablePixels;
        var original = source.WritablePixels;
        for (var i = 0; i < source.Width * source.Height; i++)
        {
            pixels[i * 4].ShouldBe(original[i * 4]);
            pixels[i * 4 + 1].ShouldBe(original[i * 4 + 1]);
            pixels[i * 4 + 2].ShouldBe(original[i * 4 + 2]);
            pixels[i * 4 + 3].ShouldBe((byte)255);
        }
    }

    [Fact]
    public void Gray8Surface_ReachesEveryChannelAsBt601Luma()
    {
        var gray = PixelFormatDescriptor.Gray8;
        var bytes = new byte[] { 10, 200, 255, 0 };
        using var surface = SurfaceOf(Packed(4, 1, gray), bytes);
        using var imported = Image.FromSurface(surface);

        var pixels = imported.WritablePixels;
        for (var x = 0; x < 4; x++)
        {
            var value = bytes[x];
            pixels[x * 4].ShouldBe(value);
            pixels[x * 4 + 1].ShouldBe(value);
            pixels[x * 4 + 2].ShouldBe(value);
            pixels[x * 4 + 3].ShouldBe((byte)255);
        }
    }

    [Fact]
    public void PaddedRowAndPixelStride_AreAddressedNotAssumed()
    {
        // 3x2 RGBA8 with a 7-byte pixel stride and an 11-byte row gap. The padding is 0xEE; reading it as
        // pixel data would be immediately visible, and writing to it would corrupt the caller's buffer.
        const int width = 3, height = 2;
        const int pixelStride = 7, rowStride = 3 * 7 + 11;
        var bytes = new byte[rowStride * height];
        Array.Fill(bytes, (byte)0xEE);

        var format = PixelFormatDescriptor.Rgba8;
        var expected = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                for (var c = 0; c < 4; c++)
                {
                    var value = (byte)(y * 40 + x * 10 + c);
                    bytes[y * rowStride + x * pixelStride + c] = value;
                    expected[(y * width + x) * 4 + c] = value;
                }
            }
        }

        var descriptor = Packed(width, height, format, rowStride: rowStride, pixelStride: pixelStride);
        using var surface = SurfaceOf(descriptor, bytes);
        using var imported = Image.FromSurface(surface);

        imported.WritablePixels.ToArray().ShouldBe(expected);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                for (var c = 4; c < pixelStride; c++)
                    bytes[y * rowStride + x * pixelStride + c].ShouldBe((byte)0xEE);
            }

            for (var c = width * pixelStride; c < rowStride; c++)
                bytes[y * rowStride + c].ShouldBe((byte)0xEE);
        }
    }

    [Theory]
    [InlineData(BitAlignment.LeastSignificant)]
    [InlineData(BitAlignment.MostSignificant)]
    public void TenBitInSixteen_IsRescaledNotTruncated(BitAlignment alignment)
    {
        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt16, 16, 10, alignment,
            AlphaSemantics.Straight);
        var shift = alignment == BitAlignment.MostSignificant ? 6 : 0;
        var samples = new ushort[] { 0, 1023, 512, 1023 };
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), (ushort)(samples[i] << shift));

        using var surface = SurfaceOf(Packed(1, 1, format), bytes);
        using var imported = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Conversion = ConversionPolicy.AllowBitDepthReduction,
        });

        // 512/1023 of 255 rounds to 128; a high-byte truncation would have given 2 for every sample.
        imported.WritablePixels.ToArray().ShouldBe(new byte[] { 0, 255, 128, 255 });
        imported.Conversion.Losses.Count.ShouldBe(1);
        imported.Conversion.Losses[0].Kind.ShouldBe(ConversionLossKind.BitDepth);
        imported.Conversion.Losses[0].From.ShouldBe(10);
        imported.Conversion.Losses[0].To.ShouldBe(8);
    }

    [Theory]
    [InlineData(BitAlignment.LeastSignificant, WorkingFormat.Rgba8, new byte[] { 0, 255, 128, 255 })]
    [InlineData(BitAlignment.MostSignificant, WorkingFormat.Rgba8, new byte[] { 0, 255, 128, 255 })]
    [InlineData(BitAlignment.LeastSignificant, WorkingFormat.Rgba16,
        new byte[] { 0, 0, 255, 255, 8, 128, 255, 255 })]
    public void TwelveBitInSixteen_IsRescaledByItsValidBits(
        BitAlignment alignment, WorkingFormat target, byte[] expected)
    {
        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt16, 16, 12, alignment,
            AlphaSemantics.Straight);
        var shift = alignment == BitAlignment.MostSignificant ? 4 : 0;
        var samples = new ushort[] { 0, 4095, 2048, 4095 };
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(
                bytes.AsSpan(i * 2), (ushort)(samples[i] << shift));

        using var surface = SurfaceOf(Packed(1, 1, format), bytes);
        using var imported = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Format = target,
            Conversion = target == WorkingFormat.Rgba8
                ? ConversionPolicy.AllowBitDepthReduction
                : ConversionPolicy.Strict,
        });

        imported.WritablePixels.ToArray().ShouldBe(expected);
        imported.NativeFormat.ShouldBe(target == WorkingFormat.Rgba8
            ? PixelFormatDescriptor.Rgba8
            : PixelFormatDescriptor.Rgba16);
        if (target == WorkingFormat.Rgba8)
        {
            imported.Conversion.Losses[0].Kind.ShouldBe(ConversionLossKind.BitDepth);
            imported.Conversion.Losses[0].From.ShouldBe(12);
        }
        else
        {
            imported.Conversion.IsLossless.ShouldBeTrue();
        }
    }

    [Fact]
    public void SixteenBitSurface_ToRgba8_KeepsTheHighByte()
    {
        var format = PixelFormatDescriptor.Rgba16;
        var bytes = new byte[4 * 2];
        for (var i = 0; i < 4; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), 0x1234);

        using var surface = SurfaceOf(Packed(1, 1, format), bytes);
        using var imported = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Conversion = ConversionPolicy.AllowBitDepthReduction,
        });

        imported.WritablePixels.ToArray().ShouldBe(new byte[] { 0x12, 0x12, 0x12, 0x12 });
    }

    [Fact]
    public void NarrowingWithoutPermission_IsRefusedBeforeAnyBufferIsRented()
    {
        var bytes = new byte[4 * 2];
        using var surface = SurfaceOf(Packed(1, 1, PixelFormatDescriptor.Rgba16), bytes);

        var error = Should.Throw<ConversionNotAllowedException>(() => Image.FromSurface(surface));
        error.Loss.Kind.ShouldBe(ConversionLossKind.BitDepth);
    }

    [Fact]
    public void Rgba16Destination_KeepsFullRangeAndIsNotLabelledAsTenBit()
    {
        // A 10-bit surface imported into Rgba16 is full-range 16-bit data. Reporting 10 valid bits here would
        // make a later 16-to-8 save rescale by the wrong depth.
        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt16, 16, 10, alpha: AlphaSemantics.Straight);
        var bytes = new byte[4 * 2];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes, 1023);

        using var surface = SurfaceOf(Packed(1, 1, format), bytes);
        using var imported = Image.FromSurface(surface, new SurfaceImportOptions { Format = WorkingFormat.Rgba16 });

        imported.Format.ShouldBe(WorkingFormat.Rgba16);
        imported.NativeFormat.ShouldBe(PixelFormatDescriptor.Rgba16);
        imported.Conversion.IsLossless.ShouldBeTrue();

        var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(imported.WritablePixels);
        pixels[0].ShouldBe((ushort)65535);
    }

    [Fact]
    public void OrientationAndDensity_TravelIntoTheImageHeader()
    {
        var descriptor = new ImageDescriptor(
            6, 4, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 6, 4)],
            MediaColorInfo.AssumedSrgb,
            orientation: PixelOrientation.Rotate90,
            resolution: new ImageDensity(300, 300, DensityUnit.Inch));

        using var surface = SurfaceOf(descriptor, new byte[6 * 4 * 4]);
        using var imported = Image.FromSurface(surface);

        imported.Info.Orientation.ShouldBe(PixelOrientation.Rotate90);
        imported.Info.Width.ShouldBe(6);
        imported.Info.Height.ShouldBe(4);
        imported.Info.Resolution.ShouldNotBeNull();
        imported.Info.Resolution!.Value.X.ShouldBe(300);
        imported.Info.Resolution!.Value.Unit.ShouldBe(DensityUnit.Inch);
    }

    [Fact]
    public void PlanarYuvSurface_ImportsWithTheMatrixConsumed()
    {
        var luma = PixelFormatDescriptor.YCbCr(8);
        var descriptor = new ImageDescriptor(4, 2, ImageLayout.Planar, luma,
            [
                new PlaneDescriptor(PlaneRole.Luma, luma, 4, 2),
                new PlaneDescriptor(PlaneRole.ChromaCb, luma, 2, 1, offset: 8, subsamplingX: 2, subsamplingY: 2),
                new PlaneDescriptor(PlaneRole.ChromaCr, luma, 2, 1, offset: 10, subsamplingX: 2, subsamplingY: 2),
            ],
            new MediaColorInfo(ColorSignalling.Signalled, MediaColorPrimaries.Bt709,
                SampleTransferCurve.Srgb, MediaMatrixCoefficients.Bt709, fullRange: false));

        var bytes = new byte[12];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(40 + i * 17);

        using var surface = SurfaceOf(descriptor, bytes);
        using var imported = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Conversion = ConversionPolicy.AllowChromaResample,
        });

        using var expected = ImageImporter.ToBuffer(surface, WorkingFormat.Rgba8, null,
            ConversionPolicy.AllowChromaResample, out _);
        imported.WritablePixels.ToArray().ShouldBe(expected.View.Span.ToArray());

        imported.Color.Matrix.ShouldBe(MediaMatrixCoefficients.Identity);
        imported.Color.FullRange.ShouldBeTrue();
        imported.Color.Primaries.ShouldBe(MediaColorPrimaries.Bt709);
        imported.Color.Transfer.ShouldBe(SampleTransferCurve.Srgb);
    }

    [Fact]
    public void DisposedSurface_IsRefused()
    {
        var surface = SurfaceOf(Packed(2, 2, PixelFormatDescriptor.Rgba8), new byte[16]);
        surface.Dispose();

        Should.Throw<ObjectDisposedException>(() => Image.FromSurface(surface));
    }

    [Fact]
    public void PremultipliedSurface_IsRefusedRatherThanRelabelled()
    {
        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt8, 8, 8, alpha: AlphaSemantics.Premultiplied);
        using var surface = SurfaceOf(Packed(1, 1, format), new byte[4]);

        Should.Throw<NotSupportedException>(() => Image.FromSurface(surface));
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba32F)]
    public void FloatDestination_IsRefused(WorkingFormat format)
    {
        using var surface = SurfaceOf(Packed(1, 1, PixelFormatDescriptor.Rgba8), new byte[4]);

        Should.Throw<NotSupportedException>(() =>
            Image.FromSurface(surface, new SurfaceImportOptions { Format = format }));
    }
}
