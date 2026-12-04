using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Color;

namespace SimdImaging.Tests;

/// <summary>
/// A packed 4:2:2 group — YUY2, UYVY, Y210 — is the shape a camera and a video decoder actually hand over, and it
/// is one plane rather than three. The promise is that it converts to exactly the bytes the equivalent planar
/// surface would: the planar path is the reference here, so a mistake in the group's sample positions shows up as
/// a difference rather than as a slightly wrong picture.
/// </summary>
public class PackedYuvImportTests
{
    private const int Width = 10;
    private const int Height = 6;

    private static ImageDescriptor Packed422(int width, int height, PixelFormatDescriptor format) =>
        new(width, height, ImageLayout.Packed, format,
            [new PlaneDescriptor(PlaneRole.Color, format, width / 2, height, subsamplingX: 2)],
            Color());

    private static ImageDescriptor Planar422(int width, int height, int validBits)
    {
        var format = PixelFormatDescriptor.YCbCr(validBits);
        var componentBytes = format.BytesPerComponent;
        var lumaBytes = (long)width * height * componentBytes;
        var chromaBytes = (long)(width / 2) * height * componentBytes;
        return new ImageDescriptor(width, height, ImageLayout.Planar, format,
            [
                new PlaneDescriptor(PlaneRole.Luma, format, width, height),
                new PlaneDescriptor(PlaneRole.ChromaCb, format, width / 2, height,
                    offset: lumaBytes, subsamplingX: 2),
                new PlaneDescriptor(PlaneRole.ChromaCr, format, width / 2, height,
                    offset: lumaBytes + chromaBytes, subsamplingX: 2),
            ],
            Color());
    }

    private static MediaColorInfo Color() =>
        new(ColorSignalling.Signalled, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
            MediaMatrixCoefficients.Bt709, fullRange: false, MediaChromaLocation.Left);

    private static byte Luma(int x, int y) => (byte)(16 + (x * 17 + y * 23) % 220);

    private static byte Cb(int group, int y) => (byte)(16 + (group * 31 + y * 7) % 240);

    private static byte Cr(int group, int y) => (byte)(16 + (group * 11 + y * 41) % 240);

    /// <summary>One row of groups in the packed order, each sample written at <paramref name="sampleBytes"/>.</summary>
    private static void WriteGroup(
        Span<byte> destination, int offset, int luma0, int luma1, int cb, int cr, bool yuvFirst, int sampleBytes)
    {
        Span<int> samples = stackalloc int[4];
        if (yuvFirst)
        {
            samples[0] = luma0; samples[1] = cb; samples[2] = luma1; samples[3] = cr;
        }
        else
        {
            samples[0] = cb; samples[1] = luma0; samples[2] = cr; samples[3] = luma1;
        }

        for (var i = 0; i < 4; i++)
        {
            var at = offset + i * sampleBytes;
            if (sampleBytes == 1)
                destination[at] = (byte)samples[i];
            else
                BinaryPrimitives.WriteUInt16LittleEndian(destination[at..], (ushort)samples[i]);
        }
    }

    private static (byte[] Packed, byte[] Planar) Samples(ComponentOrder order, int validBits)
    {
        var componentBytes = validBits > 8 ? 2 : 1;
        var packed = new byte[Width * Height * 2 * componentBytes];
        var planar = new byte[(Width * Height + 2 * (Width / 2) * Height) * componentBytes];

        var lumaBytes = Width * Height * componentBytes;
        var chromaBytes = (Width / 2) * Height * componentBytes;

        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var value = Luma(x, y) ;
                WriteSample(planar, (y * Width + x) * componentBytes, value, componentBytes);
            }

            for (var g = 0; g < Width / 2; g++)
            {
                var cb = Cb(g, y) ;
                var cr = Cr(g, y) ;
                WriteSample(planar, lumaBytes + (y * (Width / 2) + g) * componentBytes, cb, componentBytes);
                WriteSample(planar, lumaBytes + chromaBytes + (y * (Width / 2) + g) * componentBytes, cr,
                    componentBytes);

                var groupOffset = (y * Width * 2 + g * 4) * componentBytes;
                WriteGroup(packed, groupOffset, Luma(g * 2, y), Luma(g * 2 + 1, y), Cb(g, y), Cr(g, y),
                    order == ComponentOrder.Yuyv, componentBytes);
            }
        }

        return (packed, planar);
    }

    private static void WriteSample(byte[] buffer, int offset, int value, int componentBytes)
    {
        if (componentBytes == 1)
            buffer[offset] = (byte)value;
        else
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset), (ushort)value);
    }

    private static PixelSurface Surface(ImageDescriptor descriptor, byte[] bytes) =>
        PixelSurface.Create(descriptor, PixelLease.Borrow((Memory<byte>)bytes));

    [Theory]
    [InlineData(ComponentOrder.Yuyv, 8)]
    [InlineData(ComponentOrder.Uyvy, 8)]
    [InlineData(ComponentOrder.Yuyv, 10)]
    [InlineData(ComponentOrder.Uyvy, 10)]
    public void Packed422_ConvertsToTheSameBytesAsThePlanarSurface(ComponentOrder order, int validBits)
    {
        var target = validBits > 8 ? WorkingFormat.Rgba16 : WorkingFormat.Rgba8;
        var (packedBytes, planarBytes) = Samples(order, validBits);

        using var packed = Surface(Packed422(Width, Height, PixelFormatDescriptor.Yuv422(order, validBits)),
            packedBytes);
        using var planar = Surface(Planar422(Width, Height, validBits), planarBytes);

        using var fromPacked = ImageImporter.ToBuffer(packed, target, null,
            ConversionPolicy.AllowChromaResample, out var packedReport);
        using var fromPlanar = ImageImporter.ToBuffer(planar, target, null,
            ConversionPolicy.AllowChromaResample, out var planarReport);

        var a = fromPacked.View.Span;
        var b = fromPlanar.View.Span;
        var mismatch = -1;
        for (var i = 0; i < a.Length && mismatch < 0; i++)
        {
            if (a[i] != b[i])
                mismatch = i;
        }

        mismatch.ShouldBe(-1,
            $"{order} {validBits}-bit: first difference at byte {mismatch} (pixel {mismatch / 4}) — a packed " +
            "group must convert to the same bytes as the equivalent planes");

        // Same loss, same report: a packed group is 4:2:2 and upsampling it is a loss like any other.
        packedReport.Losses.Count.ShouldBe(planarReport.Losses.Count);
        packedReport.Losses.ShouldContain(l => l.Kind == ConversionLossKind.ChromaResample);
    }

    [Theory]
    [InlineData(ComponentOrder.Yuyv, 8)]
    [InlineData(ComponentOrder.Uyvy, 8)]
    [InlineData(ComponentOrder.Yuyv, 10)]
    [InlineData(ComponentOrder.Uyvy, 10)]
    public void Packed422_VectorPathMatchesItsScalarTwin(ComponentOrder order, int validBits)
    {
        // The strided luma load is new arithmetic-free code, but a lane selected from the wrong position would
        // still produce a plausible image. The scalar twin is the specification.
        var (packedBytes, _) = Samples(order, validBits);
        var samples = MemoryMarshal.Cast<byte, ushort>(packedBytes);
        if (validBits <= 8)
        {
            // The 8-bit path widens inside the importer, so drive the layout directly with 16-bit samples.
            var widened = new ushort[packedBytes.Length];
            for (var i = 0; i < packedBytes.Length; i++)
                widened[i] = packedBytes[i];
            samples = widened;
        }

        var layout = new YuvLayout(Width, Height, Width / 2, Height, 2, 1, validBits,
            MediaMatrixCoefficients.Bt709, fullRange: false, MediaChromaLocation.Left,
            lumaRowStride: Width * 2, chromaRowStride: Width / 2,
            chromaComponentStride: 4,
            cbOffset: order == ComponentOrder.Yuyv ? 1 : 0,
            crOffset: order == ComponentOrder.Yuyv ? 3 : 2,
            lumaComponentStride: 2,
            lumaOffset: order == ComponentOrder.Yuyv ? 0 : 1);

        var target = validBits > 8 ? WorkingFormat.Rgba16 : WorkingFormat.Rgba8;
        using var vector = WorkingBuffer.Rent(Width, Height, target);
        using var scalar = WorkingBuffer.Rent(Width, Height, target);
        try
        {
            YuvConversion.ForceScalar = false;
            YuvConversion.ToRgba(samples, samples, samples, layout, vector.View,
                ConversionPolicy.AllowChromaResample);

            YuvConversion.ForceScalar = true;
            YuvConversion.ToRgba(samples, samples, samples, layout, scalar.View,
                ConversionPolicy.AllowChromaResample);
        }
        finally
        {
            YuvConversion.ForceScalar = false;
        }

        vector.View.Span.SequenceEqual(scalar.View.Span).ShouldBeTrue(
            $"{order} {validBits}-bit: the vector path and the scalar twin must produce the same bytes");
    }

    [Fact]
    public void Packed422_WithoutChromaPermission_IsRefused()
    {
        var (packedBytes, _) = Samples(ComponentOrder.Yuyv, 8);
        using var surface = Surface(Packed422(Width, Height, PixelFormatDescriptor.Yuv422(ComponentOrder.Yuyv, 8)),
            packedBytes);

        var error = Should.Throw<ConversionNotAllowedException>(() =>
            ImageImporter.ToBuffer(surface, WorkingFormat.Rgba8, null, ConversionPolicy.Strict, out _));
        error.Loss.Kind.ShouldBe(ConversionLossKind.ChromaResample);
    }

    [Fact]
    public void OddWidth_IsRefusedByTheDescriptor()
    {
        var format = PixelFormatDescriptor.Yuv422(ComponentOrder.Yuyv, 8);
        var error = Should.Throw<ArgumentException>(() => new ImageDescriptor(
            9, 4, ImageLayout.Packed, format,
            [new PlaneDescriptor(PlaneRole.Color, format, 4, 4, subsamplingX: 2)],
            Color()));

        error.Message.ShouldContain("even");
    }

    [Fact]
    public void GroupCountThatDoesNotCoverTheRow_IsRefused()
    {
        var format = PixelFormatDescriptor.Yuv422(ComponentOrder.Yuyv, 8);
        Should.Throw<ArgumentException>(() => new ImageDescriptor(
            10, 4, ImageLayout.Packed, format,
            [new PlaneDescriptor(PlaneRole.Color, format, 10, 4)],
            Color()));
    }

    [Fact]
    public void PaddedPackedRow_ReadsTheSameGroups()
    {
        // A video pipeline pads rows to a macroblock boundary. The chroma row stride is derived from the plane's
        // row stride, not assumed tight, so the padding must not shift which group a row reads.
        const int padding = 4;
        var tight = new byte[Width * Height * 2];
        var padded = new byte[(Width * 2 + padding) * Height];
        for (var y = 0; y < Height; y++)
        {
            for (var g = 0; g < Width / 2; g++)
            {
                var from = (y * Width * 2 + g * 4);
                var to = y * (Width * 2 + padding) + g * 4;
                WriteGroup(padded, to, Luma(g * 2, y), Luma(g * 2 + 1, y), Cb(g, y), Cr(g, y),
                    yuvFirst: true, sampleBytes: 1);
                WriteGroup(tight, from, Luma(g * 2, y), Luma(g * 2 + 1, y), Cb(g, y), Cr(g, y),
                    yuvFirst: true, sampleBytes: 1);
            }
        }

        var format = PixelFormatDescriptor.Yuv422(ComponentOrder.Yuyv, 8);
        var paddedDescriptor = new ImageDescriptor(Width, Height, ImageLayout.Packed, format,
            [new PlaneDescriptor(PlaneRole.Color, format, Width / 2, Height, subsamplingX: 2,
                rowStride: Width * 2 + padding)],
            Color());

        using var tightSurface = Surface(Packed422(Width, Height, format), tight);
        using var paddedSurface = Surface(paddedDescriptor, padded);

        using var a = ImageImporter.ToBuffer(tightSurface, WorkingFormat.Rgba8, null,
            ConversionPolicy.AllowChromaResample, out _);
        using var b = ImageImporter.ToBuffer(paddedSurface, WorkingFormat.Rgba8, null,
            ConversionPolicy.AllowChromaResample, out _);

        b.View.Span.SequenceEqual(a.View.Span).ShouldBeTrue(
            "row padding must not change which group a row's chroma comes from");
    }

    [Theory]
    [InlineData(ComponentOrder.Yuyv, 8)]
    [InlineData(ComponentOrder.Uyvy, 8)]
    [InlineData(ComponentOrder.Yuyv, 10)]
    [InlineData(ComponentOrder.Uyvy, 10)]
    public void PackedExport_MatchesTheEquivalentPlanarExport(ComponentOrder order, int validBits)
    {
        // The export direction is the mirror of the import: a packed 4:2:2 target must receive exactly the
        // samples the equivalent planar 4:2:2 target receives, at the group positions the reader looks for.
        var componentBytes = validBits > 8 ? 2 : 1;
        var working = validBits > 8 ? WorkingFormat.Rgba16 : WorkingFormat.Rgba8;
        var format = PixelFormatDescriptor.Yuv422(order, validBits);

        using var image = Image.Create(Width, Height, working);
        var pixels = image.WritablePixels;
        for (var i = 0; i < pixels.Length; i += componentBytes)
        {
            var value = (byte)((i * 37 + (i >> 5) * 11) & 0xFF);
            if (componentBytes == 1)
                pixels[i] = value;
            else
                BinaryPrimitives.WriteUInt16LittleEndian(pixels[i..], (ushort)(value * 257));
        }

        var packedBytes = new byte[Width * Height * 2 * componentBytes];
        var planarBytes = new byte[(Width * Height + 2 * (Width / 2) * Height) * componentBytes];
        using var packedSurface = Surface(Packed422(Width, Height, format), packedBytes);
        using var planarSurface = Surface(Planar422(Width, Height, validBits), planarBytes);

        // 16-bit working samples into a 10-bit container is a bit-depth reduction; both targets take the same
        // authorisation, which is what makes the two outputs comparable at all.
        const ConversionPolicy policy = ConversionPolicy.AllowChromaResample | ConversionPolicy.AllowBitDepthReduction;
        image.CopyTo(packedSurface, policy);
        image.CopyTo(planarSurface, policy);

        int Read(byte[] buffer, int offset) => componentBytes == 1
            ? buffer[offset]
            : BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset));

        var lumaBytes = Width * Height * componentBytes;
        var chromaBytes = (Width / 2) * Height * componentBytes;
        var yuvFirst = order == ComponentOrder.Yuyv;

        for (var y = 0; y < Height; y++)
        {
            for (var g = 0; g < Width / 2; g++)
            {
                var group = (y * Width * 2 + g * 4) * componentBytes;
                var luma0 = (y * Width + g * 2) * componentBytes;
                var luma1 = (y * Width + g * 2 + 1) * componentBytes;
                var cb = lumaBytes + (y * (Width / 2) + g) * componentBytes;
                var cr = lumaBytes + chromaBytes + (y * (Width / 2) + g) * componentBytes;

                Read(packedBytes, group + (yuvFirst ? 0 : 1) * componentBytes)
                    .ShouldBe(Read(planarBytes, luma0), $"{order}: luma of pixel {g * 2}, row {y}");
                Read(packedBytes, group + (yuvFirst ? 1 : 0) * componentBytes)
                    .ShouldBe(Read(planarBytes, cb), $"{order}: Cb of group {g}, row {y}");
                Read(packedBytes, group + (yuvFirst ? 2 : 3) * componentBytes)
                    .ShouldBe(Read(planarBytes, luma1), $"{order}: luma of pixel {g * 2 + 1}, row {y}");
                Read(packedBytes, group + (yuvFirst ? 3 : 2) * componentBytes)
                    .ShouldBe(Read(planarBytes, cr), $"{order}: Cr of group {g}, row {y}");
            }
        }
    }

    [Fact]
    public void CapabilityTable_AnswersBothDirections()
    {
        // One table. The reader accepts the packed 4:2:2 orders; the row writer does not, because it lays out one
        // four-component pixel and has no second pixel to average chroma over — `Image.CopyTo` routes a packed
        // 4:2:2 target to `CopyYuv`, which does. The three layouts that used to be import-only are writable now.
        PackedFormats.CanRead(PixelFormatDescriptor.Yuv422(ComponentOrder.Yuyv, 8)).ShouldBeTrue();
        PackedFormats.CanRead(PixelFormatDescriptor.Yuv422(ComponentOrder.Uyvy, 10)).ShouldBeTrue();
        PackedFormats.CanWrite(PixelFormatDescriptor.Yuv422(ComponentOrder.Yuyv, 8)).ShouldBeFalse();

        PackedFormats.CanWrite(PixelFormatDescriptor.Gray8).ShouldBeTrue();
        PackedFormats.CanWrite(new PixelFormatDescriptor(
            ColorModel.Gray, ComponentOrder.GrayAlpha, SampleType.UInt16, 16, 16,
            alpha: AlphaSemantics.Straight)).ShouldBeTrue();
        PackedFormats.CanWrite(new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Bgr, SampleType.UInt16, 16, 16)).ShouldBeTrue();

        PackedFormats.TryGetLayout(PixelFormatDescriptor.Yuv422(ComponentOrder.Uyvy, 8), out var layout)
            .ShouldBeTrue();
        layout.IsYuv422.ShouldBeTrue();
        (layout.Luma, layout.Cb, layout.Cr).ShouldBe((1, 0, 2));

        // The table answers the caller's question, not a narrower one: a float 4:2:2 surface has a known layout
        // but no integer converter, so both directions say no rather than "yes, and then throw".
        var floatGroup = new PixelFormatDescriptor(
            ColorModel.YCbCr, ComponentOrder.Yuyv, SampleType.Float32, 32, 32);
        PackedFormats.TryGetLayout(floatGroup, out _).ShouldBeTrue();
        PackedFormats.CanRead(floatGroup).ShouldBeFalse();
        PackedFormats.CanWrite(floatGroup).ShouldBeFalse();
    }
}
