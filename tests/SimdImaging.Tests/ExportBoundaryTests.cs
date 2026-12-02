using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// The export boundary has to be the only place that decides what an encoder option means. These tests pin the
/// delegation in both directions: the public entry produces exactly the boundary's bytes, and a quality change
/// still reaches the encoder through it.
/// </summary>
public class ExportBoundaryTests
{
    private static Image Gradient(int width, int height)
    {
        var image = Image.Create(width, height, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        for (var i = 0; i < width * height; i++)
        {
            pixels[i * 4] = (byte)(i % 251);
            pixels[i * 4 + 1] = (byte)((i / 7) % 241);
            pixels[i * 4 + 2] = (byte)((i / 13) % 239);
            pixels[i * 4 + 3] = 255;
        }

        return image;
    }

    [Theory]
    [InlineData(ContainerFormat.Png)]
    [InlineData(ContainerFormat.Jpeg)]
    [InlineData(ContainerFormat.Bmp)]
    public void Encode_DelegatesToTheBoundary(ContainerFormat format)
    {
        using var image = Gradient(24, 18);

        var throughImage = Image.Encode(image, format);
        var throughBoundary = ImageExporter.Encode(image, format);

        throughImage.SequenceEqual(throughBoundary).ShouldBeTrue();
    }

    [Fact]
    public void Encode_StillHonoursTheQualitySetting()
    {
        using var image = Gradient(24, 18);
        var low = ImageExporter.Encode(image, ContainerFormat.Jpeg, new SaveOptions { JpegQuality = 40 });
        var high = ImageExporter.Encode(image, ContainerFormat.Jpeg, new SaveOptions { JpegQuality = 95 });

        low.SequenceEqual(high).ShouldBeFalse("the quality setting must reach the encoder through the boundary");
        low.Length.ShouldBeLessThan(high.Length);
    }

    [Fact]
    public void Encode_OfAMultiFrameImage_IsRefused()
    {
        using var first = Gradient(8, 8);
        using var second = Gradient(8, 8);
        using var pair = Image.ComposeAnimation(8, 8, [first, second]);
        pair.FrameCount.ShouldBe(2);

        Should.Throw<NotSupportedException>(() => ImageExporter.Encode(pair, ContainerFormat.Png))
            .Message.ShouldContain("frames");
    }
}
