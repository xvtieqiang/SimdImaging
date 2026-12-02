using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// Colour is no longer a codec value hanging off Image: it is the contract's MediaColorInfo, with Unknown and
/// Assumed kept apart. ICC is colour semantics, so it travels on Color rather than being filed away as an
/// inert metadata block that nobody reads.
/// </summary>
public class ImageColourContractTests
{
    [Fact]
    public void CreatedImage_ReportsAssumedColourNotUnknown()
    {
        using var image = Image.Create(8, 8, WorkingFormat.Rgba16);

        image.Color.Signalling.ShouldBe(ColorSignalling.Assumed);
        image.Color.Primaries.ShouldBe(MediaColorPrimaries.Bt709);
        image.Color.IsUnknown.ShouldBeFalse();
    }

    [Fact]
    public void NativeFormat_FollowsTheWorkingFormatForInMemoryImages()
    {
        using var eight = Image.Create(8, 8, WorkingFormat.Rgba8);
        using var sixteen = Image.Create(8, 8, WorkingFormat.Rgba16);
        using var floating = Image.Create(8, 8, WorkingFormat.Rgba32F);

        eight.NativeFormat.ShouldBe(PixelFormatDescriptor.Rgba8);
        sixteen.NativeFormat.ShouldBe(PixelFormatDescriptor.Rgba16);
        floating.NativeFormat.ShouldBe(PixelFormatDescriptor.Rgba32F);
    }

    [Fact]
    public void IccProfile_IsVisibleAsColourSemantics()
    {
        var profile = new byte[] { 0, 0, 2, 12, 65, 68, 66, 69 };
        using var source = Image.Create(8, 8, WorkingFormat.Rgba8);
        using var withIcc = source.WithColor(new MediaColorInfo(ColorSignalling.Signalled, icc: profile));

        withIcc.Color.HasIcc.ShouldBeTrue();
        withIcc.Color.Icc.Span.SequenceEqual(profile).ShouldBeTrue();
        withIcc.Metadata.Exif.Length.ShouldBe(0, "ICC is colour, not an attachment");
    }

    [Fact]
    public void ExifAndXmp_TravelAsMetadataWithoutChangingColour()
    {
        using var source = Image.Create(8, 8, WorkingFormat.Rgba8);
        using var stamped = source.WithMetadata(new MediaMetadata(new byte[] { 1, 2 }, new byte[] { 3, 4 }));

        stamped.Metadata.Exif.Length.ShouldBe(2);
        stamped.Metadata.Xmp.Length.ShouldBe(2);
        stamped.Color.HasIcc.ShouldBeFalse();
    }

    [Fact]
    public void Info_DescribesTheFileWithoutCodecTypes()
    {
        using var source = Image.Create(8, 8, WorkingFormat.Rgba8);
        var bytes = Image.Encode(source, ContainerFormat.Png);

        using var loaded = Image.Load(bytes);

        loaded.Info.Container.ShouldBe(ContainerFormat.Png);
        loaded.Info.Width.ShouldBe(8);
        loaded.Info.Height.ShouldBe(8);
        loaded.Info.FrameCount.ShouldBe(1);
        loaded.Info.Orientation.ShouldBe(PixelOrientation.Normal);
        loaded.Info.SwapsDimensions.ShouldBeFalse();
    }

    [Fact]
    public void Info_SwapsDimensionsForQuarterTurns()
    {
        new ImageProperties(4, 8, 8, 4, SampleType.UInt8, PixelOrientation.Rotate90, 1, ContainerFormat.Jpeg)
            .SwapsDimensions.ShouldBeTrue();
        new ImageProperties(4, 8, 8, 4, SampleType.UInt8, PixelOrientation.Rotate180, 1, ContainerFormat.Jpeg)
            .SwapsDimensions.ShouldBeFalse();
    }

    [Fact]
    public void CloneAndOperatorResult_KeepTheContractFields()
    {
        var profile = new byte[] { 1, 2, 3, 4 };
        using var source = Image.Create(8, 8, WorkingFormat.Rgba16);
        using var stamped = source.WithColor(new MediaColorInfo(ColorSignalling.Signalled, icc: profile));
        using var clone = stamped.Clone();
        using var result = stamped.Mutate(p => p.Invert());

        clone.Color.Icc.Span.SequenceEqual(profile).ShouldBeTrue();
        result.Color.Icc.Span.SequenceEqual(profile).ShouldBeTrue();
        clone.NativeFormat.ShouldBe(PixelFormatDescriptor.Rgba16);
        result.NativeFormat.ShouldBe(PixelFormatDescriptor.Rgba16);
    }
}
