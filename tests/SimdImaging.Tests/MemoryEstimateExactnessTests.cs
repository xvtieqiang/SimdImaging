using System.Runtime.InteropServices;
using SimdImaging.Abstractions;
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
        var previousNoReuse = FloatScratch.DisableReuseForTests;
        try
        {
            RowParallel.DegreeOverride = 1;
            FloatScratch.DisableReuseForTests = true;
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
            FloatScratch.DisableReuseForTests = previousNoReuse;
        }
    }

    private static readonly (string Name, Func<ImageOp> Build)[] PointOperators =
    [
        ("brightness", () => PlanOps.Brightness(0.1f)),
        ("contrast", () => PlanOps.Contrast(1.2f)),
        ("gamma", () => PlanOps.Gamma(1.2f)),
        ("invert", () => PlanOps.Invert()),
        ("posterize", () => PlanOps.Posterize(8)),
        ("grayscale", () => PlanOps.Grayscale()),
        ("sepia", () => PlanOps.Sepia(0.6f)),
        ("saturation", () => PlanOps.Saturation(1.4f)),
        ("levels", () => PlanOps.Levels(0.05f, 0.95f, 1.1f)),
        ("temperature", () => PlanOps.Temperature(0.2f)),
        ("curves", () => PlanOps.Curves([new CurvePoint(0f, 0f), new CurvePoint(0.5f, 0.6f), new CurvePoint(1f, 1f)])),
        ("vibrance", () => PlanOps.Vibrance(0.3f)),
        ("premultiply", () => PlanOps.Premultiply()),
        ("unpremultiply", () => PlanOps.Unpremultiply()),
        ("color-matrix", () => PlanOps.ColorMatrix(
            [0.9f, 0.1f, 0f, 0.02f, 0f, 1.1f, -0.1f, 0f, 0.05f, 0f, 0.8f, -0.01f])),
        ("hue-rotate", () => PlanOps.HueRotate(37f)),
        ("alpha-threshold", () => PlanOps.AlphaThreshold(0.4f)),
        ("tint", () => PlanOps.Tint(new RgbaColor(20, 200, 90, 255), 0.4f)),
        ("color-balance", () => PlanOps.ColorBalance(new ColorBalanceShifts(0.1f, 0f, -0.1f),
            new ColorBalanceShifts(0f, 0.05f, 0f), new ColorBalanceShifts(-0.05f, 0f, 0.05f))),
        ("channel-swap", () => PlanOps.ChannelSwap(2, 0, 1)),
        ("replace-background", () => PlanOps.ReplaceBackground(new RgbaColor(0, 0, 0, 255),
            new RgbaColor(255, 255, 255, 255))),
        ("black-white", () => PlanOps.BlackWhite(0.5f)),
        ("clamp", () => PlanOps.Clamp(0.1f, 0.9f)),
        ("opacity", () => PlanOps.Opacity(0.6f)),
        ("lightness", () => PlanOps.Lightness(1.2f)),
        ("threshold", () => PlanOps.Threshold(0.5f)),
        ("linearize", () => PlanOps.Linearize(TransferCurve.Srgb)),
        ("delinearize", () => PlanOps.Delinearize(TransferCurve.Srgb)),
        ("color-blindness", () => PlanOps.ColorBlindness(ColorVisionDeficiency.Deuteranopia, 0.8f)),
        ("map-to-palette", () => PlanOps.MapToPalette(PaletteQuantizer.WebSafe)),
        ("point-chain-table", () => PlanOps.PointChain(PointChainTable.Create(PointOps.InvertRow()))),
        ("point-chain", () => PlanOps.PointChain(PointOps.ContrastRow(1.2f), PointOps.InvertRow())),
    ];

    public static IEnumerable<object[]> PointOperatorCases()
    {
        foreach (var format in new[] { WorkingFormat.Rgba8, WorkingFormat.Rgba16, WorkingFormat.Rgba32F })
        foreach (var (name, _) in PointOperators)
        {
            if ((name is "point-chain" or "point-chain-table") && format != WorkingFormat.Rgba8)
                continue;
            foreach (var degree in new[] { 1, 16 })
            foreach (var mode in new[] { "auto", "stepwise" })
                yield return [format, name, degree, mode];
        }
    }

    [Theory]
    [MemberData(nameof(PointOperatorCases))]
    public void PointOperators_WriteDirectlyAndMatchThePool(WorkingFormat format, string opName, int degree, string mode)
    {
        const int width = 321, height = 239;
        var op = PointOperators.Single(item => item.Name == opName).Build();
        var plan = new ProcessingPlan().Add(op);
        using var image = TestImages.Gradient(width, height, format);
        var options = new ExecuteOptions { MaxDegreeOfParallelism = degree };
        if (mode == "stepwise") options = options with { AllowFusion = false };

        var estimate = MemoryEstimator.Estimate(image[0].Pixels.View, plan, options);
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        using (var result = plan.ExecuteWithOptions(image[0].Pixels.View, options, pool))
        {
            result.Width.ShouldBe(width);
            result.Height.ShouldBe(height);
        }

        estimate.HasEstimatedTerms.ShouldBeTrue();
        pool.PeakBytes.ShouldBe(estimate.OutputBytes + estimate.PlanScratchBytes,
            $"{opName} {format} degree={degree} mode={mode}: pool peak must equal output plus plan scratch");
        pool.Rents.ShouldBe(1, $"{opName} {format} degree={degree} mode={mode}: only the destination is rented");
        estimate.PlanScratchBytes.ShouldBe(0, $"{opName} {format} degree={degree} mode={mode}: no band window");
        pool.OutstandingBytes.ShouldBe(0);
    }

    [Fact]
    public void LargeRgba16PointStep_UsesTheTablePathWithoutPooledScratch()
    {
        const int width = 1024, height = 512;
        using var image = TestImages.Gradient(width, height, WorkingFormat.Rgba16);
        var plan = new ProcessingPlan { BandRows = height }.Add(PlanOps.Invert());
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 1 };
        var estimate = MemoryEstimator.Estimate(image[0].Pixels.View, plan, options);
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        using (var result = plan.ExecuteWithOptions(image[0].Pixels.View, options, pool))
        {
            using var direct = PointOps.Invert(image[0].Pixels.View);
            result.View.Span.SequenceEqual(direct.View.Span).ShouldBeTrue();
        }

        estimate.PerWorkerBytes.ShouldBe(4L * 65536 * sizeof(ushort));
        estimate.PlanScratchBytes.ShouldBe(0);
        pool.PeakBytes.ShouldBe(estimate.OutputBytes);
        pool.Rents.ShouldBe(1);
        pool.OutstandingBytes.ShouldBe(0);
    }

    [Fact]
    public void MultiBandRgba16PointStep_ReusesTheSharedTableAndMatchesDirect()
    {
        const int width = 1024, height = 1024;
        using var image = TestImages.Gradient(width, height, WorkingFormat.Rgba16);
        var plan = new ProcessingPlan { BandRows = 512 }.Add(PlanOps.Invert());
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 1 };
        var estimate = MemoryEstimator.Estimate(image[0].Pixels.View, plan, options);
        using var result = plan.ExecuteWithOptions(image[0].Pixels.View, options);
        using var direct = PointOps.Invert(image[0].Pixels.View);

        result.View.Span.SequenceEqual(direct.View.Span).ShouldBeTrue();
        estimate.PerWorkerBytes.ShouldBe(4L * 65536 * sizeof(ushort));
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba16)]
    [InlineData(WorkingFormat.Rgba32F)]
    public void PointOperatorScratchEqualsActiveFloatScratch(WorkingFormat format)    {
        const int width = 321, height = 239;
        var names = new[]
        {
            "invert", "brightness", "contrast", "gamma", "posterize", "temperature", "clamp",
            "alpha-threshold", "tint", "opacity", "lightness", "vibrance", "threshold", "color-balance",
            "channel-swap", "black-white", "premultiply", "unpremultiply", "replace-background",
        };
        var previousDegree = RowParallel.DegreeOverride;
        var previousNoReuse = FloatScratch.DisableReuseForTests;
        try
        {
            RowParallel.DegreeOverride = 1;
            FloatScratch.DisableReuseForTests = true;
            using var image = TestImages.Gradient(width, height, format);
            foreach (var name in names)
            {
                var plan = new ProcessingPlan().Add(PointOperators.Single(item => item.Name == name).Build());
                var options = new ExecuteOptions { MaxDegreeOfParallelism = 1, ForceFusion = true };
                MemoryBudget.Trim();
                FloatScratch.ResetForTests();
                var estimate = MemoryEstimator.Estimate(image[0].Pixels.View, plan, options);
                using var result = plan.ExecuteWithOptions(image[0].Pixels.View, options);

                estimate.OperatorScratchBytes.ShouldBe(FloatScratch.PeakLiveBytes,
                    $"{name} {format}: declared {estimate.OperatorScratchBytes}, active {FloatScratch.PeakLiveBytes}");
            }
        }
        finally
        {
            RowParallel.DegreeOverride = previousDegree;
            FloatScratch.DisableReuseForTests = previousNoReuse;
        }
    }
}
