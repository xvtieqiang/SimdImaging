using System.Runtime.InteropServices;
using SimdImaging.Processing;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

public class PackedSeparableReferenceTests
{
    [Theory]
    [InlineData(1, 1, WorkingFormat.Rgba8)]
    [InlineData(3, 5, WorkingFormat.Rgba8)]
    [InlineData(97, 37, WorkingFormat.Rgba8)]
    [InlineData(257, 19, WorkingFormat.Rgba8)]
    [InlineData(7, 5, WorkingFormat.Rgba16)]
    [InlineData(97, 37, WorkingFormat.Rgba16)]
    [InlineData(3, 5, WorkingFormat.Rgba32F)]
    [InlineData(97, 37, WorkingFormat.Rgba32F)]
    public void BoxBlur_MatchesWholeImageReference(int width, int height, WorkingFormat format)
    {
        using var image = Image.Create(width, height, format);
        var random = new Random(173);
        random.NextBytes(image.WritablePixels);
        if (format == WorkingFormat.Rgba32F)
        {
            var samples = MemoryMarshal.Cast<byte, float>(image.WritablePixels);
            for (var i = 0; i < samples.Length; i++)
                samples[i] = i % 4 == 3 ? (i % 12 == 3 ? 0f : random.NextSingle())
                    : random.NextSingle() * 4f - 0.5f;
        }
        const int radius = 5;
        var kernel = Enumerable.Repeat(1f / (2 * radius + 1), 2 * radius + 1).ToArray();
        var source = image[0].Pixels.View;
        using var expected = Reference(source, kernel, radius);
        using var actual = FilterOps.BoxBlur(source, radius);
        actual.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());
    }

    [Theory]
    [InlineData(513, WorkingFormat.Rgba8, false)]
    [InlineData(1025, WorkingFormat.Rgba8, true)]
    [InlineData(1025, WorkingFormat.Rgba16, false)]
    [InlineData(1025, WorkingFormat.Rgba32F, true)]
    public void ColumnBoundaries_MatchWholeImageReference(int width, WorkingFormat format, bool gaussian)
    {
        using var image = Image.Create(width, 27, format);
        new Random(879).NextBytes(image.WritablePixels);
        if (format == WorkingFormat.Rgba32F)
        {
            var values = MemoryMarshal.Cast<byte, float>(image.WritablePixels);
            for (var i = 0; i < values.Length; i++)
                values[i] = i % 4 == 3 ? (i % 12 == 3 ? 0f : 0.75f) : (i % 137 - 17) / 31f;
        }
        var kernel = gaussian ? FilterOps.GaussianKernel(3f) : FilterOps.BoxKernel(5);
        using var expected = Reference(image[0].Pixels.View, kernel, kernel.Length / 2);
        using var actual = gaussian ? FilterOps.GaussianBlur(image[0].Pixels.View, 3f)
            : FilterOps.BoxBlur(image[0].Pixels.View, 5);
        actual.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());
    }

    [Fact]
    public void WideBlurScratch_IsBoundedByTheColumnStrip()
    {
        FilterOps.SeparablePlanWorkerScratchBytes(7680, 80, 9, WorkingFormat.Rgba8)
            .ShouldBeLessThan(256L << 10);
    }

    // Two complete passes with explicit channel indexing: independent of the packed stencil and ring.
    private static WorkingBuffer Reference(PixelView source, float[] kernel, int radius)
    {
        var width = source.Width;
        var height = source.Height;
        var stride = width * 4;
        var input = new float[stride * height];
        var horizontal = new float[input.Length];
        for (var y = 0; y < height; y++)
            Pixels.ReadRowPremultiplied(source.Row(y), width, source.Format,
                input.AsSpan(y * stride, stride));
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        for (var c = 0; c < 4; c++)
        {
            var sum = 0f;
            for (var k = -radius; k <= radius; k++)
                sum += input[y * stride + Math.Clamp(x + k, 0, width - 1) * 4 + c] * kernel[k + radius];
            horizontal[y * stride + x * 4 + c] = sum;
        }
        var result = WorkingBuffer.Rent(width, height, source.Format);
        var row = new float[stride];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < stride; x++)
            {
                var sum = 0f;
                for (var k = -radius; k <= radius; k++)
                    sum += horizontal[Math.Clamp(y + k, 0, height - 1) * stride + x] * kernel[k + radius];
                row[x] = sum;
            }
            Pixels.WriteRowUnpremultiplied(row, width, source.Format, result.View.Row(y));
        }
        return result;
    }
}
