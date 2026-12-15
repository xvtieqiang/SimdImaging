using System.Runtime.Intrinsics;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;
using SimdImaging.Processing.Fusion;

namespace SimdImaging.Processing.Geometry;

/// <summary>Immutable sampling geometry. Only the bounded weight cache retains coefficient arrays between calls.</summary>
internal readonly record struct ResizeLayout(int SourceWidth, int SourceHeight, WorkingFormat Format,
    int Width, int Height, Resampler Sampler, int TapsX, int TapsY, bool Nearest, int TapX, int TapY)
{
    internal KernelWork Horizontal { get; init; }
    internal KernelWork Vertical { get; init; }

    // Never construct an unbounded table just to price a candidate. Large tables retain the
    // support upper bound. The compiled plan retains counts only, never the cache's arrays.
    private static WeightTable? Axis(int source, int target, int taps, Resampler sampler) =>
        (long)target * (taps + 1L) <= WeightTable.DefaultBudgetBytes / sizeof(float)
            ? WeightTable.Build(source, target, sampler) : null;

    internal WeightTable? VerticalAxis() => Axis(SourceHeight, Height, TapsY, Sampler);

    internal static ResizeLayout Bind(int sw, int sh, WorkingFormat format, int width, int height, Resampler sampler)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var tapsX = TapPlanBuilder.Parameters(sw, width, sampler).Taps;
        var tapsY = TapPlanBuilder.Parameters(sh, height, sampler).Taps;
        var x = 0;
        var y = 0;
        var nearest = sampler == Resampler.Nearest && format == WorkingFormat.Rgba8 &&
            WeightTable.Build(sw, width, sampler).TryUnitTap(out x) &&
            WeightTable.Build(sh, height, sampler).TryUnitTap(out y);
        var layout = new ResizeLayout(sw, sh, format, width, height, sampler, tapsX, tapsY, nearest, x, y);
        if (nearest) return layout;
        var axis = Axis(sw, width, tapsX, sampler);
        var vector = axis?.VectorOutputs ?? 0;
        var shared = axis?.SinglePhase == true ? vector : 0;
        var paired = axis?.PackedWeights is not null ? vector - shared : 0;
        var vertical = Vector256.IsHardwareAccelerated ? width & ~1 : 0;
        return layout with
        {
            Horizontal = new KernelWork(Uniform: shared, Indexed: vector - shared - paired, Paired: paired,
                Single: width - vector) * tapsX,
            Vertical = new KernelWork(Contiguous: vertical, Single: width - vertical) * tapsY,
        };
    }

    internal ResizeWorkspace Stream(ExecuteOptions options, int producerRows = 0) => ResizeWorkspace.Estimate(SourceWidth, SourceHeight,
        Width, Height, TapsX, TapsY, Nearest, Format, options, producerRows, this);

    internal FrameResizeLayout Frame(int degree) => FrameResizeLayout.Bind(this, degree);
}

/// <summary>The complete frame resize allocation and dispatch decision. Source and destination are each charged once.</summary>
internal readonly record struct FrameResizeLayout(ResizeLayout Sampling, int Degree, int BandRows, int BandCount,
    int RingRows, int Workers, long WorkerBytes)
{
    internal long ScratchBytes => checked(WorkerBytes * Workers);
    internal long PeakBytes => checked(((long)Sampling.SourceWidth * Sampling.SourceHeight +
        (long)Sampling.Width * Sampling.Height) * Sampling.Format.BytesPerPixel() + ScratchBytes);

    internal static FrameResizeLayout Bind(ResizeLayout sampling, int degree)
    {
        degree = RowParallel.ResolveDegree(degree);
        var height = sampling.Height;
        var rowsPerWorker = 1 + (height - 1) / degree;
        if (sampling.Nearest)
        {
            var rows = Math.Max(16, rowsPerWorker);
            var count = 1 + (height - 1) / rows;
            return new(sampling, degree, rows, count, 0, Math.Min(degree, count), 0);
        }

        var taps = sampling.TapsY;
        // Each worker keeps its ring across contiguous bands. Only worker boundaries repeat
        // horizontal support. A synthetic storage-only layout has no horizontal filter.
        var work = sampling.Horizontal * sampling.SourceHeight + sampling.Vertical * height;
        if (work.Visits == 0) work = new KernelWork(Contiguous: (double)sampling.Width * height * taps);
        var bound = Math.Min(degree, 1 + (height - 1) / Math.Max(8, taps));
        var machine = ScheduleMachine.Current;
        degree = machine.BestTeam(work, bound);
        if (machine.Teams is { } teams && degree > 1)
        {
            var overlap = Math.Max(0, taps - (double)sampling.SourceHeight / height);
            double Score(int p) => machine.Price(work + sampling.Horizontal * ((p - 1) * overlap), 0, 0, p, 1).Work;
            var score = Score(degree);
            foreach (var team in teams)
            {
                if (team.Workers >= bound) break;
                var other = Score(team.Workers);
                if (other < score) (score, degree) = (other, team.Workers);
            }
        }
        rowsPerWorker = 1 + (height - 1) / degree;
        var stride = checked(sampling.Width * 4);
        var budgetRows = Math.Max(checked(taps + 2), (int)(Resample.ScratchBudgetBytes / ((long)stride * sizeof(float))));
        var scale = (double)height / sampling.SourceHeight;
        var bandRows = (int)Math.Clamp((budgetRows - taps) * Math.Max(scale, 1e-9), 1, 512);
        bandRows = Math.Min(bandRows, rowsPerWorker);
        var bands = 1 + (height - 1) / bandRows;
        var ringRows = Math.Min(sampling.SourceHeight, taps + 2);
        const long maxScratchBytes = 512L << 20;
        var required = checked((long)stride * ringRows * sizeof(float));
        if (required > maxScratchBytes)
            throw new InvalidOperationException(
                $"The vertical pass needs {required / (1024 * 1024)} MiB of scratch " +
                $"({ringRows} rows x {stride} floats), above the {maxScratchBytes / (1024 * 1024)} MiB " +
                "working-set limit. Reduce the downsample ratio or resize in two steps.");
        var tapBytes = (long)Math.Max(taps, Resample.VerticalStackTapLimit) * (sizeof(int) + sizeof(float));
        var workerBytes = checked(((long)sampling.SourceWidth * 4 + stride + (long)stride * ringRows) * sizeof(float) + tapBytes);
        return new(sampling, degree, bandRows, bands, ringRows, Math.Min(degree, bands), workerBytes);
    }
}
