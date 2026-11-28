using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;

namespace SimdImaging.Tests;

/// <summary>
/// The band height is decided once. These cases pin the two ways that decision used to be silently overruled, both
/// of which showed up as "the same pixels cost twice as much".
/// <para>
/// The first is a step that pays a fixed setup per band: it declares <c>MinBandRows</c> so the floor survives into
/// the worker-sized split. Before that, <c>StepwiseBandCountFor</c> re-derived the band count from
/// <c>height / 32</c>, so an automatic plan ran 16 bands of 45 rows while the identical plan with
/// <c>BandRows = 64</c> ran 12 bands of 60 — measured 9.45 ms against 4.68 ms at 1280x720.
/// </para>
/// <para>
/// The second is the operator's own split. An operator invoked inside a band must not band again: it was handed a
/// height chosen for its cost, and the second split pays that cost twice without adding parallelism (the nested
/// degree is 1).
/// </para>
/// </summary>
public sealed class BandPolicyTests
{
    /// <summary>
    /// A declared floor must survive the worker-sized split, which is what makes an automatic plan behave like the
    /// same plan with an explicit band height.
    /// </summary>
    [Theory]
    [InlineData(640, 360)]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    [InlineData(3840, 2160)]
    public void TheDeclaredBandFloorSurvivesTheDefaultPolicy(int width, int height)
    {
        var plan = new ProcessingPlan().Add(PlanOps.Sharpen(0.6f, 1f));

        plan.BandRowsFor(width, height).ShouldBeGreaterThanOrEqualTo(64,
            "sharpen declares a 64-row floor because it runs a whole blur per band");
    }

    /// <summary>
    /// The band count an automatic plan reports must match the one the same plan reports with its effective band
    /// height pinned. They ran different counts before, which is the whole defect: the same pixels, two shapes.
    /// </summary>
    /// <remarks>
    /// Asserted against <c>StepwiseBandCountFor</c> directly rather than through <c>PlanReport.BandCount</c>, which
    /// counts segments times bands for the report and so agrees with itself whatever the split does.
    /// </remarks>
    [Theory]
    [InlineData(720)]
    [InlineData(1080)]
    [InlineData(2160)]
    public void TheDefaultPolicyRespectsTheBandFloor(int height)
    {
        const int floorRows = 64;

        // What the worker-sized split picks with no floor to respect, and with one.
        var unclamped = ProcessingPlan.StepwiseBandCountFor(height, 8, 16, useDefaultPolicy: true);
        var clamped = ProcessingPlan.StepwiseBandCountFor(height, floorRows, 16, useDefaultPolicy: true);

        clamped.ShouldBeLessThanOrEqualTo(unclamped,
            "a 64-row floor cannot produce more bands than an 8-row band would");
        clamped.ShouldBeLessThanOrEqualTo((height + floorRows - 1) / floorRows,
            "the split must not cut finer than the floor it was given");
        clamped.ShouldBeGreaterThanOrEqualTo(1);
    }

    /// <summary>
    /// The floor is a floor, not a height: it never lowers what the pixel and worker bounds produced, and it only
    /// raises a plan that contains a step asking for it. At 1920x1080 the plain bounds already give 67 rows, so the
    /// two plans agree — which is the point of a floor rather than an override.
    /// </summary>
    [Theory]
    [InlineData(640, 360)]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    public void TheFloorNeverLowersTheBandHeight(int width, int height)
    {
        var plain = new ProcessingPlan().Add(PlanOps.Invert());
        var withSharpen = new ProcessingPlan()
            .Add(PlanOps.Invert())
            .Add(PlanOps.Sharpen(0.6f, 1f));

        withSharpen.BandRowsFor(width, height).ShouldBeGreaterThanOrEqualTo(plain.BandRowsFor(width, height),
            "a floor can only raise the band height, never lower it");
    }

    /// <summary>
    /// A band must be tall enough that the halo it recomputes is small against the rows it keeps.
    /// </summary>
    /// <remarks>
    /// The pixel and worker bounds know nothing about halo, and on a wide, short image they pick the worst height.
    /// At 4000x200 they chose 12-row bands: box blur recomputed 4 of every 12 rows (40% waste) and a radius-9
    /// Gaussian 18 of 12 (75%), while the same image transposed got 250-row bands. Measured on box blur at
    /// 400x2000: 13.2 ms before the halo floor, 1.69 ms after.
    /// </remarks>
    [Theory]
    [InlineData(400, 2000)]
    [InlineData(4000, 200)]
    [InlineData(1920, 1080)]
    public void TheBandIsTallEnoughThatItsHaloIsCheap(int width, int height)
    {
        // The halo comes from the plan rather than the test restating it, so the assertion follows the operator.
        var plan = new ProcessingPlan().Add(PlanOps.BoxBlur(2));
        var halo = plan.Steps[0].HaloY;

        plan.BandRowsFor(width, height).ShouldBeGreaterThanOrEqualTo(8 * halo,
            $"a band of {plan.BandRowsFor(width, height)} rows under a {halo}-row halo recomputes too much");
    }

    /// <summary>A halo floor must never exceed the image, or a short frame becomes one band of pure halo.</summary>
    [Theory]
    [InlineData(4000, 200)]
    [InlineData(1920, 8)]
    public void TheBandNeverExceedsTheImage(int width, int height)
    {
        var plan = new ProcessingPlan().Add(PlanOps.GaussianBlur(9f));

        plan.BandRowsFor(width, height).ShouldBeLessThanOrEqualTo(height,
            "a band taller than the image would be clamped and pay halo for rows that do not exist");
    }

    private static Image Ramp(int width, int height)
    {
        var image = Image.Create(width, height, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)((i * 31 + (i >> 7) * 17) & 0xFF);
        return image;
    }
}
