using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// Representation belongs to a frame and a compiled plan is planned for one frame. These tests hold the two
/// consequences: an entry that runs a plan refuses a sequence instead of returning frame 0, and an entry that
/// compiles one plan for many images treats the representation as part of the key.
/// </summary>
public class FrameScopeTests
{
    private static readonly SurfaceImportOptions NativeOptions = new()
    {
        Representation = ImageRepresentation.Native,
        Format = WorkingFormat.Rgba8,
    };

    private static Image Animation()
    {
        using var first = Image.Create(8, 8, WorkingFormat.Rgba8);
        first.Fill(new RgbaColor(10, 20, 30, 255));
        using var second = Image.Create(8, 8, WorkingFormat.Rgba8);
        second.Fill(new RgbaColor(40, 50, 60, 255));
        return Image.ComposeAnimation(8, 8, [first, second], TimeSpan.FromMilliseconds(40));
    }

    /// <summary>A packed RGBA8 surface; <paramref name="rowPadding"/> pads every row so two surfaces of the same
    /// size can have different storage geometry.</summary>
    private static PixelSurface Rgba8Surface(int width, int height, byte seed, int rowPadding = 0)
    {
        var stride = (width * 4) + rowPadding;
        var descriptor = new ImageDescriptor(
            width, height, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, width, height, rowStride: stride)],
            MediaColorInfo.AssumedSrgb);

        var lease = PixelLease.Own(ArrayPixelPool.Shared.Rent((int)descriptor.Planes[0].RequiredLength));
        var bytes = lease.WritableMemory.Span;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width * 4; x++)
                bytes[(y * stride) + x] = (byte)(((y * width * 4) + x) * 7 + seed * 31);
        }

        return PixelSurface.Create(descriptor, lease);
    }

    private static Image Native(int width, int height, byte seed, int rowPadding = 0) =>
        Image.FromSurface(Rgba8Surface(width, height, seed, rowPadding), NativeOptions);

    [Fact]
    public void RepresentationMovesFromTheFrameToTheImageAndBack()
    {
        using var image = Native(4, 4, 3);

        image.Representation.ShouldBe(ImageRepresentation.Native);
        image[0].Representation.ShouldBe(ImageRepresentation.Native);
        image[0].Surface.ShouldNotBeNull();

        // The first read converts that frame and only that frame; the image reports frame 0, so it follows.
        _ = image[0].Pixels;

        image[0].Representation.ShouldBe(ImageRepresentation.Working);
        image[0].Surface.ShouldBeNull();
        image.Representation.ShouldBe(ImageRepresentation.Working);
    }

    [Fact]
    public void PipeWithWork_RefusesAMultiFrameImageInsteadOfDroppingFrames()
    {
        using var animation = Animation();

        Should.Throw<NotSupportedException>(() => animation.Pipe().Contrast(1.2f).ToImage());
        Should.Throw<NotSupportedException>(() => animation.Mutate(p => p.Contrast(1.2f)));
    }

    [Fact]
    public void IdentityPipe_StillCopiesEveryFrame()
    {
        using var animation = Animation();

        using var copy = animation.Pipe().ToImage();

        copy.FrameCount.ShouldBe(2);
        copy.Frames[0].Duration.ShouldBe(TimeSpan.FromMilliseconds(40));
        copy.Frames[1].Pixels.View.Span[0].ShouldBe(animation.Frames[1].Pixels.View.Span[0]);
    }

    [Fact]
    public void Batch_RefusesAMultiFrameSource()
    {
        using var animation = Animation();
        using var still = Image.Create(8, 8, WorkingFormat.Rgba8);

        Should.Throw<ArgumentException>(() => ImageBatch.Create(animation));
        Should.Throw<ArgumentException>(() => ImageBatch.Create([still, animation]));
    }

    [Fact]
    public void Batch_RefusesMixedRepresentations()
    {
        using var native = Native(8, 8, 1);
        using var working = Image.Create(8, 8, WorkingFormat.Rgba8);

        Should.Throw<ArgumentException>(() => ImageBatch.Create([native, working]));
    }

    [Fact]
    public void Batch_RefusesNativeSourcesWithDifferentPlaneGeometry()
    {
        using var tight = Native(12, 9, 1);
        using var padded = Native(12, 9, 2, rowPadding: 16);

        Should.Throw<ArgumentException>(() => ImageBatch.Create([tight, padded]));
    }

    [Fact]
    public void BatchOfNativeSources_MatchesTheSingleImagePath()
    {
        using var first = Native(12, 9, 1);
        using var second = Native(12, 9, 2);
        first.Representation.ShouldBe(ImageRepresentation.Native);

        using var batch = ImageBatch.Create([first, second]);
        batch.Invert();
        var result = batch.Run();

        result.Failures.ShouldBeEmpty();
        result.Images.Count.ShouldBe(2);

        // The expected bytes come from fresh native images: running the single path on the batch's own sources
        // after the batch has read them would only prove the working path against itself.
        for (var i = 0; i < 2; i++)
        {
            using var source = Native(12, 9, (byte)(i + 1));
            using var expected = source.Pipe().Invert().ToImage();

            result.Images[i].Representation.ShouldBe(ImageRepresentation.Working);
            result.Images[i].WritablePixels.ToArray().ShouldBe(expected.WritablePixels.ToArray());
        }
    }
}
