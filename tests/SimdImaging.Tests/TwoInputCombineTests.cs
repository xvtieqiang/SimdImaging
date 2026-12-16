using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;

namespace SimdImaging.Tests;

/// <summary>
/// The two-input combine table (sharpen, glow) is per-step state, not per-band. These cases pin both halves of that
/// claim: the bytes must not depend on how many bands the step was cut into, and the table's cost must not either.
/// <para>
/// The second half is the one that regressed quietly. A table built inside the kernel delegate is allocated once per
/// band, so a 17-band 1080p sharpen allocated 1554 KiB against 66 KiB for the same operator on one band — a 24x
/// amplification that no byte comparison would catch, because the pixels are identical.
/// </para>
/// </summary>
public sealed class TwoInputCombineTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(64)]
    public void Sharpen_IsByteIdenticalAcrossBandHeights(int bandRows)
    {
        var reference = Run(sharp: true, bandRows: 72);
        var banded = Run(sharp: true, bandRows: bandRows);

        banded.ShouldBe(reference,
            $"a {bandRows}-row band must produce the same bytes as one whole band");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void Glow_IsByteIdenticalAcrossBandHeights(int bandRows)
    {
        var reference = Run(sharp: false, bandRows: 72);
        var banded = Run(sharp: false, bandRows: bandRows);

        banded.ShouldBe(reference);
    }

    /// <summary>
    /// The table's contribution, isolated by comparing against an operator with no table at the same band count.
    /// <para>
    /// Measuring raw allocation would not answer this: the executor allocates a small fixed amount per band for its
    /// own state, so a many-band run always allocates more than a one-band run even when nothing is rebuilt. What
    /// must not happen is 64 KiB per band, so the bound is expressed as "sharpen minus a table-free blur", which
    /// cancels that per-band floor.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData(1024, 768, 256)]
    [InlineData(1920, 1080, 64)]
    public void Sharpen_DoesNotAllocateATablePerBand(int width, int height, int bandRows)
    {
        var sharpen = Allocated(new ProcessingPlan { BandRows = bandRows }.Add(PlanOps.Sharpen(0.6f, 1f)), width, height);
        var blur = Allocated(new ProcessingPlan { BandRows = bandRows }.Add(PlanOps.GaussianBlur(1f)), width, height);
        var bandCount = (height + bandRows - 1) / bandRows;

        // A per-band table would put 64 KiB per band between the two figures. Allow one table's worth of slack: the
        // sharpen path builds its probe once, and that belongs to the table's first-use cost, not to a rebuild.
        const long oneTable = 64 * 1024;
        var extra = sharpen - blur;
        extra.ShouldBeLessThan(oneTable,
            $"sharpen allocated {extra} bytes more than a table-free blur over {bandCount} bands; "
            + $"one table per band would be {oneTable} bytes per band");
    }

    /// <summary>
    /// Above the table floor a fused chain reaches the row-writing <c>SharpenInto</c> with a prepared table while
    /// the stepwise path takes the whole-image table branch. Both must agree byte for byte in every format.
    /// </summary>
    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    [InlineData(WorkingFormat.Rgba32F)]
    public void Sharpen_FusedChainMatchesStepwiseAboveTheTableFloor(WorkingFormat format)
    {
        using var image = Pattern(320, 240, format);
        var plan = new ProcessingPlan { BandRows = 32 }
            .Add(PlanOps.Invert()).Add(PlanOps.Sharpen(0.6f, 1f)).Add(PlanOps.Contrast(1.2f));
        using var fused = image.ApplyWithOptions(plan,
            new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 });
        using var stepwise = image.ApplyWithOptions(plan,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });

        fused.WritablePixels.SequenceEqual(stepwise.WritablePixels)
            .ShouldBeTrue($"{format}: fused sharpen must match the stepwise chain byte for byte");
    }

    private static Image Pattern(int width, int height, WorkingFormat format)
    {
        var image = Image.Create(width, height, format);
        var pixels = image.WritablePixels;
        switch (format)
        {
            case WorkingFormat.Rgba8:
                for (var i = 0; i < pixels.Length; i++)
                    pixels[i] = (byte)((i * 31 + (i >> 7) * 17) & 0xFF);
                break;
            case WorkingFormat.Rgba16:
                var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(pixels);
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = (ushort)((i * 7919 + 3) & 0xFFFF);
                break;
            default:
                var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(pixels);
                for (var i = 0; i < values.Length; i++)
                    values[i] = (i * 7919 % 1000) / 1000f;
                break;
        }

        return image;
    }

    private static long Allocated(ProcessingPlan plan, int width, int height)
    {
        using var image = Ramp(width, height);
        var view = image[0].Pixels.View;

        // One worker, on purpose. The property is "a table per BAND"; with several workers the same reading also
        // carries each worker's first-use allocations — the pool's first block, the band scratch — whenever the
        // thread pool brings a worker up during the measured run. That is load-dependent, and it made this test
        // fail inside the full suite while passing alone: sharpen is measured first, so its reading was the one
        // that paid for workers blur's warm-up had not started yet. One worker is fully warmed by the runs below,
        // and BandRows is explicit here, so the plan is still cut into the same 17 bands.
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 1 };

        // Warm the pool, the lazy table and the JIT, or the first call's cost lands in the reading.
        for (var i = 0; i < 3; i++)
            using (plan.ExecuteWithOptions(view, options)) { }

        var before = GC.GetTotalAllocatedBytes(precise: true);
        using (plan.ExecuteWithOptions(view, options)) { }
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }

    private static byte[] Run(bool sharp, int bandRows)
    {
        using var image = Ramp(96, 72);
        var plan = new ProcessingPlan { BandRows = bandRows }
            .Add(sharp ? PlanOps.Sharpen(0.6f, 1f) : PlanOps.Glow(0.5f, 2f, 0.6f));
        using var result = plan.Execute(image[0].Pixels.View);
        return result.View.Span.ToArray();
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
