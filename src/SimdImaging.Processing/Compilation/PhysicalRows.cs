using SimdImaging.Abstractions;
using SimdImaging.Processing.Fusion;

namespace SimdImaging.Processing.Compilation;

/// <summary>The edge rectangles include downstream support and stay in original image coordinates.
/// Pull stages coexist. Each output goes straight into the next group's source window.</summary>
internal sealed class PhysicalRows
{
    internal IReadOnlyList<PlanStep> Steps { get; }
    internal IReadOnlyList<int> FirstOriginal { get; }
    internal IReadOnlyList<int> OriginalCount { get; }
    internal IReadOnlyList<PhysicalSegment> Segments { get; }
    private readonly ImageRect[] _bounds;
    internal ImageRect SourceWindow => _bounds[0];
    internal ImageRect Target => _bounds[^1];
    internal RowChainGroup.Layout Layout => Segments.Count == 0 ? default : Segments[^1].Layout;
    internal long OutputBytes { get; }
    internal long WindowBytes { get; }
    internal long ScratchBytes { get; }
    internal int Undeclared { get; }
    internal long Bytes => checked(WindowBytes + ScratchBytes + OutputBytes);

    private PhysicalRows(IReadOnlyList<PlanStep> steps, IReadOnlyList<int> first, IReadOnlyList<int> count,
        ImageRect[] bounds, PhysicalSegment[] segments, long outputBytes)
    {
        Steps = steps;
        FirstOriginal = first;
        OriginalCount = count;
        Segments = Array.AsReadOnly(segments);
        _bounds = bounds;
        OutputBytes = outputBytes;
        foreach (var segment in segments)
        {
            WindowBytes = checked(WindowBytes + segment.Layout.WindowBytes);
            ScratchBytes = checked(ScratchBytes + segment.Scratch.PeakBytes);
            Undeclared += segment.Scratch.Undeclared;
        }
    }

    // The largest tile fixes the slab stride and block height. Clip every group, including the
    // halo-only parts of intermediate outputs. The same reservation covers all edge tiles.
    internal PhysicalRows ForTile(ImageRect tile, int width, int height)
    {
        var bounds = Bounds(Steps, tile, width, height, false);
        var segments = new PhysicalSegment[Segments.Count];
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = Segments[i];
            var target = bounds[segment.First + segment.Count];
            var layout = segment.Layout;
            var workers = 1 + (target.Width - 1) / layout.CoreColumns;
            segments[i] = segment with { Workers = workers, Layout = layout with { Owners = workers } };
        }
        return new(Steps, FirstOriginal, OriginalCount, bounds, segments, 0);
    }

    private static ImageRect[] Bounds(IReadOnlyList<PlanStep> steps, ImageRect target, int width, int height, bool tile)
    {
        var bounds = new ImageRect[steps.Count + 1];
        bounds[^1] = target;
        var full = new ImageRect(0, 0, width, height);
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            var next = bounds[i + 1];
            if (next == full) bounds[i] = full;
            else if (tile) bounds[i] = new ImageRect(0, 0,
                (int)Math.Min(width, next.Width + 2L * steps[i].HaloX),
                (int)Math.Min(height, next.Height + 2L * steps[i].HaloY));
            else bounds[i] = RegionExecutor.SourceWindow(steps[i], next, width, height);
        }
        return bounds;
    }

    internal static PhysicalRows Bind(ProcessingPlan plan, int width, int height, WorkingFormat format,
        ExecuteOptions options, ImageRect? region = null, bool tile = false, List<PhysicalRows>? alternatives = null,
        bool borrowSource = false)
    {
        if (region is { } rect && (rect.Width <= 0 || rect.Height <= 0 || !rect.FitsIn(width, height)))
            throw new ArgumentException($"The region {rect} must be nonempty and inside {width}x{height}.", nameof(region));
        var key = PhysicalRun.BindKey(0, width, height, format, plan.BandRows, options, false);
        var steps = PhysicalRun.Fold(plan.Steps, format, key.AllowFusion, out var first, out var count).AsReadOnly();
        var target = region ?? new ImageRect(0, 0, width, height);
        var bounds = Bounds(steps, target, width, height, tile);
        var layouts = alternatives is null ? null : new List<PhysicalSegment[]>();
        var winner = SchedulePlanner.Pump(steps, key, bounds, region is null, borrowSource && steps.Count == 1, layouts);
        var firstIndices = Array.AsReadOnly(first);
        var counts = Array.AsReadOnly(count);
        PhysicalRows BindRows(PhysicalSegment[] segments)
        {
            var output = region is null && segments.Length > 0
                ? checked((long)width * segments[^1].Rows * format.BytesPerPixel()) : 0;
            return new(steps, firstIndices, counts, bounds, segments, output);
        }
        if (layouts is not null)
            foreach (var layout in layouts) alternatives!.Add(BindRows(layout));
        return BindRows(winner);
    }

    internal RowChainGroup Open(RowChain.IRowInput source, WorkingFormat format, CancellationToken cancellation, IPixelPool? pool)
    {
        RowChainGroup? group = null;
        try
        {
            foreach (var segment in Segments)
            {
                var window = _bounds[segment.First];
                var target = _bounds[segment.First + segment.Count];
                group = new RowChainGroup(group ?? source, null, Steps, segment.First, segment.Count, format,
                    segment.Layout, target.X - window.X, target.Y, target.Width, cancellation, pool);
            }
            return group ?? throw new InvalidOperationException("An empty row plan has no groups.");
        }
        catch { group?.Dispose(); throw; }
    }
}
