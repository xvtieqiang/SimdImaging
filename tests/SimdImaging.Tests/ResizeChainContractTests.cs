using Sdcb.SimdCodecs.Abstractions;
using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Geometry;

namespace SimdImaging.Tests;

public class ResizeChainContractTests
{
    [Theory]
    [InlineData(Resampler.Bilinear, Resampler.Bicubic)]
    [InlineData(Resampler.Bicubic, Resampler.Bilinear)]
    public void MixedAlpha_PlansAndTwoResizesKeepWholeAndStreamingBytesIdentical(Resampler first, Resampler second)
    {
        using var image = Image.Create(65, 49, WorkingFormat.Rgba8);
        new Random(20261211).NextBytes(image.WritablePixels);
        for (var i = 3; i < image.WritablePixels.Length; i += 4)
            image.WritablePixels[i] = (byte)((i / 4 * 37) & 255);
        using var expected = image.Pipe().Invert().Resize(43, 31, first).Contrast(1.1f)
            .Resize(87, 65, second).Invert().ToImage();
        using var input = new MemoryStream(Image.Encode(image, ContainerFormat.Png));
        using var output = new MemoryStream();
        var report = ImageTranscode.From(input).Invert().Resize(43, 31, first).Contrast(1.1f)
            .Resize(87, 65, second).Invert().Run(output, ContainerFormat.Png);
        report.Mode.ShouldBe(ProcessMode.Streamed);
        using var actual = Image.Load(output.ToArray());
        actual.WritablePixels.ToArray().ShouldBe(expected.WritablePixels.ToArray());
    }
}
