using SimdImaging.Processing;

namespace SimdImaging.Tests;

public sealed class PointChainStorageTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(37)]
    public void MatrixIntoPreservesTheOriginalTailWhenSourceIsDestination(int width)
    {
        using var image = TestImages.Gradient(width, 11, WorkingFormat.Rgba8);
        var coefficients = PointOps.SaturationCoefficients(1.6f, false);
        using var expected = WorkingBuffer.Rent(width, image.Height, image.Format);
        PointOps.ColorMatrixInto(image[0].Pixels.View, coefficients, expected.View, 0, image.Height, 0);
        PointOps.ColorMatrixInto(image[0].Pixels.View, coefficients, image[0].Pixels.View, 0, image.Height, 0);
        for (var y = 0; y < image.Height; y++)
            image[0].Pixels.View.Row(y).SequenceEqual(expected.View.Row(y)).ShouldBeTrue();
    }

    public static IEnumerable<object[]> Shapes()
    {
        foreach (var format in new[] { WorkingFormat.Rgba8, WorkingFormat.Rgba16, WorkingFormat.Rgba32F })
            foreach (var width in new[] { 1, 7, 8, 9, 17, 37, 193 })
                yield return [width, format];
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void CertifiedPointChainsRentOnlyTheDestinationAndKeepEveryByte(int width, WorkingFormat format)
    {
        using var image = TestImages.Gradient(width, 53, format);
        var original = image.WritablePixels.ToArray();
        var plan = new ProcessingPlan { BandRows = 7 }.Add(PlanOps.Saturation(1.6f))
            .Add(PlanOps.Grayscale()).Add(PlanOps.Invert()).Add(PlanOps.Brightness(0.05f))
            .Add(PlanOps.Sepia(0.7f));
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 4, ForceFusion = true };
        using var expected = image.ApplyWithOptions(plan, options with { AllowFusion = false });
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        using (var actual = image.ApplyWithOptions(plan, options, pool))
            actual.WritablePixels.SequenceEqual(expected.WritablePixels).ShouldBeTrue();
        pool.Rents.ShouldBe(1, "certified point stages can reuse the destination without a pixel window");
        pool.OutstandingBytes.ShouldBe(0);
        image.WritablePixels.SequenceEqual(original).ShouldBeTrue();
        foreach (var segment in plan.Bind(width, image.Height, format, options).Segments)
            segment.Layout.WindowBytes.ShouldBe(0);
    }

    [Fact]
    public void AnUncertifiedLocalKernelKeepsDisjointStorage()
    {
        using var image = TestImages.Gradient(37, 29, WorkingFormat.Rgba8);
        var plan = new ProcessingPlan { BandRows = 7 }.Add(PlanOps.Invert())
            .Add("read-next-pixel", OpCategory.Point, (source, destination, rect, _) =>
            {
                // Deliberately reads ahead and behind while claiming no halo: this internal test kernel
                // has no in-place certificate, so the executor must keep its source disjoint.
                for (var y = rect.Y; y < rect.Y + rect.Height; y++)
                {
                    var from = source.Row(y); var to = destination.Row(y);
                    for (var x = 0; x < source.Width; x++)
                        from.Slice(Math.Max(0, x - 1) * 4, 4).CopyTo(to.Slice(x * 4, 4));
                }
            }).Add(PlanOps.Saturation(1.6f));
        var options = new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 };
        using var expected = image.ApplyWithOptions(plan, options with { AllowFusion = false });
        using var actual = image.ApplyWithOptions(plan, options);
        actual.WritablePixels.SequenceEqual(expected.WritablePixels).ShouldBeTrue();
        plan.Bind(image.Width, image.Height, image.Format, options).Segments[0].Layout.WindowBytes
            .ShouldBeGreaterThan(0);
    }
}
