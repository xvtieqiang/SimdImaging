namespace SimdImaging.Tests;

/// <summary>
/// The descriptor decides whether an arrangement is even representable: plane count against layout, chroma
/// planes against the subsampling factor they declare, and the primary format against the first plane.
/// <para>A descriptor that exists is one whose planes agree with each other; whether they fit the memory is
/// the surface's check, because only the surface knows how much there is.</para>
/// </summary>
public class ImageDescriptorTests
{
    private static PlaneDescriptor Full(PlaneRole role, PixelFormatDescriptor format, int w, int h) =>
        new(role, format, w, h);

    private static PlaneDescriptor Chroma(PlaneRole role, PixelFormatDescriptor format, int w, int h, int sx, int sy) =>
        new(role, format, w, h, subsamplingX: sx, subsamplingY: sy);

    [Fact]
    public void PackedRgba_IsOneFullResolutionPlane()
    {
        var descriptor = new ImageDescriptor(8, 6, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [Full(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 8, 6)], MediaColorInfo.AssumedSrgb);

        descriptor.Planes.Count.ShouldBe(1);
        descriptor.IsSubsampled.ShouldBeFalse();
        descriptor.ChromaSubsampling.ShouldBe((1, 1));
    }

    [Fact]
    public void PackedWithTwoPlanes_IsRejected() =>
        Should.Throw<ArgumentException>(() => new ImageDescriptor(8, 6, ImageLayout.Packed,
            PixelFormatDescriptor.Rgba8,
            [
                Full(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 8, 6),
                Full(PlaneRole.Alpha, PixelFormatDescriptor.Gray8, 8, 6),
            ], MediaColorInfo.AssumedSrgb));

    [Fact]
    public void PackedYCbCr_IsRejected() =>
        Should.Throw<ArgumentException>(() => new ImageDescriptor(8, 6, ImageLayout.Packed,
            PixelFormatDescriptor.YCbCr(8),
            [Full(PlaneRole.Color, PixelFormatDescriptor.YCbCr(8), 8, 6)], MediaColorInfo.Unknown))
            .Message.ShouldContain("never packed");

    [Fact]
    public void Planar420_IsThreePlanesWithHalvedChroma()
    {
        var y = PixelFormatDescriptor.YCbCr(8);
        var descriptor = new ImageDescriptor(8, 6, ImageLayout.Planar, y,
            [
                Full(PlaneRole.Luma, y, 8, 6),
                Chroma(PlaneRole.ChromaCb, y, 4, 3, 2, 2),
                Chroma(PlaneRole.ChromaCr, y, 4, 3, 2, 2),
            ], MediaColorInfo.Unknown);

        descriptor.IsSubsampled.ShouldBeTrue();
        descriptor.ChromaSubsampling.ShouldBe((2, 2));
    }

    [Fact]
    public void Planar420_WithOddHeight_RoundsChromaUp()
    {
        var y = PixelFormatDescriptor.YCbCr(8);
        var descriptor = new ImageDescriptor(7, 5, ImageLayout.Planar, y,
            [
                Full(PlaneRole.Luma, y, 7, 5),
                Chroma(PlaneRole.ChromaCb, y, 4, 3, 2, 2),
                Chroma(PlaneRole.ChromaCr, y, 4, 3, 2, 2),
            ], MediaColorInfo.Unknown);

        descriptor.Planes[1].Width.ShouldBe(4);
        descriptor.Planes[1].Height.ShouldBe(3);
    }

    [Fact]
    public void Planar420_WithWrongChromaSize_IsRejected()
    {
        var y = PixelFormatDescriptor.YCbCr(8);
        Should.Throw<ArgumentException>(() => new ImageDescriptor(8, 6, ImageLayout.Planar, y,
            [
                Full(PlaneRole.Luma, y, 8, 6),
                Chroma(PlaneRole.ChromaCb, y, 8, 6, 2, 2),
                Chroma(PlaneRole.ChromaCr, y, 4, 3, 2, 2),
            ], MediaColorInfo.Unknown)).Message.ShouldContain("must be 4x3");
    }

    [Fact]
    public void SemiPlanar_InterleavesChromaInOnePlane()
    {
        var y = PixelFormatDescriptor.YCbCr(8);
        var cbcr = new PixelFormatDescriptor(ColorModel.YCbCr, ComponentOrder.CbCr, SampleType.UInt8, 8, 8);

        var descriptor = new ImageDescriptor(8, 6, ImageLayout.SemiPlanar, y,
            [
                Full(PlaneRole.Luma, y, 8, 6),
                Chroma(PlaneRole.ChromaCb, cbcr, 4, 3, 2, 2),
            ], MediaColorInfo.Unknown);

        descriptor.Planes[1].Format.BytesPerPixel.ShouldBe(2);
        descriptor.Planes[1].RowBytes.ShouldBe(8);
    }

    [Fact]
    public void SemiPlanar_WithSingleComponentChroma_IsRejected()
    {
        var y = PixelFormatDescriptor.YCbCr(8);
        Should.Throw<ArgumentException>(() => new ImageDescriptor(8, 6, ImageLayout.SemiPlanar, y,
            [
                Full(PlaneRole.Luma, y, 8, 6),
                Chroma(PlaneRole.ChromaCb, y, 4, 3, 2, 2),
            ], MediaColorInfo.Unknown)).Message.ShouldContain("interleaves Cb and Cr");
    }

    [Fact]
    public void PrimaryFormatMustBeTheFirstPlane() =>
        Should.Throw<ArgumentException>(() => new ImageDescriptor(8, 6, ImageLayout.Packed,
            PixelFormatDescriptor.Rgba16,
            [Full(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 8, 6)], MediaColorInfo.AssumedSrgb))
            .Message.ShouldContain("first plane");

    [Fact]
    public void PlanesOfADifferentColourModel_AreRejected() =>
        Should.Throw<ArgumentException>(() => new ImageDescriptor(8, 6, ImageLayout.Packed,
            PixelFormatDescriptor.Rgba8,
            [Full(PlaneRole.Color, PixelFormatDescriptor.Gray8, 8, 6)], MediaColorInfo.AssumedSrgb))
            .Message.ShouldContain("primary format is");
}
