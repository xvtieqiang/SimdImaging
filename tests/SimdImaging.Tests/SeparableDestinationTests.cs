using System.Runtime.InteropServices;
using SimdImaging.Processing;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

public class SeparableDestinationTests
{
    [Theory]
    [InlineData(1, 1, WorkingFormat.Rgba8, 0, 1)]
    [InlineData(3, 7, WorkingFormat.Rgba8, 0, 7)]
    [InlineData(97, 41, WorkingFormat.Rgba8, 5, 31)]
    [InlineData(97, 41, WorkingFormat.Rgba16, 5, 31)]
    [InlineData(97, 41, WorkingFormat.Rgba32F, 5, 31)]
    [InlineData(511, 73, WorkingFormat.Rgba8, 9, 55)]
    public void WritesOnlyRequestedRows_AndMatchesOwnedOutput(int width, int height, WorkingFormat format,
        int sourceOffset, int rows)
    {
        using var image = Image.Create(width, height, format);
        var random = new Random(761);
        random.NextBytes(image.WritablePixels);
        if (format == WorkingFormat.Rgba32F)
        {
            var values = MemoryMarshal.Cast<byte, float>(image.WritablePixels);
            for (var i = 0; i < values.Length; i++)
                values[i] = i % 4 == 3 ? random.NextSingle() : random.NextSingle() * 4f - 0.5f;
        }
        var inputBytes = image.WritablePixels.ToArray();
        foreach (var gaussian in new[] { false, true })
        {
            var kernel = gaussian ? FilterOps.GaussianKernel(3f) : FilterOps.BoxKernel(5);
            var source = image[0].Pixels.View;
            using var expected = gaussian ? FilterOps.GaussianBlur(source, 3f) : FilterOps.BoxBlur(source, 5);
            using var output = WorkingBuffer.Rent(width, rows + 4, format);
            output.View.Span.Fill(0xCD);
            FilterOps.SeparableInto(source, kernel, output.View, 2, rows, sourceOffset);
            for (var y = 0; y < rows; y++)
                output.View.Row(y + 2).ToArray().ShouldBe(expected.View.Row(sourceOffset + y).ToArray());
            output.View.Row(0).ToArray().ShouldAllBe(value => value == 0xCD);
            output.View.Row(1).ToArray().ShouldAllBe(value => value == 0xCD);
            output.View.Row(rows + 2).ToArray().ShouldAllBe(value => value == 0xCD);
            output.View.Row(rows + 3).ToArray().ShouldAllBe(value => value == 0xCD);
            image.WritablePixels.ToArray().ShouldBe(inputBytes);
        }
    }

    [Fact]
    public void PlanWorkspace_DoesNotChargeATemporaryPixelResult()
    {
        var blur = PlanOps.GaussianBlur(3f);
        blur.Kernels.Into.ShouldNotBeNull();
        var box = PlanOps.BoxBlur(5);
        box.Kernels.Into.ShouldNotBeNull();
    }
}
