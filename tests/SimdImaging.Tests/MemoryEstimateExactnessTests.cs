using System.Runtime.InteropServices;
using SimdImaging.Processing;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

/// <summary>
/// Locks the two kinds of memory terms to the executed run. Engine-owned buffers (`InputBytes`,
/// `OutputBytes`, `PlanScratchBytes`) are exact arithmetic and must equal the executor pool's measured
/// peak; declared operator scratch is a per-step bound that may be conservative but must cover the active
/// float scratch, and the peak estimate must cover source + pooled buffers + active scratch.
/// </summary>
[Collection(MemoryBudgetCollection.Name)]
public sealed class MemoryEstimateExactnessTests : IDisposable
{
    public MemoryEstimateExactnessTests() => MemoryBudget.ResetForTests();
    public void Dispose() => MemoryBudget.ResetForTests();

    private static readonly (string Name, Func<int, int, ProcessingPlan> Build)[] Plans =
    [
        ("point5", (w, h) => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.Contrast(1.2f))
            .Add(PlanOps.Saturation(1.5f)).Add(PlanOps.Sepia(0.6f)).Add(PlanOps.Grayscale())),
        ("blur3", (w, h) => new ProcessingPlan().Add(PlanOps.GaussianBlur(1f))
            .Add(PlanOps.GaussianBlur(1.3f)).Add(PlanOps.GaussianBlur(1.7f))),
        ("cut10_23", (w, h) => new ProcessingPlan().Add(PlanOps.GaussianBlur(10f)).Add(PlanOps.BoxBlur(23))),
        ("mixed", (w, h) => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.GaussianBlur(1.5f))
            .Add(PlanOps.Sharpen(0.5f, 1f)).Add(PlanOps.Saturation(1.2f)).Add(PlanOps.BoxBlur(2))),
        ("sharpen3", (w, h) => new ProcessingPlan().Add(PlanOps.Sharpen(0.5f, 1f))
            .Add(PlanOps.Sharpen(0.5f, 1f)).Add(PlanOps.Sharpen(0.5f, 1f))),
        ("median3", (w, h) => new ProcessingPlan().Add(PlanOps.Median3x3())
            .Add(PlanOps.Emboss(0.6f)).Add(PlanOps.Sobel())),
        ("globalMix", (w, h) => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.Equalize())
            .Add(PlanOps.GaussianBlur(2f)).Add(PlanOps.Grayscale())),
        ("resizeBicubic", (w, h) => new ProcessingPlan().Resize(Math.Max(1, w / 2), Math.Max(1, h / 2), Resampler.Bicubic)),
        ("stepsResize", (w, h) => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.GaussianBlur(1f))
            .Resize(Math.Max(1, w / 2), Math.Max(1, h / 2), Resampler.Bicubic)),
        ("pointResize", (w, h) => new ProcessingPlan().Add(PlanOps.Saturation(1.5f)).Add(PlanOps.Invert())
            .Resize(Math.Max(1, w * 3 / 4), Math.Max(1, h * 3 / 4), Resampler.Bilinear)),
    ];

    public static IEnumerable<object[]> BufferCases()
    {
        var formats = new[] { WorkingFormat.Rgba8, WorkingFormat.Rgba16, WorkingFormat.Rgba32F };
        foreach (var format in formats)
        foreach (var (name, _) in Plans)
        {
            if (name == "resizeBicubic" && format != WorkingFormat.Rgba8) continue;
            foreach (var degree in new[] { 1, 16 })
            foreach (var mode in new[] { "auto", "stepwise" })
            {
                if (mode == "stepwise" && degree == 16 && name is not ("mixed" or "stepsResize")) continue;
                if (mode == "auto" && degree == 16 && name is not ("cut10_23" or "globalMix" or "stepsResize" or "sharpen3")) continue;
                yield return [format, name, degree, mode];
            }
        }
    }

    [Theory]
    [MemberData(nameof(BufferCases))]
    public void BufferTermsEqualTheExecutedPoolPeak(WorkingFormat format, string planName, int degree, string mode)
    {
        const int width = 321, height = 239;
        var plan = Plans.Single(item => item.Name == planName).Build(width, height);
        using var image = TestImages.Gradient(width, height, format);
        var options = new ExecuteOptions { MaxDegreeOfParallelism = degree };
        if (mode == "stepwise") options = options with { AllowFusion = false };

        var estimate = MemoryEstimator.Estimate(image[0].Pixels.View, plan, options);
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        using var result = plan.ExecuteWithOptions(image[0].Pixels.View, options, pool);

        estimate.HasEstimatedTerms.ShouldBeTrue();
        pool.PeakBytes.ShouldBe(estimate.OutputBytes + estimate.PlanScratchBytes,
            $"{planName} {format} degree={degree} mode={mode}: pool peak must equal output plus plan scratch");
    }

    [Fact]
    public void TrailingResizePlanScratchCountsOnlyTheLiveIntermediate()
    {
        const int width = 321, height = 193;
        using var image = TestImages.Gradient(width, height, WorkingFormat.Rgba8);
        var steps = new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.GaussianBlur(1f));
        var resized = new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.GaussianBlur(1f))
            .Resize(160, 96, Resampler.Bicubic);
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 1 };

        var before = MemoryEstimator.Estimate(image[0].Pixels.View, steps, options);
        var estimate = MemoryEstimator.Estimate(image[0].Pixels.View, resized, options);
        var output = 160L * 96 * WorkingFormat.Rgba8.BytesPerPixel();

        estimate.OutputBytes.ShouldBe(output);
        estimate.PlanScratchBytes.ShouldBe(estimate.InputBytes + Math.Max(0, before.PlanScratchBytes - output));

        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        using var result = resized.ExecuteWithOptions(image[0].Pixels.View, options, pool);
        pool.PeakBytes.ShouldBe(estimate.OutputBytes + estimate.PlanScratchBytes);
    }

    [Fact]
    public void AlignedOperatorScratchMatchesActiveFloatScratch()
    {
        const int width = 321, height = 193;
        var cases = new (string Name, Func<ProcessingPlan> Build, long Extra)[]
        {
            ("emboss", () => new ProcessingPlan().Add(PlanOps.Emboss(0.6f)), 9L * sizeof(float)),
            ("sobel", () => new ProcessingPlan().Add(PlanOps.Sobel()), 0),
            ("median3", () => new ProcessingPlan().Add(PlanOps.Median3x3()), 0),
            ("erode3", () => new ProcessingPlan().Add(PlanOps.Erode3x3()), 0),
            ("sharpen", () => new ProcessingPlan().Add(PlanOps.Sharpen(0.5f, 1f)), 0),
        };
        var previousDegree = RowParallel.DegreeOverride;
        try
        {
            RowParallel.DegreeOverride = 1;
            foreach (var format in new[] { WorkingFormat.Rgba8, WorkingFormat.Rgba16, WorkingFormat.Rgba32F })
            using (var image = TestImages.Gradient(width, height, format))
            foreach (var (name, build, extra) in cases)
            {
                var plan = build();
                var options = new ExecuteOptions { MaxDegreeOfParallelism = 1, ForceFusion = true };
                MemoryBudget.Trim();
                FloatScratch.ResetForTests();
                var estimate = MemoryEstimator.Estimate(image[0].Pixels.View, plan, options);
                using var result = plan.ExecuteWithOptions(image[0].Pixels.View, options);

                var expected = FloatScratch.PeakLiveBytes + extra
                    + (name == "sharpen" && format == WorkingFormat.Rgba8 ? 256L * 256 : 0);
                estimate.OperatorScratchPeakBytes.ShouldBe(expected,
                    $"{name} {format}: declared {estimate.OperatorScratchPeakBytes}, active {FloatScratch.PeakLiveBytes}");
            }
        }
        finally
        {
            RowParallel.DegreeOverride = previousDegree;
        }
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    [InlineData(WorkingFormat.Rgba32F)]
    public void DeclaredScratchCoversActiveFloatScratchAndPeak(WorkingFormat format)
    {
        const int width = 321, height = 193;
        using var image = TestImages.Gradient(width, height, format);
        var previousDegree = RowParallel.DegreeOverride;
        try
        {
            RowParallel.DegreeOverride = 1;
            foreach (var planName in new[] { "point5", "blur3", "cut10_23", "mixed", "sharpen3", "median3" })
            {
                var plan = Plans.Single(item => item.Name == planName).Build(width, height);
                var options = new ExecuteOptions { MaxDegreeOfParallelism = 1, ForceFusion = true };
                plan.Bind(width, height, format, options).Segments.Length.ShouldBe(1);

                MemoryBudget.Trim();
                FloatScratch.ResetForTests();
                var estimate = MemoryEstimator.Estimate(image[0].Pixels.View, plan, options);
                var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
                using var result = plan.ExecuteWithOptions(image[0].Pixels.View, options, pool);

                estimate.OperatorScratchBytes.ShouldBeGreaterThanOrEqualTo(FloatScratch.PeakLiveBytes,
                    $"{planName} {format}: declared {estimate.OperatorScratchBytes}, active {FloatScratch.PeakLiveBytes}");
                estimate.PeakBytes.ShouldBeGreaterThanOrEqualTo(
                    estimate.InputBytes + pool.PeakBytes + FloatScratch.PeakLiveBytes,
                    $"{planName} {format}: peak must cover source, pooled buffers and active float scratch");
            }
        }
        finally
        {
            RowParallel.DegreeOverride = previousDegree;
        }
    }
}
