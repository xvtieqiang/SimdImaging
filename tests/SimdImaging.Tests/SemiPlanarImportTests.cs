using System.Runtime.InteropServices;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// Semi-planar is the third layout P0 promises. An NV12 / NV21 / P010 frame must produce exactly what the same
/// samples produce as three separate planes — same bytes, same losses — or the layout enum would be a promise
/// the conversion does not keep.
/// </summary>
public class SemiPlanarImportTests
{
    private const int Width = 4;
    private const int Height = 2;
    private const int ChromaWidth = Width / 2;
    private const int ChromaHeight = Height / 2;

    private static MediaColorInfo Color => new(
        ColorSignalling.Signalled, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
        MediaMatrixCoefficients.Bt709, fullRange: true);

    private static PixelSurface Surface(
        ImageLayout layout, PixelFormatDescriptor lumaFormat, PixelFormatDescriptor chromaFormat,
        byte[] bytes, int lumaStride = 0, int chromaStride = 0, bool cbFirst = true) =>
        PixelSurface.Create(
            new ImageDescriptor(Width, Height, layout, lumaFormat,
                layout == ImageLayout.SemiPlanar
                    ? [
                        new PlaneDescriptor(PlaneRole.Luma, lumaFormat, Width, Height, rowStride: lumaStride),
                        new PlaneDescriptor(PlaneRole.ChromaCb, chromaFormat, ChromaWidth, ChromaHeight,
                            offset: lumaStride == 0 ? Width * Height : lumaStride * Height,
                            rowStride: chromaStride,
                            subsamplingX: 2, subsamplingY: 2),
                    ]
                    : [
                        new PlaneDescriptor(PlaneRole.Luma, lumaFormat, Width, Height, rowStride: lumaStride),
                        new PlaneDescriptor(PlaneRole.ChromaCb, lumaFormat, ChromaWidth, ChromaHeight,
                            offset: lumaStride == 0 ? Width * Height : lumaStride * Height,
                            rowStride: chromaStride, subsamplingX: 2, subsamplingY: 2),
                        new PlaneDescriptor(PlaneRole.ChromaCr, lumaFormat, ChromaWidth, ChromaHeight,
                            offset: (lumaStride == 0 ? Width * Height : lumaStride * Height)
                                + (chromaStride == 0 ? ChromaWidth : chromaStride) * ChromaHeight,
                            rowStride: chromaStride, subsamplingX: 2, subsamplingY: 2),
                    ],
                Color),
            PixelLease.Borrow((Memory<byte>)bytes));

    private static PixelFormatDescriptor ChromaFormat(bool cbFirst, int validBits = 8) =>
        new(ColorModel.YCbCr, cbFirst ? ComponentOrder.CbCr : ComponentOrder.CrCb,
            validBits == 8 ? SampleType.UInt8 : SampleType.UInt16,
            validBits == 8 ? 8 : 16, validBits);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NV12AndNV21_MatchTheSameSamplesAsThreePlanes(bool cbFirst)
    {
        var luma = new byte[] { 16, 40, 80, 235, 4, 60, 120, 200 };
        var cb = new byte[] { 100, 140 };
        var cr = new byte[] { 90, 170 };

        var interleaved = new byte[luma.Length + cb.Length + cr.Length];
        luma.CopyTo(interleaved, 0);
        for (var i = 0; i < cb.Length; i++)
        {
            interleaved[luma.Length + i * 2] = cbFirst ? cb[i] : cr[i];
            interleaved[luma.Length + i * 2 + 1] = cbFirst ? cr[i] : cb[i];
        }

        var planarBytes = new byte[luma.Length + cb.Length + cr.Length];
        luma.CopyTo(planarBytes, 0);
        cb.CopyTo(planarBytes, luma.Length);
        cr.CopyTo(planarBytes, luma.Length + cb.Length);

        var lumaFormat = PixelFormatDescriptor.YCbCr(8);
        using var semi = Surface(ImageLayout.SemiPlanar, lumaFormat, ChromaFormat(cbFirst), interleaved);
        using var planar = Surface(ImageLayout.Planar, lumaFormat, lumaFormat, planarBytes);

        using var actual = ImageImporter.ToBuffer(semi, WorkingFormat.Rgba8, null,
            ConversionPolicy.BestEffort, out var actualReport);
        using var expected = ImageImporter.ToBuffer(planar, WorkingFormat.Rgba8, null,
            ConversionPolicy.BestEffort, out var expectedReport);

        actual.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        actualReport.ToString().ShouldBe(expectedReport.ToString());
    }

    [Fact]
    public void P010_TenBitInterleaved_MatchesTheSameSamplesAsThreePlanes()
    {
        var luma = new ushort[] { 256, 640, 1280, 3760, 64, 960, 1920, 3200 };
        var cb = new ushort[] { 400, 600 };
        var cr = new ushort[] { 450, 700 };
        var lumaBytes = MemoryMarshal.Cast<ushort, byte>(luma).ToArray();
        var cbBytes = MemoryMarshal.Cast<ushort, byte>(cb).ToArray();
        var crBytes = MemoryMarshal.Cast<ushort, byte>(cr).ToArray();

        var interleaved = new byte[lumaBytes.Length + (cb.Length + cr.Length) * 2];
        lumaBytes.CopyTo(interleaved, 0);
        for (var i = 0; i < cb.Length; i++)
        {
            Write(interleaved, lumaBytes.Length + i * 4, cb[i]);
            Write(interleaved, lumaBytes.Length + i * 4 + 2, cr[i]);
        }

        var planarBytes = new byte[lumaBytes.Length + cbBytes.Length + crBytes.Length];
        lumaBytes.CopyTo(planarBytes, 0);
        cbBytes.CopyTo(planarBytes, lumaBytes.Length);
        crBytes.CopyTo(planarBytes, lumaBytes.Length + cbBytes.Length);

        var lumaFormat = PixelFormatDescriptor.YCbCr(10);
        using var semi = Surface(ImageLayout.SemiPlanar, lumaFormat, ChromaFormat(true, 10),
            interleaved, lumaStride: Width * 2, chromaStride: ChromaWidth * 4);
        using var planar = Surface(ImageLayout.Planar, lumaFormat, lumaFormat, planarBytes,
            lumaStride: Width * 2, chromaStride: ChromaWidth * 2);

        using var actual = ImageImporter.ToBuffer(semi, WorkingFormat.Rgba16, null,
            ConversionPolicy.BestEffort, out var actualReport);
        using var expected = ImageImporter.ToBuffer(planar, WorkingFormat.Rgba16, null,
            ConversionPolicy.BestEffort, out var expectedReport);

        actual.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        actualReport.ToString().ShouldBe(expectedReport.ToString());
    }

    [Fact]
    public void PaddedPlanes_AreAddressedAtTheirOwnStrides()
    {
        const int lumaStride = Width + 3;
        const int chromaStride = ChromaWidth * 2 + 4;
        var bytes = new byte[lumaStride * Height + chromaStride * ChromaHeight];
        Array.Fill(bytes, (byte)0xEE);
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                bytes[y * lumaStride + x] = (byte)(30 + y * 40 + x * 20);
        for (var i = 0; i < ChromaWidth * ChromaHeight; i++)
        {
            bytes[lumaStride * Height + i * 2] = (byte)(100 + i * 10);
            bytes[lumaStride * Height + i * 2 + 1] = (byte)(150 - i * 10);
        }

        var planarBytes = new byte[lumaStride * Height + 2 * chromaStride * ChromaHeight];
        Array.Fill(planarBytes, (byte)0xEE);
        Array.Copy(bytes, planarBytes, lumaStride * Height);
        for (var i = 0; i < ChromaWidth; i++)
        {
            planarBytes[lumaStride * Height + i] = bytes[lumaStride * Height + i * 2];
            planarBytes[lumaStride * Height + chromaStride + i] = bytes[lumaStride * Height + i * 2 + 1];
        }

        var lumaFormat = PixelFormatDescriptor.YCbCr(8);
        using var surface = Surface(ImageLayout.SemiPlanar, lumaFormat, ChromaFormat(true), bytes,
            lumaStride: lumaStride, chromaStride: chromaStride);
        using var planar = Surface(ImageLayout.Planar, lumaFormat, lumaFormat, planarBytes,
            lumaStride: lumaStride, chromaStride: chromaStride);
        using var actual = ImageImporter.ToBuffer(surface, WorkingFormat.Rgba8, null,
            ConversionPolicy.BestEffort, out var actualReport);
        using var expected = ImageImporter.ToBuffer(planar, WorkingFormat.Rgba8, null,
            ConversionPolicy.BestEffort, out var expectedReport);

        // The padding is 0xEE in both surfaces. If either path read it as a sample, the bytes would differ.
        actual.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        actualReport.ToString().ShouldBe(expectedReport.ToString());
        for (var y = 0; y < lumaStride * Height; y++)
        {
            if (y % lumaStride >= Width)
                bytes[y].ShouldBe((byte)0xEE);
        }
    }

    [Fact]
    public void WrongChromaPixelStride_IsRefused()
    {
        var format = PixelFormatDescriptor.YCbCr(8);
        var descriptor = new ImageDescriptor(Width, Height, ImageLayout.SemiPlanar, format,
            [
                new PlaneDescriptor(PlaneRole.Luma, format, Width, Height),
                new PlaneDescriptor(PlaneRole.ChromaCb, ChromaFormat(true), ChromaWidth, ChromaHeight,
                    offset: Width * Height, pixelStride: 4, subsamplingX: 2, subsamplingY: 2),
            ],
            Color);
        using var surface = PixelSurface.Create(descriptor,
            PixelLease.Borrow((Memory<byte>)new byte[Width * Height + ChromaWidth * ChromaHeight * 4]));

        Should.Throw<NotSupportedException>(() => ImageImporter.ToBuffer(
            surface, WorkingFormat.Rgba8, null, ConversionPolicy.BestEffort, out _));
    }

    [Fact]
    public void AnAlphaPlane_IsRefusedInsteadOfDropped()
    {
        var format = PixelFormatDescriptor.YCbCr(8);
        var descriptor = new ImageDescriptor(Width, Height, ImageLayout.SemiPlanar, format,
            [
                new PlaneDescriptor(PlaneRole.Luma, format, Width, Height),
                new PlaneDescriptor(PlaneRole.ChromaCb, ChromaFormat(true), ChromaWidth, ChromaHeight,
                    offset: Width * Height, subsamplingX: 2, subsamplingY: 2),
                new PlaneDescriptor(PlaneRole.Alpha, format, Width, Height,
                    offset: Width * Height + ChromaWidth * ChromaHeight * 2),
            ],
            Color);
        using var surface = PixelSurface.Create(descriptor,
            PixelLease.Borrow((Memory<byte>)new byte[Width * Height * 2 + ChromaWidth * ChromaHeight * 2]));

        Should.Throw<NotSupportedException>(() => ImageImporter.ToBuffer(
            surface, WorkingFormat.Rgba8, null, ConversionPolicy.BestEffort, out _))
            .Message.ShouldContain("alpha plane");
    }

    private static void Write(byte[] bytes, int offset, ushort value)
    {
        bytes[offset] = (byte)value;
        bytes[offset + 1] = (byte)(value >> 8);
    }
}
