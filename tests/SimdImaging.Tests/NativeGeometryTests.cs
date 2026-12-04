using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// A crop is the first step that runs on a native surface instead of a working buffer. The point is not that it
/// is faster: it is that a planar frame can be cut without being converted to RGBA first, and the proof is the
/// working path's own crop — for a rectangle on the subsampling grid the two must produce the same picture.
/// </summary>
public class NativeGeometryTests
{
    private const int Width = 16;
    private const int Height = 8;

    private static PixelFormatDescriptor Format => PixelFormatDescriptor.YCbCr(8);

    private static MediaColorInfo Color => new(
        ColorSignalling.Signalled, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
        MediaMatrixCoefficients.Bt709, fullRange: false, MediaChromaLocation.Left);

    private static byte Luma(int x, int y) => (byte)(16 + (x * 13 + y * 29) % 200);

    private static byte Cb(int group, int y) => (byte)(16 + (group * 31 + y * 7) % 220);

    private static byte Cr(int group, int y) => (byte)(16 + (group * 11 + y * 41) % 220);

    /// <summary>A 16x8 planar 4:2:0 surface: luma 128 B, then two 8x4 chroma planes.</summary>
    private static PixelSurface Planar420(IPixelPool? pool = null)
    {
        var format = Format;
        var descriptor = new ImageDescriptor(Width, Height, ImageLayout.Planar, format,
            [
                new PlaneDescriptor(PlaneRole.Luma, format, Width, Height),
                new PlaneDescriptor(PlaneRole.ChromaCb, format, Width / 2, Height / 2, offset: 128,
                    subsamplingX: 2, subsamplingY: 2),
                new PlaneDescriptor(PlaneRole.ChromaCr, format, Width / 2, Height / 2, offset: 160,
                    subsamplingX: 2, subsamplingY: 2),
            ], Color);

        var bytes = new byte[192];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                bytes[y * Width + x] = Luma(x, y);
        for (var y = 0; y < Height / 2; y++)
            for (var g = 0; g < Width / 2; g++)
            {
                bytes[128 + y * (Width / 2) + g] = Cb(g, y);
                bytes[160 + y * (Width / 2) + g] = Cr(g, y);
            }

        var lease = PixelLease.Own((pool ?? ArrayPixelPool.Shared).Rent(bytes.Length));
        bytes.AsSpan().CopyTo(lease.WritableMemory.Span);
        return PixelSurface.Create(descriptor, lease);
    }

    // The source is 4:2:0, so reading it at all resamples chroma; both paths must authorise the same loss for
    // the comparison to be about the crop rather than about the policy.
    private static SurfaceImportOptions NativeOptions(IPixelPool? pool = null) => new()
    {
        Representation = ImageRepresentation.Native,
        Format = WorkingFormat.Rgba8,
        Pool = pool,
        Conversion = ConversionPolicy.AllowChromaResample,
    };

    private static SurfaceImportOptions WorkingOptions() => new()
    {
        Format = WorkingFormat.Rgba8,
        Conversion = ConversionPolicy.AllowChromaResample,
    };

    [Fact]
    public void CropOfANativeFrame_StaysNative_AndCutsEveryPlane()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());
        image.Representation.ShouldBe(ImageRepresentation.Native);

        using var cropped = image.Pipe().Crop(new ImageRect(4, 2, 8, 4)).ToImage();

        cropped.Representation.ShouldBe(ImageRepresentation.Native);
        cropped.Width.ShouldBe(8);
        cropped.Height.ShouldBe(4);
        var surface = cropped.Surface!;
        surface.Descriptor.Layout.ShouldBe(ImageLayout.Planar);
        surface.Descriptor.Planes.Count.ShouldBe(3);
        surface.Descriptor.Planes[0].Width.ShouldBe(8);
        surface.Descriptor.Planes[1].Width.ShouldBe(4);
        surface.Descriptor.Planes[1].Height.ShouldBe(2);

        // Luma is a straight rectangle of the source plane.
        var luma = surface.Planes[0].Span;
        for (var y = 0; y < 4; y++)
            for (var x = 0; x < 8; x++)
                luma[y * 8 + x].ShouldBe(Luma(4 + x, 2 + y));

        // Chroma starts at the block the rectangle starts on: x=4 → group 2, y=2 → row 1.
        var cb = surface.Planes[1].Span;
        for (var y = 0; y < 2; y++)
            for (var g = 0; g < 4; g++)
                cb[y * 4 + g].ShouldBe(Cb(2 + g, 1 + y));

        // The colour statement travels with the samples.
        cropped.Color.Matrix.ShouldBe(MediaMatrixCoefficients.Bt709);
        cropped.Color.FullRange.ShouldBeFalse();
    }

    [Fact]
    public void CropOfANativeFrame_MatchesTheWorkingPath_ByteForByte()
    {
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        var region = new ImageRect(4, 2, 8, 4);
        using var fromNative = native.Pipe().Crop(region).ToImage();
        using var fromWorking = working.Pipe().Crop(region).ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Native);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void CropOfANativeFrame_RentsOneSurfaceAndNoRgbaFrame()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());
        var pool = new CountingPool();

        using var cropped = image.Pipe(pool).Crop(new ImageRect(4, 2, 8, 4)).ToImage();

        // One lease: the cropped surface itself. A converted frame would have rented a full-size RGBA buffer.
        pool.Rented.ShouldBe(1);
        cropped.Representation.ShouldBe(ImageRepresentation.Native);
    }

    [Fact]
    public void UnalignedCrop_IsRefusedByName()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());

        var error = Should.Throw<NotSupportedException>(
            () => image.Pipe().Crop(new ImageRect(1, 0, 8, 4)).ToImage());
        error.Message.ShouldContain("grid");
        error.Message.ShouldContain("resampling chroma");
    }

    [Fact]
    public void CropOutsideTheImage_IsRejected()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());

        Should.Throw<ArgumentOutOfRangeException>(() => image.Pipe().Crop(new ImageRect(12, 0, 8, 4)).ToImage());
        Should.Throw<ArgumentOutOfRangeException>(() => image.Pipe().Crop(new ImageRect(0, 0, 0, 4)).ToImage());
    }

    [Fact]
    public void AChainWithANonLayoutBlindStep_ConvertsOnceAndMatchesTheWorkingPath()
    {
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        var region = new ImageRect(4, 2, 8, 4);
        using var fromNative = native.Pipe().Crop(region).Brightness(0.1f).ToImage();
        using var fromWorking = working.Pipe().Crop(region).Brightness(0.1f).ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Working);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void TwoCrops_ComposeOnTheSurface()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        using var fromNative = image.Pipe()
            .Crop(new ImageRect(4, 0, 8, 8))
            .Crop(new ImageRect(2, 2, 4, 4))
            .ToImage();
        using var fromWorking = working.Pipe()
            .Crop(new ImageRect(4, 0, 8, 8))
            .Crop(new ImageRect(2, 2, 4, 4))
            .ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Native);
        fromNative.Width.ShouldBe(4);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }
}
