using System.Diagnostics;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing;

/// <summary>Why a plan was not run over a rectangle instead of a whole image.</summary>
public enum RegionRefusal : byte
{
    /// <summary>Nothing refused it; the plan ran.</summary>
    None = 0,

    /// <summary>A <see cref="OpCategory.Global"/> step needs a whole-image statistic before it writes a pixel, and a
    /// rectangle cannot supply it.</summary>
    GlobalStep,

    /// <summary>A <see cref="OpCategory.Composite"/> step combines two inputs; a region source supplies one.</summary>
    CompositeStep,

    /// <summary>A step reads the whole source image and not just its window (the general convolution's Mirror and
    /// Wrap borders). A window would reflect about the window edge and seam.</summary>
    StepNeedsWholeSource,

    /// <summary>The plan ends with a size change; a region run produces the rectangle at its own size. Run the
    /// resize on the returned image instead.</summary>
    GeometricStep,

    /// <summary>A step changes the working format, which the region path's single destination format cannot carry.</summary>
    FormatChange,

    /// <summary>The derived source read is far larger than the output region; a whole-frame run is cheaper.</summary>
    RegionCost,

    /// <summary>A step declares order-dependent or per-call state, which a rectangle walk cannot reproduce.</summary>
    StatefulStep,

}

/// <summary>What <see cref="ProcessingPlan.TryExecuteRegion"/> did.</summary>
/// <param name="Refusal">Why the plan did not run; <see cref="RegionRefusal.None"/> when it did.</param>
/// <param name="BandCount">Bands the region was processed in; 0 when refused.</param>
/// <param name="WorkerCount">Workers the last band's row loop used; 0 when refused.</param>
public readonly record struct RegionResult(RegionRefusal Refusal, int BandCount, int WorkerCount)
{
    /// <summary>True when the plan ran.</summary>
    public bool Succeeded => Refusal == RegionRefusal.None;

    /// <summary>The step that caused the refusal, when one did.</summary>
    public string? RefusingStep { get; init; }
}

/// <summary>Execute a region in source coordinates. The caller owns its destination and its reservation.</summary>
internal static class RegionExecutor
{
    /// <summary>The plan-level conditions, mapped from the single classifier the row pump uses.</summary>
    internal static RegionRefusal Classify(IReadOnlyList<PlanStep> steps, out string? refusingStep) =>
        Classify(steps, hasResize: false, out refusingStep);

    internal static RegionRefusal Classify(IReadOnlyList<PlanStep> steps, bool hasResize, out string? refusingStep)
    {
        if (hasResize)
        {
            refusingStep = "Resize";
            return RegionRefusal.GeometricStep;
        }

        var refusal = StreamingExecutor.Classify(steps, out refusingStep);
        return refusal switch
        {
            StreamRefusal.None => RegionRefusal.None,
            StreamRefusal.GlobalStep => RegionRefusal.GlobalStep,
            StreamRefusal.CompositeStep => RegionRefusal.CompositeStep,
            StreamRefusal.StepNeedsWholeSource => RegionRefusal.StepNeedsWholeSource,
            StreamRefusal.StatefulStep => RegionRefusal.StatefulStep,
            _ => throw new UnreachableException(
                $"StreamRefusal.{refusal} has no region equivalent; the classifier returned a value it never used to."),
        };
    }

    public static RegionResult Execute(ProcessingPlan plan, IRegionSource source, ImageRect region,
        PixelView destination, ExecuteOptions? options, IPixelPool? pool, PhysicalRows? bound = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(source);
        options ??= new ExecuteOptions();

        var width = source.Width;
        var height = source.Height;
        if (width <= 0 || height <= 0)
            throw new ArgumentException($"A region source must have a positive size; got {width}x{height}.", nameof(source));
        if (region.Width <= 0 || region.Height <= 0)
            throw new ArgumentException($"The region is empty: {region}.", nameof(region));
        if (!region.FitsIn(width, height))
            throw new ArgumentException($"The region {region} does not lie inside {width}x{height}.", nameof(region));
        if (destination.Width != region.Width || destination.Height != region.Height)
            throw new ArgumentException(
                $"The destination is {destination.Width}x{destination.Height}; the region is {region.Width}x{region.Height}.",
                nameof(destination));
        if (destination.Format != source.Format)
            throw new ArgumentException(
                $"The destination is {destination.Format}; the source writes {source.Format}.", nameof(destination));

        var steps = plan.Steps;
        var refusal = Classify(steps, plan.HasResize, out var refusingStep);
        if (refusal != RegionRefusal.None)
            return new RegionResult(refusal, 0, 0) { RefusingStep = refusingStep };

        // A no-op region is a direct source copy: it rents no windows and has no operator scratch.
        if (steps.Count == 0)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            source.ReadRegion(region, destination);
            return new RegionResult(RegionRefusal.None, 1, 1);
        }

        var rows = bound ?? PhysicalRows.Bind(plan, width, height, source.Format, options, region);
        var window = rows.SourceWindow;
        steps = rows.Steps;
        WorkingSetBudget.Ensure(rows.Bytes, rows.Undeclared, steps.Count, options, "The region");
        using var lease = options.Workspace?.Reserve(rows.Bytes, "region row chain");
        options.CancellationToken.ThrowIfCancellationRequested();
        using var group = rows.Open(new RowChain.RegionInput(source, window.X, window.Width),
            source.Format, options.CancellationToken, pool);
        group.CopyTo(destination,0,region.Height);
        return new RegionResult(RegionRefusal.None,group.Blocks,group.Workers);
    }

    /// <summary>
    /// Maps a destination rectangle backwards through every step's declared footprint. The bounding box is enough
    /// for the region backend: it accepts only identity and constant-halo footprints, whose union is a rectangle.
    /// </summary>
    internal static ImageRect SourceWindow(IReadOnlyList<PlanStep> steps, ImageRect destination, int width,
        int height)
    {
        var current = destination;
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            current = SourceWindow(steps[i], current, width, height);
            if (current.Width == 0 || current.Height == 0)
                return current;
        }

        return current;
    }

    internal static ImageRect SourceWindow(PlanStep step, ImageRect target, int width, int height) =>
        step.Definition.Contract.Footprint.MapSourceRegions(target, width, height).Normalize()
            .Clamp(width, height).BoundingBox;
}
