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
    public void PackedYCbCr_ThatIsNotA422Group_IsRejected() =>
        // A Gray order is one luma sample per pixel; a packed YCbCr surface is a 4:2:2 group or nothing, so
        // this shape belongs to a semi-planar surface instead.
        Should.Throw<ArgumentException>(() => new ImageDescriptor(8, 6, ImageLayout.Packed,
            PixelFormatDescriptor.YCbCr(8),
            [Full(PlaneRole.Color, PixelFormatDescriptor.YCbCr(8), 8, 6)], MediaColorInfo.Unknown))
            .Message.ShouldContain("4:2:2");

    [Fact]
    public void Packed422_IsOnePlaneCountedInGroups()
    {
        var yuy2 = PixelFormatDescriptor.Yuv422(ComponentOrder.Yuyv, 8);
        var descriptor = new ImageDescriptor(8, 6, ImageLayout.Packed, yuy2,
            [Chroma(PlaneRole.Color, yuy2, 4, 6, 2, 1)], MediaColorInfo.Unknown);

        descriptor.Planes.Count.ShouldBe(1);
        descriptor.IsSubsampled.ShouldBeTrue();
        descriptor.ChromaSubsampling.ShouldBe((2, 1));
    }

    [Fact]
    public void Packed422_WithAnOddWidth_IsRejected()
    {
        var yuy2 = PixelFormatDescriptor.Yuv422(ComponentOrder.Yuyv, 8);
        Should.Throw<ArgumentException>(() => new ImageDescriptor(7, 6, ImageLayout.Packed, yuy2,
            [Chroma(PlaneRole.Color, yuy2, 3, 6, 2, 1)], MediaColorInfo.Unknown))
            .Message.ShouldContain("even");
    }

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

    [Fact]
    public void VisibleRegion_DefaultsToTheWholeImage()
    {
        var descriptor = new ImageDescriptor(8, 6, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [Full(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 8, 6)], MediaColorInfo.AssumedSrgb);

        descriptor.IsFullFrame.ShouldBeTrue();
        descriptor.VisibleRegion.ShouldBe(new ImageRect(0, 0, 8, 6));
        descriptor.ToString().ShouldNotContain("visible");
    }

    [Fact]
    public void VisibleRegion_CanCropInsideTheStoredImage()
    {
        var descriptor = new ImageDescriptor(8, 6, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [Full(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 8, 6)], MediaColorInfo.AssumedSrgb,
            new ImageRect(2, 1, 4, 3));

        descriptor.IsFullFrame.ShouldBeFalse();
        descriptor.VisibleRegion.ShouldBe(new ImageRect(2, 1, 4, 3));
        descriptor.Planes[0].Width.ShouldBe(8);   // planes still cover the stored image
        descriptor.ToString().ShouldContain("visible 4x3+2+1");
    }

    [Fact]
    public void VisibleRegion_OutsideTheImage_IsRejected() =>
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageDescriptor(8, 6, ImageLayout.Packed,
            PixelFormatDescriptor.Rgba8,
            [Full(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 8, 6)], MediaColorInfo.AssumedSrgb,
            new ImageRect(6, 0, 4, 6))).Message.ShouldContain("must lie inside");

    [Fact]
    public void Orientation_DefaultsToNormalAndDoesNotSwapTheDisplaySize()
    {
        var descriptor = new ImageDescriptor(8, 6, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [Full(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 8, 6)], MediaColorInfo.AssumedSrgb);

        descriptor.Orientation.ShouldBe(PixelOrientation.Normal);
        descriptor.SwapsDimensions.ShouldBeFalse();
        descriptor.DisplayWidth.ShouldBe(8);
        descriptor.DisplayHeight.ShouldBe(6);
        descriptor.Resolution.ShouldBeNull();
    }

    [Theory]
    [InlineData(PixelOrientation.Rotate90)]
    [InlineData(PixelOrientation.Transpose)]
    [InlineData(PixelOrientation.Transverse)]
    [InlineData(PixelOrientation.Rotate270)]
    public void Orientation_5To8_ExchangesTheDisplayAxes(PixelOrientation orientation)
    {
        var descriptor = new ImageDescriptor(8, 6, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [Full(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 8, 6)], MediaColorInfo.AssumedSrgb,
            orientation: orientation);

        descriptor.SwapsDimensions.ShouldBeTrue();
        descriptor.DisplayWidth.ShouldBe(6);
        descriptor.DisplayHeight.ShouldBe(8);
        descriptor.ToString().ShouldContain(orientation.ToString());
    }

    [Fact]
    public void Resolution_IsCarriedWithItsUnit()
    {
        var density = new ImageDensity(300, 300, DensityUnit.Inch);
        var descriptor = new ImageDescriptor(8, 6, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [Full(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 8, 6)], MediaColorInfo.AssumedSrgb,
            resolution: density);

        descriptor.Resolution.ShouldBe(density);
        descriptor.ToString().ShouldContain("Inch");
    }
}
