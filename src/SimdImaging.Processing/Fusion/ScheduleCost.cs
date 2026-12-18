using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Fusion;

/// <summary>Affine work and transfer terms for one fixed schedule. The uncalibrated unit-cost
/// convention charges one tap per 32-bit transfer. See docs/theory-baseline.md, section 2.</summary>
internal readonly record struct SchedulePrice(double Work, double Words)
{
    internal static double WordCost => ScheduleMachine.Current.WordCost;
    internal double At(double wordCost) => Work + wordCost * Words;
    internal double Score => At(WordCost);
    public static SchedulePrice operator +(SchedulePrice a, SchedulePrice b) =>
        new(a.Work + b.Work, a.Words + b.Words);
}

/// <summary>Nonnegative word prices for which a selected prefix costs at most as much as its
/// feasible competitors, with their layouts fixed. Null denotes an unbounded upper endpoint.</summary>
internal readonly record struct PriceInterval(double Lower, double? Upper, int Alternatives)
{
    internal PriceInterval Intersect(SchedulePrice chosen, SchedulePrice other)
    {
        var slope = chosen.Words - other.Words;
        var next = this with { Alternatives = Alternatives + 1 };
        // The caller has already compared the intercepts for equal slopes.
        if (slope == 0) return next;
        var crossing = (other.Work - chosen.Work) / slope;
        return slope > 0 ? next with { Upper = Math.Min(Upper ?? double.PositiveInfinity, crossing) }
            : next with { Lower = Math.Max(Lower, crossing) };
    }
}

/// <summary>Logical work and extra traffic. Model structure follows Mullapudi et al. (2016, §4.2)
/// and the total/minimum point distinction of Adams et al. (2019, appendix A). A transfer is a logical
/// access and may hit in cache. Shared frame handoffs have a separate throughput ceiling. Admission uses the actual layout.</summary>
internal readonly record struct ScheduleCost(double Useful, double Repeated, double TransferBytes,
    int Dispatches, SchedulePrice Price)
{
    public double Score => Price.Score;

    public double SharedBytes { get; init; }
    public KernelWork Kernels { get; init; }

    private static ScheduleCost PriceGroup(double useful, double repeated, double bytes, int owners, int dispatches,
        double shared, double contiguous)
    {
        var kernels = new KernelWork(useful + repeated - contiguous, contiguous);
        var price = ScheduleMachine.Current.Price(kernels, bytes - shared, shared, owners, dispatches);
        return new(useful, repeated, bytes, dispatches, price) { SharedBytes = shared, Kernels = kernels };
    }

    internal static int SamplingWorkers(KernelWork row, int rows, int degree, int rowFloor) =>
        ScheduleMachine.Current.BestTeam(row * rows, Math.Min(degree, 1 + (rows - 1) / rowFloor));

    // Sum min(radius, first + j * stride) without looping over the image. A short tail changes
    // the right side of the last seam. Even a radius spanning multiple strips is clipped exactly.
    private static double Support(int first, int stride, int seams, int radius)
    {
        var n = first >= radius ? 0 : Math.Min(seams, 1 + (radius - first - 1) / stride);
        return (double)n * (first + (n - 1.0) * stride / 2) + (double)(seams - n) * radius;
    }

    private static double Visits(PlanStep step) => step.Definition.Contract.Work.Visits;


    internal static ScheduleCost Rows(PlanStep step, int width, int height, int workers, int rows,
        int bytesPerPixel, bool boundary)
    {
        var seams = (height - 1) / rows;
        var extra = Support(rows, rows, seams, step.HaloY) + Support(height - seams * rows, rows, seams, step.HaloY);
        var kernel = step.Definition.Kernels.SeparableKernel is not null && step.HaloY > 0;
        var horizontal = 2.0 * step.HaloX + 1;
        var work = kernel ? horizontal + 2.0 * step.HaloY + 1 : Visits(step);
        // A strip restarts the horizontal ring. Only adapters computing a complete temporary
        // repeat the whole neighbourhood operation on the extra input rows; a separable kernel
        // or a RowInto writer recomputes the horizontal pass only.
        var repeatedWork = kernel || step.Definition.RowInto is not null ? horizontal
            : step.Definition.Into is null ? work : 0;
        var repeated = extra * width * repeatedWork;
        var bytes = boundary ? 2.0 * width * height * bytesPerPixel : 0;
        var useful = (double)width * height * work;
        // A boundary frame is written and reread by the next segment in parallel; the shared
        // copy curve prices that streaming handoff instead of serialising it.
        return PriceGroup(useful, repeated, bytes, workers, 1, bytes, kernel ? useful + repeated : 0);
    }

    internal static ScheduleCost Columns(IReadOnlyList<PlanStep> steps, int first, int count,
        int width, int height, WorkingFormat format, RowChainGroup.Layout layout, bool pumped,
        ImageRect[]? bounds = null)
    {
        var owners = layout.Owners;
        var blocks = 1 + (height - 1) / layout.BlockRows;
        double useful = 0, repeated = 0, traffic = 0, contiguous = 0;
        var frame = new ImageRect(0, 0, width, height);
        var bpp = format.BytesPerPixel();
        long suffix = 0;
        for (var i = first + count - 1; i >= first; i--)
        {
            var step = steps[i];
            var input = bounds?[i] ?? frame;
            var output = bounds?[i + 1] ?? frame;
            // The union is clipped to real image edges. Plan enforces core width >= group halo,
            // so every interior seam has the full support on both sides, including in a region.
            var overlap = 2.0 * suffix * (owners - 1);
            suffix += step.HaloX;
            if (step.HaloY > 0 && step.Definition.Kernels.SeparableKernel is not null)
            {
                // The horizontal ring advances once per *input* row, even across short pulls.
                // Vertical taps run only on the output rectangle. Neither pass restarts per block.
                var work = (2.0 * step.HaloX + 1) * input.Height + (2.0 * step.HaloY + 1) * output.Height;
                useful += output.Width * work;
                repeated += overlap * work;
                contiguous += (output.Width + overlap) * work;
                traffic += 2.0 * step.HaloX * (owners - 1) * input.Height * bpp;
            }
            else
            {
                // A local adapter gets its entire input width unless it declares a column writer.
                // A byte table and a column writer accept an output offset. A whole-window adapter
                // also evaluates its vertical halo on each restart.
                var table = format == WorkingFormat.Rgba8 && step.Definition.Kernels.ByteTable is not null;
                var offsetAware = table || step.Definition.Kernels.IntoColumns is not null;
                var extra = offsetAware ? overlap : input.Width - output.Width + 2.0 * suffix * (owners - 1);
                var work = Visits(step) * output.Height;
                useful += output.Width * work;
                repeated += extra * work;
                if (step.Definition.Into is null && step.HaloY > 0)
                {
                    // Each internal boundary repeats both sides, clipped by the true image edges.
                    var seams = (output.Height - 1) / layout.BlockRows;
                    var restart = Support(layout.BlockRows, layout.BlockRows, seams, step.HaloY) +
                        Support(output.Height - seams * layout.BlockRows, layout.BlockRows, seams, step.HaloY);
                    var restartWork = step.Definition.RowInto is not null ? 2.0 * step.HaloX + 1 : Visits(step);
                    repeated += (input.Height - output.Height + restart) * (output.Width + extra) * restartWork;
                }
            }
        }
        var source = bounds?[first] ?? frame;
        if (!layout.ByRows)
        {
            if (!layout.Storage.BorrowFirst)
                traffic += 2.0 * (source.Width + 2.0 * suffix * (owners - 1)) * source.Height * bpp;
            if (!layout.Storage.DirectLast) traffic += 2.0 * width * height * bpp;
        }
        // Charge the receiving group during partition selection as well as segmentation.
        var handoff = first > 0 ? (double)source.Width * source.Height * bpp * (pumped ? 1 : 2) : 0;
        return PriceGroup(useful, repeated, traffic + handoff, owners, layout.ByRows ? 1 : blocks, handoff, contiguous);
    }
}
