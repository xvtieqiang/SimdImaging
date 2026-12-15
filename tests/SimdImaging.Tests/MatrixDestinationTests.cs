using System.Runtime.InteropServices;
using SimdImaging.Processing;

namespace SimdImaging.Tests;

public class MatrixDestinationTests
{
    [Theory]
    [InlineData(WorkingFormat.Rgba8, 1)]
    [InlineData(WorkingFormat.Rgba8, 97)]
    [InlineData(WorkingFormat.Rgba16, 97)]
    [InlineData(WorkingFormat.Rgba32F, 97)]
    public void PlannedMatrices_MatchOwnedPath_AndPreserveSource(WorkingFormat format, int width)
    {
        using var source = Image.Create(width, 37, format);
        var random = new Random(7719);
        random.NextBytes(source.WritablePixels);
        if (format == WorkingFormat.Rgba32F)
        {
            var values = MemoryMarshal.Cast<byte, float>(source.WritablePixels);
            for (var i = 0; i < values.Length; i++)
                values[i] = i % 4 == 3 ? random.NextSingle() : random.NextSingle() * 4f - 0.5f;
        }
        var input = source.WritablePixels.ToArray();
        var cases = new (ImageOp Op, Func<PixelView, WorkingBuffer> Reference)[]
        {
            (PlanOps.Grayscale(), v => PointOps.Grayscale(v)),
            (PlanOps.Grayscale(true), v => PointOps.Grayscale(v, true)),
            (PlanOps.Saturation(1.6f), v => PointOps.Saturation(v, 1.6f)),
            (PlanOps.Saturation(0f, true), v => PointOps.Saturation(v, 0f, true)),
            (PlanOps.Sepia(0.7f), v => PointOps.Sepia(v, 0.7f)),
        };
        foreach (var item in cases)
        {
            item.Op.Into.ShouldNotBeNull();
            using var expected = item.Reference(source[0].Pixels.View);
            using var actual = source.ApplyWithOptions(new ProcessingPlan { BandRows = 7 }.Add(item.Op),
                new ExecuteOptions { MaxDegreeOfParallelism = 4 });
            actual.WritablePixels.ToArray().ShouldBe(expected.View.Span.ToArray());
            source.WritablePixels.ToArray().ShouldBe(input);
        }
    }
}
