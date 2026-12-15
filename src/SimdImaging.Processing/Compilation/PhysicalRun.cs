using SimdImaging.Abstractions;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Compilation;

/// <summary>One resolved dispatch. Stepwise rows and fused owner windows have different geometry.</summary>
internal readonly record struct PhysicalSegment(int First, int Count, int Rows, int Bands, int Workers,
    bool Whole, RowChainGroup.Layout Layout, WorkingSetBudget.Scratch Scratch, ScheduleCost Cost = default,
    PriceInterval PrefixPrices = default);

/// <summary>Binding is independent of the pixel lease. No cursor, mutable scratch or cancellation token is cached.</summary>
internal sealed class PhysicalRun
{
    internal readonly record struct Key(int Version, int Width, int Height, WorkingFormat Format, int BandRows,
        int Degree, bool ExplicitSingle, bool AllowFusion, bool ForceFusion, long Limit);

    internal Key Binding { get; }
    internal IReadOnlyList<PlanStep> Steps { get; }
    internal IReadOnlyList<int> FirstOriginal { get; }
    internal IReadOnlyList<int> OriginalCount { get; }
    private readonly PhysicalSegment[] _segments;
    internal ReadOnlySpan<PhysicalSegment> Segments => _segments;
    internal MemoryEstimate Estimate { get; }
    internal FrameResizeLayout? TrailingResize { get; }
    internal bool HasCategoryBoundary { get; }
    internal int BandCount { get; }

    internal static Key BindKey(int version, int width, int height, WorkingFormat format, int bandRows,
        ExecuteOptions options, bool observe)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(bandRows);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxDegreeOfParallelism);
        return new(version, width, height, format, bandRows, RowParallel.ResolveDegree(options.MaxDegreeOfParallelism),
            options.MaxDegreeOfParallelism == 1, options.AllowFusion && !observe, options.ForceFusion, Math.Max(0, options.MaxWorkingBytes));
    }

    internal PhysicalRun(IReadOnlyList<PlanStep> logical, Key key,
        (int Width, int Height, Resampler Resampler)? resize = null)
    {
        Binding = key;
        var steps = Fold(logical, key.Format, key.AllowFusion, out var firsts, out var counts);
        Steps = steps.AsReadOnly();
        FirstOriginal = Array.AsReadOnly(firsts);
        OriginalCount = Array.AsReadOnly(counts);
        var width = key.Width;
        var height = key.Height;
        _segments = SchedulePlanner.Frame(Steps, key);
        foreach (var segment in _segments)
        {
            HasCategoryBoundary |= segment.Whole;
            BandCount = checked(BandCount + segment.Bands);
        }
        if (resize is { } target)
        {
            var layout = ResizeLayout.Bind(width, height, key.Format, target.Width, target.Height, target.Resampler)
                .Frame(key.Degree);
            TrailingResize = layout;
            BandCount = checked(BandCount + layout.BandCount);
        }
        Estimate = MemoryEstimator.EstimateBound(this);
    }

    // Explicit LUTs and certified byte transforms share the same representation. Snapshot the table
    // handles, never the caller's mutable step list. Probes run lazily after the execution reservation.
    internal static List<PlanStep> Fold(IReadOnlyList<PlanStep> logical, WorkingFormat format, bool fold,
        out int[] firstOriginal, out int[] originalCount)
    {
        var steps = new List<PlanStep>(logical.Count);
        var firsts = new List<int>(logical.Count);
        var counts = new List<int>(logical.Count);
        for (var first = 0; first < logical.Count;)
        {
            var end = first + 1;
            if (fold && format == WorkingFormat.Rgba8 && logical[first].Definition.Kernels.ByteTable is not null)
                while (end < logical.Count && logical[end].Definition.Kernels.ByteTable is not null) end++;
            firsts.Add(first);
            counts.Add(end - first);
            steps.Add(end == first + 1 ? logical[first] : Compose(logical, first, end));
            first = end;
        }
        firstOriginal = firsts.ToArray();
        originalCount = counts.ToArray();
        return steps;
    }

    private static PlanStep Compose(IReadOnlyList<PlanStep> logical, int first, int end)
    {
        var tables = new Lazy<byte[]>[end - first];
        var names = new string[tables.Length];
        var probes = 0;
        for (var i = first; i < end; i++)
        {
            names[i - first] = logical[i].Name;
            tables[i - first] = logical[i].Definition.Kernels.ByteTable!;
            if (logical[i].Lut is null) probes++;
        }
        var composed = new Lazy<byte[]>(() =>
        {
            var table = (byte[])tables[0].Value.Clone();
            for (var i = 1; i < tables.Length; i++)
            {
                var next = tables[i].Value;
                for (var j = 0; j < table.Length; j++)
                    table[j] = next[(j & ~255) + table[j]];
            }
            return table;
        });
        // One composed table, one table per generated transform and one serial probe's two rows and LUT.
        var bytes = (1L + probes + (probes == 0 ? 0 : 3)) * 1024;
        return new PlanStep(ImageOp.PointLut(string.Join(" + ", names), composed, bytes));
    }
}
