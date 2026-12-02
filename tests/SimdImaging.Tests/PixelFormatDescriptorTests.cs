namespace SimdImaging.Tests;

/// <summary>
/// The descriptor is the contract's answer to "every concrete format": orthogonal fields instead of one enum
/// per codec layout, with the invalid combinations rejected at construction rather than at read time.
/// </summary>
public class PixelFormatDescriptorTests
{
    [Fact]
    public void NamedFormats_AreValidAndTight()
    {
        PixelFormatDescriptor.Rgba8.Validate();
        PixelFormatDescriptor.Rgba16.Validate();
        PixelFormatDescriptor.Rgba32F.Validate();
        PixelFormatDescriptor.Gray8.Validate();
        PixelFormatDescriptor.Gray16.Validate();

        PixelFormatDescriptor.Rgba8.BytesPerPixel.ShouldBe(4);
        PixelFormatDescriptor.Rgba16.BytesPerPixel.ShouldBe(8);
        PixelFormatDescriptor.Rgba32F.BytesPerPixel.ShouldBe(16);
        PixelFormatDescriptor.Gray8.BytesPerPixel.ShouldBe(1);
    }

    [Fact]
    public void TenBitInSixteenBitContainer_KeepsBothWidths()
    {
        var format = PixelFormatDescriptor.YCbCr(10);
        format.ContainerBits.ShouldBe(16);
        format.ValidBits.ShouldBe(10);
        format.BytesPerComponent.ShouldBe(2);
        format.Alignment.ShouldBe(BitAlignment.LeastSignificant);
        format.IsNarrowOrFloat.ShouldBeTrue();
        format.Validate();
    }

    [Fact]
    public void SampleTypeThatDisagreesWithContainer_IsRejected()
    {
        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt8, containerBits: 16, validBits: 8,
            alpha: AlphaSemantics.Straight);
        Should.Throw<ArgumentException>(format.Validate).Message.ShouldContain("occupies 8 bits");
    }

    [Fact]
    public void ValidBitsWiderThanContainer_IsRejected()
    {
        var format = new PixelFormatDescriptor(
            ColorModel.Gray, ComponentOrder.Gray, SampleType.UInt16, containerBits: 16, validBits: 17);
        Should.Throw<ArgumentException>(format.Validate);
    }

    [Fact]
    public void FullWidthSampleWithHighAlignment_IsRejectedAsNonCanonical()
    {
        var format = new PixelFormatDescriptor(
            ColorModel.Gray, ComponentOrder.Gray, SampleType.UInt16, containerBits: 16, validBits: 16,
            BitAlignment.MostSignificant);
        Should.Throw<ArgumentException>(format.Validate).Message.ShouldContain("no spare bits");
    }

    [Theory]
    [InlineData(ColorModel.Rgb, ComponentOrder.Gray)]      // RGB has no single-component packing
    [InlineData(ColorModel.Gray, ComponentOrder.Rgba)]     // gray with four components
    [InlineData(ColorModel.YCbCr, ComponentOrder.Rgba)]    // YUV is never packed
    public void OrderThatContradictsTheModel_IsRejected(ColorModel model, ComponentOrder order)
    {
        var format = new PixelFormatDescriptor(model, order, SampleType.UInt8, 8, 8);
        Should.Throw<ArgumentException>(format.Validate).Message.ShouldContain("not a valid order");
    }

    [Fact]
    public void AlphaMustBeDeclaredExactlyWhenTheOrderHasIt()
    {
        var missing = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt8, 8, 8, alpha: AlphaSemantics.None);
        Should.Throw<ArgumentException>(missing.Validate).Message.ShouldContain("has an alpha channel");

        var extra = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgb, SampleType.UInt8, 8, 8, alpha: AlphaSemantics.Straight);
        Should.Throw<ArgumentException>(extra.Validate).Message.ShouldContain("has no alpha channel");
    }

    [Fact]
    public void FloatVideo_IsRejected()
    {
        var format = new PixelFormatDescriptor(
            ColorModel.YCbCr, ComponentOrder.Gray, SampleType.Float32, 32, 32);
        Should.Throw<ArgumentException>(format.Validate).Message.ShouldContain("integer");
    }

    [Fact]
    public void Equality_IsByValue() =>
        PixelFormatDescriptor.Rgba8.ShouldBe(new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt8, 8, 8, alpha: AlphaSemantics.Straight));

    [Fact]
    public void Endianness_DefaultsToLittleAndIsPartOfEquality()
    {
        var little = new PixelFormatDescriptor(ColorModel.Rgb, ComponentOrder.Rgb, SampleType.UInt16, 16, 16);
        var big = new PixelFormatDescriptor(ColorModel.Rgb, ComponentOrder.Rgb, SampleType.UInt16, 16, 16,
            endianness: SampleEndianness.BigEndian);

        little.Endianness.ShouldBe(SampleEndianness.LittleEndian);
        big.Endianness.ShouldBe(SampleEndianness.BigEndian);
        little.ShouldNotBe(big);
        big.Validate();
        big.ToString().ShouldContain("/BE");
        little.ToString().ShouldNotContain("/BE");
    }

    [Fact]
    public void EightBitSampleWithBigEndian_IsRejectedAsNonCanonical()
    {
        var format = new PixelFormatDescriptor(ColorModel.Gray, ComponentOrder.Gray, SampleType.UInt8, 8, 8,
            endianness: SampleEndianness.BigEndian);
        Should.Throw<ArgumentException>(format.Validate).Message.ShouldContain("no byte order");
    }
}
