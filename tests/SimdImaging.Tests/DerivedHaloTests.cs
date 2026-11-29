using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Contracts;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

/// <summary>
/// Every neighbourhood operator's declared halo, derived from its behaviour rather than restated from its
/// documentation.
/// </summary>
/// <remarks>
/// <para>
/// A halo that is too small does not throw. It produces a wrong pixel at every band boundary — the worst class
/// of defect this library can ship, because the image still looks plausible and the failure depends on where
/// the caller's bands happened to fall. That is not hypothetical here: GuidedFilter declared <c>radius</c> while
/// being two stages deep, so at radius 6 it wrote 50 wrong bytes per band boundary, and the table-driven
/// conformance test had the wrong number written into it and passed.
/// </para>
/// <para>
/// So this test does not read the declaration and check it against a table. It runs the operator banded at every
/// halo below the declared one and asserts that <b>the declaration is not smaller than the smallest halo that
/// works</b>. Over-declaring is allowed — it costs a row of arithmetic — under-declaring is not, because it costs
/// a pixel. The failure message names both numbers.
/// </para>
/// <para>
/// The image is a ramp, and that choice is load-bearing for the guided filter. Guided filter at radius 6 differs
/// by 11786 bytes at halo 0 and 0 at halo 11 on a ramp — and by 0 at every halo, including 0, on noise and on a
/// step edge. It guides on the image itself, so on inputs whose local variance is either huge (noise) or
/// degenerate (a flat step) the weights collapse and the output stops depending on the window at all. A ramp is
/// the input where the window is exercised, which is why the sufficiency test uses one; the "half is not enough"
/// test uses noise for the opposite reason, because a ramp is too smooth for a morphological operator to break.
/// </para>
/// </remarks>
public class DerivedHaloTests
{
    private const int Width = 64;
    private const int Height = 200;
    private const int BandRows = 9;

    /// <summary>Rounding differs between a banded and a whole-image run; a wrong row is 256 bytes at this width.</summary>
    private const int NoiseBudget = 20;

    public static TheoryData<string> Cases => new()
    {
        // 3x3 family: radius one.
        "sobel", "prewitt", "scharr", "laplacian", "emboss", "erode", "dilate", "median-r1",
        // Morphology: open and close are two passes, so radius two.
        "open", "close",
        // Gaussian family: support is ceil(3 sigma), two settings each to prove it moves.
        "blur-s1", "blur-s3", "sharpen-s1", "sharpen-s3", "gaussian-sharpen-s2",
        // Box: radius is the support.
        "box-r1", "box-r5",
        // Parameterised neighbourhoods.
        "bilateral-r1", "bilateral-r4",
        "bokeh-r1", "bokeh-r6",
        "guided-r2", "guided-r6",
        // Motion: the trail is length/2 rows each way.
        "motion-l5", "motion-l11",
        // Non-local means: search window plus patch.
        "nlm-s1", "nlm-s3",
        // Deconvolution: two radii per iteration, the case that was already fixed once.
        "rl-s1-i2", "rl-s2-i2",
        "rlm-l5-i1", "rlm-l11-i2",
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void DeclaredHalo_IsNotSmallerThanTheSmallestThatWorks(string id)
    {
        var (op, direct) = Build(id);
        var declared = op.HaloY;

        using var source = Ramp();
        var full = SteppedThenInvert(source, direct);

        // Below the declared halo until the output stops being wrong. Starting from half keeps a large sigma
        // or iteration count from turning this into a forty-run scan.
        var measured = -1;
        var counts = new List<int>();
        for (var halo = Math.Max(0, declared / 2); halo <= declared; halo++)
        {
            var differing = Differing(BandedTwoStep(source, direct, halo), full);
            counts.Add(differing);
            if (measured < 0 && differing <= NoiseBudget)
                measured = halo;
        }

        measured.ShouldBeGreaterThanOrEqualTo(0,
            $"{id}: no halo up to the declared {declared} reproduces the whole-image result " +
            $"(differing bytes by halo from {Math.Max(0, declared / 2)}: {string.Join(",", counts)})");

        declared.ShouldBeGreaterThanOrEqualTo(measured,
            $"{id}: declares {declared} rows but needs {measured}; a halo this small writes wrong pixels at every " +
            $"band boundary (differing bytes by halo: {string.Join(",", counts)})");
    }

    /// <summary>
    /// The test above is only about the declaration if a smaller halo really does break the output. This proves
    /// it has teeth on a sample, so a future operator that ignores its window cannot pass by being insensitive.
    /// </summary>
    /// <remarks>
    /// On noise, not on the ramp. A ramp is smooth in one direction, so a morphological operator that reads one
    /// row too few can still land on the same value: opening at half its halo differed by 4 bytes on the ramp and
    /// by 1807 on noise. The ramp is right for the sufficiency test, where a wrong row is easy to describe; this
    /// test needs an input where being wrong is unavoidable, and noise is that input.
    /// </remarks>
    [Theory]
    [InlineData("blur-s3")]
    [InlineData("sharpen-s3")]
    [InlineData("box-r5")]
    [InlineData("bokeh-r6")]
    [InlineData("open")]
    [InlineData("close")]
    [InlineData("median-r1")]
    public void HalfTheDeclaredHalo_CorruptsTheOutput(string id)
    {
        var (op, direct) = Build(id);
        using var source = Noise();
        var full = SteppedThenInvert(source, direct);

        var half = op.HaloY / 2;
        var differing = Differing(BandedTwoStep(source, direct, half), full);

        differing.ShouldBeGreaterThan(NoiseBudget,
            $"{id}: {half} rows of halo (half the declared {op.HaloY}) left only {differing} differing bytes, " +
            "so the operator is insensitive to its window and the sufficiency test proves nothing");
    }

    private static Image Noise()
    {
        var image = Image.Create(Width, Height, WorkingFormat.Rgba8);
        var span = image.WritablePixels;
        var random = new Random(11);
        for (var i = 0; i < span.Length; i += 4)
        {
            span[i] = (byte)random.Next(256);
            span[i + 1] = (byte)random.Next(256);
            span[i + 2] = (byte)random.Next(256);
            span[i + 3] = 255;
        }

        return image;
    }

    /// <summary>
    /// A point operator reads exactly one pixel, so a band never needs context and any plan may split freely.
    /// </summary>
    [Theory]
    [InlineData("invert")]
    [InlineData("brightness")]
    [InlineData("grayscale")]
    [InlineData("posterize")]
    [InlineData("threshold")]
    public void PointOperators_DeclareNoHalo(string id)
    {
        var op = id switch
        {
            "invert" => PlanOps.Invert(),
            "brightness" => PlanOps.Brightness(0.05f),
            "grayscale" => PlanOps.Grayscale(),
            "posterize" => PlanOps.Posterize(5),
            "threshold" => PlanOps.Threshold(0.5f),
            _ => throw new ArgumentOutOfRangeException(nameof(id)),
        };

        op.HaloX.ShouldBe(0, $"{id}: a point op reads one pixel horizontally");
        op.HaloY.ShouldBe(0, $"{id}: a point op reads one pixel vertically");
        op.Contract.Footprint.Kind.ShouldBe(InputFootprintKind.Identity,
            $"{id}: a non-identity footprint would let a band adapter widen a window that needs no context");
    }

    private static int Differing(byte[] a, byte[] b)
    {
        var differing = 0;
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i])
                differing++;

        return differing;
    }

    private static (ImageOp Op, Func<PixelView, WorkingBuffer> Direct) Build(string id) => id switch
    {
        "sobel" => (PlanOps.Sobel(), v => FilterOps.Sobel(v)),
        "prewitt" => (PlanOps.Prewitt(), v => FilterOps.Prewitt(v)),
        "scharr" => (PlanOps.Scharr(), v => FilterOps.Scharr(v)),
        "laplacian" => (PlanOps.Laplacian(), v => FilterOps.Laplacian(v)),
        "emboss" => (PlanOps.Emboss(), v => FilterOps.Emboss(v)),
        "erode" => (PlanOps.Erode3x3(), v => FilterOps.Erode3x3(v)),
        "dilate" => (PlanOps.Dilate3x3(), v => FilterOps.Dilate3x3(v)),
        "median-r1" => (PlanOps.Median(1), v => FilterOps.Median(v, 1)),
        "open" => (PlanOps.Open3x3(), v => FilterOps.Open3x3(v)),
        "close" => (PlanOps.Close3x3(), v => FilterOps.Close3x3(v)),
        "blur-s1" => (PlanOps.GaussianBlur(1f), v => FilterOps.GaussianBlur(v, 1f)),
        "blur-s3" => (PlanOps.GaussianBlur(3f), v => FilterOps.GaussianBlur(v, 3f)),
        "sharpen-s1" => (PlanOps.Sharpen(0.6f, 1f), v => FilterOps.Sharpen(v, 0.6f, 1f)),
        "sharpen-s3" => (PlanOps.Sharpen(0.6f, 3f), v => FilterOps.Sharpen(v, 0.6f, 3f)),
        "gaussian-sharpen-s2" => (PlanOps.GaussianSharpen(0.5f, 2f), v => FilterOps.GaussianSharpen(v, 0.5f, 2f)),
        "box-r1" => (PlanOps.BoxBlur(1), v => FilterOps.BoxBlur(v, 1)),
        "box-r5" => (PlanOps.BoxBlur(5), v => FilterOps.BoxBlur(v, 5)),
        "bilateral-r1" => (PlanOps.Bilateral(1), v => FilterOps.Bilateral(v, 1, 0f, 0.1f)),
        "bilateral-r4" => (PlanOps.Bilateral(4), v => FilterOps.Bilateral(v, 4, 0f, 0.1f)),
        "bokeh-r1" => (PlanOps.BokehBlur(1), v => FilterOps.BokehBlur(v, 1)),
        "bokeh-r6" => (PlanOps.BokehBlur(6), v => FilterOps.BokehBlur(v, 6)),
        "guided-r2" => (PlanOps.GuidedFilter(2), v => GuidedFilterOps.GuidedFilter(v, 2, 1e-4f)),
        "guided-r6" => (PlanOps.GuidedFilter(6), v => GuidedFilterOps.GuidedFilter(v, 6, 1e-4f)),
        "motion-l5" => (PlanOps.MotionBlur(5), v => FilterOps.MotionBlur(v, 5, 0f)),
        "motion-l11" => (PlanOps.MotionBlur(11), v => FilterOps.MotionBlur(v, 11, 0f)),
        "nlm-s1" => (PlanOps.NonLocalMeans(1), v => NonLocalMeansOps.NonLocalMeans(v, 1, 1, 0.1f)),
        "nlm-s3" => (PlanOps.NonLocalMeans(3), v => NonLocalMeansOps.NonLocalMeans(v, 3, 1, 0.1f)),
        "rl-s1-i2" => (PlanOps.RichardsonLucy(1f, 2), v => RichardsonLucyOps.RichardsonLucy(v, 1f, 2)),
        "rl-s2-i2" => (PlanOps.RichardsonLucy(2f, 2), v => RichardsonLucyOps.RichardsonLucy(v, 2f, 2)),
        "rlm-l5-i1" => (PlanOps.RichardsonLucyMotion(5, 0f, 1), v => RichardsonLucyOps.RichardsonLucyMotion(v, 5, 0f, 1)),
        "rlm-l11-i2" => (PlanOps.RichardsonLucyMotion(11, 0f, 2), v => RichardsonLucyOps.RichardsonLucyMotion(v, 11, 0f, 2)),
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown case."),
    };

    /// <summary>
    /// A banded run needs a second step to fuse: a single-step plan executes whole, so the halo under test never
    /// participates and every halo appears to work.
    /// </summary>
    private static byte[] BandedTwoStep(Image source, Func<PixelView, WorkingBuffer> op, int halo)
    {
        var plan = new ProcessingPlan { BandRows = BandRows }
            .Add("op", OpCategory.Neighborhood, PlanSteps.Neighborhood(op, halo, halo), halo, halo)
            .Add(PlanOps.Invert());

        try
        {
            RowParallel.DegreeOverride = 1;
            using var result = plan.ExecuteWithOptions(source[0].Pixels.View,
                new ExecuteOptions { ForceFusion = true });
            return result.View.Span.ToArray();
        }
        finally
        {
            RowParallel.DegreeOverride = 0;
        }
    }

    private static byte[] SteppedThenInvert(Image source, Func<PixelView, WorkingBuffer> op)
    {
        using var first = op(source[0].Pixels.View);
        using var second = PointOps.Invert(first.View);
        return second.View.Span.ToArray();
    }

    private static Image Ramp()
    {
        var image = Image.Create(Width, Height, WorkingFormat.Rgba8);
        var span = image.WritablePixels;
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var o = (y * Width + x) * 4;
                span[o] = (byte)(x * 4);
                span[o + 1] = (byte)y;
                span[o + 2] = (byte)((x + y) & 0xFF);
                span[o + 3] = 255;
            }

        return image;
    }
}
